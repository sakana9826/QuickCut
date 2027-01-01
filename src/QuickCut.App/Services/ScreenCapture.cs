using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickCut.App.Services;

/// <summary>自动化测试用：把窗口在屏幕上的实际合成画面（包含 LibVLC 的独立视频窗口）截成 PNG。</summary>
public static class ScreenCapture
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public uint[] bmiColors;
    }

    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const uint DIB_RGB_COLORS = 0;

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint start, uint lines, byte[] bits, ref BITMAPINFO bmi, uint usage);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    public static string LastMethod { get; private set; } = "";

    public static void Activate(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
            window.Activate();
        }
        catch { /* 忽略 */ }
    }

    public static bool CaptureWindow(Window window, string path, bool preferScreen = false)
    {
        try
        {
            window.UpdateLayout();
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return false;
            if (!GetWindowRect(hwnd, out var r)) return false;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0) return false;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr bmp = CreateCompatibleBitmap(screenDc, w, h);
            IntPtr old = SelectObject(memDc, bmp);
            // PW_RENDERFULLCONTENT(2)：让 DWM 渲染整窗（包括 Direct3D 交换链承载的视频画面）。
            // 屏幕 GDI BitBlt 对硬件叠加层（MPO）上的视频常常只能拍到空白，所以优先用 PrintWindow，失败再退回 BitBlt。
            // 环境变量 QUICKCUT_CAPTURE=screen 可强制走屏幕 BitBlt（用于核对嵌入视频窗口的真实显示情况）。
            // preferScreen=true 同样走屏幕 BitBlt：LibVLC 覆盖层（ForegroundWindow）是独立窗口，PrintWindow 拍不到。
            bool preferPrint = !preferScreen && !string.Equals(Environment.GetEnvironmentVariable("QUICKCUT_CAPTURE"), "screen", StringComparison.OrdinalIgnoreCase);
            bool ok = preferPrint && PrintWindow(hwnd, memDc, 2);
            bool usedPrintWindow = ok;
            if (!ok)
            {
                ok = BitBlt(memDc, 0, 0, w, h, screenDc, r.Left, r.Top, SRCCOPY | CAPTUREBLT);
            }
            LastMethod = usedPrintWindow ? "PrintWindow" : "BitBlt";

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                },
                bmiColors = new uint[3]
            };
            var bytes = new byte[w * h * 4];
            int lines = GetDIBits(memDc, bmp, 0, (uint)h, bytes, ref bmi, DIB_RGB_COLORS);

            SelectObject(memDc, old);
            DeleteObject(bmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);

            if (!ok || lines == 0) return false;

            var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, bytes, w * 4);
            source.Freeze();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var fs = File.Create(path);
            encoder.Save(fs);
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "截图失败 {Path}", path);
            return false;
        }
    }
}
