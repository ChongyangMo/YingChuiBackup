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
        private readonly ScreenOffDiagnostics _diagnostics;
        private bool _displayOff;
        private int? _lastDisplayStatus;
        private long _displayRestoredAt;
        private long _offConfirmationDeadline;
        private int _offRetries;
        private long _lastOffRetry;
        private long _motionWindowStart;
        private long _lastMouseMotion;
        private long _lastMouseWithoutMotion;
        private long _mouseX;
        private long _mouseY;

        public bool IsFiltering { get; private set; }
        public event Action<string>? Woke;

        public ScreenOffPowerWindow()
        {
            // 由自己的隐藏顶层窗口处理关屏命令，避免广播导致其他窗口重复关屏。
            CreateHandle(new CreateParams());
            _diagnostics = new ScreenOffDiagnostics(Handle);
            _displayNotification = NativeMethods.RegisterScreenOffPowerSetting(Handle, ScreenOffPowerSetting.SessionDisplay);
            if (_displayNotification == IntPtr.Zero)
                AppLogger.Log($"注册显示器状态通知失败，使用系统默认唤醒方式。错误码 {Marshal.GetLastWin32Error()}。");

            _wakeTimer.Tick += (_, _) => CheckWake();
        }

        public bool TurnOff(string source)
        {
            CancelWakeFilter("收到新的息屏请求");
            _diagnostics.Begin(source);
            _offRetries = 0;
            _lastOffRetry = 0;
            _lastMouseMotion = 0;
            _lastMouseWithoutMotion = 0;
            _motionWindowStart = 0;
            if (_displayNotification != IntPtr.Zero)
            {
                IsFiltering = NativeMethods.SetScreenOffRawInput(Handle);
                if (!IsFiltering)
                    AppLogger.Log($"注册息屏输入检测失败，使用系统默认唤醒方式。错误码 {Marshal.GetLastWin32Error()}。");
            }

            _diagnostics.Write(IsFiltering ? "原始键鼠监听已开启。" : "原始键鼠监听不可用，保留系统会话输入诊断。");
            if (!RequestOff())
                return false;

            _diagnostics.CapturePowerRequests("投递关屏指令后");
            return true;
        }

        public void CheckOffConfirmation(long now)
        {
            if (IsFiltering && _offConfirmationDeadline != 0 && now >= _offConfirmationDeadline)
            {
                AppLogger.Log("未收到显示器息屏通知，已恢复系统默认唤醒方式。");
                _diagnostics.Write("等待会话显示关闭超时，切换为系统会话输入检测。");
                StopWakeFilter();
            }
        }

        public void RecordFallbackWake(string reason)
        {
            _diagnostics.CapturePowerRequests("系统会话输入检测结束息屏时");
            _diagnostics.Finish(reason);
        }

        public void CancelWakeFilter(string reason)
        {
            StopWakeFilter();
            _diagnostics.Finish(reason);
        }

        private void StopWakeFilter()
        {
            _wakeTimer.Stop();
            _offConfirmationDeadline = 0;
            if (!IsFiltering)
                return;

            IsFiltering = false;
            if (!NativeMethods.SetScreenOffRawInput(IntPtr.Zero))
                AppLogger.Log($"解除息屏输入检测失败，错误码 {Marshal.GetLastWin32Error()}。");
        }

        public void Dispose()
        {
            CancelWakeFilter("程序退出，结束息屏诊断");
            _wakeTimer.Dispose();
            if (_displayNotification != IntPtr.Zero)
                NativeMethods.UnregisterPowerSettingNotification(_displayNotification);
            _diagnostics.Dispose();
            DestroyHandle();
        }

        protected override void WndProc(ref Message message)
        {
            // CreateHandle 期间也会收到窗口消息，此时诊断对象尚未建立。
            _diagnostics?.ObserveWindowMessage(message);
            if (message.Msg == NativeMethods.WM_INPUT && IsFiltering)
                HandleInput(message.LParam);
            else if (message.Msg == NativeMethods.WM_POWERBROADCAST)
            {
                if (message.WParam == NativeMethods.PBT_POWERSETTINGCHANGE &&
                    NativeMethods.TryReadScreenOffPowerSetting(message.LParam, out var setting, out int value))
                {
                    long receivedAt = Environment.TickCount64;
                    _diagnostics?.RecordPowerSetting(setting, value);
                    if (setting == ScreenOffPowerSetting.SessionDisplay)
                        HandleDisplayStatus(value, receivedAt);
                }
                else if (message.WParam == NativeMethods.PBT_APMSUSPEND)
                    StopWakeFilter();
            }

            base.WndProc(ref message);
        }

        private void HandleInput(IntPtr handle)
        {
            if (!NativeMethods.TryReadScreenOffInput(handle, out var input, out int error))
            {
                _diagnostics.RecordRawInputError(error);
                return;
            }

            IntPtr device = input.Header.Device;
            if (input.Header.Type == NativeMethods.RIM_TYPEKEYBOARD)
            {
                CompleteWakeFromInput(input.IsKeyRelease ? "键盘按键松开" : "键盘按键按下", device);
                return;
            }

            if (input.Header.Type != NativeMethods.RIM_TYPEMOUSE)
            {
                _diagnostics.RecordRawInput("其他原始输入", device);
                return;
            }

            if (input.MouseButtonFlags != 0)
            {
                CompleteWakeFromInput((input.MouseButtonFlags & (NativeMethods.RI_MOUSE_WHEEL | NativeMethods.RI_MOUSE_HWHEEL)) != 0
                    ? "鼠标滚轮滚动"
                    : "鼠标按键操作", device);
                return;
            }

            if ((input.MouseFlags & NativeMethods.MOUSE_MOVE_ABSOLUTE) != 0)
            {
                CompleteWakeFromInput("鼠标移动（绝对坐标）", device);
                return;
            }

            if (input.MouseX == 0 && input.MouseY == 0)
            {
                _lastMouseWithoutMotion = Environment.TickCount64;
                _diagnostics.RecordRawInput("鼠标无位移事件", device);
                return;
            }

            _diagnostics.RecordRawInput("鼠标相对移动", device);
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

        private void CompleteWakeFromInput(string reason, IntPtr device)
        {
            _diagnostics.RecordRawInput(reason, device);
            CompleteWake(reason);
        }

        private void HandleDisplayStatus(int status, long receivedAt)
        {
            _lastDisplayStatus = status;
            if (status == 0)
            {
                if (!_displayOff)
                    _lastMouseWithoutMotion = 0;
                _displayOff = true;
                _offConfirmationDeadline = 0;
                _wakeTimer.Stop();
            }
            else if (status is 1 or 2)
            {
                // Windows 可能先点亮显示器，稍等输入到齐后再确定是否重新息屏。
                if (_displayOff && IsFiltering)
                {
                    _displayRestoredAt = receivedAt;
                    _wakeTimer.Start();
                }
                _displayOff = false;
            }
        }

        private void CheckWake()
        {
            _wakeTimer.Stop();
            long now = Environment.TickCount64;
            if (now - _lastOffRetry >= OffRetryResetMilliseconds)
                _offRetries = 0;

            if (_lastMouseMotion == 0 || now - _lastMouseMotion > WakeInputMatchMilliseconds)
            {
                // 按亮屏通知的时间匹配，避免等待输入的时间把已经收到的事件排除掉。
                if (_lastMouseWithoutMotion != 0 &&
                    Math.Abs(_lastMouseWithoutMotion - _displayRestoredAt) <= WakeInputMatchMilliseconds)
                {
                    ReapplyScreenOff("鼠标无位移事件");
                    return;
                }

                _diagnostics.CapturePowerRequests("显示状态变化且未匹配到原始键鼠输入时");
                CompleteWake(_diagnostics.DescribeUnmatchedDisplayChange(_lastDisplayStatus, WakeInputMatchMilliseconds));
                return;
            }

            if (_offRetries >= MaxOffRetries)
            {
                CompleteWake("鼠标轻微移动，短时间内已达到重新息屏次数上限");
                return;
            }

            _offRetries++;
            _lastOffRetry = now;
            ReapplyScreenOff("鼠标轻微移动");
        }

        private void ReapplyScreenOff(string reason)
        {
            _lastMouseMotion = 0;
            _lastMouseWithoutMotion = 0;
            if (RequestOff(reason))
                AppLogger.Log($"检测到{reason}，已请求重新息屏。");
            else
                Woke?.Invoke($"{reason}后重新息屏失败");
        }

        private bool RequestOff(string? retryReason = null)
        {
            if (PostDisplayPower(NativeMethods.MONITOR_OFF))
            {
                if (IsFiltering && !_displayOff)
                    _offConfirmationDeadline = Environment.TickCount64 + OffConfirmationMilliseconds;
                _diagnostics.Write(retryReason == null ? "已投递关屏指令。" : $"已投递重新关屏指令，触发原因：{retryReason}。");
                return true;
            }

            AppLogger.Log($"发送息屏请求失败。错误码 {Marshal.GetLastWin32Error()}。");
            CancelWakeFilter("投递关屏指令失败");
            return false;
        }

        private void CompleteWake(string reason)
        {
            // 有效输入恰好赶在关屏命令处理前，补一条亮屏命令以免吞掉本次唤醒。
            if (_offConfirmationDeadline != 0)
            {
                if (PostDisplayPower(NativeMethods.MONITOR_ON))
                    _diagnostics.Write("程序已补发亮屏指令，先前的关屏尚未确认。");
                else
                    _diagnostics.Write($"程序补发亮屏指令失败，错误码 {Marshal.GetLastWin32Error()}。");
            }

            CancelWakeFilter(reason);
            Woke?.Invoke(reason);
        }

        private bool PostDisplayPower(IntPtr state) =>
            NativeMethods.PostMessage(Handle, NativeMethods.WM_SYSCOMMAND, NativeMethods.SC_MONITORPOWER, state);
    }
}
