using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;

namespace Prescience
{
    internal enum ProfileKind
    {
        Default = 0,
        Home = 1
    }

    internal sealed class ProfileSettings
    {
        public int DimDelaySeconds;
        public int DimDurationSeconds;
        public bool DisablePresenceOnExternalMonitor;
        public bool DisableLidLockOnExternalMonitor;
        public List<string> Ssids = new List<string>();
    }

    internal static class WifiHelper
    {
        private const int WlanInterfaceStateConnected = 1;
        private const int WlanIntfOpcodeCurrentConnection = 7;
        private const int InterfaceInfoSize = 532; // GUID(16) + WCHAR[256](512) + WLAN_INTERFACE_STATE(4)

        [DllImport("wlanapi.dll")]
        private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanQueryInterface(
            IntPtr hClientHandle,
            ref Guid pInterfaceGuid,
            int OpCode,
            IntPtr pReserved,
            out uint pdwDataSize,
            out IntPtr ppData,
            out int pWlanOpcodeValueType);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr pMemory);

        /// <summary>
        /// Returns the currently connected Wi-Fi SSID (trimmed), or null if disconnected or unavailable.
        /// Uses wlanapi.dll directly so it works identically on every Windows UI language without spawning netsh.
        /// </summary>
        public static string GetConnectedSsid()
        {
            uint negotiatedVersion;
            IntPtr handle = IntPtr.Zero;
            try
            {
                if (WlanOpenHandle(2, IntPtr.Zero, out negotiatedVersion, out handle) != 0 || handle == IntPtr.Zero)
                {
                    return null;
                }

                IntPtr listPtr;
                if (WlanEnumInterfaces(handle, IntPtr.Zero, out listPtr) != 0 || listPtr == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    int count = Marshal.ReadInt32(listPtr, 0);
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr itemPtr = new IntPtr(listPtr.ToInt64() + 8 + (i * InterfaceInfoSize));
                        Guid ifaceGuid = (Guid)Marshal.PtrToStructure(itemPtr, typeof(Guid));
                        int state = Marshal.ReadInt32(itemPtr, 528);
                        if (state != WlanInterfaceStateConnected)
                        {
                            continue;
                        }

                        uint dataSize;
                        IntPtr dataPtr;
                        int valueType;
                        uint rc = WlanQueryInterface(
                            handle,
                            ref ifaceGuid,
                            WlanIntfOpcodeCurrentConnection,
                            IntPtr.Zero,
                            out dataSize,
                            out dataPtr,
                            out valueType);

                        if (rc != 0 || dataPtr == IntPtr.Zero)
                        {
                            continue;
                        }

                        try
                        {
                            // WLAN_CONNECTION_ATTRIBUTES layout:
                            //   isState (4) + wlanConnectionMode (4) + strProfileName (512)
                            //   wlanAssociationAttributes.dot11Ssid: uSSIDLength (4 @ 520), ucSSID[32] (@ 524)
                            uint ssidLen = (uint)Marshal.ReadInt32(dataPtr, 520);
                            if (ssidLen > 0 && ssidLen <= 32)
                            {
                                var bytes = new byte[ssidLen];
                                Marshal.Copy(new IntPtr(dataPtr.ToInt64() + 524), bytes, 0, (int)ssidLen);
                                string ssid = Encoding.UTF8.GetString(bytes).Trim();
                                if (ssid.Length > 0)
                                {
                                    return ssid;
                                }
                            }
                        }
                        finally
                        {
                            WlanFreeMemory(dataPtr);
                        }
                    }
                }
                finally
                {
                    WlanFreeMemory(listPtr);
                }
            }
            catch
            {
                // Ignore WLAN errors on machines without Wi-Fi or when the service is stopped.
            }
            finally
            {
                if (handle != IntPtr.Zero)
                {
                    try { WlanCloseHandle(handle, IntPtr.Zero); } catch { }
                }
            }

