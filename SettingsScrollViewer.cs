using System.Windows.Controls;
using System.Windows.Input;

namespace AntoCopy
{
    public sealed class SettingsScrollViewer : ScrollViewer
    {
        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            // 设置区到底后，把滚轮交给窗口外层，继续滚动到日志区域。
            bool canScroll = e.Delta < 0 ? VerticalOffset < ScrollableHeight : VerticalOffset > 0;
            if (canScroll)
                base.OnMouseWheel(e);
        }
    }
}
