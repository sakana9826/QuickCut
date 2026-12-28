using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace QuickCut.App.Services;

/// <summary>
/// 把 LibVLC 的输出窗口嵌入到 WPF 的 HwndHost 里。
/// 关键点：libvlc 只在“播放开始前”读取一次窗口句柄（内部变量 window=embed-hwnd），
/// 一旦在没有句柄的情况下开始播放，它就会在屏幕左上角自建一个独立的顶层视频窗口。
/// 所以这里在每次播放前都确认一次：MediaPlayer.Hwnd 是否已经指向 VideoView 模板里的 HwndHost。
/// </summary>
public static class VlcSurface
{
    /// <summary>确保播放器的目标窗口句柄已经指向 VideoView 内部的 HwndHost；返回是否已嵌入。</summary>
    public static bool EnsureEmbedded(FrameworkElement? videoView, VlcMediaPlayer? player)
    {
        if (videoView is null || player is null) return false;
        if (player.Hwnd != IntPtr.Zero) return true;
        try
        {
            if (videoView is System.Windows.Controls.Control ctrl)
            {
                ctrl.ApplyTemplate();
                var byName = ctrl.Template?.FindName("PART_PlayerHost", ctrl) as HwndHost;
                if (byName is not null && byName.Handle != IntPtr.Zero)
                {
                    player.Hwnd = byName.Handle;
                    Serilog.Log.Debug("[VLC] 已把播放器嵌入 HwndHost（模板名），Hwnd=0x{Hwnd:X}", byName.Handle.ToInt64());
                    return true;
                }
            }
            var host = FindHwndHost(videoView);
            if (host is null)
            {
                Serilog.Log.Warning("[VLC] 未找到 VideoView 模板中的 HwndHost（PART_PlayerHost）");
                return false;
            }
            var handle = host.Handle;
            if (handle == IntPtr.Zero)
            {
                Serilog.Log.Warning("[VLC] HwndHost 句柄尚未创建，无法嵌入视频");
                return false;
            }
            player.Hwnd = handle;
            Serilog.Log.Debug("[VLC] 已把播放器嵌入 HwndHost，Hwnd=0x{Hwnd:X}", handle.ToInt64());
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[VLC] 嵌入视频窗口失败");
            return false;
        }
    }

    private static HwndHost? FindHwndHost(DependencyObject root)
    {
        if (root is HwndHost host) return host;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            var found = FindHwndHost(child);
            if (found is not null) return found;
        }
        // 模板里的元素可能还没进入可视树，退化用模板名查找
        if (root is System.Windows.Controls.Control ctrl && ctrl.Template is not null)
        {
            var templated = ctrl.Template.FindName("PART_PlayerHost", ctrl);
            if (templated is HwndHost tHost) return tHost;
        }
        return null;
    }
}
