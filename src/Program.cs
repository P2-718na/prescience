using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Prescience.Config;
using Prescience.Daemon;

[assembly: AssemblyTitle("Prescience")]
[assembly: AssemblyDescription("ThinkPad presence-sensing and lid-close workstation auto-locking toolkit")]
[assembly: AssemblyProduct("Prescience")]
[assembly: AssemblyCompany("@P2-718na")]
[assembly: AssemblyCopyright("Copyright (c) 2026 @P2-718na (AGPL-3.0)")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace Prescience
{
    internal static class Program
    {
        private const string DaemonMutexName = @"Local\PrescienceDaemon_Mutex";
        private const string ConfigMutexName = @"Local\PrescienceConfig_Mutex";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int SW_RESTORE = 9;

        [STAThread]
        private static int Main(string[] args)
        {
            bool runConfig = false;
            bool syncVls = false;
            bool previewAnim = false;
            bool dryRun = false;
            bool skipPowerConfig = false;
            string logPath = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--config", StringComparison.OrdinalIgnoreCase))
                {
                    runConfig = true;
                }
                else if (string.Equals(arg, "--sync-vls", StringComparison.OrdinalIgnoreCase))
                {
                    syncVls = true;
                }
                else if (string.Equals(arg, "--preview-lock-animation", StringComparison.OrdinalIgnoreCase))
                {
                    previewAnim = true;
                }
                else if (string.Equals(arg, "--dry-run", StringComparison.OrdinalIgnoreCase))
                {
                    dryRun = true;
                }
                else if (string.Equals(arg, "--skip-power-config", StringComparison.OrdinalIgnoreCase))
                {
                    skipPowerConfig = true;
                }
                else if (string.Equals(arg, "--log", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    logPath = args[++i];
                }
            }

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => LogCrash("UI ThreadException", e.Exception, runConfig);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => LogCrash("UnhandledException", e.ExceptionObject as Exception, runConfig);

            if (syncVls)
            {
                if (IsAdministrator())
                {
                    EllipticVlsHelper.SyncVlsEngineState(EllipticVlsHelper.UseDefaultThinkPadEngine());
                }
                return 0;
            }

            if (previewAnim)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var ctx = new ApplicationContext())
                using (var anim = new LockAnimationOverlay(ctx.ExitThread))
                {
                    Application.Run(ctx);
                }
                return 0;
            }

            if (runConfig)
            {
                return RunConfigMode();
            }

            return RunDaemonMode(dryRun, skipPowerConfig, logPath);
        }

        private static int RunConfigMode()
        {
            if (!IsAdministrator())
            {
                LaunchElevatedConfig();
                return 0;
            }

            bool createdNew;
            using (var mutex = new Mutex(false, ConfigMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    FocusConfigWindow();
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }

            return 0;
        }

        private static int RunDaemonMode(bool dryRun, bool skipPowerConfig, string logPath)
        {
            bool createdNew;
            using (var mutex = new Mutex(false, DaemonMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    // Daemon is already running; open the configuration UI instead.
                    LaunchElevatedConfig();
                    return 0;
                }

                if (!skipPowerConfig)
                {
                    ConfigurePowerPlan(logPath);
                }

                if (!dryRun)
                {
                    EnsureVlsSyncedForSelectedEngine(logPath);
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                using (var monitor = new PrescienceMonitor(dryRun, logPath))
                using (var trayContext = new PrescienceTrayContext(monitor))
                {
                    monitor.Log("Monitoring lid switch and presence overrides" + (dryRun ? " (dry-run)" : "") + ".");
                    Application.Run(trayContext);
                    monitor.Log("Prescience daemon stopped.");
                }
            }

            return 0;
        }

        internal static bool LaunchElevatedConfig()
        {
            if (IsConfigAlreadyOpen())
            {
                FocusConfigWindow();
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = "--config",
                    UseShellExecute = true,
                    Verb = IsAdministrator() ? string.Empty : "runas"
                };
                Process.Start(psi);
                return true;
            }
            catch (Win32Exception ex)
            {
                // 1223 = ERROR_CANCELLED (user declined the UAC prompt).
                if (ex.NativeErrorCode != 1223)
                {
                    MessageBox.Show(
                        "Failed to open Prescience Configuration: " + ex.Message,
                        "Prescience",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
                return false;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Failed to open Prescience Configuration: " + ex.Message,
                    "Prescience",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }
        }

        internal static bool IsConfigAlreadyOpen()
        {
            if (FindWindow(null, MainForm.WindowTitle) != IntPtr.Zero)
            {
                return true;
            }

            try
            {
                using (Mutex existing = Mutex.OpenExisting(ConfigMutexName))
                {
                    return existing != null;
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Mutex exists and is owned by an elevated instance.
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void FocusConfigWindow()
        {
            IntPtr hwnd = FindWindow(null, MainForm.WindowTitle);
            if (hwnd != IntPtr.Zero)
            {
                ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
            }
        }

        private static void LogCrash(string kind, Exception ex, bool showDialog)
        {
            string details = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + kind + "] "
                + (ex != null ? ex.ToString() : "(unknown exception)");
            try
            {
                PrescienceMonitor.WriteLog(@"C:\ProgramData\Prescience\crash.log", details);
            }
            catch
            {
                // Ignore logging errors during crash handling.
            }
            if (showDialog && ex != null)
            {
                try
                {
                    MessageBox.Show(ex.Message + "\r\n\r\nDetails written to C:\\ProgramData\\Prescience\\crash.log",
                        "Prescience Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                catch
                {
                    // Ignore UI errors during crash handling.
                }
            }
        }

        private static void EnsureVlsSyncedForSelectedEngine(string logPath)
        {
            bool useDefault = EllipticVlsHelper.UseDefaultThinkPadEngine();
            if (!EllipticVlsHelper.NeedsVlsSync(useDefault))
            {
                return;
            }

            if (IsAdministrator())
            {
                try
                {
                    if (EllipticVlsHelper.SyncVlsEngineState(useDefault))
                    {
                        PrescienceMonitor.WriteLog(logPath, useDefault
                            ? "Re-enabled default ThinkPad presence engine (EllipticVLS)."
                            : "Disabled default ThinkPad presence engine (EllipticVLS).");
                    }
                }
                catch (Exception ex)
                {
                    PrescienceMonitor.WriteLog(logPath, "Failed to sync EllipticVLS state: " + ex.Message);
                }
                return;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = "--sync-vls",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (Process proc = Process.Start(psi))
                {
                    if (proc != null)
                    {
                        proc.WaitForExit(35000);
                    }
                }
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223) // ERROR_CANCELLED
                {
                    PrescienceMonitor.WriteLog(logPath, "Failed to elevate for EllipticVLS sync: " + ex.Message);
                }
            }
            catch (Exception ex)
            {
                PrescienceMonitor.WriteLog(logPath, "Failed to elevate for EllipticVLS sync: " + ex.Message);
            }
        }

        private static bool IsAdministrator()
        {
            using (WindowsIdentity id = WindowsIdentity.GetCurrent())
            {
                var principal = new WindowsPrincipal(id);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        private static void ConfigurePowerPlan(string logPath)
        {
            string[][] commands = new[]
            {
                new[] { "/setacvalueindex", "SCHEME_CURRENT", "SUB_BUTTONS", "LIDACTION", "0" },
                new[] { "/setdcvalueindex", "SCHEME_CURRENT", "SUB_BUTTONS", "LIDACTION", "0" },
                new[] { "/setactive", "SCHEME_CURRENT" }
            };

            foreach (string[] cmdArgs in commands)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "powercfg.exe",
                        Arguments = string.Join(" ", cmdArgs),
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    using (var proc = Process.Start(psi))
                    {
                        if (proc != null)
                        {
                            proc.WaitForExit(5000);
                            if (proc.ExitCode != 0)
                            {
                                PrescienceMonitor.WriteLog(logPath, "powercfg " + psi.Arguments + " exited with code " + proc.ExitCode);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    PrescienceMonitor.WriteLog(logPath, "powercfg error: " + ex.Message);
                }
            }
        }
    }

    internal sealed class PrescienceTrayContext : ApplicationContext
    {
        private readonly PrescienceMonitor _monitor;
        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _pausePresenceMenuItem;
        private readonly ToolStripMenuItem _pauseLidMenuItem;
        private readonly ToolStripMenuItem _statusMenuItem;
        private readonly ToolStripMenuItem _presenceMenuItem;
        private IntPtr _iconHandle;
        private Icon _trayIcon;
        private bool? _lastIconPresencePaused;
        private bool? _lastIconLidPaused;
        private bool _disposed;

        public PrescienceTrayContext(PrescienceMonitor monitor)
        {
            _monitor = monitor;

            _menu = new ContextMenuStrip();

            var openItem = new ToolStripMenuItem("Open Configuration...");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += (s, e) => OpenConfig();

            _pausePresenceMenuItem = new ToolStripMenuItem("Pause Presence Auto-Lock");
            _pausePresenceMenuItem.CheckOnClick = true;
            _pausePresenceMenuItem.Click += (s, e) => _monitor.SetManualPause(_pausePresenceMenuItem.Checked);

            _pauseLidMenuItem = new ToolStripMenuItem("Pause Lid Auto-Lock");
            _pauseLidMenuItem.CheckOnClick = true;
            _pauseLidMenuItem.Click += (s, e) => _monitor.SetManualLidPause(_pauseLidMenuItem.Checked);

            _statusMenuItem = new ToolStripMenuItem("Status: Active");
            _statusMenuItem.Enabled = false;

            _presenceMenuItem = new ToolStripMenuItem(_monitor.PresenceStatus);
            _presenceMenuItem.Enabled = false;

            var exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += (s, e) => ExitThread();

            _menu.Items.Add(openItem);
            _menu.Items.Add(_pausePresenceMenuItem);
            _menu.Items.Add(_pauseLidMenuItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_statusMenuItem);
            _menu.Items.Add(_presenceMenuItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(exitItem);

            _notifyIcon = new NotifyIcon
            {
                ContextMenuStrip = _menu,
                Visible = false
            };
            _notifyIcon.MouseClick += OnTrayMouseClick;

            _monitor.StatusChanged += OnMonitorStatusChanged;
            _monitor.PresenceChanged += OnMonitorPresenceChanged;
            UpdateStatus(_monitor.IsAutoLockPaused, _monitor.PauseReason);
            _notifyIcon.Visible = true;
        }

        private void OnTrayMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                ShowTrayMenu();
            }
        }

        private void ShowTrayMenu()
        {
            MethodInfo showContextMenu = typeof(NotifyIcon).GetMethod(
                "ShowContextMenu",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (showContextMenu != null)
            {
                showContextMenu.Invoke(_notifyIcon, null);
            }
            else
            {
                _menu.Show(Cursor.Position);
            }
        }

        private void OpenConfig()
        {
            if (Program.IsConfigAlreadyOpen())
            {
                if (!Program.LaunchElevatedConfig())
                {
                    _notifyIcon.ShowBalloonTip(2000, "Prescience", "Configuration window is already open.", ToolTipIcon.Info);
                }
                return;
            }
            Program.LaunchElevatedConfig();
        }

        private void OnMonitorStatusChanged(bool paused, string reason)
        {
            UpdateStatus(paused, reason);
        }

        private void OnMonitorPresenceChanged(string status)
        {
            _presenceMenuItem.Text = status;
        }

        private void UpdateStatus(bool paused, string reason)
        {
            bool lidPaused = _monitor.IsLidLockPaused;
            string presenceDetail = string.IsNullOrEmpty(reason) ? "active rule" : reason;
            string statusText;
            if (paused && lidPaused)
            {
                statusText = "Presence (" + presenceDetail + ") & lid paused";
            }
            else if (paused)
            {
                statusText = "Presence paused (" + presenceDetail + ")";
            }
            else if (lidPaused)
            {
                statusText = _monitor.ManualLidPause ? "Lid paused (manual)" : "Lid paused (external monitor)";
            }
            else
            {
                statusText = "Active";
            }

            _statusMenuItem.Text = "Status: " + statusText + " [" + _monitor.ActiveProfileName + "]";
            _pausePresenceMenuItem.Checked = _monitor.ManualPause;
            _pauseLidMenuItem.Checked = _monitor.ManualLidPause;

            string tooltip = "Prescience [" + _monitor.ActiveProfileName + "] - " + statusText;
            if (tooltip.Length >= 64)
            {
                tooltip = tooltip.Substring(0, 60) + "...";
            }
            _notifyIcon.Text = tooltip;

            UpdateTrayIcon(paused, lidPaused);
        }

        private void UpdateTrayIcon(bool presencePaused, bool lidPaused)
        {
            if (_lastIconPresencePaused == presencePaused && _lastIconLidPaused == lidPaused)
            {
                return;
            }

            IntPtr oldHandle = _iconHandle;
            Icon oldIcon = _trayIcon;

            IntPtr newHandle;
            Icon newIcon = AppIcon.Create(32, out newHandle, presencePaused, lidPaused);

            _trayIcon = newIcon;
            _iconHandle = newHandle;
            _notifyIcon.Icon = newIcon;
            _lastIconPresencePaused = presencePaused;
            _lastIconLidPaused = lidPaused;

            if (oldIcon != null)
            {
                oldIcon.Dispose();
            }
            if (oldHandle != IntPtr.Zero)
            {
                AppIcon.Destroy(oldHandle);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                _monitor.StatusChanged -= OnMonitorStatusChanged;
                _monitor.PresenceChanged -= OnMonitorPresenceChanged;
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _menu.Dispose();
                if (_trayIcon != null)
                {
                    _trayIcon.Dispose();
                    _trayIcon = null;
                }
                if (_iconHandle != IntPtr.Zero)
                {
                    AppIcon.Destroy(_iconHandle);
                    _iconHandle = IntPtr.Zero;
                }
            }
            base.Dispose(disposing);
        }
    }

    internal static class AppIcon
    {
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static Icon Create(int size, out IntPtr hIcon)
        {
            return Create(size, out hIcon, false, false);
        }

        public static Icon Create(int size, out IntPtr hIcon, bool presencePaused, bool lidPaused)
        {
            using (var bmp = new Bitmap(size, size))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                int pad = Math.Max(1, size / 16);
                int diam = size - (pad * 2);

                Color activeColor = Color.FromArgb(56, 189, 248);
                Color pausedColor = Color.FromArgb(100, 116, 139);
                Color ringColor = presencePaused ? pausedColor : activeColor;
                Color dotColor = lidPaused ? pausedColor : activeColor;

                using (var bgBrush = new SolidBrush(Color.FromArgb(20, 32, 48)))
                using (var ringPen = new Pen(ringColor, Math.Max(2f, size / 10f)))
                using (var irisBrush = new SolidBrush(dotColor))
                {
                    g.FillEllipse(bgBrush, pad, pad, diam, diam);
                    int ringPad = Math.Max(3, size / 6);
                    g.DrawEllipse(ringPen, ringPad, ringPad, size - (ringPad * 2), size - (ringPad * 2));
                    int dotSize = Math.Max(4, size / 4);
                    int dotPos = (size - dotSize) / 2;
                    g.FillEllipse(irisBrush, dotPos, dotPos, dotSize, dotSize);
                }

                hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }

        public static void Destroy(IntPtr hIcon)
        {
            if (hIcon != IntPtr.Zero)
            {
                DestroyIcon(hIcon);
            }
        }
    }
}
