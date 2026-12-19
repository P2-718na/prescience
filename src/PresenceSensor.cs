using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Prescience.Daemon
{
    // Reads the Elliptic Labs presence sensor through the legacy Windows Sensor API (sensorsapi.h).
    // The sensor is registered under SENSOR_CATEGORY_OTHER with manufacturer "Elliptic Labs" (it is NOT a
    // Windows Human Presence sensor, which is why Windows Settings does not list it). See MAINTAINERS.md.

    internal sealed class SensorReport
    {
        public DateTime Time;
        public byte State;        // HID sensor state: 2 Ready, 4 No data, 5 Initializing, ...
        public bool? Present;     // human presence flag (level, reported on change); null if unavailable
        public bool Initial;      // first report after (re)connecting; may be a cached value
    }

    internal sealed class SensorReader
    {
        private static readonly Guid ClsidSensorManager = new Guid("77A1C827-FCD2-4689-8915-9D613CC5FA3E");
        private static readonly Guid CategoryOther = new Guid("2C90E7A9-F4C9-4FA2-AF37-56D471FE5A3D");
        private static readonly Guid PkDeviceFmt = new Guid("7F8383EC-D3EC-495C-A8CF-B8BBE85C2920");
        private static readonly SensorPropertyKey PkManufacturer = new SensorPropertyKey(PkDeviceFmt, 6);
        private static readonly SensorPropertyKey PkModel = new SensorPropertyKey(PkDeviceFmt, 7);
        private static readonly SensorPropertyKey KeyPresence = new SensorPropertyKey(new Guid("2299288A-6D9E-4B0B-B7EC-3528F89E40AF"), 2);
        private static readonly SensorPropertyKey KeyState = new SensorPropertyKey(new Guid("B14C764F-07CF-41E8-9D82-EBE3D0776A6F"), 7);

        // Raised on the reader thread.
        public event Action<SensorReport> ReportReceived;
        public event Action<string> Info;
        public event Action Connected;

        public volatile string Description = "(not connected)";

        private Thread _thread;
        private volatile bool _stop;

        public void Start()
        {
            if (_thread != null)
            {
                return;
            }
            _thread = new Thread(Run);
            _thread.IsBackground = true;
            _thread.Name = "PrescienceSensorReader";
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        // GetData() blocks for up to ~5 s; the thread is a background thread and exits on its own afterwards.
        public void Stop()
        {
            _stop = true;
        }

        private void Raise(string message)
        {
            Action<string> handler = Info;
            if (handler != null)
            {
                handler(message);
            }
        }

        private static string ReadString(SensorPropVariant v)
        {
            string s = null;
            if (v.vt == 31)
            {
                IntPtr p = IntPtr.Size == 8 ? new IntPtr(v.d1) : new IntPtr(unchecked((int)v.d1));
                s = Marshal.PtrToStringUni(p);
            }
            SensorNative.PropVariantClear(ref v);
            return s;
        }

        private ISensor FindSensor()
        {
            var mgr = (ISensorManager)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidSensorManager));
            Guid category = CategoryOther;
            ISensorCollection coll;
            int hr = mgr.GetSensorsByCategory(ref category, out coll);
            if (hr < 0 || coll == null)
            {
                Raise("GetSensorsByCategory failed: 0x" + hr.ToString("X8"));
                return null;
            }

            uint count;
            coll.GetCount(out count);
            for (uint i = 0; i < count; i++)
            {
                ISensor sensor;
                if (coll.GetAt(i, out sensor) < 0 || sensor == null)
                {
                    continue;
                }

                SensorPropVariant pv;
                SensorPropertyKey key = PkManufacturer;
                if (sensor.GetProperty(ref key, out pv) < 0)
                {
                    continue;
                }
                string manufacturer = ReadString(pv);
                if (manufacturer == null || !manufacturer.StartsWith("Elliptic Labs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                key = PkModel;
                string model = sensor.GetProperty(ref key, out pv) >= 0 ? ReadString(pv) : "?";
                string name;
                sensor.GetFriendlyName(out name);
                Description = manufacturer + " / " + model + " (" + name + ")";
                return sensor;
            }
            return null;
        }

        private void Run()
        {
            while (!_stop)
            {
                ISensor sensor = null;
                try
                {
                    sensor = FindSensor();
                }
                catch (Exception ex)
                {
                    Raise("Sensor lookup error: " + ex.Message);
                }

                if (sensor == null)
                {
                    Description = "(not found - retrying)";
                    for (int i = 0; i < 40 && !_stop; i++)
                    {
                        Thread.Sleep(250);
                    }
                    continue;
                }

                Raise("Presence sensor connected: " + Description);
                Action connectedHandler = Connected;
                if (connectedHandler != null)
                {
                    connectedHandler();
                }
                DateTime connectTime = DateTime.UtcNow;
                bool initial = true;
                int errors = 0;

                while (!_stop)
                {
                    ISensorDataReport report = null;
                    int hr;
                    try
                    {
                        hr = sensor.GetData(out report);
                    }
                    catch (Exception ex)
                    {
                        Raise("GetData exception: " + ex.Message);
                        break;
                    }

                    if (hr < 0)
                    {
                        Raise("GetData failed: 0x" + hr.ToString("X8"));
                        if (++errors > 3)
                        {
                            break;
                        }
                        Thread.Sleep(1000);
                        continue;
                    }
                    errors = 0;

                    if (report == null)
                    {
                        initial = false; // No cached report was queued; anything after this is a live change.
                        continue; // Nothing changed within the API's ~5 s wait.
                    }

                    var r = new SensorReport();
                    r.Time = DateTime.Now;
                    r.Initial = initial && (DateTime.UtcNow - connectTime).TotalSeconds < 2.0;
                    initial = false;

                    SensorPropVariant v;
                    SensorPropertyKey kp = KeyPresence;
                    SensorPropertyKey ks = KeyState;
                    if (report.GetSensorValue(ref kp, out v) >= 0)
                    {
                        r.Present = ((short)(v.d1 & 0xFFFF)) != 0; // same truncation as VirtualLockSensor.exe
                        SensorNative.PropVariantClear(ref v);
                    }
                    if (report.GetSensorValue(ref ks, out v) >= 0)
                    {
                        r.State = (byte)(v.d1 & 0xFF);
                        SensorNative.PropVariantClear(ref v);
                    }
                    Marshal.ReleaseComObject(report);

                    Action<SensorReport> handler = ReportReceived;
                    if (handler != null)
                    {
                        handler(r);
                    }
                }

                try { Marshal.ReleaseComObject(sensor); } catch (Exception) { }
                if (!_stop)
                {
                    Raise("Presence sensor disconnected; reconnecting...");
                    Thread.Sleep(1000);
                }
            }
        }
    }

    // ---------------------------------------------------------------- COM interop

    [StructLayout(LayoutKind.Sequential)]
    internal struct SensorPropertyKey
    {
        public Guid fmtid;
        public uint pid;

        public SensorPropertyKey(Guid g, uint p)
        {
            fmtid = g;
            pid = p;
        }
    }

    // Large enough for PROPVARIANT on x86 (16 bytes) and x64 (24 bytes); the value union starts at offset 8 on both.
    [StructLayout(LayoutKind.Sequential)]
    internal struct SensorPropVariant
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public long d1;
        public long d2;
    }

    internal static class SensorNative
    {
        [DllImport("ole32.dll")]
        public static extern int PropVariantClear(ref SensorPropVariant pv);
    }

    [ComImport, Guid("BD77DB67-45A8-42DC-8D00-6DCF15F8377A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISensorManager
    {
        [PreserveSig] int GetSensorsByCategory([In] ref Guid category, out ISensorCollection collection);
        [PreserveSig] int GetSensorsByType([In] ref Guid type, out ISensorCollection collection);
        [PreserveSig] int GetSensorByID([In] ref Guid id, out ISensor sensor);
        [PreserveSig] int SetEventSink(IntPtr sink);
        [PreserveSig] int RequestPermissions(IntPtr hwnd, ISensorCollection collection, [MarshalAs(UnmanagedType.Bool)] bool modal);
    }

    [ComImport, Guid("23571E11-E545-4DD8-A337-B89BF44B10DF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISensorCollection
    {
        [PreserveSig] int GetAt(uint index, out ISensor sensor);
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Add(ISensor sensor);
        [PreserveSig] int Remove(ISensor sensor);
        [PreserveSig] int RemoveByID([In] ref Guid id);
        [PreserveSig] int Clear();
    }

    [ComImport, Guid("5FA08F80-2657-458E-AF75-46F73FA6AC5C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISensor
    {
        [PreserveSig] int GetID(out Guid id);
        [PreserveSig] int GetCategory(out Guid category);
        [PreserveSig] int GetType(out Guid type);
        [PreserveSig] int GetFriendlyName([MarshalAs(UnmanagedType.BStr)] out string name);
        [PreserveSig] int GetProperty([In] ref SensorPropertyKey key, out SensorPropVariant value);
        [PreserveSig] int GetProperties(IntPtr keys, out IntPtr values);
        [PreserveSig] int GetSupportedDataFields(out IntPtr keys);
        [PreserveSig] int SetProperties(IntPtr properties, out IntPtr results);
        [PreserveSig] int SupportsDataField([In] ref SensorPropertyKey key, [MarshalAs(UnmanagedType.Bool)] out bool supported);
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetData(out ISensorDataReport report);
        [PreserveSig] int SupportsEvent([In] ref Guid eventId, [MarshalAs(UnmanagedType.Bool)] out bool supported);
        [PreserveSig] int GetEventInterest(out IntPtr events, out uint count);
        [PreserveSig] int SetEventInterest(IntPtr events, uint count);
        [PreserveSig] int SetEventSink(IntPtr sink);
    }

    [ComImport, Guid("0AB9DF9B-C4B5-4796-8898-0470706A2E1D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISensorDataReport
    {
        [PreserveSig] int GetTimestamp(out long timestamp);
        [PreserveSig] int GetSensorValue([In] ref SensorPropertyKey key, out SensorPropVariant value);
        [PreserveSig] int GetSensorValues(IntPtr keys, out IntPtr values);
    }
}
