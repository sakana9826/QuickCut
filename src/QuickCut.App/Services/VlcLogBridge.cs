using LibVLCSharp.Shared;

namespace QuickCut.App.Services;

/// <summary>
/// 把 libvlc 的原生日志（仅与视频输出窗口/嵌入相关的条目）桥接到 Serilog，便于排查“视频输出到了哪个窗口”这类问题。
/// </summary>
public static class VlcLogBridge
{
    private static readonly string[] Keywords =
    {
        "vout", "window", "hwnd", "drawable", "direct3d", "swapchain", "output", "resize"
    };

    public static void Attach(LibVLC lib, string tag)
    {
        try
        {
            bool all = Environment.GetEnvironmentVariable("QUICKCUT_VLC_LOG") == "1";
            lib.Log += (_, e) =>
            {
                var m = e.Message;
                if (string.IsNullOrEmpty(m)) return;
                if (all)
                {
                    Serilog.Log.Debug("[VLC:{Tag}] {Level} {Message}", tag, e.Level, m);
                    return;
                }
                foreach (var k in Keywords)
                {
                    if (m.Contains(k, StringComparison.OrdinalIgnoreCase))
                    {
                        Serilog.Log.Debug("[VLC:{Tag}] {Level} {Message}", tag, e.Level, m);
                        return;
                    }
                }
            };
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "挂接 VLC 日志失败");
        }
    }
}
