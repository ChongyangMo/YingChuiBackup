using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AntoCopy
{
    internal sealed class ScreenOffPowerWindow : NativeWindow, IDisposable
    {
        private const int MouseMotionThreshold = 32;
        private const int MouseMotionWindowMilliseconds = 350;
        private const int WakeCheckDelayMilliseconds = 180;
        private const int WakeInputMatchMilliseconds = 500;
        private const int OffConfirmationMilliseconds = 3000;
        private const int MaxOffRetries = 2;
        private const int OffRetryResetMilliseconds = 10_000;

        private readonly IntPtr _displayNotification;
        private readonly Timer _wakeTimer = new() { Interval = WakeCheckDelayMilliseconds };
        private bool _displayOff;
        private long _offConfirmationDeadline;
        private int _offRetries;
        private long _lastOffRetry;
        private long _motionWindowStart;
        private long _lastMouseMotion;
        private long _mouseX;
        private long _mouseY;

        public bool IsFiltering { get; private set; }
        public event Action<string>? Woke;

        public ScreenOffPowerWindow()
        {
            // 由自己的隐藏顶层窗口处理关屏命令，避免广播导致其他窗口重复关屏。
            CreateHandle(new CreateParams());
            _displayNotification = NativeMethods.RegisterDisplayStatus(Handle);
            if (_displayNotification == IntPtr.Zero)
                AppLogger.Log($"注册显示器状态通知失败，使用系统默认唤醒方式。错误码 {Marshal.GetLastWin32Error()}。");

            _wakeTimer.Tick += (_, _) => CheckWake();
        }

        public bool TurnOff()
        {
            CancelWakeFilter();
            _offRetries = 0;
            _lastOffRetry = 0;
            _lastMouseMotion = 0;
            _motionWindowStart = 0;
            if (_displayNotification != IntPtr.Zero)
            {
                IsFiltering = NativeMethods.SetScreenOffRawInput(Handle);
                if (!IsFiltering)
                    AppLogger.Log($"注册息屏输入检测失败，使用系统默认唤醒方式。错误码 {Marshal.GetLastWin32Error()}。");
            }

            return RequestOff();
        }

        public void CheckOffConfirmation(long now)
        {
            if (IsFiltering && _offConfirmationDeadline != 0 && now >= _offConfirmationDeadline)
            {
                AppLogger.Log("未收到显示器息屏通知，已恢复系统默认唤醒方式。");
                CancelWakeFilter();
            }
        }

        public void CancelWakeFilter()
        {
            _wakeTimer.Stop();
            _offConfirmationDeadline = 0;
            if (!IsFiltering)
                return;

            IsFiltering = false;
            NativeMethods.SetScreenOffRawInput(IntPtr.Zero);
        }

        public void Dispose()
        {
            CancelWakeFilter();
            _wakeTimer.Dispose();
            if (_displayNotification != IntPtr.Zero)
                NativeMethods.UnregisterPowerSettingNotification(_displayNotification);
            DestroyHandle();
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == NativeMethods.WM_INPUT && IsFiltering)
                HandleInput(message.LParam);
            else if (message.Msg == NativeMethods.WM_POWERBROADCAST)
            {
                if (message.WParam == NativeMethods.PBT_POWERSETTINGCHANGE)
                    HandleDisplayStatus(NativeMethods.ReadDisplayStatus(message.LParam));
                else if (message.WParam == NativeMethods.PBT_APMSUSPEND)
                    CancelWakeFilter();
            }

            base.WndProc(ref message);
        }

        private void HandleInput(IntPtr handle)
        {
            if (!NativeMethods.TryReadScreenOffInput(handle, out var input))
                return;

            if (input.Header.Type == NativeMethods.RIM_TYPEKEYBOARD)
            {
                CompleteWake(input.IsKeyRelease ? "键盘按键松开" : "键盘按键按下");
                return;
            }

            if (input.Header.Type != NativeMethods.RIM_TYPEMOUSE)
                return;

            if (input.MouseButtonFlags != 0)
            {
                CompleteWake((input.MouseButtonFlags & (NativeMethods.RI_MOUSE_WHEEL | NativeMethods.RI_MOUSE_HWHEEL)) != 0
                    ? "鼠标滚轮滚动"
                    : "鼠标按键操作");
                return;
            }

            if ((input.MouseFlags & NativeMethods.MOUSE_MOVE_ABSOLUTE) != 0)
            {
                CompleteWake("鼠标移动（绝对坐标）");
                return;
            }

            if (input.MouseX == 0 && input.MouseY == 0)
                return;

            long now = Environment.TickCount64;
            if (_motionWindowStart == 0 || now - _motionWindowStart > MouseMotionWindowMilliseconds)
            {
                _motionWindowStart = now;
                _mouseX = _mouseY = 0;
            }

            _lastMouseMotion = now;
            _mouseX += input.MouseX;
            _mouseY += input.MouseY;
            // 用净位移，避免来回抖动累加成一次有效操作。
            if (Math.Abs(_mouseX) >= MouseMotionThreshold || Math.Abs(_mouseY) >= MouseMotionThreshold ||
                _mouseX * _mouseX + _mouseY * _mouseY >= MouseMotionThreshold * MouseMotionThreshold)
                CompleteWake("鼠标移动达到唤醒阈值");
        }

        private void HandleDisplayStatus(int? status)
        {
            if (status == 0)
            {
                _displayOff = true;
                _offConfirmationDeadline = 0;
                _wakeTimer.Stop();
            }
            else if (status is 1 or 2)
            {
                // Windows 可能先点亮显示器，稍等输入到齐后再确定是否重新息屏。
                if (_displayOff && IsFiltering)
                    _wakeTimer.Start();
                _displayOff = false;
            }
        }

        private void CheckWake()
        {
            _wakeTimer.Stop();
            long now = Environment.TickCount64;
            if (now - _lastOffRetry >= OffRetryResetMilliseconds)
                _offRetries = 0;

            // 唤醒来源不明或短时间内已尝试两次时保留亮屏，避免持续亮灭。
            if (_lastMouseMotion == 0 || now - _lastMouseMotion > WakeInputMatchMilliseconds)
            {
                CompleteWake("Windows 报告屏幕恢复显示，未捕获对应的键鼠输入");
                return;
            }

            if (_offRetries >= MaxOffRetries)
            {
                CompleteWake("鼠标轻微移动，短时间内已达到重新息屏次数上限");
                return;
            }

            _offRetries++;
            _lastOffRetry = now;
            _lastMouseMotion = 0;
            if (RequestOff())
                AppLogger.Log("检测到鼠标轻微移动，显示器重新息屏。");
            else
                Woke?.Invoke("鼠标轻微移动后重新息屏失败");
        }

        private bool RequestOff()
        {
            if (PostDisplayPower(NativeMethods.MONITOR_OFF))
            {
                if (IsFiltering && !_displayOff)
                    _offConfirmationDeadline = Environment.TickCount64 + OffConfirmationMilliseconds;
                return true;
            }

            AppLogger.Log($"发送息屏请求失败。错误码 {Marshal.GetLastWin32Error()}。");
            CancelWakeFilter();
            return false;
        }

        private void CompleteWake(string reason)
        {
            // 有效输入恰好赶在关屏命令处理前，补一条亮屏命令以免吞掉本次唤醒。
            if (_offConfirmationDeadline != 0)
                PostDisplayPower(NativeMethods.MONITOR_ON);

            CancelWakeFilter();
            Woke?.Invoke(reason);
        }

        private bool PostDisplayPower(IntPtr state) =>
            NativeMethods.PostMessage(Handle, NativeMethods.WM_SYSCOMMAND, NativeMethods.SC_MONITORPOWER, state);
    }
}