            return null;
        }
    }

    internal static class ProfileStore
    {
        public const string PrescienceKey = @"SOFTWARE\Prescience";
        private const string HomeSubKey = @"SOFTWARE\Prescience\Profiles\Home";
        private const string LegacyVlsPluggedInKey = @"SOFTWARE\Elliptic Labs\Virtual Lock Sensor\UserSettings\PluggedIn";

        public static string DisplayName(ProfileKind kind)
        {
            return kind == ProfileKind.Home ? "Home" : "Work / Default";
        }

        private static string SubKeyFor(ProfileKind kind)
        {
            return kind == ProfileKind.Home ? HomeSubKey : PrescienceKey;
        }

        public static ProfileSettings Load(ProfileKind kind)
        {
            ProfileSettings defaults = LoadDefault();
            if (kind == ProfileKind.Default)
            {
                return defaults;
            }

            var settings = new ProfileSettings
            {
                DimDelaySeconds = Clamp(ReadDword(HomeSubKey, "PresenceDimDelaySeconds", ReadDword(HomeSubKey, "PresenceLockDelaySeconds", defaults.DimDelaySeconds)), 0, 3600),
                DimDurationSeconds = Clamp(ReadDword(HomeSubKey, "PresenceDimDurationSeconds", ReadDword(HomeSubKey, "PresenceDimLeadSeconds", defaults.DimDurationSeconds)), 0, 600),
                DisablePresenceOnExternalMonitor = ReadDword(HomeSubKey, "DisablePresenceOnExternalMonitor", defaults.DisablePresenceOnExternalMonitor ? 1 : 0) != 0,
                DisableLidLockOnExternalMonitor = ReadDword(HomeSubKey, "DisableLidLockWithExternalMonitor", defaults.DisableLidLockOnExternalMonitor ? 1 : 0) != 0,
                Ssids = ReadMultiString(HomeSubKey, "Ssids")
            };
            return settings;
        }

        private static ProfileSettings LoadDefault()
        {
            int disablePresenceExt = ReadDword(PrescienceKey, "DisablePresenceOnExternalMonitor", -1);
            if (disablePresenceExt == -1)
            {
                disablePresenceExt = ReadDword(LegacyVlsPluggedInKey, "EnableWithExternalMonitor", 1) == 0 ? 1 : 0;
            }

            return new ProfileSettings
            {
                DimDelaySeconds = Clamp(ReadDword(PrescienceKey, "PresenceDimDelaySeconds", ReadDword(PrescienceKey, "PresenceLockDelaySeconds", 0)), 0, 3600),
                DimDurationSeconds = Clamp(ReadDword(PrescienceKey, "PresenceDimDurationSeconds", ReadDword(PrescienceKey, "PresenceDimLeadSeconds", 0)), 0, 600),
                DisablePresenceOnExternalMonitor = disablePresenceExt != 0,
                DisableLidLockOnExternalMonitor = ReadDword(PrescienceKey, "DisableLidLockWithExternalMonitor", 0) != 0,
                Ssids = new List<string>()
            };
        }

        public static void Save(ProfileKind kind, ProfileSettings settings)
        {
            string subKey = SubKeyFor(kind);
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = hklm.CreateSubKey(subKey))
            {
                key.SetValue("PresenceDimDelaySeconds", Clamp(settings.DimDelaySeconds, 0, 3600), RegistryValueKind.DWord);
                key.SetValue("PresenceDimDurationSeconds", Clamp(settings.DimDurationSeconds, 0, 600), RegistryValueKind.DWord);
                key.SetValue("DisablePresenceOnExternalMonitor", settings.DisablePresenceOnExternalMonitor ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("DisableLidLockWithExternalMonitor", settings.DisableLidLockOnExternalMonitor ? 1 : 0, RegistryValueKind.DWord);
                if (kind == ProfileKind.Home)
                {
                    var clean = NormalizeSsids(settings.Ssids);
                    key.SetValue("Ssids", clean.ToArray(), RegistryValueKind.MultiString);
                }
            }
        }

        public static ProfileKind ResolveProfile(string connectedSsid)
        {
            if (string.IsNullOrEmpty(connectedSsid))
            {
                return ProfileKind.Default;
            }
            string target = connectedSsid.Trim();
            if (target.Length == 0)
            {
                return ProfileKind.Default;
            }

            if (ContainsSsid(ReadMultiString(HomeSubKey, "Ssids"), target))
            {
                return ProfileKind.Home;
            }
            return ProfileKind.Default;
        }

        private static bool ContainsSsid(List<string> list, string target)
        {
            foreach (string entry in list)
            {
                if (string.Equals(entry.Trim(), target, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static List<string> NormalizeSsids(IEnumerable<string> raw)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (raw == null)
            {
                return result;
            }
            foreach (string item in raw)
            {
                if (item == null)
                {
                    continue;
                }
                string trimmed = item.Trim();
                if (trimmed.Length > 0 && seen.Add(trimmed))
                {
                    result.Add(trimmed);
                }
            }
            return result;
        }

        private static int ReadDword(string subKey, string name, int fallback)
        {
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = hklm.OpenSubKey(subKey, false))
                {
                    if (key == null) return fallback;
                    object val = key.GetValue(name);
                    return val != null ? Convert.ToInt32(val) : fallback;
                }
            }
            catch
            {
                return fallback;
            }
        }

        private static List<string> ReadMultiString(string subKey, string name)
        {
            var result = new List<string>();
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = hklm.OpenSubKey(subKey, false))
                {
                    if (key == null) return result;
                    string[] values = key.GetValue(name) as string[];
                    if (values != null)
                    {
                        return NormalizeSsids(values);
                    }
                }
            }
            catch
            {
                // Ignore read failures.
            }
            return result;
        }

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }
    }

    internal static class EllipticVlsHelper
    {
        private const string SoftwareBase = @"SOFTWARE\Elliptic Labs\Virtual Lock Sensor";
        private const string ServiceBase = @"SYSTEM\CurrentControlSet\Services\EllipticVLS";
        private const string ServiceName = "EllipticVLS";

        public static bool UseDefaultThinkPadEngine()
        {
            return ReadDword(ProfileStore.PrescienceKey, "UseDefaultThinkPadEngine", 0) != 0;
        }

        public static void SetUseDefaultThinkPadEngine(bool useDefault)
        {
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = hklm.CreateSubKey(ProfileStore.PrescienceKey))
            {
                key.SetValue("UseDefaultThinkPadEngine", useDefault ? 1 : 0, RegistryValueKind.DWord);
            }
        }

        public static bool NeedsVlsSync(bool useDefaultEngine)
        {
            int enableAc = ReadDword(SoftwareBase + @"\UserSettings\PluggedIn", "Enable", -1);
            int enableDc = ReadDword(SoftwareBase + @"\UserSettings\OnBattery", "Enable", -1);
            if (enableAc == -1 && enableDc == -1)
            {
                return false; // EllipticVLS not installed on this machine.
            }

            if (!useDefaultEngine)
            {
                return (enableAc != -1 && enableAc != 0) || (enableDc != -1 && enableDc != 0);
            }

            int targetLock;
            int targetDim;
            int targetExt;
            GetTargetVlsSettings(out targetLock, out targetDim, out targetExt);

            if ((enableAc != -1 && enableAc != 1) || (enableDc != -1 && enableDc != 1))
            {
                return true;
            }
            if (ReadDword(SoftwareBase + @"\UserSettings\PluggedIn", "LockScreenTimeout", -1) != targetLock ||
                ReadDword(SoftwareBase + @"\UserSettings\OnBattery", "LockScreenTimeout", -1) != targetLock)
            {
                return true;
            }
            if (ReadDword(SoftwareBase + @"\SystemSettings\PluggedIn", "DimDuration", -1) != targetDim ||
                ReadDword(SoftwareBase + @"\SystemSettings\OnBattery", "DimDuration", -1) != targetDim)
            {
                return true;
            }
            if (ReadDword(SoftwareBase + @"\UserSettings\PluggedIn", "EnableWithExternalMonitor", -1) != targetExt ||
                ReadDword(SoftwareBase + @"\UserSettings\OnBattery", "EnableWithExternalMonitor", -1) != targetExt)
            {
                return true;
            }
            return false;
        }

        private static void GetTargetVlsSettings(out int lockScreenTimeout, out int dimDuration, out int enableWithExtMonitor)
        {
            ProfileSettings defaults = ProfileStore.Load(ProfileKind.Default);
            // EllipticVLS expects positive LockScreenTimeout (total seconds from leaving to lock) and DimDuration (1..300s).
            dimDuration = Clamp(defaults.DimDurationSeconds, 1, 300);
            lockScreenTimeout = Clamp(defaults.DimDelaySeconds + defaults.DimDurationSeconds, 1, 3600);
            enableWithExtMonitor = defaults.DisablePresenceOnExternalMonitor ? 0 : 1;
        }

        /// <summary>
        /// Aligns EllipticVLS with the selected engine: disables Enable for Prescience's custom engine,
        /// or re-enables EllipticVLS and applies the Work / Default profile settings (LockScreenTimeout,
        /// DimDuration, EnableWithExternalMonitor). Restarts EllipticVLS only when a value changed.
        /// Requires Administrator privileges.
        /// </summary>
        public static bool SyncVlsEngineState(bool useDefaultEngine)
        {
            if (!NeedsVlsSync(useDefaultEngine))
            {
                return false;
            }

            int desired = useDefaultEngine ? 1 : 0;
            WriteDwordBoth(@"UserSettings\PluggedIn", "Enable", desired);
            WriteDwordBoth(@"UserSettings\OnBattery", "Enable", desired);

            if (useDefaultEngine)
            {
                int targetLock;
                int targetDim;
                int targetExt;
                GetTargetVlsSettings(out targetLock, out targetDim, out targetExt);

                WriteDwordBoth(@"UserSettings\PluggedIn", "LockScreenTimeout", targetLock);
                WriteDwordBoth(@"UserSettings\OnBattery", "LockScreenTimeout", targetLock);
                WriteDwordBoth(@"SystemSettings\PluggedIn", "DimDuration", targetDim);
                WriteDwordBoth(@"SystemSettings\OnBattery", "DimDuration", targetDim);
                WriteDwordBoth(@"UserSettings\PluggedIn", "EnableWithExternalMonitor", targetExt);
                WriteDwordBoth(@"UserSettings\OnBattery", "EnableWithExternalMonitor", targetExt);
            }

            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = hklm.CreateSubKey(ProfileStore.PrescienceKey))
            {
                key.SetValue("PrescienceDisabledVls", useDefaultEngine ? 0 : 1, RegistryValueKind.DWord);
            }

            RestartVlsService();
            return true;
        }

        private static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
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
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = hklm.OpenSubKey(subKey, false))
                {
                    if (key == null) return fallback;
                    object val = key.GetValue(name);
                    return val != null ? Convert.ToInt32(val) : fallback;
                }
            }
            catch
            {
                return fallback;
            }
        }

        private static void WriteDwordBoth(string relativeSubKey, string name, int value)
        {
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                using (RegistryKey key = hklm.CreateSubKey(SoftwareBase + "\\" + relativeSubKey))
                {
                    key.SetValue(name, value, RegistryValueKind.DWord);
                }
                using (RegistryKey svcKey = hklm.OpenSubKey(ServiceBase + "\\" + relativeSubKey, true))
                {
                    if (svcKey != null)
                    {
                        svcKey.SetValue(name, value, RegistryValueKind.DWord);
                    }
                }
            }
        }
    }
}
