using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.ServiceProcess;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Prescience.Config
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    internal sealed class MainForm : Form
    {
        private const string SoftwareBase = @"SOFTWARE\Elliptic Labs\Virtual Lock Sensor";
        private const string ServiceBase = @"SYSTEM\CurrentControlSet\Services\EllipticVLS";
        private const string BlocklistPath = @"C:\ProgramData\Prescience\disable_autolock_apps.txt";
        private const string LegacyBlocklistPath = @"C:\ProgramData\PresenceLockConfig\disable_autolock_apps.txt";
        private const string ServiceName = "EllipticVLS";

        private NumericUpDown _numAcLock;
        private NumericUpDown _numAcDim;
        private NumericUpDown _numDcLock;
        private NumericUpDown _numDcDim;

        private CheckBox _chkAllowSleepNever;
        private CheckBox _chkDisableOnExtMonitor;

        private ListBox _lstOverrides;
        private ComboBox _cmbProcessInput;
        private ListBox _lstDisableApps;
        private ComboBox _cmbDisableAppInput;
        private Label _lblStatus;

        public MainForm()
        {
            Text = "Prescience — Presence & Lid Lock Config";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(470, 684);
            Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);

            BuildUi();
            LoadState();
        }

        private void BuildUi()
        {
            // 1. Timings Group
            var grpTimings = new GroupBox
            {
                Text = "Lock Timings (seconds)",
                Location = new Point(12, 12),
                Size = new Size(446, 96)
            };

            var lblAc = new Label { Text = "Plugged In (AC):", Location = new Point(14, 28), AutoSize = true };
            var lblAcLock = new Label { Text = "Away timeout:", Location = new Point(128, 28), AutoSize = true };
            _numAcLock = new NumericUpDown { Location = new Point(218, 25), Width = 60, Minimum = 1, Maximum = 3600, Value = 27 };
            var lblAcDim = new Label { Text = "Dim duration:", Location = new Point(290, 28), AutoSize = true };
            _numAcDim = new NumericUpDown { Location = new Point(374, 25), Width = 56, Minimum = 1, Maximum = 300, Value = 5 };

            var lblDc = new Label { Text = "On Battery (DC):", Location = new Point(14, 60), AutoSize = true };
            var lblDcLock = new Label { Text = "Away timeout:", Location = new Point(128, 60), AutoSize = true };
            _numDcLock = new NumericUpDown { Location = new Point(218, 57), Width = 60, Minimum = 1, Maximum = 3600, Value = 27 };
            var lblDcDim = new Label { Text = "Dim duration:", Location = new Point(290, 60), AutoSize = true };
            _numDcDim = new NumericUpDown { Location = new Point(374, 57), Width = 56, Minimum = 1, Maximum = 300, Value = 5 };

            grpTimings.Controls.AddRange(new Control[]
            {
                lblAc, lblAcLock, _numAcLock, lblAcDim, _numAcDim,
                lblDc, lblDcLock, _numDcLock, lblDcDim, _numDcDim
            });

            // 2. Behavior Tweaks Group
            var grpTweak = new GroupBox
            {
                Text = "Behavior Tweaks",
                Location = new Point(12, 116),
                Size = new Size(446, 84)
            };

            _chkAllowSleepNever = new CheckBox
            {
                Text = "Allow presence lock when Sleep is set to 'Never'",
                Location = new Point(14, 24),
                Size = new Size(416, 24)
            };

            _chkDisableOnExtMonitor = new CheckBox
            {
                Text = "Disable auto-lock when an external monitor is connected",
                Location = new Point(14, 52),
                Size = new Size(416, 24)
            };

            grpTweak.Controls.Add(_chkAllowSleepNever);
            grpTweak.Controls.Add(_chkDisableOnExtMonitor);

            // 3. Powercfg Display Request Overrides Group
            var grpOverrides = new GroupBox
            {
                Text = "Apps Ignored from DISPLAY Wake Requests (powercfg /requestsoverride)",
                Location = new Point(12, 208),
                Size = new Size(446, 195)
            };

            _lstOverrides = new ListBox
            {
                Location = new Point(14, 24),
                Size = new Size(416, 90)
            };

            _cmbProcessInput = new ComboBox
            {
                Location = new Point(14, 122),
                Size = new Size(254, 24),
                DropDownStyle = ComboBoxStyle.DropDown
            };

            var btnAddOverride = new Button
            {
                Text = "Add",
                Location = new Point(276, 121),
                Size = new Size(72, 25)
            };
            btnAddOverride.Click += (s, e) => AddOverride();

            var btnBrowse = new Button
            {
                Text = "Browse...",
                Location = new Point(354, 121),
                Size = new Size(76, 25)
            };
            btnBrowse.Click += (s, e) => BrowseProcessInto(_cmbProcessInput);

            var btnRemoveOverride = new Button
            {
                Text = "Remove Selected",
                Location = new Point(14, 154),
                Size = new Size(130, 26)
            };
            btnRemoveOverride.Click += (s, e) => RemoveSelectedOverride();

            var btnRefresh = new Button
            {
                Text = "Refresh Active Apps",
                Location = new Point(290, 154),
                Size = new Size(140, 26)
            };
            btnRefresh.Click += (s, e) => RefreshOverridesAndActive();

            grpOverrides.Controls.AddRange(new Control[]
            {
                _lstOverrides, _cmbProcessInput, btnAddOverride, btnBrowse, btnRemoveOverride, btnRefresh
            });

            // 4. Apps That Disable Auto-Lock While Running Group
            var grpDisableApps = new GroupBox
            {
                Text = "Apps That Disable Auto-Lock While Running",
                Location = new Point(12, 411),
                Size = new Size(446, 195)
            };

            _lstDisableApps = new ListBox
            {
                Location = new Point(14, 24),
                Size = new Size(416, 90)
            };

            _cmbDisableAppInput = new ComboBox
            {
                Location = new Point(14, 122),
                Size = new Size(254, 24),
                DropDownStyle = ComboBoxStyle.DropDown
            };

            var btnAddDisableApp = new Button
            {
                Text = "Add",
                Location = new Point(276, 121),
                Size = new Size(72, 25)
            };
            btnAddDisableApp.Click += (s, e) => AddDisableApp();

            var btnBrowseDisableApp = new Button
            {
                Text = "Browse...",
                Location = new Point(354, 121),
                Size = new Size(76, 25)
            };
            btnBrowseDisableApp.Click += (s, e) => BrowseProcessInto(_cmbDisableAppInput);

            var btnRemoveDisableApp = new Button
            {
                Text = "Remove Selected",
                Location = new Point(14, 154),
                Size = new Size(130, 26)
            };
            btnRemoveDisableApp.Click += (s, e) => RemoveSelectedDisableApp();

            var btnRefreshDisableApps = new Button
            {
                Text = "Refresh Running Apps",
                Location = new Point(290, 154),
                Size = new Size(140, 26)
            };
            btnRefreshDisableApps.Click += (s, e) => RefreshDisableAppsAndRunning();

            grpDisableApps.Controls.AddRange(new Control[]
            {
                _lstDisableApps, _cmbDisableAppInput, btnAddDisableApp, btnBrowseDisableApp, btnRemoveDisableApp, btnRefreshDisableApps
            });

            var btnSaveAll = new Button
            {
                Text = "Save All && Restart Sensor",
                Location = new Point(12, 616),
                Size = new Size(446, 32)
            };
            btnSaveAll.Click += (s, e) => SaveAllAndRestart();

            _lblStatus = new Label
            {
                Text = "Ready.",
                Location = new Point(14, 656),
                Size = new Size(442, 20),
                ForeColor = SystemColors.GrayText
            };

            Controls.AddRange(new Control[] { grpTimings, grpTweak, grpOverrides, grpDisableApps, btnSaveAll, _lblStatus });
        }

        private void LoadState()
        {
            _numAcLock.Value = Clamp(_numAcLock, ReadDword(SoftwareBase + @"\UserSettings\PluggedIn", "LockScreenTimeout", 27));
            _numDcLock.Value = Clamp(_numDcLock, ReadDword(SoftwareBase + @"\UserSettings\OnBattery", "LockScreenTimeout", 27));
            _numAcDim.Value = Clamp(_numAcDim, ReadDword(SoftwareBase + @"\SystemSettings\PluggedIn", "DimDuration", 5));
            _numDcDim.Value = Clamp(_numDcDim, ReadDword(SoftwareBase + @"\SystemSettings\OnBattery", "DimDuration", 5));

            int allowAc = ReadDword(SoftwareBase + @"\UserSettings\PluggedIn", "AllowLeaveWhenSystemTimerDisabled", 0);
            int allowDc = ReadDword(SoftwareBase + @"\UserSettings\OnBattery", "AllowLeaveWhenSystemTimerDisabled", 0);
            _chkAllowSleepNever.Checked = (allowAc == 1 && allowDc == 1);

            int extAc = ReadDword(SoftwareBase + @"\UserSettings\PluggedIn", "EnableWithExternalMonitor", 1);
            int extDc = ReadDword(SoftwareBase + @"\UserSettings\OnBattery", "EnableWithExternalMonitor", 1);
            _chkDisableOnExtMonitor.Checked = (extAc == 0 && extDc == 0);

            RefreshOverridesAndActive();
            RefreshDisableAppsAndRunning();
        }

        private void SaveAllAndRestart()
        {
            try
            {
                int acLock = (int)_numAcLock.Value;
                int dcLock = (int)_numDcLock.Value;
                int acDim = (int)_numAcDim.Value;
                int dcDim = (int)_numDcDim.Value;
                int allowSleepNever = _chkAllowSleepNever.Checked ? 1 : 0;
                int allowExtMonitor = _chkDisableOnExtMonitor.Checked ? 0 : 1;

                WriteDwordBoth(@"UserSettings\PluggedIn", "LockScreenTimeout", acLock);
                WriteDwordBoth(@"UserSettings\OnBattery", "LockScreenTimeout", dcLock);
                WriteDwordBoth(@"SystemSettings\PluggedIn", "DimDuration", acDim);
                WriteDwordBoth(@"SystemSettings\OnBattery", "DimDuration", dcDim);

                WriteDwordBoth(@"UserSettings\PluggedIn", "AllowLeaveWhenSystemTimerDisabled", allowSleepNever);
                WriteDwordBoth(@"UserSettings\OnBattery", "AllowLeaveWhenSystemTimerDisabled", allowSleepNever);

                WriteDwordBoth(@"UserSettings\PluggedIn", "EnableWithExternalMonitor", allowExtMonitor);
                WriteDwordBoth(@"UserSettings\OnBattery", "EnableWithExternalMonitor", allowExtMonitor);

                var apps = new List<string>();
                foreach (object item in _lstDisableApps.Items)
                {
                    apps.Add(item.ToString());
                }
                SaveDisableApps(apps);

                RestartVlsService();
                SetStatus("Saved all settings and restarted Virtual Lock Sensor.");
            }
            catch (Exception ex)
            {
                ShowError("Failed to save settings", ex);
            }
        }

        private void RefreshOverridesAndActive()
        {
            _lstOverrides.Items.Clear();
            foreach (string entry in GetProcessOverrides())
            {
                _lstOverrides.Items.Add(entry);
            }

            string currentText = _cmbProcessInput.Text;
            _cmbProcessInput.Items.Clear();
            foreach (string proc in GetActiveDisplayRequestProcesses())
            {
                _cmbProcessInput.Items.Add(proc);
            }
            if (!string.IsNullOrEmpty(currentText))
            {
                _cmbProcessInput.Text = currentText;
            }
            else if (_cmbProcessInput.Items.Count > 0)
            {
                _cmbProcessInput.SelectedIndex = 0;
            }
        }

        private void AddOverride()
        {
            string proc = _cmbProcessInput.Text.Trim().Trim('"');
            if (string.IsNullOrEmpty(proc))
            {
                return;
            }
            proc = Path.GetFileName(proc);

            try
            {
                RunPowerCfg("/requestsoverride PROCESS \"" + proc + "\" DISPLAY");
                _cmbProcessInput.Text = string.Empty;
                RefreshOverridesAndActive();
                SetStatus("Added DISPLAY override for " + proc + ".");
            }
            catch (Exception ex)
            {
                ShowError("Failed to add override", ex);
            }
        }

        private void RemoveSelectedOverride()
        {
            if (_lstOverrides.SelectedItem == null)
            {
                return;
            }
            string line = _lstOverrides.SelectedItem.ToString();
            string proc = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];

            try
            {
                RunPowerCfg("/requestsoverride PROCESS \"" + proc + "\"");
                RefreshOverridesAndActive();
                SetStatus("Removed override for " + proc + ".");
            }
            catch (Exception ex)
            {
                ShowError("Failed to remove override", ex);
            }
        }

        private void BrowseProcessInto(ComboBox target)
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Filter = "Executables (*.exe)|*.exe";
                dlg.Title = "Select Application Executable";
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    target.Text = Path.GetFileName(dlg.FileName);
                }
            }
        }

        private void RefreshDisableAppsAndRunning()
        {
            _lstDisableApps.Items.Clear();
            foreach (string app in LoadDisableApps())
            {
                _lstDisableApps.Items.Add(app);
            }

            string currentText = _cmbDisableAppInput.Text;
            _cmbDisableAppInput.Items.Clear();
            foreach (string proc in GetRunningGuiProcessExes())
            {
                _cmbDisableAppInput.Items.Add(proc);
            }
            if (!string.IsNullOrEmpty(currentText))
            {
                _cmbDisableAppInput.Text = currentText;
            }
            else if (_cmbDisableAppInput.Items.Count > 0)
            {
                _cmbDisableAppInput.SelectedIndex = 0;
            }
        }

        private void AddDisableApp()
        {
            string proc = _cmbDisableAppInput.Text.Trim().Trim('"');
            if (string.IsNullOrEmpty(proc))
            {
                return;
            }
            proc = Path.GetFileName(proc);
            if (!proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                proc += ".exe";
            }

            try
            {
                var apps = LoadDisableApps();
                if (!apps.Exists(a => string.Equals(a, proc, StringComparison.OrdinalIgnoreCase)))
                {
                    apps.Add(proc);
                    apps.Sort(StringComparer.OrdinalIgnoreCase);
                    SaveDisableApps(apps);
                }
                _cmbDisableAppInput.Text = string.Empty;
                RefreshDisableAppsAndRunning();
                SetStatus("Auto-lock will pause whenever " + proc + " is running.");
            }
            catch (Exception ex)
            {
                ShowError("Failed to add app", ex);
            }
        }

        private void RemoveSelectedDisableApp()
        {
            if (_lstDisableApps.SelectedItem == null)
            {
                return;
            }
            string selected = _lstDisableApps.SelectedItem.ToString();

            try
            {
                var apps = LoadDisableApps();
                apps.RemoveAll(a => string.Equals(a, selected, StringComparison.OrdinalIgnoreCase));
                SaveDisableApps(apps);
                RefreshDisableAppsAndRunning();
                SetStatus("Removed " + selected + " from auto-lock disable list.");
            }
            catch (Exception ex)
            {
                ShowError("Failed to remove app", ex);
            }
        }

        private static List<string> LoadDisableApps()
        {
            var result = new List<string>();
            string sourcePath = File.Exists(BlocklistPath)
                ? BlocklistPath
                : (File.Exists(LegacyBlocklistPath) ? LegacyBlocklistPath : null);
            if (sourcePath == null)
            {
                return result;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawLine in File.ReadAllLines(sourcePath, System.Text.Encoding.UTF8))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }
                if (!line.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    line += ".exe";
                }
                if (seen.Add(line))
                {
                    result.Add(line);
                }
            }
            return result;
        }

        private static void SaveDisableApps(List<string> apps)
        {
            string dir = Path.GetDirectoryName(BlocklistPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllLines(BlocklistPath, apps.ToArray(), System.Text.Encoding.UTF8);
        }

        private static List<string> GetRunningGuiProcessExes()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero &&
                        !string.Equals(p.ProcessName, "PrescienceConfig", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(p.ProcessName, "PrescienceDaemon", StringComparison.OrdinalIgnoreCase))
                    {
                        names.Add(p.ProcessName + ".exe");
                    }
                }
                catch
                {
                    // Ignore inaccessible processes.
                }
                finally
                {
                    p.Dispose();
                }
            }
            var sorted = new List<string>(names);
            sorted.Sort(StringComparer.OrdinalIgnoreCase);
            return sorted;
        }

        private static List<string> GetProcessOverrides()
        {
            var result = new List<string>();
            string output = RunPowerCfg("/requestsoverride");
            bool inProcess = false;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("[", StringComparison.Ordinal))
                {
                    inProcess = string.Equals(line, "[PROCESS]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (inProcess && !string.IsNullOrEmpty(line))
                {
                    result.Add(line);
                }
            }
            return result;
        }

        private static List<string> GetActiveDisplayRequestProcesses()
        {
            var result = new List<string>();
            string output = RunPowerCfg("/requests");
            bool inDisplay = false;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.EndsWith(":", StringComparison.Ordinal) && !line.StartsWith("[", StringComparison.Ordinal))
                {
                    inDisplay = line.StartsWith("DISPLAY", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (inDisplay && line.StartsWith("[PROCESS]", StringComparison.OrdinalIgnoreCase))
                {
                    string path = line.Substring("[PROCESS]".Length).Trim();
                    string exe = Path.GetFileName(path);
                    if (!string.IsNullOrEmpty(exe) && !result.Contains(exe))
                    {
                        result.Add(exe);
                    }
                }
            }
            return result;
        }

        private static string RunPowerCfg(string arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var proc = Process.Start(psi))
            {
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(5000);
                if (proc.ExitCode != 0)
                {
                    throw new InvalidOperationException("powercfg " + arguments + " failed: " + (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr));
                }
                return stdout;
            }
        }

        private static void RestartVlsService()
        {
            using (var sc = new ServiceController(ServiceName))
            {
                if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending)
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                }
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            }
        }

        private static int ReadDword(string subKey, string name, int fallback)
        {
            using (var key = Registry.LocalMachine.OpenSubKey(subKey, false))
            {
                if (key == null) return fallback;
                object val = key.GetValue(name);
                return val is int ? (int)val : fallback;
            }
        }

        private static void WriteDwordBoth(string relativeSubKey, string name, int value)
        {
            using (var key = Registry.LocalMachine.CreateSubKey(SoftwareBase + "\\" + relativeSubKey))
            {
                key.SetValue(name, value, RegistryValueKind.DWord);
            }
            using (var svcKey = Registry.LocalMachine.OpenSubKey(ServiceBase + "\\" + relativeSubKey, true))
            {
                if (svcKey != null)
                {
                    svcKey.SetValue(name, value, RegistryValueKind.DWord);
                }
            }
        }

        private static decimal Clamp(NumericUpDown nud, int value)
        {
            if (value < nud.Minimum) return nud.Minimum;
            if (value > nud.Maximum) return nud.Maximum;
            return value;
        }

        private void SetStatus(string text)
        {
            _lblStatus.Text = text;
        }

        private void ShowError(string title, Exception ex)
        {
            SetStatus(title + ": " + ex.Message);
            MessageBox.Show(this, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
