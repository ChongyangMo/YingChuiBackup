using System;
using System.Runtime.InteropServices;

namespace AntoCopy
{
    internal static partial class NativeMethods
    {
        public const uint WM_SYSCOMMAND = 0x0112;
        public const int WM_INPUT = 0x00FF;
        public const int WM_POWERBROADCAST = 0x0218;
        public const int PBT_APMSUSPEND = 0x0004;
        public const int PBT_POWERSETTINGCHANGE = 0x8013;
        public static readonly IntPtr SC_MONITORPOWER = new(0xF170);
        public static readonly IntPtr MONITOR_OFF = new(2);
        public static readonly IntPtr MONITOR_ON = new(-1);

        private const uint RIDEV_REMOVE = 0x0001;
        private const uint RIDEV_INPUTSINK = 0x0100;
        private const uint RID_INPUT = 0x10000003;
        public const uint RIM_TYPEMOUSE = 0;
        public const uint RIM_TYPEKEYBOARD = 1;
        public const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;
        public const ushort RI_MOUSE_WHEEL = 0x0400;
        public const ushort RI_MOUSE_HWHEEL = 0x0800;
        private const ushort RI_KEY_BREAK = 0x0001;

        private static readonly Guid SessionDisplayStatus = new("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5");
        private static readonly uint RawInputHeaderSize = (uint)Marshal.SizeOf<RawInputHeader>();
        private static readonly uint RawInputSize = (uint)Marshal.SizeOf<RawInput>();

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputDevice(ushort usage, uint flags, IntPtr target)
        {
            public ushort UsagePage = 0x01;
            public ushort Usage = usage;
            public uint Flags = flags;
            public IntPtr Target = target;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RawInputHeader
        {
            public uint Type;
            public uint Size;
            public IntPtr Device;
            public IntPtr Param;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RawInput
        {
            public RawInputHeader Header;
            // RAWMOUSE 是 RAWINPUT 联合体中鼠标和键盘两种结构里较大的一种。
            public ushort MouseFlags;
            // RAWMOUSE 的对齐空位与 RAWKEYBOARD.Flags 共用偏移。
            private ushort _keyboardFlags;
            public ushort MouseButtonFlags;
            public ushort MouseButtonData;
            private uint _rawButtons;
            public int MouseX;
            public int MouseY;
            private uint _extraInformation;

            public bool IsKeyRelease => (_keyboardFlags & RI_KEY_BREAK) != 0;
        }

        public static bool SetScreenOffRawInput(IntPtr window)
        {
            uint flags = window == IntPtr.Zero ? RIDEV_REMOVE : RIDEV_INPUTSINK;
            RawInputDevice[] devices = [new(0x02, flags, window), new(0x06, flags, window)];
            return RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RawInputDevice>());
        }

        public static bool TryReadScreenOffInput(IntPtr handle, out RawInput input)
        {
            uint size = RawInputSize;
            uint bytes = GetRawInputData(handle, RID_INPUT, out input, ref size, RawInputHeaderSize);
            return bytes != uint.MaxValue && bytes > RawInputHeaderSize;
        }

        public static IntPtr RegisterDisplayStatus(IntPtr window) =>
            RegisterPowerSettingNotification(window, in SessionDisplayStatus, 0);

        public static int? ReadDisplayStatus(IntPtr data)
        {
            // POWERBROADCAST_SETTING：GUID（16 字节）、数据长度（4 字节）、显示状态（4 字节）。
            if (data == IntPtr.Zero || Marshal.PtrToStructure<Guid>(data) != SessionDisplayStatus ||
                Marshal.ReadInt32(data, 16) != sizeof(int))
                return null;

            return Marshal.ReadInt32(data, 20);
        }

        [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern uint GetRawInputData(IntPtr input, uint command, out RawInput data, ref uint size, uint headerSize);

        [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, in Guid setting, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern bool UnregisterPowerSettingNotification(IntPtr notification);

        [DllImport("user32.dll", SetLastError = true, EntryPoint = "PostMessageW")]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    }
}
