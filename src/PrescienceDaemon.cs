using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Prescience.Daemon
{
    internal sealed class PrescienceMonitor : NativeWindow, IDisposable
    {
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_POWERBROADCAST = 0x0218;
        private const int WM_DEVICECHANGE = 0x0219;
        private const int WM_PRESCIENCE_CONFIG_CHANGED = 0x8001;
        private const int WM_PRESCIENCE_NETWORK_CHANGED = 0x8002;
        private const int PBT_POWERSETTINGCHANGE = 0x8013;
        private const int DBT_DEVNODES_CHANGED = 0x0007;
        private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0;
        private const uint TH32CS_SNAPPROCESS = 0x00000002;

        private static Guid GUID_LIDSWITCH_STATE_CHANGE = new Guid("BA3E0F4D-B817-4094-A2D1-D56379E6A0F3");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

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
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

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
        private struct DISPLAYCONFIG_RATIONAL
        {
            public uint Numerator;
            public uint Denominator;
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
            public DISPLAYCONFIG_RATIONAL refreshRate;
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
        private const string ConfigChangedEventName = @"Local\PrescienceConfigChanged";

        private IntPtr _notifyHandle;
        private int? _lastState;
        private readonly bool _dryRun;
        private readonly string _logPath;
        private readonly System.Windows.Forms.Timer _blocklistTimer;
        private readonly System.Windows.Forms.Timer _displayDebounceTimer;
        private readonly System.Windows.Forms.Timer _networkPollTimer;
        private readonly EventWaitHandle _configChangedEvent;
        private RegisteredWaitHandle _configChangedWait;
        private DateTime _lastBlocklistWriteUtc = DateTime.MinValue;
        private string _activeBlocklistPath;
        private readonly HashSet<string> _blocklistApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _externalMonitorConnected;
        private bool _disableOnExternalMonitor;
        private bool _disableLidLockOnExternalMonitor;
        private ProfileKind _activeProfile = ProfileKind.Default;
        private string _activeSsid;
        private bool _profileLogged;
        private bool _holdingDisplayRequired;
        private bool _manualPause;
        private bool _manualLidPause;
        private bool _lastLidLockPaused;
        private string _pauseReason;
        private readonly PresenceLockEngine _presenceEngine;
        private static readonly object LogSync = new object();

        public event Action<bool, string> StatusChanged;
        public event Action<string> PresenceChanged;

        public string ActiveProfileName
        {
            get { return ProfileStore.DisplayName(_activeProfile); }
        }

        public string PresenceStatus
        {
            get { return _presenceEngine != null ? _presenceEngine.Status : "Presence: waiting for sensor"; }
        }

        public bool ManualPause
        {
            get { return _manualPause; }
        }

        public bool ManualLidPause
        {
            get { return _manualLidPause; }
        }

        public bool IsLidLockPaused
        {
            get { return _manualLidPause || (_disableLidLockOnExternalMonitor && _externalMonitorConnected); }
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

        public void SetManualLidPause(bool paused)
        {
            _manualLidPause = paused;
            Log("Lid auto-lock " + (paused ? "paused (manual)." : "resumed."));
            Action<bool, string> handler = StatusChanged;
            if (handler != null)
            {
                handler(_holdingDisplayRequired, _pauseReason);
            }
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

            _externalMonitorConnected = HasExternalMonitorConnected();
            _activeSsid = WifiHelper.GetConnectedSsid();
            _activeProfile = ProfileStore.ResolveProfile(_activeSsid);
            ProfileSettings initialSettings = ProfileStore.Load(_activeProfile);
            _disableOnExternalMonitor = initialSettings.DisablePresenceOnExternalMonitor;
            _disableLidLockOnExternalMonitor = initialSettings.DisableLidLockOnExternalMonitor;
            Log("Active profile: " + ProfileStore.DisplayName(_activeProfile) + (string.IsNullOrEmpty(_activeSsid) ? " (no Wi-Fi)" : " (Wi-Fi: " + _activeSsid + ")"));
            _profileLogged = true;
            LoadBlocklistIfChanged();

            _configChangedEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ConfigChangedEventName);
            _configChangedWait = ThreadPool.RegisterWaitForSingleObject(_configChangedEvent, OnConfigChangedSignal, null, -1, false);

            _blocklistTimer = new System.Windows.Forms.Timer();
            _blocklistTimer.Interval = 5000;
            _blocklistTimer.Tick += (s, e) => EvaluateAutoLockSuppression();

            _displayDebounceTimer = new System.Windows.Forms.Timer();
            _displayDebounceTimer.Interval = 1500;
            _displayDebounceTimer.Tick += (s, e) =>
            {
                _displayDebounceTimer.Stop();
                _externalMonitorConnected = HasExternalMonitorConnected();
                EvaluateAutoLockSuppression();
            };

            _networkPollTimer = new System.Windows.Forms.Timer();
            _networkPollTimer.Interval = 120000;
            _networkPollTimer.Tick += (s, e) => RefreshProfile(false);
            _networkPollTimer.Start();

            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;

            SyncBlocklistTimer();
            EvaluateAutoLockSuppression();

            bool useCustomEngine = !EllipticVlsHelper.UseDefaultThinkPadEngine();
            _presenceEngine = new PresenceLockEngine(
                dryRun,
                Log,
                () => _holdingDisplayRequired ? (_pauseReason ?? "paused") : null,
                _activeProfile,
                initialSettings,
                useCustomEngine);
            _presenceEngine.PresenceChanged += s =>
            {
                Action<string> handler = PresenceChanged;
                if (handler != null)
                {
                    handler(s);
                }
            };
        }

        private void OnNetworkChanged(object sender, EventArgs e)
        {
            PostNetworkChanged();
        }

        private void OnNetworkAvailabilityChanged(object sender, NetworkAvailabilityEventArgs e)
        {
            PostNetworkChanged();
        }

        private void PostNetworkChanged()
        {
            try
            {
                IntPtr hwnd = this.Handle;
                if (hwnd != IntPtr.Zero)
                {
                    PostMessage(hwnd, WM_PRESCIENCE_NETWORK_CHANGED, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch
            {
                // Ignore handle race during shutdown.
            }
        }

        private void RefreshProfile(bool forceReloadSettings)
        {
            string ssid = WifiHelper.GetConnectedSsid();
            ProfileKind profile = ProfileStore.ResolveProfile(ssid);
            bool profileChanged = !_profileLogged || profile != _activeProfile || !string.Equals(ssid, _activeSsid, StringComparison.Ordinal);

            if (!profileChanged && !forceReloadSettings)
            {
                return;
            }

            _activeSsid = ssid;
            _activeProfile = profile;
            _profileLogged = true;

            ProfileSettings settings = ProfileStore.Load(profile);
            _disableOnExternalMonitor = settings.DisablePresenceOnExternalMonitor;
            _disableLidLockOnExternalMonitor = settings.DisableLidLockOnExternalMonitor;

            if (profileChanged)
            {
                Log("Active profile: " + ProfileStore.DisplayName(profile) + (string.IsNullOrEmpty(ssid) ? " (no Wi-Fi)" : " (Wi-Fi: " + ssid + ")"));
            }

            bool useCustomEngine = !EllipticVlsHelper.UseDefaultThinkPadEngine();
            if (_presenceEngine != null)
            {
                _presenceEngine.ApplyProfile(profile, settings, useCustomEngine);
            }

            EvaluateAutoLockSuppression();
            Action<bool, string> handler = StatusChanged;
            if (handler != null)
            {
                handler(_holdingDisplayRequired, _pauseReason);
            }
        }

        private void OnConfigChangedSignal(object state, bool timedOut)
        {
            if (timedOut)
            {
                return;
            }
            try
            {
                IntPtr hwnd = this.Handle;
                if (hwnd != IntPtr.Zero)
                {
                    PostMessage(hwnd, WM_PRESCIENCE_CONFIG_CHANGED, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch
            {
                // Ignore handle race during shutdown.
            }
        }

        private void SyncBlocklistTimer()
        {
            bool shouldRun = _blocklistApps.Count > 0;
            if (shouldRun && !_blocklistTimer.Enabled)
            {
                _blocklistTimer.Start();
            }
            else if (!shouldRun && _blocklistTimer.Enabled)
            {
                _blocklistTimer.Stop();
            }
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

            var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                    if (line.Length > 0)
                    {
                        loaded.Add(line);
                    }
                }
            }

            _blocklistApps.Clear();
            foreach (string app in loaded)
            {
                _blocklistApps.Add(app);
            }
            _lastBlocklistWriteUtc = writeUtc;
            _activeBlocklistPath = sourcePath;
        }

        private string FindRunningBlocklistedApp()
        {
            if (_blocklistApps.Count == 0)
            {
                return null;
            }

            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            {
                return null;
            }

            try
            {
                var entry = new PROCESSENTRY32();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                if (Process32First(snapshot, ref entry))
                {
                    do
                    {
                        string exeName = Path.GetFileNameWithoutExtension(entry.szExeFile);
                        if (!string.IsNullOrEmpty(exeName) && _blocklistApps.Contains(exeName))
                        {
                            return exeName;
                        }
                    }
                    while (Process32Next(snapshot, ref entry));
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }

            return null;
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
            int val = ReadRegistryDword(PrescienceKey, "DisablePresenceOnExternalMonitor", -1);
            if (val != -1)
            {
                return val != 0;
            }
            // Fall back to the legacy EllipticVLS setting until saved from the updated config UI.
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
                bool shouldHold = false;
                string reason = null;

                if (_manualPause)
                {
                    shouldHold = true;
                    reason = "manual";
                }

                if (!shouldHold)
                {
                    string matchedApp = FindRunningBlocklistedApp();
                    if (matchedApp != null)
                    {
                        shouldHold = true;
                        reason = "app: " + matchedApp;
                    }
                }

                if (!shouldHold && _disableOnExternalMonitor && _externalMonitorConnected)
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

                bool lidPaused = IsLidLockPaused;
                bool lidChanged = (lidPaused != _lastLidLockPaused);
                _lastLidLockPaused = lidPaused;

                if (stateChanged || lidChanged)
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
            else if (m.Msg == WM_DISPLAYCHANGE ||
                     (m.Msg == WM_DEVICECHANGE && m.WParam.ToInt64() == DBT_DEVNODES_CHANGED))
            {
                _externalMonitorConnected = HasExternalMonitorConnected();
                EvaluateAutoLockSuppression();
                _displayDebounceTimer.Stop();
                _displayDebounceTimer.Start();
            }
            else if (m.Msg == WM_PRESCIENCE_NETWORK_CHANGED)
            {
                RefreshProfile(false);
            }
            else if (m.Msg == WM_PRESCIENCE_CONFIG_CHANGED)
            {
                LoadBlocklistIfChanged();
                SyncBlocklistTimer();
                RefreshProfile(true);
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
                if (_manualLidPause)
                {
                    Log((_dryRun ? "[DryRun] " : "") + "Lid closed while lid auto-lock is paused -> skipping LockWorkStation().");
                }
                else if (_disableLidLockOnExternalMonitor)
                {
                    _externalMonitorConnected = HasExternalMonitorConnected();
                    if (_externalMonitorConnected)
                    {
                        Log((_dryRun ? "[DryRun] " : "") + "Lid closed with external monitor connected -> skipping LockWorkStation().");
                        return;
                    }
                    if (_dryRun)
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
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            if (_networkPollTimer != null)
            {
                _networkPollTimer.Stop();
                _networkPollTimer.Dispose();
            }
            if (_presenceEngine != null)
            {
                _presenceEngine.Dispose();
            }
            if (_configChangedWait != null)
            {
                _configChangedWait.Unregister(null);
                _configChangedWait = null;
            }
            if (_configChangedEvent != null)
            {
                _configChangedEvent.Dispose();
            }
            if (_displayDebounceTimer != null)
            {
                _displayDebounceTimer.Stop();
                _displayDebounceTimer.Dispose();
            }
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
