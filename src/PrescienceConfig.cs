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

        private sealed class ProfileTabControls
        {
            public ProfileKind Kind;
            public NumericUpDown NumLockDelay;
            public NumericUpDown NumDimLead;
            public CheckBox ChkDisablePresenceExt;
            public CheckBox ChkDisableLidExt;
            public ListBox LstSsids;
            public ComboBox CmbSsidInput;
        }

        private IntPtr _iconHandle;
        private Icon _formIcon;

        private Label _lblWifiBanner;
        private TabControl _tabs;
        private readonly ProfileTabControls[] _profileControls = new ProfileTabControls[2];
        private string _currentSsid;

        private ListBox _lstDisableApps;
        private ComboBox _cmbDisableAppInput;
        private Button _btnSaveAll;
        private Label _lblStatus;

        public MainForm()
        {
            Text = WindowTitle;
            _formIcon = AppIcon.Create(32, out _iconHandle);
            Icon = _formIcon;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(510, 636);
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
            _lblWifiBanner = new Label
            {
                Location = new Point(14, 10),
                Size = new Size(482, 22),
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(20, 32, 48)
            };

            _tabs = new TabControl
            {
                Location = new Point(12, 36),
                Size = new Size(486, 350)
            };

            _profileControls[0] = BuildProfileTab(ProfileKind.Home, "At Home");
            _profileControls[1] = BuildProfileTab(ProfileKind.Default, "At Work / Default");

            // Shared: Apps That Pause Auto-Lock While Running
            var grpDisableApps = new GroupBox
            {
                Text = "Apps That Pause Auto-Lock While Running (all profiles)",
                Location = new Point(12, 394),
                Size = new Size(486, 174)
            };

            _lstDisableApps = new ListBox
            {
                Location = new Point(14, 22),
                Size = new Size(458, 74)
            };

            _cmbDisableAppInput = new ComboBox
            {
                Location = new Point(14, 104),
                Size = new Size(296, 24),
                DropDownStyle = ComboBoxStyle.DropDown
            };

            var btnAddDisableApp = new Button
            {
                Text = "Add",
                Location = new Point(318, 103),
                Size = new Size(72, 25)
            };
            btnAddDisableApp.Click += (s, e) => AddDisableApp();

            var btnBrowseDisableApp = new Button
            {
                Text = "Browse...",
                Location = new Point(396, 103),
                Size = new Size(76, 25)
            };
            btnBrowseDisableApp.Click += (s, e) => BrowseProcessInto(_cmbDisableAppInput);

            var btnRemoveDisableApp = new Button
            {
                Text = "Remove Selected",
                Location = new Point(14, 136),
                Size = new Size(130, 26)
            };
            btnRemoveDisableApp.Click += (s, e) => RemoveSelectedDisableApp();

            var btnRefreshDisableApps = new Button
            {
                Text = "Refresh Running Apps",
                Location = new Point(332, 136),
                Size = new Size(140, 26)
            };
            btnRefreshDisableApps.Click += (s, e) => RefreshDisableAppsAndRunning();

            grpDisableApps.Controls.AddRange(new Control[]
            {
                _lstDisableApps, _cmbDisableAppInput, btnAddDisableApp, btnBrowseDisableApp, btnRemoveDisableApp, btnRefreshDisableApps
            });

            _btnSaveAll = new Button
            {
                Text = "Save All",
                Location = new Point(12, 576),
                Size = new Size(486, 32)
            };
            _btnSaveAll.Click += (s, e) => SaveAll();

            _lblStatus = new Label
            {
                Text = "Ready.",
                Location = new Point(14, 612),
                Size = new Size(482, 18),
                ForeColor = SystemColors.GrayText
            };

            Controls.AddRange(new Control[]
            {
                _lblWifiBanner, _tabs, grpDisableApps, _btnSaveAll, _lblStatus
            });
        }

        private ProfileTabControls BuildProfileTab(ProfileKind kind, string title)
        {
            var page = new TabPage(title) { UseVisualStyleBackColor = true };
            var ctrl = new ProfileTabControls { Kind = kind };

            // 1. Presence Sensing — Dim Duration & Lock Delay
            var grpTimings = new GroupBox
            {
                Text = "Presence Sensing — Timings (seconds)",
                Location = new Point(10, 10),
                Size = new Size(458, 72)
            };

            var lblDimLead = new Label { Text = "Dim duration:", Location = new Point(14, 24), AutoSize = true };
            ctrl.NumDimLead = new NumericUpDown { Location = new Point(102, 21), Width = 64, Minimum = 0, Maximum = 600, Value = 0 };
            var lblLockDelay = new Label { Text = "Lock delay:", Location = new Point(226, 24), AutoSize = true };
            ctrl.NumLockDelay = new NumericUpDown { Location = new Point(298, 21), Width = 64, Minimum = 0, Maximum = 3600, Value = 0 };
            var lblTimingHint = new Label
            {
                Text = "Shows the open-eye preview for Dim duration, then waits Lock delay before locking.",
                Location = new Point(14, 48),
                Size = new Size(432, 16),
                ForeColor = SystemColors.GrayText
            };

            grpTimings.Controls.AddRange(new Control[]
            {
                lblDimLead, ctrl.NumDimLead, lblLockDelay, ctrl.NumLockDelay, lblTimingHint
            });

            // 2. External Monitor Behavior
            var grpBehavior = new GroupBox
            {
                Text = "External Monitor Behavior",
                Location = new Point(10, 88),
                Size = new Size(458, 74)
            };

            ctrl.ChkDisablePresenceExt = new CheckBox
            {
                Text = "Disable presence auto-lock when an external monitor is connected",
                Location = new Point(14, 22),
                Size = new Size(432, 22)
            };

            ctrl.ChkDisableLidExt = new CheckBox
            {
                Text = "Disable lid-close lock when an external monitor is connected",
                Location = new Point(14, 46),
                Size = new Size(432, 22)
            };

            grpBehavior.Controls.Add(ctrl.ChkDisablePresenceExt);
            grpBehavior.Controls.Add(ctrl.ChkDisableLidExt);

            page.Controls.Add(grpTimings);
            page.Controls.Add(grpBehavior);

            // 3. Wi-Fi Networks (for Home and Work tabs)
            if (kind != ProfileKind.Default)
            {
                var grpWifi = new GroupBox
                {
                    Text = "Wi-Fi Networks (SSIDs) for '" + title + "'",
                    Location = new Point(10, 168),
                    Size = new Size(458, 146)
                };

                ctrl.LstSsids = new ListBox
                {
                    Location = new Point(14, 22),
                    Size = new Size(430, 56)
                };

                ctrl.CmbSsidInput = new ComboBox
                {
                    Location = new Point(14, 86),
                    Size = new Size(274, 24),
                    DropDownStyle = ComboBoxStyle.DropDown
                };

                var btnAddSsid = new Button
                {
                    Text = "Add",
                    Location = new Point(294, 85),
                    Size = new Size(64, 25)
                };
                btnAddSsid.Click += (s, e) => AddSsid(ctrl, ctrl.CmbSsidInput.Text);

                var btnAddCurrent = new Button
                {
                    Text = "Add Current",
                    Location = new Point(364, 85),
                    Size = new Size(80, 25)
                };
                btnAddCurrent.Click += (s, e) => AddCurrentSsid(ctrl);

                var btnRemoveSsid = new Button
                {
                    Text = "Remove Selected",
                    Location = new Point(14, 114),
                    Size = new Size(130, 24)
                };
                btnRemoveSsid.Click += (s, e) => RemoveSelectedSsid(ctrl);

                grpWifi.Controls.AddRange(new Control[]
                {
                    ctrl.LstSsids, ctrl.CmbSsidInput, btnAddSsid, btnAddCurrent, btnRemoveSsid
                });
                page.Controls.Add(grpWifi);
            }
            else
            {
                var lblFallback = new Label
                {
                    Text = "Used automatically whenever you are not connected to one of the Wi-Fi networks listed in 'At Home'.",
                    Location = new Point(14, 180),
                    Size = new Size(446, 44),
                    ForeColor = SystemColors.GrayText
                };
                page.Controls.Add(lblFallback);
            }

            _tabs.TabPages.Add(page);
            return ctrl;
        }

        private void LoadState()
        {
            _currentSsid = WifiHelper.GetConnectedSsid();

            foreach (ProfileTabControls ctrl in _profileControls)
            {
                ProfileSettings s = ProfileStore.Load(ctrl.Kind);
                ctrl.NumLockDelay.Value = Clamp(ctrl.NumLockDelay, s.LockDelaySeconds);
                ctrl.NumDimLead.Value = Clamp(ctrl.NumDimLead, s.DimLeadSeconds);
                ctrl.ChkDisablePresenceExt.Checked = s.DisablePresenceOnExternalMonitor;
                ctrl.ChkDisableLidExt.Checked = s.DisableLidLockOnExternalMonitor;

                if (ctrl.LstSsids != null)
                {
                    ctrl.LstSsids.Items.Clear();
                    foreach (string ssid in s.Ssids)
                    {
                        ctrl.LstSsids.Items.Add(ssid);
                    }
                    ctrl.CmbSsidInput.Items.Clear();
                    if (!string.IsNullOrEmpty(_currentSsid))
                    {
                        ctrl.CmbSsidInput.Items.Add(_currentSsid);
                        ctrl.CmbSsidInput.Text = _currentSsid;
                    }
                }
            }

            UpdateWifiBanner();

            // Open the tab matching the currently active profile.
            ProfileKind active = ProfileStore.ResolveProfile(_currentSsid);
            for (int i = 0; i < _profileControls.Length; i++)
            {
                if (_profileControls[i].Kind == active)
                {
                    _tabs.SelectedIndex = i;
                    break;
                }
            }

            RefreshDisableAppsAndRunning();
        }

        private void UpdateWifiBanner()
        {
            var homeSsids = CollectSsids(_profileControls[0]);
            ProfileKind matched = ProfileKind.Default;
            if (!string.IsNullOrEmpty(_currentSsid) &&
                homeSsids.Exists(x => string.Equals(x, _currentSsid, StringComparison.OrdinalIgnoreCase)))
            {
                matched = ProfileKind.Home;
            }

            string ssidDisplay = string.IsNullOrEmpty(_currentSsid) ? "(not connected to Wi-Fi)" : _currentSsid;
            _lblWifiBanner.Text = "Wi-Fi: " + ssidDisplay + "  ->  Active profile: " + ProfileStore.DisplayName(matched);
        }

        private static List<string> CollectSsids(ProfileTabControls ctrl)
        {
            var list = new List<string>();
            if (ctrl.LstSsids != null)
            {
                foreach (object item in ctrl.LstSsids.Items)
                {
                    list.Add(item.ToString());
                }
            }
            return list;
        }

        private void AddCurrentSsid(ProfileTabControls ctrl)
        {
            string ssid = WifiHelper.GetConnectedSsid();
            _currentSsid = ssid;
            if (string.IsNullOrEmpty(ssid))
            {
                SetStatus("Not currently connected to a Wi-Fi network.");
                return;
            }
            AddSsid(ctrl, ssid);
        }

        private void AddSsid(ProfileTabControls ctrl, string raw)
        {
            string ssid = raw == null ? string.Empty : raw.Trim();
            if (ssid.Length == 0 || ctrl.LstSsids == null)
            {
                return;
            }

            foreach (object existing in ctrl.LstSsids.Items)
            {
                if (string.Equals(existing.ToString(), ssid, StringComparison.OrdinalIgnoreCase))
                {
                    SetStatus("'" + ssid + "' is already in this list.");
                    return;
                }
            }

            ctrl.LstSsids.Items.Add(ssid);
            ctrl.CmbSsidInput.Text = string.Empty;
            UpdateWifiBanner();
            SetStatus("Added '" + ssid + "' to " + ProfileStore.DisplayName(ctrl.Kind) + " (click Save All to apply).");
        }

        private void RemoveSelectedSsid(ProfileTabControls ctrl)
        {
            if (ctrl.LstSsids == null || ctrl.LstSsids.SelectedItem == null)
            {
                return;
            }
            string removed = ctrl.LstSsids.SelectedItem.ToString();
            ctrl.LstSsids.Items.Remove(ctrl.LstSsids.SelectedItem);
            UpdateWifiBanner();
            SetStatus("Removed '" + removed + "' from " + ProfileStore.DisplayName(ctrl.Kind) + " (click Save All to apply).");
        }

        private void SaveAll()
        {
            try
            {
                foreach (ProfileTabControls ctrl in _profileControls)
                {
                    var settings = new ProfileSettings
                    {
                        LockDelaySeconds = (int)ctrl.NumLockDelay.Value,
                        DimLeadSeconds = (int)ctrl.NumDimLead.Value,
                        DisablePresenceOnExternalMonitor = ctrl.ChkDisablePresenceExt.Checked,
                        DisableLidLockOnExternalMonitor = ctrl.ChkDisableLidExt.Checked,
                        Ssids = CollectSsids(ctrl)
                    };
                    ProfileStore.Save(ctrl.Kind, settings);
                }

                var apps = new List<string>();
                foreach (object item in _lstDisableApps.Items)
                {
                    apps.Add(item.ToString());
                }
                SaveDisableApps(apps);

                UpdateWifiBanner();
                if (NeedsEllipticVlsDisable())
                {
                    _btnSaveAll.Enabled = false;
                    SetStatus("Saved profiles; disabling built-in Elliptic lock logic...");
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        string statusMsg = "Saved all profiles and disabled built-in Elliptic lock logic.";
                        try
                        {
                            EnsureEllipticVlsDisabled();
                        }
                        catch (Exception ex)
                        {
                            statusMsg = "Saved profiles (warning: could not disable EllipticVLS: " + ex.Message + ").";
                        }
                        try
                        {
                            if (!IsDisposed && IsHandleCreated)
                            {
                                BeginInvoke((MethodInvoker)delegate
                                {
                                    _btnSaveAll.Enabled = true;
                                    SetStatus(statusMsg);
                                });
                            }
                        }
                        catch
                        {
                            // Form closed while service restart finished.
                        }
                    });
                }
                else
                {
                    SetStatus("Saved all profiles.");
                }
            }
            catch (Exception ex)
            {
                ShowError("Failed to save settings", ex);
            }
        }

        private static bool NeedsEllipticVlsDisable()
        {
            int enableAc = ReadDword(SoftwareBase + @"\UserSettings\PluggedIn", "Enable", 0);
            int enableDc = ReadDword(SoftwareBase + @"\UserSettings\OnBattery", "Enable", 0);
            return enableAc != 0 || enableDc != 0;
        }

        // Turn off EllipticVLS's own lock logic so it doesn't fight Prescience. Track that Prescience
        // disabled it via PrescienceDisabledVls and only restart the service when changing it.
        private static bool EnsureEllipticVlsDisabled()
        {
            if (!NeedsEllipticVlsDisable())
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
