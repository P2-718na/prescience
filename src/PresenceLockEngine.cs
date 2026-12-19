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
        private const double LeaveDebounceSeconds = 2.5;    // away report must persist this long before locking
        private const double WakeGraceSeconds = 3.0;        // ignore transient Ready+False during sensor wake-up
        private const double PostPresentCooldownSeconds = 3.0; // ignore sensor drops right after user returned
        private const double FallbackIdleSeconds = 45.0;    // sensor stuck in away after user input -> wait this long before locking
        private const double DimOpacity = 0.8;

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool LockWorkStation();

        private readonly bool _dryRun;
        private readonly Action<string> _log;
        private readonly Func<string> _suppressedReason;
        private readonly PresenceOptions _options;
        private readonly Control _ui;
        private readonly System.Windows.Forms.Timer _tick;

        private SensorReader _reader;
        private DimOverlay _overlay;
        private LockAnimationOverlay _lockAnim;
        private bool _disposed;

        private int _lockDelay;
        private int _dimLead;
        private bool _settingsLogged;

        private bool _sensorSeen;
        private bool _present = true;        // assume the user is here when the daemon starts
        private bool _pending;               // countdown to lock running
        private bool _debouncingLeave;       // away report seen; waiting LeaveDebounceSeconds for confirmation
        private bool _waking;                // Initializing(5) seen; waiting for Ready+True
        private bool _graceWait;             // sensor says away but the user is still active: waiting for idle
        private bool _lockedThisLeave;
        private bool _dimmed;
        private DateTime _pendingStart;
        private DateTime _leaveDebounceStart;
        private DateTime _wakingSince;
        private DateTime _lastPresentAt = DateTime.MinValue;
        private DateTime _lockedAt;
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

            bool changed = !_settingsLogged || lockDelay != _lockDelay || dimLead != _dimLead;
            _lockDelay = lockDelay;
            _dimLead = dimLead;
            _settingsLogged = true;

            if (changed)
            {
                _log("Presence engine active (lock " + (lockDelay == 0 ? "immediately" : "after " + lockDelay + "s") + " after leaving, dim "
                    + (dimLead == 0 ? "off" : dimLead + "s before lock")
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
                // Sensor is waking up: ignore the transient Ready+False that precedes Ready+True,
                // and cancel any pending leave debounce triggered by the preceding No data drop.
                _waking = true;
                _wakingSince = DateTime.UtcNow;
                if (_debouncingLeave)
                {
                    _debouncingLeave = false;
                    _log("Presence: leave debounce cancelled (sensor waking up).");
                }
            }
            else if (_waking && r.State == 2 && (DateTime.UtcNow - _wakingSince).TotalSeconds < WakeGraceSeconds)
            {
                // Still inside wake-up window (Ready+False usually precedes Ready+True by ~100-500 ms).
            }
            else if (_present && ((r.Present.HasValue && !r.Present.Value) || r.State == 4))
            {
                BeginLeaveDebounce();
            }
            UpdateStatus();
        }

        private void BeginLeaveDebounce()
        {
            if (_debouncingLeave)
            {
                return;
            }
            if ((DateTime.UtcNow - _lastPresentAt).TotalSeconds < PostPresentCooldownSeconds && IsRecentInput())
            {
                _log("Presence: ignoring away report right after user returned.");
                return;
            }
            _debouncingLeave = true;
            _leaveDebounceStart = DateTime.UtcNow;
            _log("Presence: away report received; confirming for " + LeaveDebounceSeconds.ToString("F1") + "s.");
            _tick.Start();
        }

        private static bool IsRecentInput()
        {
            return IdleSeconds() < InputGraceSeconds;
        }

        private void OnPresent()
        {
            bool wasAway = !_present;
            bool wasDebouncing = _debouncingLeave;
            _present = true;
            _waking = false;
            _debouncingLeave = false;
            _graceWait = false;
            _lockedThisLeave = false;
            _lastPresentAt = DateTime.UtcNow;
            CancelPending(true);
            CancelLockAnimation();
            _tick.Stop();
            if (wasDebouncing)
            {
                _log("Presence: leave debounce cancelled (user present).");
            }
            if (wasAway)
            {
                _log("Presence: user is back.");
            }
        }

        private void OnLeave()
        {
            _present = false;
            _waking = false;
            _debouncingLeave = false;
            _lockedThisLeave = false;
            CancelPending(true);
            CancelLockAnimation();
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
                if (_debouncingLeave)
                {
                    double debounced = (DateTime.UtcNow - _leaveDebounceStart).TotalSeconds;
                    if (debounced >= LeaveDebounceSeconds)
                    {
                        _debouncingLeave = false;
                        OnLeave();
                        UpdateStatus();
                    }
                    return;
                }
                _tick.Stop();
                return;
            }

            if (_lockAnim != null)
            {
                if (LastInputTick() != _inputTickAtStart)
                {
                    _log("Presence: input during lock animation; cancelled (sensor still reports away).");
                    CancelLockAnimation();
                    _graceWait = true;
                    UpdateStatus();
                }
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
                if (_lockAnim != null)
                {
                    _log("Presence: auto-lock paused (" + reason + "); animation cancelled.");
                    CancelLockAnimation();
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

            if (_lockAnim != null)
            {
                return;
            }

            _log("Presence: playing lock animation.");
            try
            {
                _lockAnim = new LockAnimationOverlay(CompleteLock);
                _tick.Start();
            }
            catch (Exception ex)
            {
                _log("Presence: lock animation failed (" + ex.Message + "); locking immediately.");
                CompleteLock();
            }
            UpdateStatus();
        }

        private void CompleteLock()
        {
            _lockAnim = null;
            if (_disposed || _present)
            {
                return;
            }

            _lockedThisLeave = true;
            _lockedAt = DateTime.UtcNow;

            if (_dryRun)
            {
                _log("[DryRun] Presence: would lock the workstation now.");
            }
            else if (!LockWorkStation())
            {
                int err = Marshal.GetLastWin32Error();
                _log("Presence: LockWorkStation() failed with Win32 error " + err + ".");
            }
            else
            {
                _log("Presence: workstation locked.");
            }
            UpdateStatus();
        }

        private void CancelLockAnimation()
        {
            if (_lockAnim != null)
            {
                _lockAnim.Dispose();
                _lockAnim = null;
            }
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
            else if (_pending || _lockAnim != null)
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
            _tick.Stop();
            _tick.Dispose();
            CancelLockAnimation();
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
