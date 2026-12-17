using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Prescience.Daemon
{
    internal sealed class PrescienceMonitor : NativeWindow, IDisposable
    {
        private const int WM_POWERBROADCAST = 0x0218;
        private const int PBT_POWERSETTINGCHANGE = 0x8013;
        private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0;

        private static Guid GUID_LIDSWITCH_STATE_CHANGE = new Guid("BA3E0F4D-B817-4094-A2D1-D56379E6A0F3");

        [StructLayout(LayoutKind.Sequential)]
        private struct POWERBROADCAST_SETTING_HEADER
        {
            public Guid PowerSetting;
            public uint DataLength;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid PowerSettingGuid, int Flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterPowerSettingNotification(IntPtr Handle);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool LockWorkStation();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint SetThreadExecutionState(uint esFlags);

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public ulong refreshRate;
            public uint scanLineOrdering;
            [MarshalAs(UnmanagedType.Bool)]
            public bool targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(
            uint flags,
            ref uint numPathArrayElements,
            [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
            ref uint numModeInfoArrayElements,
            IntPtr modeInfoArray,
            IntPtr currentTopologyId);

        private const uint QDC_ONLY_ACTIVE_PATHS = 2;
        private const uint ES_CONTINUOUS = 0x80000000;
        private const uint ES_DISPLAY_REQUIRED = 0x00000002;
        private const string BlocklistPath = @"C:\ProgramData\Prescience\disable_autolock_apps.txt";
        private const string LegacyBlocklistPath = @"C:\ProgramData\PresenceLockConfig\disable_autolock_apps.txt";
        private const string VlsPluggedInKey = @"SOFTWARE\Elliptic Labs\Virtual Lock Sensor\UserSettings\PluggedIn";
        private const string PrescienceKey = @"SOFTWARE\Prescience";

        private IntPtr _notifyHandle;
        private int? _lastState;
        private readonly bool _dryRun;
        private readonly string _logPath;
        private readonly System.Windows.Forms.Timer _blocklistTimer;
        private DateTime _lastBlocklistWriteUtc = DateTime.MinValue;
        private string _activeBlocklistPath;
        private readonly List<string> _blocklistApps = new List<string>();
        private bool _holdingDisplayRequired;
        private bool _manualPause;
        private string _pauseReason;
        private static readonly object LogSync = new object();

        public event Action<bool, string> StatusChanged;

        public bool ManualPause
        {
            get { return _manualPause; }
        }

        public bool IsAutoLockPaused
        {
            get { return _holdingDisplayRequired; }
        }

        public string PauseReason
        {
            get { return _pauseReason; }
        }

        public void SetManualPause(bool paused)
        {
            _manualPause = paused;
            EvaluateAutoLockSuppression();
        }

        public PrescienceMonitor(bool dryRun, string logPath)
        {
            _dryRun = dryRun;
            _logPath = string.IsNullOrWhiteSpace(logPath) ? null : logPath;

            CreateHandle(new CreateParams());
            _notifyHandle = RegisterPowerSettingNotification(this.Handle, ref GUID_LIDSWITCH_STATE_CHANGE, DEVICE_NOTIFY_WINDOW_HANDLE);
            if (_notifyHandle == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                DestroyHandle();
                throw new Win32Exception(err, "RegisterPowerSettingNotification failed.");
            }

            _blocklistTimer = new System.Windows.Forms.Timer();
            _blocklistTimer.Interval = 5000;
            _blocklistTimer.Tick += (s, e) => EvaluateAutoLockSuppression();
            _blocklistTimer.Start();
            EvaluateAutoLockSuppression();
        }

        private void LoadBlocklistIfChanged()
        {
            string sourcePath = File.Exists(BlocklistPath)
                ? BlocklistPath
                : (File.Exists(LegacyBlocklistPath) ? LegacyBlocklistPath : null);

            if (sourcePath == null)
            {
                _blocklistApps.Clear();
                _lastBlocklistWriteUtc = DateTime.MinValue;
                _activeBlocklistPath = null;
                return;
            }

            DateTime writeUtc = File.GetLastWriteTimeUtc(sourcePath);
            if (string.Equals(sourcePath, _activeBlocklistPath, StringComparison.OrdinalIgnoreCase) &&
                writeUtc == _lastBlocklistWriteUtc)
            {
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loaded = new List<string>();
            using (var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs, Encoding.UTF8))
            {
                string rawLine;
                while ((rawLine = reader.ReadLine()) != null)
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (line.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        line = line.Substring(0, line.Length - 4).Trim();
                    }
                    if (line.Length > 0 && seen.Add(line))
                    {
                        loaded.Add(line);
                    }
                }
            }

            _blocklistApps.Clear();
            _blocklistApps.AddRange(loaded);
            _lastBlocklistWriteUtc = writeUtc;
            _activeBlocklistPath = sourcePath;
        }

        private static int ReadRegistryDword(string subKey, string valueName, int fallback)
        {
            try
            {
                using (RegistryKey key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(subKey, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue(valueName);
                        if (val != null)
                        {
                            return Convert.ToInt32(val);
                        }
                    }
                }
            }
            catch
            {
                // Ignore registry read failures.
            }
            return fallback;
        }

        private static bool IsDisableOnExternalMonitorEnabled()
        {
            return ReadRegistryDword(VlsPluggedInKey, "EnableWithExternalMonitor", 1) == 0;
        }

        private static bool IsDisableLidLockOnExternalMonitorEnabled()
        {
            return ReadRegistryDword(PrescienceKey, "DisableLidLockWithExternalMonitor", 0) != 0;
        }

        private static bool HasExternalMonitorConnected()
        {
            if (Screen.AllScreens.Length > 1)
            {
                return true;
            }

            try
            {
                uint numPaths;
                uint numModes;
                if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out numPaths, out numModes) != 0 || numPaths == 0)
                {
                    return false;
                }

                var paths = new DISPLAYCONFIG_PATH_INFO[numPaths];
                IntPtr modeBuf = Marshal.AllocHGlobal((int)(numModes * 64));
                try
                {
                    if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref numPaths, paths, ref numModes, modeBuf, IntPtr.Zero) == 0)
                    {
                        for (int i = 0; i < numPaths; i++)
                        {
                            uint tech = paths[i].targetInfo.outputTechnology;
                            // Internal panel technologies: LVDS (6), DisplayPort Embedded (11), UDI Embedded (13), Internal (0x80000000)
                            if (tech != 0x80000000 && tech != 11 && tech != 6 && tech != 13)
                            {
                                return true;
                            }
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(modeBuf);
                }
            }
            catch
            {
                // Ignore display query failures.
            }

            return false;
        }

        private void EvaluateAutoLockSuppression()
        {
            try
            {
                LoadBlocklistIfChanged();

                bool shouldHold = false;
                string reason = null;

                if (_manualPause)
                {
                    shouldHold = true;
                    reason = "manual";
                }

                if (!shouldHold)
                {
                    foreach (string appName in _blocklistApps)
                    {
                        Process[] procs = Process.GetProcessesByName(appName);
                        try
                        {
                            if (procs.Length > 0)
                            {
                                shouldHold = true;
                                reason = "app: " + appName;
                                break;
                            }
                        }
                        finally
                        {
                            foreach (Process p in procs)
                            {
                                p.Dispose();
                            }
                        }
                    }
                }

                if (!shouldHold && IsDisableOnExternalMonitorEnabled() && HasExternalMonitorConnected())
                {
                    shouldHold = true;
                    reason = "external monitor";
                }

                bool stateChanged = (shouldHold != _holdingDisplayRequired) || !string.Equals(reason, _pauseReason, StringComparison.Ordinal);

                if (shouldHold && !_holdingDisplayRequired)
                {
                    SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED);
                    _holdingDisplayRequired = true;
                    _pauseReason = reason;
                    Log("Auto-lock paused (" + reason + ").");
                }
                else if (shouldHold && _holdingDisplayRequired && stateChanged)
                {
                    _pauseReason = reason;
                    Log("Auto-lock pause reason changed (" + reason + ").");
                }
                else if (!shouldHold && _holdingDisplayRequired)
                {
                    SetThreadExecutionState(ES_CONTINUOUS);
                    _holdingDisplayRequired = false;
                    _pauseReason = null;
                    Log("Auto-lock resumed.");
                }

                if (stateChanged)
                {
                    Action<bool, string> handler = StatusChanged;
                    if (handler != null)
                    {
                        handler(_holdingDisplayRequired, _pauseReason);
                    }
                }
            }
            catch
            {
                // Ignore transient file or process enumeration errors.
            }
        }

        public void Log(string message)
        {
            WriteLog(_logPath, message);
        }

        public static void WriteLog(string logPath, string message)
        {
            if (string.IsNullOrWhiteSpace(logPath))
            {
                return;
            }

            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message;
            lock (LogSync)
            {
                string dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_POWERBROADCAST && m.WParam.ToInt64() == PBT_POWERSETTINGCHANGE)
            {
                HandlePowerSettingChange(m.LParam);
            }

            base.WndProc(ref m);
        }

        private void HandlePowerSettingChange(IntPtr lParam)
        {
            if (lParam == IntPtr.Zero)
            {
                return;
            }

            var header = (POWERBROADCAST_SETTING_HEADER)Marshal.PtrToStructure(lParam, typeof(POWERBROADCAST_SETTING_HEADER));
            if (header.PowerSetting != GUID_LIDSWITCH_STATE_CHANGE)
            {
                return;
            }

            int dataOffset = Marshal.SizeOf(typeof(POWERBROADCAST_SETTING_HEADER));
            int state = header.DataLength >= 4
                ? Marshal.ReadInt32(lParam, dataOffset)
                : Marshal.ReadByte(lParam, dataOffset);

            string label = state == 0 ? "Closed" : "Open";

            if (!_lastState.HasValue)
            {
                _lastState = state;
                Log("Initial lid state: " + label);
                return;
            }

            if (state == _lastState.Value)
            {
                return;
            }

            int previous = _lastState.Value;
            _lastState = state;
            Log("Lid state changed: " + label);

            if (previous != 0 && state == 0)
            {
                if (IsDisableLidLockOnExternalMonitorEnabled() && HasExternalMonitorConnected())
                {
                    Log((_dryRun ? "[DryRun] " : "") + "Lid closed with external monitor connected -> skipping LockWorkStation().");
                }
                else if (_dryRun)
                {
                    Log("[DryRun] Lid closed -> skipping LockWorkStation().");
                }
                else if (!LockWorkStation())
                {
                    int err = Marshal.GetLastWin32Error();
                    Log("LockWorkStation() failed with Win32 error " + err + ": " + new Win32Exception(err).Message);
                }
                else
                {
                    Log("Workstation locked.");
                }
            }
        }

        public void Dispose()
        {
            if (_blocklistTimer != null)
            {
                _blocklistTimer.Stop();
                _blocklistTimer.Dispose();
            }
            if (_holdingDisplayRequired)
            {
                SetThreadExecutionState(ES_CONTINUOUS);
                _holdingDisplayRequired = false;
            }
            if (_notifyHandle != IntPtr.Zero)
            {
                UnregisterPowerSettingNotification(_notifyHandle);
                _notifyHandle = IntPtr.Zero;
            }
            if (this.Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }
}
