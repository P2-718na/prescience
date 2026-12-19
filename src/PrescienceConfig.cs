using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Prescience.Config
{
    internal sealed class MainForm : Form
    {
        public const string WindowTitle = "Prescience — Presence & Lid Lock Config";

        private const string SoftwareBase = @"SOFTWARE\Elliptic Labs\Virtual Lock Sensor";
        private const string ServiceBase = @"SYSTEM\CurrentControlSet\Services\EllipticVLS";
        private const string PrescienceKey = @"SOFTWARE\Prescience";
        private const string BlocklistPath = @"C:\ProgramData\Prescience\disable_autolock_apps.txt";
        private const string LegacyBlocklistPath = @"C:\ProgramData\PresenceLockConfig\disable_autolock_apps.txt";
        private const string ConfigChangedEventName = @"Local\PrescienceConfigChanged";
        private const string ServiceName = "EllipticVLS";

        private IntPtr _iconHandle;
        private Icon _formIcon;

        private NumericUpDown _numLockDelay;
        private NumericUpDown _numDimLead;
        private CheckBox _chkWakeOnApproach;
        private CheckBox _chkDisableOnExtMonitor;
        private CheckBox _chkDisableLidLockOnExtMonitor;

        private ListBox _lstDisableApps;
        private ComboBox _cmbDisableAppInput;
        private Label _lblStatus;

        public MainForm()
        {
            Text = WindowTitle;
            _formIcon = AppIcon.Create(32, out _iconHandle);
            Icon = _formIcon;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(490, 444);
            Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);

            BuildUi();
            LoadState();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_formIcon != null)
                {
                    _formIcon.Dispose();
                    _formIcon = null;
                }
                if (_iconHandle != IntPtr.Zero)
                {
                    AppIcon.Destroy(_iconHandle);
                    _iconHandle = IntPtr.Zero;
                }
            }
            base.Dispose(disposing);
        }

        private void BuildUi()
        {
            // 1. Presence Sensing — Lock & Dim Timings
            var grpTimings = new GroupBox
            {
                Text = "Presence Sensing — Lock && Dim Timings (seconds)",
                Location = new Point(12, 10),
                Size = new Size(466, 58)
            };

            var lblLockDelay = new Label { Text = "Lock after leaving (0 = instantly):", Location = new Point(14, 25), AutoSize = true };
            _numLockDelay = new NumericUpDown { Location = new Point(214, 22), Width = 60, Minimum = 0, Maximum = 3600, Value = 0 };
            var lblDimLead = new Label { Text = "Dim before lock (0 = off):", Location = new Point(290, 25), AutoSize = true };
            _numDimLead = new NumericUpDown { Location = new Point(408, 22), Width = 44, Minimum = 0, Maximum = 600, Value = 0 };

            grpTimings.Controls.AddRange(new Control[]
            {
                lblLockDelay, _numLockDelay, lblDimLead, _numDimLead
            });

            // 2. Presence Sensing — Behavior
            var grpPresenceBehavior = new GroupBox
            {
                Text = "Presence Sensing — Behavior",
                Location = new Point(12, 74),
                Size = new Size(466, 76)
            };

            _chkWakeOnApproach = new CheckBox
            {
                Text = "Wake display on approach (triggers Windows Hello)",
                Location = new Point(14, 22),
                Size = new Size(438, 22)
            };

            _chkDisableOnExtMonitor = new CheckBox
            {
                Text = "Disable presence auto-lock when an external monitor is connected",
                Location = new Point(14, 46),
                Size = new Size(438, 22)
            };

            grpPresenceBehavior.Controls.Add(_chkWakeOnApproach);
            grpPresenceBehavior.Controls.Add(_chkDisableOnExtMonitor);

            // 3. Lid Closing — Workstation Lock
            var grpLidBehavior = new GroupBox
            {
                Text = "Lid Closing — Workstation Lock",
                Location = new Point(12, 156),
                Size = new Size(466, 52)
            };

            _chkDisableLidLockOnExtMonitor = new CheckBox
            {
                Text = "Disable lid-close lock when an external monitor is connected",
                Location = new Point(14, 22),
                Size = new Size(438, 22)
            };

            grpLidBehavior.Controls.Add(_chkDisableLidLockOnExtMonitor);

            // 4. Presence Sensing — Apps That Pause Auto-Lock While Running
            var grpDisableApps = new GroupBox
            {
                Text = "Presence Sensing — Apps That Pause Auto-Lock While Running",
                Location = new Point(12, 214),
                Size = new Size(466, 170)
            };

            _lstDisableApps = new ListBox
            {
                Location = new Point(14, 22),
                Size = new Size(438, 70)
            };

            _cmbDisableAppInput = new ComboBox
            {
                Location = new Point(14, 100),
                Size = new Size(276, 24),
                DropDownStyle = ComboBoxStyle.DropDown
            };

            var btnAddDisableApp = new Button
            {
                Text = "Add",
                Location = new Point(298, 99),
                Size = new Size(72, 25)
            };
            btnAddDisableApp.Click += (s, e) => AddDisableApp();

            var btnBrowseDisableApp = new Button
            {
                Text = "Browse...",
                Location = new Point(376, 99),
                Size = new Size(76, 25)
            };
            btnBrowseDisableApp.Click += (s, e) => BrowseProcessInto(_cmbDisableAppInput);

            var btnRemoveDisableApp = new Button
            {
                Text = "Remove Selected",
                Location = new Point(14, 132),
                Size = new Size(130, 26)
            };
            btnRemoveDisableApp.Click += (s, e) => RemoveSelectedDisableApp();

            var btnRefreshDisableApps = new Button
            {
                Text = "Refresh Running Apps",
                Location = new Point(312, 132),
                Size = new Size(140, 26)
            };
            btnRefreshDisableApps.Click += (s, e) => RefreshDisableAppsAndRunning();

            grpDisableApps.Controls.AddRange(new Control[]
            {
                _lstDisableApps, _cmbDisableAppInput, btnAddDisableApp, btnBrowseDisableApp, btnRemoveDisableApp, btnRefreshDisableApps
            });

            var btnSaveAll = new Button
            {
                Text = "Save All",
                Location = new Point(12, 390),
                Size = new Size(466, 30)
            };
            btnSaveAll.Click += (s, e) => SaveAll();

            _lblStatus = new Label
            {
                Text = "Ready.",
                Location = new Point(14, 423),
                Size = new Size(462, 18),
                ForeColor = SystemColors.GrayText
            };

            Controls.AddRange(new Control[]
            {
                grpTimings, grpPresenceBehavior, grpLidBehavior, grpDisableApps, btnSaveAll, _lblStatus
            });
        }

        private void LoadState()
        {
            _numLockDelay.Value = Clamp(_numLockDelay, ReadDword(PrescienceKey, "PresenceLockDelaySeconds", 0));
            _numDimLead.Value = Clamp(_numDimLead, ReadDword(PrescienceKey, "PresenceDimLeadSeconds", 0));
            _chkWakeOnApproach.Checked = ReadDword(PrescienceKey, "PresenceWakeOnApproach", 1) != 0;

            int disableExt = ReadDword(PrescienceKey, "DisablePresenceOnExternalMonitor", -1);
            if (disableExt == -1)
            {
                disableExt = ReadDword(SoftwareBase + @"\UserSettings\PluggedIn", "EnableWithExternalMonitor", 1) == 0 ? 1 : 0;
            }
            _chkDisableOnExtMonitor.Checked = disableExt != 0;
            _chkDisableLidLockOnExtMonitor.Checked = ReadDword(PrescienceKey, "DisableLidLockWithExternalMonitor", 0) != 0;

            RefreshDisableAppsAndRunning();
        }

        private void SaveAll()
        {
            try
            {
                WriteDword(PrescienceKey, "PresenceLockDelaySeconds", (int)_numLockDelay.Value);
                WriteDword(PrescienceKey, "PresenceDimLeadSeconds", (int)_numDimLead.Value);
                WriteDword(PrescienceKey, "PresenceWakeOnApproach", _chkWakeOnApproach.Checked ? 1 : 0);
                WriteDword(PrescienceKey, "DisablePresenceOnExternalMonitor", _chkDisableOnExtMonitor.Checked ? 1 : 0);
                WriteDword(PrescienceKey, "DisableLidLockWithExternalMonitor", _chkDisableLidLockOnExtMonitor.Checked ? 1 : 0);

                var apps = new List<string>();
                foreach (object item in _lstDisableApps.Items)
                {
                    apps.Add(item.ToString());
                }
                SaveDisableApps(apps);

                bool restartedVls = EnsureEllipticVlsDisabled();
                SetStatus(restartedVls
                    ? "Saved settings and disabled built-in Elliptic lock logic."
                    : "Saved settings.");
            }
            catch (Exception ex)
            {
                ShowError("Failed to save settings", ex);
            }
        }

        // Turn off EllipticVLS's own lock logic so it doesn't fight Prescience. Track that Prescience
        // disabled it via PrescienceDisabledVls and only restart the service when changing it.
        private static bool EnsureEllipticVlsDisabled()
        {
            int enableAc = ReadDword(SoftwareBase + @"\UserSettings\PluggedIn", "Enable", 0);
            int enableDc = ReadDword(SoftwareBase + @"\UserSettings\OnBattery", "Enable", 0);
            if (enableAc == 0 && enableDc == 0)
            {
                return false;
            }

            WriteDwordBoth(@"UserSettings\PluggedIn", "Enable", 0);
            WriteDwordBoth(@"UserSettings\OnBattery", "Enable", 0);
            WriteDword(PrescienceKey, "PrescienceDisabledVls", 1);
            RestartVlsService();
            return true;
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
            string tempPath = BlocklistPath + ".tmp";
            File.WriteAllLines(tempPath, apps.ToArray(), System.Text.Encoding.UTF8);
            File.Copy(tempPath, BlocklistPath, true);
            File.Delete(tempPath);
            SignalConfigChanged();
        }

        private static void SignalConfigChanged()
        {
            try
            {
                using (EventWaitHandle evt = EventWaitHandle.OpenExisting(ConfigChangedEventName))
                {
                    evt.Set();
                }
            }
            catch
            {
                // Daemon is not running; nothing to wake.
            }
        }

        private static List<string> GetRunningGuiProcessExes()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero &&
                        !string.Equals(p.ProcessName, "Prescience", StringComparison.OrdinalIgnoreCase) &&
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

        private static void RestartVlsService()
        {
            try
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
            catch
            {
                // Ignore if EllipticVLS is absent or cannot be restarted.
            }
        }

        private static int ReadDword(string subKey, string name, int fallback)
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var key = hklm.OpenSubKey(subKey, false))
            {
                if (key == null) return fallback;
                object val = key.GetValue(name);
                return val is int ? (int)val : fallback;
            }
        }

        private static void WriteDword(string subKey, string name, int value)
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var key = hklm.CreateSubKey(subKey))
            {
                key.SetValue(name, value, RegistryValueKind.DWord);
            }
        }

        private static void WriteDwordBoth(string relativeSubKey, string name, int value)
        {
            using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                using (var key = hklm.CreateSubKey(SoftwareBase + "\\" + relativeSubKey))
                {
                    key.SetValue(name, value, RegistryValueKind.DWord);
                }
                using (var svcKey = hklm.OpenSubKey(ServiceBase + "\\" + relativeSubKey, true))
                {
                    if (svcKey != null)
                    {
                        svcKey.SetValue(name, value, RegistryValueKind.DWord);
                    }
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
