using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AntoCopy
{
    internal sealed class ScreenOffDiagnostics : IDisposable
    {
        private readonly IntPtr _window;
        private readonly IntPtr _consoleNotification;
        private readonly IntPtr _presenceNotification;
        private readonly IntPtr _monitorNotification;
        private readonly bool _sessionNotification;
        private int _sequence;
        private long _startedAt;
        private long _observeUntil;
        private bool _active;
        private int? _sessionDisplay;
        private int? _consoleDisplay;
        private int? _userPresence;
        private uint? _inputAtOff;
        private int _rawCount;
        private int _rawErrors;
        private int _lastRawError;
        private string? _lastRawKind;
        private long _lastRawAt;
        private IntPtr _lastRawDevice;

        private bool IsObserving => _active || (_sequence != 0 && Environment.TickCount64 < _observeUntil);

        public ScreenOffDiagnostics(IntPtr window)
        {
            _window = window;
            _consoleNotification = RegisterPowerSetting(window, ScreenOffPowerSetting.ConsoleDisplay, "控制台显示状态");
            _presenceNotification = RegisterPowerSetting(window, ScreenOffPowerSetting.SessionPresence, "会话活动状态");
            _monitorNotification = NativeMethods.RegisterMonitorDeviceChanges(window);
            if (_monitorNotification == IntPtr.Zero)
                AppLogger.Log($"息屏诊断：注册显示器设备变更通知失败，错误码 {Marshal.GetLastWin32Error()}。");
            _sessionNotification = NativeMethods.WTSRegisterSessionNotification(window, 0);
            if (!_sessionNotification)
                AppLogger.Log($"息屏诊断：注册当前会话变更通知失败，错误码 {Marshal.GetLastWin32Error()}。");
        }

        public void Begin(string source)
        {
            _sequence++;
            _startedAt = Environment.TickCount64;
            _active = true;
            _inputAtOff = NativeMethods.GetLastInputTick();
            _rawCount = _rawErrors = _lastRawError = 0;
            _lastRawKind = null;
            Write($"{source}开始。会话显示：{DescribeDisplay(_sessionDisplay)}，控制台显示：{DescribeDisplay(_consoleDisplay)}，" +
                $"会话活动：{DescribePresence(_userPresence)}，{DescribeInput(_inputAtOff)}。");
        }

        public void Write(string message)
        {
            if (IsObserving)
                AppLogger.Log($"息屏诊断 #{_sequence} +{Environment.TickCount64 - _startedAt} 毫秒：{message}");
        }

        public void CapturePowerRequests(string stage)
        {
            if (_active)
                ScreenOffPowerRequests.Capture(_sequence, _startedAt, stage);
        }

        public void Finish(string reason)
        {
            if (!_active)
                return;

            Write($"{reason}。{DescribeInput(NativeMethods.GetLastInputTick())}，{DescribeRawInput()}。");
            _observeUntil = Environment.TickCount64 + 1500;
            _active = false;
        }

        public string DescribeUnmatchedDisplayChange(int? status, uint recentInputMilliseconds)
        {
            string state = status == 2 ? "会话屏幕进入调暗状态" : "会话屏幕恢复显示";
            uint? input = NativeMethods.GetLastInputTick();
            if (_inputAtOff is uint before && input is uint after && before != after &&
                InputAge(after) <= recentInputMilliseconds)
                return $"Windows 报告{state}，会话检测到近期输入，未识别到对应的原始键鼠事件";

            return $"Windows 报告{state}，触发来源未知，未匹配到原始键鼠输入";
        }

        public void RecordPowerSetting(ScreenOffPowerSetting setting, int value)
        {
            switch (setting)
            {
                case ScreenOffPowerSetting.SessionDisplay:
                    if (_active && value == 0 && _sessionDisplay != value)
                        _inputAtOff = NativeMethods.GetLastInputTick();
                    if (_sessionDisplay != value)
                        Write($"会话显示：{DescribeDisplay(_sessionDisplay)} → {DescribeDisplay(value)}，" +
                            $"{DescribeInput(NativeMethods.GetLastInputTick())}，{DescribeRawInput(includeDevice: false)}。");
                    _sessionDisplay = value;
                    break;
                case ScreenOffPowerSetting.ConsoleDisplay:
                    if (_consoleDisplay != value)
                        Write($"控制台显示：{DescribeDisplay(_consoleDisplay)} → {DescribeDisplay(value)}。");
                    _consoleDisplay = value;
                    break;
                case ScreenOffPowerSetting.SessionPresence:
                    if (_userPresence != value)
                        Write($"会话活动：{DescribePresence(_userPresence)} → {DescribePresence(value)}。");
                    _userPresence = value;
                    break;
            }
        }

        public void RecordRawInput(string kind, IntPtr device)
        {
            _rawCount++;
            _lastRawAt = Environment.TickCount64;
            _lastRawKind = kind;
            _lastRawDevice = device;
        }

        public void RecordRawInputError(int error)
        {
            _rawErrors++;
            _lastRawError = error;
        }

        public void ObserveWindowMessage(in Message message)
        {
            if (!IsObserving)
                return;

            int kind = unchecked((int)message.WParam.ToInt64());
            switch (message.Msg)
            {
                case NativeMethods.WM_POWERBROADCAST when kind == NativeMethods.PBT_APMSUSPEND:
                    Write("Windows 通知系统即将挂起。");
                    break;
                case NativeMethods.WM_POWERBROADCAST when kind == NativeMethods.PBT_APMRESUMEAUTOMATIC:
                    Write("Windows 通知系统已从低功耗状态恢复。");
                    break;
                case NativeMethods.WM_POWERBROADCAST when kind == NativeMethods.PBT_APMRESUMESUSPEND:
                    Write("Windows 通知系统在用户活动后恢复。");
                    break;
                case NativeMethods.WM_DISPLAYCHANGE:
                    int size = unchecked((int)message.LParam.ToInt64());
                    Write($"Windows 通知显示模式变化，分辨率 {size & 0xFFFF}×{(uint)size >> 16}，色深 {kind}。");
                    break;
                case NativeMethods.WM_DEVICECHANGE when
                    (kind is NativeMethods.DBT_DEVICEARRIVAL or NativeMethods.DBT_DEVICEREMOVECOMPLETE) &&
                    NativeMethods.IsMonitorDeviceChange(message.LParam):
                    Write(kind == NativeMethods.DBT_DEVICEARRIVAL ? "显示器设备接入。" : "显示器设备移除。");
                    break;
                case NativeMethods.WM_INPUT_DEVICE_CHANGE when kind is 1 or 2:
                    string device = NativeMethods.DescribeRawInputDevice(message.LParam);
                    Write($"键鼠设备{(kind == 1 ? "接入" : "移除")}，{device}。");
                    break;
                case NativeMethods.WM_WTSSESSION_CHANGE:
                    Write($"Windows 会话 {message.LParam.ToInt64()}：{DescribeSessionChange(kind)}。");
                    break;
            }
        }

        public void Dispose()
        {
            if (_sessionNotification)
                NativeMethods.WTSUnRegisterSessionNotification(_window);
            if (_monitorNotification != IntPtr.Zero)
                NativeMethods.UnregisterDeviceNotification(_monitorNotification);
            if (_presenceNotification != IntPtr.Zero)
                NativeMethods.UnregisterPowerSettingNotification(_presenceNotification);
            if (_consoleNotification != IntPtr.Zero)
                NativeMethods.UnregisterPowerSettingNotification(_consoleNotification);
        }

        private string DescribeInput(uint? input) => input is uint tick
            ? $"系统会话最后输入距今 {InputAge(tick)} 毫秒，息屏基准后{DescribeInputChange(tick)}"
            : "无法读取系统会话最后输入";

        private string DescribeInputChange(uint tick) => _inputAtOff switch
        {
            null => "无可比的输入时间",
            uint baseline when baseline == tick => "输入时间未变",
            _ => "输入时间已变"
        };

        private string DescribeRawInput(bool includeDevice = true)
        {
            string details = $"原始键鼠 {_rawCount} 条";
            if (_rawErrors > 0)
                details += $"，读取失败 {_rawErrors} 次（最近错误码 {_lastRawError}）";
            if (_lastRawKind == null)
                return details;

            details += $"，最近一条为{_lastRawKind}，距今 {Environment.TickCount64 - _lastRawAt} 毫秒";
            return includeDevice ? $"{details}，{NativeMethods.DescribeRawInputDevice(_lastRawDevice)}" : details;
        }

        private static uint InputAge(uint tick) => unchecked((uint)Environment.TickCount - tick);

        private static string DescribeDisplay(int? value) => value switch
        {
            null => "未知",
            0 => "关闭",
            1 => "亮屏",
            2 => "调暗",
            _ => $"状态 {value}"
        };

        private static string DescribePresence(int? value) => value switch
        {
            null => "未知",
            0 => "有活动",
            1 => "不在场",
            2 => "空闲",
            _ => $"状态 {value}"
        };

        private static string DescribeSessionChange(int value) => value switch
        {
            1 => "本地控制台连接",
            2 => "本地控制台断开",
            3 => "远程终端连接",
            4 => "远程终端断开",
            5 => "登录",
            6 => "注销",
            7 => "锁定",
            8 => "解锁",
            9 => "远程控制状态改变",
            _ => $"状态 {value}"
        };

        private static IntPtr RegisterPowerSetting(IntPtr window, ScreenOffPowerSetting setting, string name)
        {
            IntPtr notification = NativeMethods.RegisterScreenOffPowerSetting(window, setting);
            if (notification == IntPtr.Zero)
                AppLogger.Log($"息屏诊断：注册{name}通知失败，错误码 {Marshal.GetLastWin32Error()}。");
            return notification;
        }
    }
}
