using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Prescience.Daemon
{
    // Prescience's own presence dim/lock policy, driven by the Elliptic presence sensor.
    //
    // Sensor semantics (see MAINTAINERS.md): the presence flag is a level that is reported on change
    // (False ~4-6 s after leaving, True ~1-2 s after arriving), state 4 = low power while away,
    // 5 -> 2 = wake-up. Reports only arrive on change, so the engine is edge driven and cross-checks
    // every decision against real keyboard/mouse input.
    internal sealed class PresenceLockEngine : IDisposable
    {
        private const double InputGraceSeconds = 2.0;       // input this recent contradicts a "left" report
        private const double LeaveDebounceSeconds = 2.5;    // away report must persist this long before locking
        private const double WakeGraceSeconds = 3.0;        // ignore transient Ready+False during sensor wake-up
        private const double PostPresentCooldownSeconds = 3.0; // ignore sensor drops right after user returned
        private const double FallbackIdleSeconds = 45.0;    // sensor stuck in away after user input -> wait this long before locking
        private const int MonitorOffToLockMs = 80;
        private const int LockRetryMs = 200;
        private const int MaxLockAttempts = 3;
        private const int PostLockCleanupMs = 300;
        private const uint WM_SYSCOMMAND = 0x0112;
        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
        private static readonly IntPtr SC_MONITORPOWER = new IntPtr(0xF170);
        private static readonly IntPtr MONITOR_OFF = new IntPtr(2);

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

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private readonly bool _dryRun;
        private readonly Action<string> _log;
        private readonly Func<string> _suppressedReason;
        private readonly Control _ui;
        private readonly System.Windows.Forms.Timer _tick;
        private readonly System.Windows.Forms.Timer _postBlackoutTimer;
        private int _postBlackoutStage; // 0 = idle, 1 = committed (waiting to lock), 2 = waiting to dispose blackout
        private int _lockAttempts;

        private SensorReader _reader;
        private LockAnimationOverlay _lockAnim;
        private bool _disposed;

        private bool _enabled;
        private int _lockDelay;
        private int _dimLead;
        private ProfileKind _activeProfile = ProfileKind.Default;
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

        public PresenceLockEngine(bool dryRun, Action<string> log, Func<string> suppressedReason, ProfileKind initialProfile, ProfileSettings initialSettings, bool enabled)
        {
            _dryRun = dryRun;
            _log = log;
            _suppressedReason = suppressedReason;

            _ui = new Control();
            IntPtr forceHandle = _ui.Handle; // create the handle on the UI thread so BeginInvoke works
            GC.KeepAlive(forceHandle);

            _tick = new System.Windows.Forms.Timer();
            _tick.Interval = 250;
            _tick.Tick += delegate { Evaluate(); };

            _postBlackoutTimer = new System.Windows.Forms.Timer();
            _postBlackoutTimer.Tick += OnPostBlackoutTick;

            ApplyProfile(initialProfile, initialSettings, enabled);
        }

        // ------------------------------------------------------------ settings

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }

        public void ApplyProfile(ProfileKind profile, ProfileSettings settings, bool enabled)
        {
            if (settings == null)
            {
                settings = new ProfileSettings();
            }

            int lockDelay = Clamp(settings.LockDelaySeconds, 0, 3600);
            int dimLead = Clamp(settings.DimLeadSeconds, 0, 600);

            bool changed = !_settingsLogged || enabled != _enabled || profile != _activeProfile || lockDelay != _lockDelay || dimLead != _dimLead;
            _enabled = enabled;
            _activeProfile = profile;
            _lockDelay = lockDelay;
            _dimLead = dimLead;
            _settingsLogged = true;

            if (changed)
            {
                if (enabled)
                {
                    _log("Presence engine active [" + ProfileStore.DisplayName(profile) + "] (dim "
                        + (dimLead == 0 ? "off" : dimLead + "s") + ", lock delay "
                        + (lockDelay == 0 ? "0s" : lockDelay + "s after dim")
                        + (_dryRun ? ", dry-run" : "") + ").");
                }
                else
                {
                    _log("Presence engine paused (using default ThinkPad presence engine).");
                }
            }

            if (enabled)
            {
                StartReader();
            }
            else
            {
                StopReader();
                CancelPending(true);
                if (_postBlackoutStage == 0)
                {
                    CancelLockAnimation();
                }
                _debouncingLeave = false;
                _waking = false;
                _graceWait = false;
                _present = true;
                _lockedThisLeave = false;
                _tick.Stop();
            }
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
            if (_disposed || !_enabled)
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
            // Once MONITOR_OFF has been sent (_postBlackoutStage > 0), we are committed to locking so
            // the PC can never be left black and unlocked.
            if (_postBlackoutStage == 0)
            {
                CancelLockAnimation();
            }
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
            if (_postBlackoutStage == 0)
            {
                CancelLockAnimation();
            }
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
            int totalWait = _dimLead + _lockDelay;
            _log("Presence: starting countdown (dim=" + _dimLead + "s, lock delay=" + _lockDelay + "s, total=" + totalWait + "s).");
            Evaluate();
        }

        private void CancelPending(bool hideOverlay)
        {
            _pending = false;
            if (hideOverlay && _dimmed)
            {
                HideDim();
            }
        }

        // Runs every 250 ms while a leave is being processed.
        private void Evaluate()
        {
            if (_disposed || !_enabled)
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

            if (_lockAnim != null && !_dimmed && _postBlackoutStage == 0)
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
                if (_lockAnim != null && _postBlackoutStage == 0)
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
                int totalWait = _dimLead + _lockDelay;
                if (_dimLead > 0 && !_dimmed)
                {
                    ShowDim();
                }
                if (elapsed >= totalWait)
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
            _pending = false;
            _graceWait = false;

            if (_lockAnim != null)
            {
                if (_dimmed)
                {
                    // Seamless transition from the open-eye warning hold straight into closing the eyelid.
                    _dimmed = false;
                    _log("Presence: closing lock animation.");
                    _lockAnim.BeginClose(CompleteLock);
                    _tick.Start();
                    UpdateStatus();
                }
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
            if (_disposed || _present)
            {
                CancelLockAnimation();
                return;
            }

            _lockedThisLeave = true;
            _lockedAt = DateTime.UtcNow;

            if (_dryRun)
            {
                CancelLockAnimation();
                _log("[DryRun] Presence: would turn off display and lock workstation now.");
                UpdateStatus();
                return;
            }

            // Turn off the display right as the screen hits 100% black, wait briefly so the panel
            // begins powering down, then lock underneath, and finally dispose the black backdrop.
            if (!PostMessage(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, MONITOR_OFF))
            {
                int err = Marshal.GetLastWin32Error();
                _log("Presence: failed to turn off display (Win32 error " + err + ").");
            }
            else
            {
                _log("Presence: display turned off at end of animation.");
            }

            _postBlackoutStage = 1;
            _lockAttempts = 0;
            _postBlackoutTimer.Interval = MonitorOffToLockMs;
            _postBlackoutTimer.Start();
            UpdateStatus();
        }

        private void OnPostBlackoutTick(object sender, EventArgs e)
        {
            _postBlackoutTimer.Stop();
            if (_disposed)
            {
                EnsureLockIfCommitted();
                CancelLockAnimation();
                return;
            }

            if (_postBlackoutStage == 1)
            {
                _lockAttempts++;
                if (!LockWorkStation())
                {
                    int err = Marshal.GetLastWin32Error();
                    _log("Presence: LockWorkStation() failed (attempt " + _lockAttempts + "/" + MaxLockAttempts + ", Win32 error " + err + ").");
                    if (_lockAttempts < MaxLockAttempts)
                    {
                        _postBlackoutTimer.Interval = LockRetryMs;
                        _postBlackoutTimer.Start();
                        return;
                    }
                    CancelLockAnimation();
                }
                else
                {
                    _log("Presence: workstation locked.");
                    _postBlackoutStage = 2;
                    _postBlackoutTimer.Interval = PostLockCleanupMs;
                    _postBlackoutTimer.Start();
                }
                UpdateStatus();
            }
            else
            {
                CancelLockAnimation();
            }
        }

        private void EnsureLockIfCommitted()
        {
            if (_postBlackoutStage == 1 && !_dryRun)
            {
                if (LockWorkStation())
                {
                    _log("Presence: workstation locked during shutdown.");
                }
                else
                {
                    int err = Marshal.GetLastWin32Error();
                    _log("Presence: LockWorkStation() failed during shutdown (Win32 error " + err + ").");
                }
            }
        }

        private void CancelLockAnimation()
        {
            _dimmed = false;
            _postBlackoutStage = 0;
            if (_postBlackoutTimer != null)
            {
                _postBlackoutTimer.Stop();
            }
            if (_lockAnim != null)
            {
                _lockAnim.Dispose();
                _lockAnim = null;
            }
        }

        // ------------------------------------------------------------ warning preview (open eye)

        private void ShowDim()
        {
            _dimmed = true;
            try
            {
                if (_lockAnim == null)
                {
                    _lockAnim = new LockAnimationOverlay(null, true);
                }
                _log("Presence: showing open-eye warning frame.");
            }
            catch (Exception ex)
            {
                _dimmed = false;
                _log("Presence: warning preview failed: " + ex.Message);
            }
        }

        private void HideDim()
        {
            bool wasDimmed = _dimmed;
            _dimmed = false;
            if (wasDimmed && _postBlackoutStage == 0)
            {
                CancelLockAnimation();
                _log("Presence: warning preview cancelled.");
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
            if (!_enabled)
            {
                status = "Presence: ThinkPad engine";
            }
            else if (!_sensorSeen)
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
            EnsureLockIfCommitted();
            _postBlackoutTimer.Stop();
            _postBlackoutTimer.Dispose();
            _tick.Stop();
            _tick.Dispose();
            CancelLockAnimation();
            _ui.Dispose();
        }
    }
}
