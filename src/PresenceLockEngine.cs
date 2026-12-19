using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Prescience.Daemon
{
    // Optional command-line overrides used for testing without touching the registry.
    internal sealed class PresenceOptions
    {
        public int? LockDelaySeconds;
        public int? DimLeadSeconds;
    }

    // Prescience's own presence dim/lock policy, driven by the Elliptic presence sensor.
    //
    // Sensor semantics (see MAINTAINERS.md): the presence flag is a level that is reported on change
    // (False ~4-6 s after leaving, True ~1-2 s after arriving), state 4 = low power while away,
    // 5 -> 2 = wake-up. Reports only arrive on change, so the engine is edge driven and cross-checks
    // every decision against real keyboard/mouse input.
    internal sealed class PresenceLockEngine : IDisposable
    {
        private const string PrescienceKey = @"SOFTWARE\Prescience";
        private const double InputGraceSeconds = 2.0;       // input this recent contradicts a "left" report
        private const double FallbackIdleSeconds = 10.0;    // sensor says away + this long without input -> start countdown anyway
        private const double DimOpacity = 0.8;
        private const int DisplayOffDelayMs = 500;
        private const double WakeCooldownSeconds = 5.0;
        private const uint WM_SYSCOMMAND = 0x0112;
        private const uint ES_DISPLAY_REQUIRED = 0x00000002;
        private const uint DESKTOP_READOBJECTS = 0x0001;
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const ushort VK_SPACE = 0x20;
        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
        private static readonly IntPtr SC_MONITORPOWER = new IntPtr(0xF170);
        private static readonly IntPtr MONITOR_ON = new IntPtr(-1);
        private static readonly IntPtr MONITOR_OFF = new IntPtr(2);

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)]
            public MOUSEINPUT mi;
            [FieldOffset(0)]
            public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION u;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool LockWorkStation();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint SetThreadExecutionState(uint esFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        private readonly bool _dryRun;
        private readonly Action<string> _log;
        private readonly Func<string> _suppressedReason;
        private readonly PresenceOptions _options;
        private readonly Control _ui;
        private readonly System.Windows.Forms.Timer _tick;
        private readonly System.Windows.Forms.Timer _displayOffTimer;

        private SensorReader _reader;
        private DimOverlay _overlay;
        private bool _disposed;

        private int _lockDelay;
        private int _dimLead;
        private bool _wakeOnApproach;
        private bool _settingsLogged;

        private bool _sensorSeen;
        private bool _present = true;        // assume the user is here when the daemon starts
        private bool _pending;               // countdown to lock running
        private bool _graceWait;             // sensor says away but the user is still active: waiting for idle
        private bool _lockedThisLeave;
        private bool _dimmed;
        private DateTime _pendingStart;
        private DateTime _lockedAt;
        private DateTime _lastWakeAttempt = DateTime.MinValue;
        private uint _inputTickAtStart;
        private string _status = "Presence: waiting for sensor";

        public event Action<string> PresenceChanged;

        public string Status
        {
            get { return _status; }
        }

        public PresenceLockEngine(bool dryRun, Action<string> log, Func<string> suppressedReason, PresenceOptions options)
        {
            _dryRun = dryRun;
            _log = log;
            _suppressedReason = suppressedReason;
            _options = options ?? new PresenceOptions();

            _ui = new Control();
            IntPtr forceHandle = _ui.Handle; // create the handle on the UI thread so BeginInvoke works
            GC.KeepAlive(forceHandle);

            _tick = new System.Windows.Forms.Timer();
            _tick.Interval = 250;
            _tick.Tick += delegate { Evaluate(); };

            _displayOffTimer = new System.Windows.Forms.Timer();
            _displayOffTimer.Interval = DisplayOffDelayMs;
            _displayOffTimer.Tick += delegate
            {
                _displayOffTimer.Stop();
                TurnOffDisplay();
            };

            ReloadSettings();
        }

        // ------------------------------------------------------------ settings

        private static int ReadRegistryDword(string name, int fallback)
        {
            try
            {
                using (RegistryKey key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(PrescienceKey, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue(name);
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

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }

        public void ReloadSettings()
        {
            int lockDelay = Clamp(_options.LockDelaySeconds.HasValue ? _options.LockDelaySeconds.Value : ReadRegistryDword("PresenceLockDelaySeconds", 0), 0, 3600);
            int dimLead = Clamp(_options.DimLeadSeconds.HasValue ? _options.DimLeadSeconds.Value : ReadRegistryDword("PresenceDimLeadSeconds", 0), 0, 600);
            bool wakeOnApproach = ReadRegistryDword("PresenceWakeOnApproach", 1) != 0;

            bool changed = !_settingsLogged || lockDelay != _lockDelay || dimLead != _dimLead || wakeOnApproach != _wakeOnApproach;
            _lockDelay = lockDelay;
            _dimLead = dimLead;
            _wakeOnApproach = wakeOnApproach;
            _settingsLogged = true;

            if (changed)
            {
                _log("Presence engine active (lock " + (lockDelay == 0 ? "immediately" : "after " + lockDelay + "s") + " after leaving, dim "
                    + (dimLead == 0 ? "off" : dimLead + "s before lock")
                    + ", wake " + (wakeOnApproach ? "on" : "off")
                    + (_dryRun ? ", dry-run" : "") + ").");
            }

            StartReader();
            UpdateStatus();
        }

        // ------------------------------------------------------------ sensor wiring

        private void StartReader()
        {
            if (_reader != null)
            {
                return;
            }
            _sensorSeen = false;
            _reader = new SensorReader();
            _reader.Info += delegate(string m) { PostToUi(delegate { _log(m); UpdateStatus(); }); };
            _reader.Connected += delegate { PostToUi(delegate { _sensorSeen = true; UpdateStatus(); }); };
            _reader.ReportReceived += delegate(SensorReport r) { PostToUi(delegate { OnReport(r); }); };
            _reader.Start();
        }

        private void StopReader()
        {
            if (_reader != null)
            {
                _reader.Stop();
                _reader = null;
            }
        }

        private void PostToUi(MethodInvoker action)
        {
            try
            {
                if (!_disposed && _ui.IsHandleCreated && !_ui.IsDisposed)
                {
                    _ui.BeginInvoke(action);
                }
            }
            catch (InvalidOperationException)
            {
                // Shutting down.
            }
        }

        private static string StateName(byte s)
        {
            switch (s)
            {
                case 1: return "Unknown";
                case 2: return "Ready";
                case 3: return "Not available";
                case 4: return "No data";
                case 5: return "Initializing";
                case 6: return "Access denied";
                case 7: return "Error";
                default: return "?(" + s + ")";
            }
        }

        // ------------------------------------------------------------ decisions

        private void OnReport(SensorReport r)
        {
            if (_disposed)
            {
                return;
            }

            _sensorSeen = true;
            _log("Presence sensor: state=" + StateName(r.State) + " presence="
                + (r.Present.HasValue ? r.Present.Value.ToString() : "n/a") + (r.Initial ? " (initial, ignored)" : ""));

            if (r.Initial)
            {
                // An immediate cached report after connecting may be stale: accept True to update status,
                // but ignore False so we don't lock the user out right as the daemon starts.
                if (r.Present.HasValue && r.Present.Value)
                {
                    OnPresent();
                }
                UpdateStatus();
                return;
            }

            if (r.Present.HasValue && r.Present.Value)
            {
                OnPresent();
            }
            else if (r.State == 5)
            {
                // Waking up: wait for the presence flag.
            }
            else if (_present && ((r.Present.HasValue && !r.Present.Value) || r.State == 4))
            {
                OnLeave();
            }
            UpdateStatus();
        }

        private void OnPresent()
        {
            bool wasAway = !_present;
            bool wasLocked = _lockedThisLeave;
            _present = true;
            _graceWait = false;
            _lockedThisLeave = false;
            _displayOffTimer.Stop();
            CancelPending(true);
            _tick.Stop();
            if (wasAway)
            {
                _log("Presence: user is back.");
                if (_wakeOnApproach && (wasLocked || IsWorkstationLocked()))
                {
                    WakeDisplay();
                }
            }
        }

        private void OnLeave()
        {
            _present = false;
            _lockedThisLeave = false;
            CancelPending(true);
            _graceWait = false;
            _log("Presence: user left.");

            string reason = _suppressedReason();
            double idle = IdleSeconds();
            if (reason != null)
            {
                _log("Presence: auto-lock paused (" + reason + "); not locking.");
                _graceWait = true; // re-evaluated by the timer once the pause ends
            }
            else if (idle < InputGraceSeconds)
            {
                _log("Presence: sensor says away but input was " + idle.ToString("F1") + "s ago; waiting for the user to go idle.");
                _graceWait = true;
            }
            else
            {
                BeginPending();
            }
            _tick.Start();
        }

        private void BeginPending()
        {
            _pending = true;
            _pendingStart = DateTime.UtcNow;
            _inputTickAtStart = LastInputTick();
            _dimmed = false;
            _log("Presence: starting lock countdown (" + (_lockDelay == 0 ? "immediate" : _lockDelay + "s") + ").");
            Evaluate();
        }

        private void CancelPending(bool hideOverlay)
        {
            _pending = false;
            if (hideOverlay)
            {
                HideDim();
            }
        }

        // Runs every 250 ms while a leave is being processed.
        private void Evaluate()
        {
            if (_disposed)
            {
                _tick.Stop();
                return;
            }

            if (_present)
            {
                _tick.Stop();
                return;
            }

            if (_lockedThisLeave)
            {
                // Sensor never reported the return but the user is typing again after the lock -> they are back.
                if ((DateTime.UtcNow - _lockedAt).TotalSeconds > 3 && IdleSeconds() < 1.0)
                {
                    _log("Presence: input after lock without a presence report; assuming the user is back.");
                    OnPresent();
                    UpdateStatus();
                }
                return;
            }

            string reason = _suppressedReason();
            if (reason != null)
            {
                if (_pending)
                {
                    _log("Presence: auto-lock paused (" + reason + "); countdown cancelled.");
                    CancelPending(true);
                    _graceWait = true;
                    UpdateStatus();
                }
                return;
            }

            if (_pending)
            {
                if (LastInputTick() != _inputTickAtStart)
                {
                    _log("Presence: input during countdown; cancelled (sensor still reports away).");
                    CancelPending(true);
                    _graceWait = true;
                    UpdateStatus();
                    return;
                }

                double elapsed = (DateTime.UtcNow - _pendingStart).TotalSeconds;
                if (_dimLead > 0 && _lockDelay > 0 && !_dimmed && elapsed >= _lockDelay - _dimLead)
                {
                    ShowDim();
                }
                if (elapsed >= _lockDelay)
                {
                    FireLock();
                }
                return;
            }

            if (_graceWait && IdleSeconds() >= FallbackIdleSeconds)
            {
                _graceWait = false;
                _log("Presence: sensor reports away and the user has been idle for " + FallbackIdleSeconds + "s.");
                BeginPending();
                UpdateStatus();
            }
        }

        private void FireLock()
        {
            HideDim();
            _pending = false;
            _graceWait = false;
            _lockedThisLeave = true;
            _lockedAt = DateTime.UtcNow;

            if (_dryRun)
            {
                _log("[DryRun] Presence: would lock the workstation and turn off the display now.");
            }
            else if (!LockWorkStation())
            {
                int err = Marshal.GetLastWin32Error();
                _log("Presence: LockWorkStation() failed with Win32 error " + err + ".");
            }
            else
            {
                _log("Presence: workstation locked.");
                _displayOffTimer.Stop();
                _displayOffTimer.Start();
            }
            UpdateStatus();
        }

        private void TurnOffDisplay()
        {
            if (_disposed || _present)
            {
                return;
            }
            if (!PostMessage(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, MONITOR_OFF))
            {
                int err = Marshal.GetLastWin32Error();
                _log("Presence: failed to turn off display (Win32 error " + err + ").");
            }
            else
            {
                _log("Presence: display turned off.");
            }
        }

        private void WakeDisplay()
        {
            DateTime now = DateTime.UtcNow;
            if ((now - _lastWakeAttempt).TotalSeconds < WakeCooldownSeconds)
            {
                return;
            }
            _lastWakeAttempt = now;

            if (_dryRun)
            {
                _log("[DryRun] Presence: would wake display on approach.");
                return;
            }

            _log("Presence: waking display on approach.");
            // One-shot pulse (no ES_CONTINUOUS) asks Windows to turn the display on without holding a wake lock.
            SetThreadExecutionState(ES_DISPLAY_REQUIRED);
            PostMessage(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, MONITOR_ON);

            // Simulate a spacebar press only if the workstation is actually locked, so we never type
            // into an active app. Note: Windows UIPI may block SendInput on the Winlogon secure desktop
            // from an unelevated process; log the result so we can verify during testing.
            if (IsWorkstationLocked())
            {
                TrySendSpaceKey();
            }
        }

        private void TrySendSpaceKey()
        {
            var inputs = new INPUT[2];
            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].u.ki.wVk = VK_SPACE;
            inputs[1].type = INPUT_KEYBOARD;
            inputs[1].u.ki.wVk = VK_SPACE;
            inputs[1].u.ki.dwFlags = KEYEVENTF_KEYUP;

            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
            if (sent == 0)
            {
                int err = Marshal.GetLastWin32Error();
                _log("Presence: Space key wake blocked/failed (Win32 error " + err + ").");
            }
            else
            {
                _log("Presence: sent Space key to wake lock screen / Windows Hello.");
            }
        }

        private static bool IsWorkstationLocked()
        {
            IntPtr desktop = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (desktop == IntPtr.Zero)
            {
                return true; // Unelevated access to the Winlogon secure desktop is denied while locked.
            }
            CloseDesktop(desktop);
            return false;
        }

        // ------------------------------------------------------------ dim overlay

        private void ShowDim()
        {
            _dimmed = true;
            if (_dryRun)
            {
                _log("[DryRun] Presence: would dim the screen now.");
                return;
            }
            try
            {
                if (_overlay == null)
                {
                    _overlay = new DimOverlay(DimOpacity);
                }
                _overlay.Show();
                _log("Presence: screen dimmed.");
            }
            catch (Exception ex)
            {
                _log("Presence: dim overlay failed: " + ex.Message);
            }
        }

        private void HideDim()
        {
            bool wasDimmed = _dimmed;
            _dimmed = false;
            if (_overlay != null)
            {
                _overlay.Dispose();
                _overlay = null;
                if (wasDimmed)
                {
                    _log("Presence: dim overlay removed.");
                }
            }
        }

        // ------------------------------------------------------------ helpers

        private static uint LastInputTick()
        {
            var info = new LASTINPUTINFO();
            info.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            return GetLastInputInfo(ref info) ? info.dwTime : 0;
        }

        private static double IdleSeconds()
        {
            uint last = LastInputTick();
            if (last == 0)
            {
                return 0;
            }
            return (uint)(Environment.TickCount - (int)last) / 1000.0;
        }

        private void UpdateStatus()
        {
            string status;
            if (!_sensorSeen)
            {
                status = "Presence: waiting for sensor";
            }
            else if (_present)
            {
                status = "Presence: present";
            }
            else if (_lockedThisLeave)
            {
                status = "Presence: away (locked)";
            }
            else if (_pending)
            {
                status = "Presence: away (locking...)";
            }
            else
            {
                status = "Presence: away";
            }

            if (!string.Equals(status, _status, StringComparison.Ordinal))
            {
                _status = status;
                Action<string> handler = PresenceChanged;
                if (handler != null)
                {
                    handler(status);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            StopReader();
            _displayOffTimer.Stop();
            _displayOffTimer.Dispose();
            _tick.Stop();
            _tick.Dispose();
            HideDim();
            _ui.Dispose();
        }
    }

    // Semi-transparent, click-through, topmost black overlay on every monitor.
    internal sealed class DimOverlay : IDisposable
    {
        private readonly List<Form> _forms = new List<Form>();
        private readonly double _opacity;

        private sealed class OverlayForm : Form
        {
            private const int WS_EX_TRANSPARENT = 0x00000020;
            private const int WS_EX_TOOLWINDOW = 0x00000080;
            private const int WS_EX_LAYERED = 0x00080000;
            private const int WS_EX_NOACTIVATE = 0x08000000;

            public OverlayForm(Rectangle bounds, double opacity)
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                Bounds = bounds;
                BackColor = Color.Black;
                Opacity = opacity;
                ShowInTaskbar = false;
                TopMost = true;
            }

            protected override bool ShowWithoutActivation
            {
                get { return true; }
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
                    return cp;
                }
            }
        }

        public DimOverlay(double opacity)
        {
            _opacity = opacity;
        }

        public void Show()
        {
            if (_forms.Count > 0)
            {
                return;
            }
            foreach (Screen screen in Screen.AllScreens)
            {
                var form = new OverlayForm(screen.Bounds, _opacity);
                _forms.Add(form);
                form.Show();
            }
        }

        public void Dispose()
        {
            foreach (Form form in _forms)
            {
                try
                {
                    form.Close();
                    form.Dispose();
                }
                catch
                {
                    // Ignore teardown races.
                }
            }
            _forms.Clear();
        }
    }
}
