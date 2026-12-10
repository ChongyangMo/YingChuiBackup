using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace AntoCopy
{
    internal enum ScreenOffPowerSetting
    {
        SessionDisplay,
        ConsoleDisplay,
        SessionPresence
    }

    internal static partial class NativeMethods
    {
        public const int WM_INPUT_DEVICE_CHANGE = 0x00FE;
        public const int WM_DISPLAYCHANGE = 0x007E;
        public const int WM_DEVICECHANGE = 0x0219;
        public const int WM_WTSSESSION_CHANGE = 0x02B1;
        public const int PBT_APMRESUMESUSPEND = 0x0007;
        public const int PBT_APMRESUMEAUTOMATIC = 0x0012;
        public const int DBT_DEVICEARRIVAL = 0x8000;
        public const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

        private const int DBT_DEVTYP_DEVICEINTERFACE = 5;
        private const uint RIDI_DEVICENAME = 0x20000007;
        private static readonly Guid SessionDisplayStatus = new("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5");
        private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
        private static readonly Guid SessionUserPresence = new("3C0F4548-C03F-4C4D-B9F2-237EDE686376");
        private static readonly Guid MonitorInterface = new("E6F07B5F-EE97-4A90-B076-33F57BF4EAA7");
        private static readonly Regex DeviceModel = new(
            @"(?:VID|PID|VEN|DEV)_[0-9A-F]{4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceBroadcastInterface
        {
            public int Size;
            public int DeviceType;
            public int Reserved;
            public Guid ClassGuid;
            public ushort Name;
        }

        public static IntPtr RegisterScreenOffPowerSetting(IntPtr window, ScreenOffPowerSetting setting)
        {
            Guid guid = setting switch
            {
                ScreenOffPowerSetting.SessionDisplay => SessionDisplayStatus,
                ScreenOffPowerSetting.ConsoleDisplay => ConsoleDisplayState,
                ScreenOffPowerSetting.SessionPresence => SessionUserPresence,
                _ => throw new ArgumentOutOfRangeException(nameof(setting))
            };
            return RegisterPowerSettingNotification(window, in guid, 0);
        }

        public static bool TryReadScreenOffPowerSetting(IntPtr data, out ScreenOffPowerSetting setting, out int value)
        {
            setting = default;
            value = default;
            // POWERBROADCAST_SETTING：GUID（16 字节）、数据长度（4 字节）、数据。
            if (data == IntPtr.Zero || Marshal.ReadInt32(data, 16) != sizeof(int))
                return false;

            Guid guid = Marshal.PtrToStructure<Guid>(data);
            if (guid == SessionDisplayStatus)
                setting = ScreenOffPowerSetting.SessionDisplay;
            else if (guid == ConsoleDisplayState)
                setting = ScreenOffPowerSetting.ConsoleDisplay;
            else if (guid == SessionUserPresence)
                setting = ScreenOffPowerSetting.SessionPresence;
            else
                return false;

            value = Marshal.ReadInt32(data, 20);
            return true;
        }

        public static IntPtr RegisterMonitorDeviceChanges(IntPtr window)
        {
            DeviceBroadcastInterface filter = new()
            {
                Size = Marshal.SizeOf<DeviceBroadcastInterface>(),
                DeviceType = DBT_DEVTYP_DEVICEINTERFACE,
                ClassGuid = MonitorInterface
            };
            return RegisterDeviceNotification(window, in filter, 0);
        }

        public static bool IsMonitorDeviceChange(IntPtr data) =>
            data != IntPtr.Zero &&
            Marshal.ReadInt32(data, 0) >= 28 &&
            Marshal.ReadInt32(data, 4) == DBT_DEVTYP_DEVICEINTERFACE &&
            Marshal.PtrToStructure<Guid>(IntPtr.Add(data, 12)) == MonitorInterface;

        public static string DescribeRawInputDevice(IntPtr device)
        {
            if (device == IntPtr.Zero)
                return "无设备句柄";

            uint size = 0;
            if (GetRawInputDeviceInfoSize(device, RIDI_DEVICENAME, IntPtr.Zero, ref size) == uint.MaxValue ||
                size is 0 or > 2048)
                return $"设备句柄 0x{device.ToInt64():X}";

            // 多留一个字符给字符串结尾，只记录型号字段，避免写入设备实例号。
            StringBuilder name = new((int)size + 1);
            if (GetRawInputDeviceInfoName(device, RIDI_DEVICENAME, name, ref size) != uint.MaxValue)
            {
                MatchCollection fields = DeviceModel.Matches(name.ToString());
                if (fields.Count >= 2)
                    return $"设备句柄 0x{device.ToInt64():X}，{fields[0].Value} {fields[1].Value}";
            }

            return $"设备句柄 0x{device.ToInt64():X}";
        }

        [DllImport("user32.dll", SetLastError = true, EntryPoint = "RegisterDeviceNotificationW")]
        private static extern IntPtr RegisterDeviceNotification(IntPtr recipient, in DeviceBroadcastInterface filter, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern bool UnregisterDeviceNotification(IntPtr handle);

        [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")]
        private static extern uint GetRawInputDeviceInfoSize(IntPtr device, uint command, IntPtr data, ref uint size);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetRawInputDeviceInfoW")]
        private static extern uint GetRawInputDeviceInfoName(IntPtr device, uint command, StringBuilder data, ref uint size);

        [DllImport("wtsapi32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);

        [DllImport("wtsapi32.dll", ExactSpelling = true)]
        public static extern bool WTSUnRegisterSessionNotification(IntPtr window);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern uint GetOEMCP();
    }
}
