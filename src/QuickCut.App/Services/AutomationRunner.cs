using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using QuickCut.App.Controls;
using QuickCut.App.ViewModels;
using QuickCut.App.Views;
using QuickCut.Core.Models;
using QuickCut.Core.Services;
using Serilog;

namespace QuickCut.App.Services;

/// <summary>
/// 端到端自动化：启动真实的 WPF 窗口，用真实键盘事件（keybd_event）+ 窗口/命令驱动完整流程，
/// 每个关键界面用屏幕截图留证，最后把 PASS/FAIL 列表写入结果文件并以退出码返回。
/// 仅在命令行传入 --autotest &lt;scenario&gt; &lt;outDir&gt; 时启用，不参与正常使用流程。
/// </summary>
public sealed class AutomationRunner
{
    private const byte VK_SHIFT = 0x10, VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_SPACE = 0x20, VK_LEFT = 0x25, VK_RIGHT = 0x27, VK_I = 0x49, VK_O = 0x4F;

    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    /// <summary>诊断用：列出当前进程拥有的全部顶层/子窗口（类名、标题、父窗口、矩形），用于确认 VLC 视频输出窗口挂在哪里。</summary>
    private void DumpWindows(string stage)
    {
        try
        {
            uint myPid = (uint)Environment.ProcessId;
            int topCount = 0, childCount = 0;
            Note($"窗口[{stage}] 主播放器 Hwnd=0x{(_vm.Cut.Player?.Hwnd ?? IntPtr.Zero).ToInt64():X}");
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (pid != myPid) return true;
                var cls = new StringBuilder(128); GetClassName(h, cls, 128);
                var title = new StringBuilder(256); GetWindowText(h, title, 256);
                GetWindowRect(h, out var r);
                bool vis = IsWindowVisible(h);
                if (vis && topCount < 12)
                {
                    topCount++;
                    Note($"窗口[{stage}] 顶层 hwnd=0x{h.ToInt64():X} class={cls} title={title} rect=({r.Left},{r.Top})-({r.Right},{r.Bottom}) owner=0x{GetWindow(h, 4).ToInt64():X}");
                }
                EnumChildWindows(h, (c, __) =>
                {
                    var ccls = new StringBuilder(128); GetClassName(c, ccls, 128);
                    var ctitle = new StringBuilder(256); GetWindowText(c, ctitle, 256);
                    GetWindowRect(c, out var cr);
                    if (IsWindowVisible(c) && childCount < 25)
                    {
                        childCount++;
                        Note($"窗口[{stage}]   子 hwnd=0x{c.ToInt64():X} class={ccls} title={ctitle} parent=0x{GetParent(c).ToInt64():X} rect=({cr.Left},{cr.Top})-({cr.Right},{cr.Bottom})");
                    }
                    return true;
                }, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Note("DumpWindows 异常：" + ex.Message);
        }
    }

    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc cb, IntPtr lParam);

    private readonly MainWindow _window;
    private readonly MainViewModel _vm;
    private readonly string _scenario;
    private readonly string _outDir;
    private readonly List<string> _lines = new();
    private int _pass, _fail;
    private Timer? _watchdog;
    private const int WatchdogMs = 100000;

    public AutomationRunner(MainWindow window, MainViewModel vm, string scenario, string outDir)
    {
        _window = window;
        _vm = vm;
        _scenario = scenario;
        _outDir = Path.GetFullPath(outDir);
        Directory.CreateDirectory(_outDir);
        Directory.CreateDirectory(Path.Combine(_outDir, "shots"));
    }

    private void Note(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] {msg}";
        _lines.Add(line);
        Serilog.Log.Logger.Information("[AUTO] {Msg}", msg);
        try { _watchdog?.Change(WatchdogMs, Timeout.Infinite); } catch { /* 忽略 */ }
    }

    /// <summary>看门狗：若界面卡死（例如 UI 线程阻塞）导致自动化长时间无进展，把已有结果落盘并强制退出，避免无限挂起。</summary>
    private void OnWatchdog()
    {
        try
        {
            var snapshot = new List<string>(_lines);
            snapshot.Add($"[{DateTime.Now:HH:mm:ss.fff}] FAIL  自动化看门狗：超过 {WatchdogMs / 1000} 秒无任何进展（疑似界面卡死），强制退出");
            File.WriteAllLines(Path.Combine(_outDir, $"result_{_scenario}.txt"), snapshot, Encoding.UTF8);
        }
        catch { /* 忽略 */ }
        Environment.Exit(3);
    }

    private void Check(bool cond, string what)
    {
        if (cond) { _pass++; Note("PASS  " + what); }
        else { _fail++; Note("FAIL  " + what); }
    }

    private async Task<bool> WaitUntilAsync(Func<bool> cond, int timeoutMs, string what, bool reportTimeout = true)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try { if (cond()) return true; } catch { /* 忽略瞬时异常 */ }
            await Task.Delay(50);
        }
        if (reportTimeout) Check(false, $"等待超时（{timeoutMs}ms）：{what}");
        return false;
    }

    private async Task ShotAsync(string name)
    {
        await Task.Delay(160);
        var path = Path.Combine(_outDir, "shots", name + ".png");
        bool ok = ScreenCapture.CaptureWindow(_window, path);
        Note((ok ? "SHOT  " : "SHOT-FAIL  ") + name + " [" + ScreenCapture.LastMethod + "]");
    }

    private async Task ShotAsync(Window window, string name)
    {
        await Task.Delay(200);
        var path = Path.Combine(_outDir, "shots", name + ".png");
        ScreenCapture.Activate(window);
        await Task.Delay(220);
        bool ok = ScreenCapture.CaptureWindow(window, path);
        Note((ok ? "SHOT  " : "SHOT-FAIL  ") + name + " [" + ScreenCapture.LastMethod + "]");
    }

    /// <summary>强制走屏幕合成截图（包含 LibVLC 覆盖层独立窗口，例如预览顶部的参数条）。</summary>
    private async Task ShotScreenAsync(string name)
    {
        await Task.Delay(200);
        var path = Path.Combine(_outDir, "shots", name + ".png");
        ScreenCapture.Activate(_window);
        await Task.Delay(220);
        bool ok = ScreenCapture.CaptureWindow(_window, path, preferScreen: true);
        Note((ok ? "SHOT  " : "SHOT-FAIL  ") + name + " [" + ScreenCapture.LastMethod + "]");
    }

    private static TextBlock? FindTextBlockByText(DependencyObject root, string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (root is TextBlock tb && tb.Text == text) return tb;
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var found = FindTextBlockByText(VisualTreeHelper.GetChild(root, i), text);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>主窗口之外可见窗口（LibVLC 覆盖层等）里的全部文本。</summary>
    private string CollectOtherWindowsText()
    {
        var sb = new StringBuilder();
        foreach (Window w in Application.Current.Windows)
        {
            if (ReferenceEquals(w, _window) || !w.IsVisible) continue;
            sb.Append(CollectText(w));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 按键的扫描码与是否为扩展键。必须和虚拟键一起给出：像箭头键若以扫描码 0 注入，系统会把它当成另一颗键，
    /// 甚至在注入方向键的瞬间把按住的 Shift 清掉（实测：Shift+→ 变成单独 →）。
    /// </summary>
    private static (byte Scan, bool Extended) ScanOf(byte vk) => vk switch
    {
        VK_SPACE => (0x39, false),
        VK_RETURN => (0x1C, false),
        VK_ESCAPE => (0x01, false),
        VK_LEFT => (0x4B, true),
        VK_RIGHT => (0x4D, true),
        VK_I => (0x17, false),
        VK_O => (0x18, false),
        VK_SHIFT => (0x2A, false),
        _ => (0, false)
    };

    private static void RawKey(byte vk, bool up)
    {
        var (scan, ext) = ScanOf(vk);
        uint flags = (up ? 2u : 0u) | (ext ? 1u : 0u);
        keybd_event(vk == VK_SHIFT ? (byte)0xA0 : vk, scan, flags, UIntPtr.Zero);
    }

    private static void SendKey(byte vk, params byte[] modifiers)
    {
        foreach (var m in modifiers) RawKey(m, false);
        if (modifiers.Length > 0) Thread.Sleep(25);
        RawKey(vk, false);
        Thread.Sleep(35);
        RawKey(vk, true);
        for (int i = modifiers.Length - 1; i >= 0; i--) RawKey(modifiers[i], true);
        if (modifiers.Length > 0) Thread.Sleep(25);
    }

    /// <summary>
    /// 带修饰键的异步按键：按下修饰键后让出 UI 线程，等 WPF 真正派发主键事件时修饰键仍处于按下状态。
    /// 同步版 SendKey 会把按下/抬起全部塞进消息队列，键盘状态表在 WPF 派发前就已被抬起消息刷新，修饰键会“消失”。
    /// </summary>
    private async Task KeyChordAsync(byte vk, params byte[] modifiers)
    {
        var target = ActiveWindowForInput();
        ScreenCapture.Activate(target);
        await Task.Delay(70);
        foreach (var m in modifiers) RawKey(m, false);
        await Task.Delay(45);
        RawKey(vk, false);
        await Task.Delay(70);
        RawKey(vk, true);
        await Task.Delay(25);
        for (int i = modifiers.Length - 1; i >= 0; i--) RawKey(modifiers[i], true);
        await Task.Delay(45);
    }

    private void Key(byte vk, params byte[] modifiers)
    {
        var target = ActiveWindowForInput();
        ScreenCapture.Activate(target);
        Thread.Sleep(60);
        SendKey(vk, modifiers);
    }

    /// <summary>
    /// 触发“可能弹出模态对话框”的命令：把命令投递到 UI 队列后立刻返回，不占用自动化协程的调用栈。
    /// 真实用户点击按钮由消息循环发起、不会阻塞；自动化若同步调用会卡在 ShowDialog 的模态循环里，
    /// 后续“等待窗口 / 点击按钮”的步骤便永远得不到执行。
    /// </summary>
    private async Task FireAsync(Action trigger)
    {
        _ = _window.Dispatcher.BeginInvoke(trigger, System.Windows.Threading.DispatcherPriority.Normal);
        await Task.Delay(140);
    }

    private Window ActiveWindowForInput()
    {
        var candidates = Application.Current.Windows.OfType<Window>().Where(w => w.IsVisible && w.IsActive).ToList();
        return candidates.FirstOrDefault() ?? _window;
    }

    private async Task<T?> WaitForWindowAsync<T>(int timeoutMs = 6000) where T : Window
    {
        T? found = null;
        await WaitUntilAsync(() =>
        {
            found = Application.Current.Windows.OfType<T>().FirstOrDefault(w => w.IsVisible && w.IsLoaded);
            return found is not null;
        }, timeoutMs, $"出现窗口 {typeof(T).Name}", reportTimeout: false);
        return found;
    }

    private void PrepareWindow()
    {
        try
        {
            var wa = SystemParameters.WorkArea;
            _window.WindowState = WindowState.Normal;
            _window.Width = Math.Min(1480, Math.Max(900, wa.Width - 20));
            _window.Height = Math.Min(920, Math.Max(600, wa.Height - 20));
            _window.Left = wa.Left + Math.Max(0, (wa.Width - _window.Width) / 2);
            _window.Top = wa.Top + Math.Max(0, (wa.Height - _window.Height) / 2);
            _window.Topmost = true;
            _window.UpdateLayout();

            var hwnd = new WindowInteropHelper(_window).Handle;
            // 模拟一次 Alt 按键以解除系统的前台窗口锁定，确保窗口真正激活、能接收键盘输入并显示在最前
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            keybd_event(0x12, 0, 2, UIntPtr.Zero);
            ShowWindow(hwnd, 9);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            _window.Activate();
            _window.Focus();

            var dpi = VisualTreeHelper.GetDpi(_window);
            GetWindowRect(hwnd, out var r);
            Note($"窗口诊断：WorkArea={wa.Width:0}x{wa.Height:0} DIP, DPI={dpi.DpiScaleX:0.##}, Window=({_window.Left:0},{_window.Top:0}) {_window.ActualWidth:0}x{_window.ActualHeight:0} DIP, 物理矩形=({r.Left},{r.Top})-({r.Right},{r.Bottom}), 前台窗口匹配={GetForegroundWindow() == hwnd}");
        }
        catch (Exception ex)
        {
            Note("PrepareWindow 异常：" + ex.Message);
        }
    }

    // =====================================================================
    public async Task RunAsync()
    {
        int exitCode = 0;
        try
        {
            _watchdog = new Timer(_ => OnWatchdog(), null, WatchdogMs, Timeout.Infinite);
            PrepareWindow();
            await WaitUntilAsync(() => _vm.IsInitialized, 15000, "应用初始化完成");
            Note($"场景 {_scenario} 开始；数据目录 {_vm.DataDirectory}");

            switch (_scenario)
            {
                case "full": await RunFullAsync(); break;
                case "dialog": await RunDialogAsync(); break;
                case "crash_part1": await RunCrashPart1Async(); break;
                case "crash_verify": await RunCrashVerifyAsync(); break;
                case "cancel": await RunCancelAsync(); break;
                case "online": await RunOnlineAsync(); break;
                case "settings_online": await RunSettingsOnlineAsync(); break;
                case "online_recover": await RunOnlineRecoverAsync(); break;
                case "ui_v13": await RunUiV13Async(); break;
                case "ui_v131": await RunUiV131Async(); break;
                case "ui_v133": await RunUiV133Async(); break;
                case "ui_v134": await RunUiV134Async(); break;
                case "ui_v135": await RunUiV135Async(); break;
                case "ui_v141": await RunUiV141Async(); break;
                case "ui_v142": await RunUiV142Async(); break;
                default: Check(false, "未知场景：" + _scenario); break;
            }
        }
        catch (Exception ex)
        {
            _fail++;
            Note("FAIL  自动化异常：" + ex);
        }

        int total = _pass + _fail;
        Note($"========== 场景 {_scenario} 结束：{_pass}/{total} 通过，{_fail} 失败 ==========");
        exitCode = _fail == 0 ? 0 : 2;

        try
        {
            var resultPath = Path.Combine(_outDir, $"result_{_scenario}.txt");
            File.WriteAllLines(resultPath, _lines, Encoding.UTF8);
            File.WriteAllText(Path.Combine(_outDir, $"result_{_scenario}.json"),
                JsonSerializer.Serialize(new { scenario = _scenario, pass = _pass, fail = _fail, total, lines = _lines },
                    new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), Encoding.UTF8);
        }
        catch { /* 忽略 */ }

        try { await _vm.Cut.ShutdownAsync(); } catch { /* 忽略 */ }
        Serilog.Log.CloseAndFlush();
        Environment.Exit(exitCode);
    }

    // =====================================================================
    // 场景 1b：片段确认窗的压力验证（确认 / 取消 各一次，验证预览播放器能安全关闭）
    // =====================================================================
    private async Task RunDialogAsync()
    {
        var home = _vm.Home;
        var cut = _vm.Cut;
        string mediaDir = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA") ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string outputDir = Path.Combine(_outDir, "output");
        if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
        home.InputDirectory = mediaDir;
        home.OutputDirectory = outputDir;
        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && cut.CurrentVideo is not null && !cut.IsLoadingVideo, 20000, "进入粗剪页并完成视频分析");
        if (!entered) return;
        await WaitUntilAsync(() => cut.IsPlaying && cut.CurrentTimeMs > 400, 8000, "自动播放", reportTimeout: false);
        await Task.Delay(500);
        Check(cut.IsPlaying, "粗剪页自动播放中");
        await ShotAsync("dlg_00_cut_playing");
        DumpWindows("cut_playing");

        // Shift+→ / Shift+← 快进快退 1 秒（真实按键，检查修饰键识别）
        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 2500, "测试快进前按 Space 暂停", reportTimeout: false);
        await Task.Delay(200);
        long jump0 = cut.CurrentTimeMs;
        await KeyChordAsync(VK_RIGHT, VK_SHIFT);
        await Task.Delay(350);
        Check(Math.Abs(cut.CurrentTimeMs - (jump0 + 1000)) <= 45, $"Shift+→ 快进 1 秒（{jump0} → {cut.CurrentTimeMs}）");
        await KeyChordAsync(VK_LEFT, VK_SHIFT);
        await Task.Delay(350);
        Check(Math.Abs(cut.CurrentTimeMs - jump0) <= 45, $"Shift+← 快退 1 秒（回到 {cut.CurrentTimeMs}，期望约 {jump0}）");
        Key(VK_SPACE);
        await WaitUntilAsync(() => cut.IsPlaying, 2500, "继续播放", reportTimeout: false);
        await Task.Delay(300);

        for (int round = 1; round <= 3; round++)
        {
            int before = cut.Clips.Count;
            cut.RequestSeek(1000 + round * 200);
            await Task.Delay(350);
            Key(VK_I);
            await Task.Delay(200);
            cut.RequestSeek(3000 + round * 200);
            await Task.Delay(350);
            Key(VK_O);
            await Task.Delay(200);
            Key(VK_RETURN);
            bool added = await WaitUntilAsync(() => cut.Clips.Count == before + 1, 5000, $"第 {round} 次 Enter 直接加入片段列表");
            Check(added, $"第 {round} 次 Enter 直接加入待导出片段（共 {cut.Clips.Count} 个）");
            if (!added) return;
            await Task.Delay(350);
            Check(Application.Current.Windows.OfType<ClipConfirmWindow>().All(w => !w.IsVisible), $"第 {round} 次 Enter 不弹出确认窗");

            // 点击刚加入的片段卡片 → 打开编辑窗（验证预览播放器可安全关闭：取消 / 保存各一次）
            var card = cut.Clips[^1];
            await FireAsync(() => cut.EditClipCommand.Execute(card));
            var dlg = await WaitForWindowAsync<ClipConfirmWindow>(4000);
            Check(dlg is not null, $"第 {round} 次点击片段卡片打开编辑窗");
            if (dlg is null) return;
            await Task.Delay(900);
            if (round == 1) DumpWindows("dialog_open");
            await ShotAsync(dlg, $"dlg_{round:00}_open");
            if (round == 2)
            {
                dlg.SimulateCancel();
                await Task.Delay(700);
                Check(cut.Clips.Count == before + 1, $"第 {round} 次取消编辑后片段不变（共 {cut.Clips.Count} 个）");
            }
            else
            {
                dlg.SimulateConfirm();
                await Task.Delay(700);
                Check(cut.Clips.Count == before + 1, $"第 {round} 次保存编辑成功（共 {cut.Clips.Count} 个）");
            }
            await Task.Delay(500);
            bool dlgGone = Application.Current.Windows.OfType<ClipConfirmWindow>().All(w => !w.IsVisible);
            Check(dlgGone, $"第 {round} 次编辑窗已关闭");
            await ShotAsync($"dlg_{round:00}_closed");
        }
    }

    // =====================================================================
    // 场景 6：在线视频解析 → 下载 → 合并 → 进入同一套粗剪 → 导出（真实链接）
    // 环境变量：
    //   QUICKCUT_ONLINE_URL   必填/默认 Bilibili 测试视频
    //   QUICKCUT_ONLINE_URL2  可选：第二个链接，用于验证“导出后自动下载并进入下一个视频”
    //   QUICKCUT_ONLINE_FORMAT_HEIGHT 可选：手动选择的清晰度高度（如 360），不填则用默认最佳画质
    //   QUICKCUT_ONLINE_YTDLP 可选：yt-dlp.exe 路径
    //   QUICKCUT_ONLINE_PROXY 可选：代理，如 http://127.0.0.1:7890
    // =====================================================================
    private async Task RunOnlineAsync()
    {
        var online = _vm.Online;
        var cut = _vm.Cut;
        string url = Environment.GetEnvironmentVariable("QUICKCUT_ONLINE_URL") ?? "https://www.bilibili.com/video/BV1GJ411x7h7";
        string? url2 = Environment.GetEnvironmentVariable("QUICKCUT_ONLINE_URL2");
        string? ytdlp = Environment.GetEnvironmentVariable("QUICKCUT_ONLINE_YTDLP");
        string? proxy = Environment.GetEnvironmentVariable("QUICKCUT_ONLINE_PROXY");
        if (!string.IsNullOrWhiteSpace(ytdlp)) _vm.Settings.YtDlpPath = ytdlp.Trim();
        if (!string.IsNullOrWhiteSpace(proxy)) _vm.Settings.ProxyUrl = proxy.Trim();
        _vm.ApplyOnlineTools();

        await Task.Delay(300);
        await ShotAsync("online_00_home_two_entries");
        Check(_vm.Home.OnlineEntryCommand.CanExecute(null), "首页存在「在线视频粗剪」入口");

        await _vm.NavigateOnlineAsync();
        await Task.Delay(700);
        Check(_vm.IsOnlinePage, "进入在线视频页");
        await ShotAsync("online_01_page");

        bool ytReady = await WaitUntilAsync(() => online.YtDlpOk, 25000, "检测到 yt-dlp：" + online.YtDlpText);
        if (!ytReady) { Check(false, "yt-dlp 不可用：" + online.YtDlpText); return; }

        // ---------- 解析链接 ----------
        online.UrlInput = url;
        await FireAsync(() => online.AddCommand.Execute(null));
        await Task.Delay(700);
        bool parsed = await WaitUntilAsync(() => !online.IsBusy && (online.Items.Count >= 1 || online.StatusIsError), 120000, "解析链接并加入队列");
        var first = online.Items.FirstOrDefault();
        Check(parsed && first is not null, first is not null
            ? $"解析成功：{first.PlatformLabel} · 《{first.Title}》 · {first.DurationText} · {first.FormatOptions.Count} 档清晰度"
            : "解析失败：" + online.StatusMessage);
        if (first is null) { await ShotAsync("online_02_parse_failed"); return; }

        Check(first.FormatOptions.Count >= 1, $"返回可用清晰度 {first.FormatOptions.Count} 档");
        Check(first.SelectedFormatIndex == 0 && first.FormatOptions[0].Format.IsBest, $"默认选中最佳画质：{first.FormatLabel}");
        if (first.FormatOptions.Count > 1) Note("清晰度列表：" + string.Join(" ｜ ", first.FormatOptions.Take(5).Select(f => f.Label)));
        // 可选：手动切换清晰度，验证“选清晰度”链路
        string? preferHeight = Environment.GetEnvironmentVariable("QUICKCUT_ONLINE_FORMAT_HEIGHT");
        if (int.TryParse(preferHeight, out int wantHeight) && wantHeight > 0)
        {
            var opt = first.FormatOptions.FirstOrDefault(f => f.Format.Height == wantHeight);
            if (opt is not null)
            {
                first.SelectedFormatOption = opt;
                await Task.Delay(600);
                Check(first.SelectedFormatOption?.Format.Height == wantHeight && first.FormatLabel == opt.Label,
                    $"已手动切换清晰度：{first.FormatLabel}");
            }
            else
            {
                Note($"未找到 {wantHeight}p 清晰度，仍使用默认：{first.FormatLabel}");
            }
        }
        await WaitUntilAsync(() => first.HasThumbnail, 15000, "封面加载并写入缩略图缓存", reportTimeout: false);
        await Task.Delay(300);
        await ShotAsync("online_02_parsed");

        // ---------- 可选：解析第二个链接（先不下载，用于验证自动下一个）----------
        string? secondId = null;
        if (!string.IsNullOrWhiteSpace(url2))
        {
            online.UrlInput = url2!;
            await FireAsync(() => online.AddCommand.Execute(null));
            await Task.Delay(700);
            bool parsed2 = await WaitUntilAsync(() => !online.IsBusy && (online.Items.Count >= 2 || online.StatusIsError), 120000, "解析第二个链接");
            var secondItem = online.Items.FirstOrDefault(i => i.Id != first.Id);
            secondId = secondItem?.Id;
            Check(parsed2 && secondItem is not null, secondItem is not null
                ? $"第二个链接解析成功：《{secondItem.Title}》（暂不下载）"
                : "第二个链接解析失败：" + online.StatusMessage);
            await ShotAsync("online_03_two_queued");
        }

        // ---------- 下载并合并（真实进度）----------
        await FireAsync(() => first.DownloadCommand.Execute(null));
        await Task.Delay(1200);
        Check(first.IsDownloading || first.IsCompleted, "点击下载后进入下载状态");
        await Task.Delay(1500);
        await ShotAsync("online_04_downloading");

        bool finished = await WaitDownloadAsync(first, 300000);
        Check(finished && first.IsCompleted, "下载完成：" + (first.IsCompleted
            ? $"{first.SizeText} · 文件位于下载缓存"
            : first.ErrorText ?? first.StatusText));
        if (!first.IsCompleted) { await ShotAsync("online_05_download_failed"); return; }

        // 校验缓存文件真实存在且非空
        string taskDir = Path.Combine(_vm.DataDirectory, "Cache", "Downloads", first.Id);
        string? mediaFile = Directory.Exists(taskDir) ? Directory.GetFiles(taskDir, "*", SearchOption.AllDirectories).FirstOrDefault() : null;
        Check(mediaFile is not null && new FileInfo(mediaFile).Length > 10_000, "下载缓存文件存在且非空：" + (mediaFile ?? "无"));
        Check(first.CanCut, "下载完成并通过 FFprobe 校验，可用于粗剪");
        Note("缓存用量：" + online.CacheUsageText);
        await ShotAsync("online_05_downloaded");

        // ---------- 进入统一粗剪页 ----------
        await FireAsync(() => online.StartCutCommand.Execute(null));
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && cut.CurrentVideo is not null && !cut.IsLoadingVideo, 60000, "下载完成后进入粗剪页");
        if (!entered) { Check(false, "未进入粗剪页：" + online.StatusMessage); await ShotAsync("online_06_cut_failed"); return; }
        string firstVideoId = cut.CurrentVideo!.Id;
        Check(cut.CurrentVideo.IsOnline, "粗剪加载的是在线下载的统一媒体记录：" + cut.CurrentVideo.FileName);
        Check(!string.IsNullOrWhiteSpace(cut.CurrentVideo.OnlineTaskId) && cut.CurrentVideo.OnlineTaskId == first.Id,
            "媒体任务正确关联下载任务：" + cut.CurrentVideo.OnlineTaskId);
        Check(cut.Videos.Count == 1, "粗剪队列与在线队列一致（当前 " + cut.Videos.Count + " 个）");

        bool playing = await WaitUntilAsync(() => cut.IsPlaying && cut.CurrentTimeMs > 400, 12000, "在线视频自动播放", reportTimeout: false);
        Check(playing, "在线视频可在同一播放器中播放（当前 " + cut.CurrentTimeMs + " ms）");
        await Task.Delay(300);
        await ShotAsync("online_06_cut_playing");

        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停在线视频", reportTimeout: false);

        // ---------- 使用原有快捷键打点 + 确认片段 ----------
        cut.RequestSeek(1000);
        await Task.Delay(450);
        Key(VK_I);
        await Task.Delay(220);
        Check(cut.InPointMs == 1000, $"快捷键 I 设置入点 1000ms（实际 {cut.InPointMs}）");

        cut.RequestSeek(3500);
        await Task.Delay(450);
        Key(VK_O);
        await Task.Delay(250);
        Check(cut.OutPointMs == 3500, $"快捷键 O 设置出点 3500ms（实际 {cut.OutPointMs}）");
        await ShotAsync("online_07_marked");

        Key(VK_RETURN);
        bool onlineAdded = await WaitUntilAsync(() => cut.Clips.Count == 1, 5000, "Enter 直接加入片段");
        Check(onlineAdded, "Enter 直接加入待导出列表（不弹确认窗）");
        if (onlineAdded)
        {
            Check(cut.Clips[0].FileName.EndsWith("_001.mp4", StringComparison.OrdinalIgnoreCase), "自动命名沿用原有规则：" + cut.Clips[0].FileName);
            await Task.Delay(350);
            await ShotAsync("online_08_clip_added");
        }

        // ---------- 记录决定（不立即输出），再到首页「确认处理」统一输出 ----------
        await SetDecisionAsync(false, "online_09_decision");
        Check(cut.CurrentVideo is not null && cut.CurrentVideo.ResultKind == VideoResultKind.Trimmed && !cut.CurrentVideo.IsCompleted,
            "在线视频只记录放弃决定，尚未输出文件");
        string exportDir = string.IsNullOrWhiteSpace(online.OutputDirectory) ? Path.Combine(_vm.DataDirectory, "Exports") : online.OutputDirectory;
        await ConfirmProcessAsync(exportDir, "online_10");
        string exportedFile = Path.Combine(exportDir, cut.Clips[0].Clip.FileName);
        Check(File.Exists(exportedFile) && new FileInfo(exportedFile).Length > 10_000, "确认处理后输出文件存在且非空：" + exportedFile);
        Check(_vm.Home.ExportResultMessage.Contains("处理完成"), "确认处理汇总：" + _vm.Home.ExportResultMessage.Replace("\n", " "));
    }

    // =====================================================================
    // 场景 7：设置窗口“在线视频（可选模块）”选项的保存、清除与回显
    // =====================================================================
    private async Task RunSettingsOnlineAsync()
    {
        await Task.Delay(300);
        await FireAsync(() => _ = _vm.ShowSettingsAsync());
        var win = await WaitForWindowAsync<SettingsWindow>(5000);
        Check(win is not null, "打开设置窗口");
        if (win is null) return;
        var svm = (SettingsViewModel)win.DataContext;
        string cookieFile = Path.Combine(_vm.DataDirectory, "cookies-test.txt");
        File.WriteAllText(cookieFile, "# Netscape HTTP Cookie File\n");
        string onlineOut = Path.Combine(_vm.DataDirectory, "OnlineOut");
        Directory.CreateDirectory(onlineOut);
        svm.CookieFile = cookieFile;
        svm.SelectedCookieBrowserIndex = 1;
        svm.CacheMaxSizeText = "1024";
        svm.ProxyUrl = "http://127.0.0.1:7890";
        svm.OnlineOutputDirectory = onlineOut;
        svm.YtDlpPath = @"C:\tools\yt-dlp.exe";
        await Task.Delay(200);
        var sv = FindVisualChild<ScrollViewer>(win);
        if (sv is not null) { sv.ScrollToEnd(); await Task.Delay(400); }
        await ShotAsync(win, "settings_online_section");
        win.SimulateSave();
        await WaitUntilAsync(() => !win.IsVisible, 4000, "保存在线设置后关闭窗口");
        await Task.Delay(500);
        Check(_vm.Settings.CacheMaxSizeMb == 1024, $"缓存上限已保存：{_vm.Settings.CacheMaxSizeMb} MB");
        Check(_vm.Settings.CookieBrowser == "edge" && _vm.Settings.CookieFile == cookieFile, "Cookie 授权配置已保存（浏览器 + 文件）");
        Check(_vm.Settings.ProxyUrl == "http://127.0.0.1:7890", "代理配置已保存");
        Check(_vm.Settings.OnlineOutputDirectory == onlineOut, "在线导出目录已保存");
        Check(_vm.Settings.YtDlpPath == @"C:\tools\yt-dlp.exe", "yt-dlp 路径已保存");

        await FireAsync(() => _ = _vm.ShowSettingsAsync());
        var win2 = await WaitForWindowAsync<SettingsWindow>(5000);
        Check(win2 is not null, "重新打开设置窗口");
        if (win2 is not null)
        {
            var svm2 = (SettingsViewModel)win2.DataContext;
            Check(svm2.SelectedCookieBrowserIndex == 1 && svm2.CookieFile == cookieFile && svm2.CacheMaxSizeText == "1024",
                "重新打开设置时回显已保存的在线设置");
            svm2.ClearCookieCommand.Execute(null);
            await Task.Delay(200);
            Check(string.IsNullOrEmpty(svm2.CookieFile) && svm2.SelectedCookieBrowserIndex == 0, "点击“清除已保存的 Cookie 配置”立即清空");
            var sv2 = FindVisualChild<ScrollViewer>(win2);
            if (sv2 is not null) { sv2.ScrollToEnd(); await Task.Delay(300); }
            await ShotAsync(win2, "settings_online_cleared");
            win2.SimulateSave();
            await WaitUntilAsync(() => !win2.IsVisible, 4000, "清除 Cookie 后保存");
            await Task.Delay(500);
            Check(string.IsNullOrEmpty(_vm.Settings.CookieFile) && string.IsNullOrEmpty(_vm.Settings.CookieBrowser),
                "清除后的 Cookie 配置已持久化（不再传给 yt-dlp）");
        }
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    // =====================================================================
    // 场景 8：重启后恢复在线队列与缓存（复用上一次运行的数据目录）
    // =====================================================================
    private async Task RunOnlineRecoverAsync()
    {
        var online = _vm.Online;
        var cut = _vm.Cut;
        string? ytdlp = Environment.GetEnvironmentVariable("QUICKCUT_ONLINE_YTDLP");
        if (!string.IsNullOrWhiteSpace(ytdlp)) { _vm.Settings.YtDlpPath = ytdlp.Trim(); _vm.ApplyOnlineTools(); }
        await Task.Delay(300);
        await _vm.NavigateOnlineAsync();
        await Task.Delay(900);
        bool loaded = await WaitUntilAsync(() => online.Items.Count >= 2 && !online.IsBusy, 20000, "重启后恢复在线队列");
        var items = online.Items.ToList();
        Check(loaded, $"重启后恢复待处理队列：{items.Count} 个任务");
        if (!loaded) { await ShotAsync("online_restart_failed"); return; }
        Check(items.All(i => i.IsCompleted), "已下载任务重启后仍为已完成（命中缓存，不重复下载）");
        Check(items.All(i => i.FormatOptions.Count >= 1 && i.CanCut), "重启后从持久化记录恢复清晰度与“进入粗剪”能力");
        Check(items.All(i => i.HasThumbnail), "重启后缩略图缓存仍可显示");
        Check(online.CacheUsageText.Contains("MB") && online.CacheUsageText.Contains("下载"), "重启后统计缓存用量：" + online.CacheUsageText);
        await ShotAsync("online_restart_01_queue_restored");

        await FireAsync(() => online.StartCutCommand.Execute(null));
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && cut.CurrentVideo is not null && !cut.IsLoadingVideo, 60000, "重启后直接进入粗剪");
        Check(entered, "重启后点击“开始在线粗剪”进入同一粗剪页");
        if (entered)
        {
            Check(cut.Videos.Count == 2, $"粗剪队列按在线队列顺序加载全部已下载视频（实际 {cut.Videos.Count} 个）");
            Check(cut.Videos.All(v => v.Video.IsOnline), "加载的视频均标记为在线来源");
            await Task.Delay(900);
            await ShotAsync("online_restart_02_cut_restored");
        }
    }

    private async Task<bool> WaitDownloadAsync(OnlineItemViewModel item, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        long lastNote = -5000;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (item.IsCompleted || item.IsFailed || item.IsCancelled) return true;
            if (sw.ElapsedMilliseconds - lastNote >= 3000)
            {
                lastNote = sw.ElapsedMilliseconds;
                Note($"下载中：{item.StatusText} {item.ProgressPercent:0}% {item.ProgressDetailText}");
            }
            await Task.Delay(200);
        }
        return false;
    }

    private async Task<bool> WaitAutoNextAsync(CutViewModel cut, string firstVideoId, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        long lastNote = -5000;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cut.CurrentVideo is not null && cut.CurrentVideo.Id != firstVideoId && !cut.IsLoadingVideo) return true;
            if (sw.ElapsedMilliseconds - lastNote >= 3000)
            {
                lastNote = sw.ElapsedMilliseconds;
                Note($"等待下一个在线视频：{cut.StatusMessage}");
            }
            await Task.Delay(200);
        }
        return false;
    }

    // ===== 新流程辅助：粗剪页只记录决定，输出统一在首页「确认处理」 =====
    private async Task SetDecisionAsync(bool keepOriginal, string shotName)
    {
        var cut = _vm.Cut;
        await FireAsync(() => (keepOriginal ? cut.KeepOriginalCommand : cut.DropOriginalCommand).Execute(null));
        bool ok = await WaitUntilAsync(() => cut.ShowToast && !cut.IsLoadingVideo, 6000,
            keepOriginal ? "记录保留原片段决定" : "记录放弃原片段决定");
        Check(ok, (keepOriginal ? "保留" : "放弃") + "决定已记录：" + cut.ToastText);
        Check(cut.ToastText.Contains("尚未输出文件"), "点击后不立即操作文件夹：" + cut.ToastText);
        await ShotAsync(shotName);
    }

    private async Task SelectVideoAsync(string fileName)
    {
        var cut = _vm.Cut;
        var row = cut.Videos.FirstOrDefault(r => string.Equals(r.Video.FileName, fileName, StringComparison.OrdinalIgnoreCase));
        Check(row is not null, "左侧列表找到视频：" + fileName);
        if (row is null) return;
        await FireAsync(() => cut.SelectedVideoRow = row);
        bool ok = await WaitUntilAsync(() => cut.CurrentVideo is not null &&
            string.Equals(cut.CurrentVideo.FileName, fileName, StringComparison.OrdinalIgnoreCase) && !cut.IsLoadingVideo,
            15000, "切换到 " + fileName);
        Check(ok, "手动切换到视频：" + fileName);
    }

    private async Task ConfirmProcessAsync(string outputDir, string shotPrefix)
    {
        var home = _vm.Home;
        _vm.NavigateHome();
        await WaitUntilAsync(() => !_vm.IsCutPage, 4000, "返回首页准备确认处理");
        await Task.Delay(400);
        var card = home.Tasks.FirstOrDefault(c => c.CanConfirmProcess);
        Check(card is not null, "任务卡片显示「确认处理」入口");
        if (card is null) return;
        DialogService.FolderPickerOverride = (_, _) => outputDir;
        try
        {
            await FireAsync(() => home.ConfirmProcessCommand.Execute(card));
            await ShotAsync(shotPrefix + "_01_progress");
            bool done = await WaitUntilAsync(() => !home.IsExporting && home.HasExportResult, 120000, "确认处理完成");
            Check(done, "任务统一确认处理结束：" + home.ExportResultMessage.Replace("\n", " "));
            await ShotAsync(shotPrefix + "_02_result");
        }
        finally
        {
            DialogService.FolderPickerOverride = null;
        }
    }

    // =====================================================================
    // 场景 2：完整流程
    // =====================================================================
    private async Task RunFullAsync()
    {
        var home = _vm.Home;
        var cut = _vm.Cut;
        int baselineClips = home.ClipCount; // 兼容数据库中已有的历史片段
        string mediaDir = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA") ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string outputDir = Path.Combine(_outDir, "output");
        if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);

        // ---------- 首页 ----------
        await Task.Delay(400);
        Check(home.FfmpegOk, "首页检测到可用的 FFmpeg/FFprobe：" + home.FfmpegText);
        await ShotAsync("01_home_initial");

        home.InputDirectory = mediaDir;
        home.OutputDirectory = outputDir;
        home.Recursive = false;
        await Task.Delay(250);
        await ShotAsync("02_home_ready");
        Check(!home.HasError, "首页无错误提示");

        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && cut.CurrentVideo is not null && !cut.IsLoadingVideo, 20000, "进入粗剪页并完成视频分析");
        if (!entered) { await ShotAsync("02b_enter_cut_failed"); return; }
        Check(cut.CurrentVideo!.FileName == "1_重庆旅游.mp4", "自然排序后当前视频为 1_重庆旅游.mp4（实际 " + cut.CurrentVideo!.FileName + "）");
        await WaitUntilAsync(() => cut.IsPlaying && cut.CurrentTimeMs > 500, 8000, "进入粗剪页后自动开始播放");
        await Task.Delay(450);
        Check(cut.IsPlaying, "粗剪页正在播放");
        await ShotAsync("03_cut_playing");

        // ---------- 快捷键：Space 暂停 / 恢复 ----------
        Key(VK_SPACE);
        bool paused = await WaitUntilAsync(() => !cut.IsPlaying, 3000, "按 Space 暂停");
        long tPaused = cut.CurrentTimeMs;
        await Task.Delay(450);
        Check(paused && Math.Abs(cut.CurrentTimeMs - tPaused) < 40, $"暂停后时间冻结（{tPaused} → {cut.CurrentTimeMs}）");
        await ShotAsync("04_cut_paused");

        Key(VK_SPACE);
        bool resumed = await WaitUntilAsync(() => cut.IsPlaying, 3000, "再按 Space 恢复播放（VLC 暂停后恢复）");
        long tResume = cut.CurrentTimeMs;
        await Task.Delay(900);
        Check(resumed && cut.CurrentTimeMs > tResume + 300, $"恢复播放后时间继续前进（{tResume} → {cut.CurrentTimeMs}）");
        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 3000, "再次暂停");

        // ---------- 快捷键：逐帧 ----------
        long s0 = cut.CurrentTimeMs;
        Key(VK_RIGHT);
        await WaitUntilAsync(() => cut.CurrentTimeMs != s0, 2000, "→ 下一帧", reportTimeout: false);
        long s1 = cut.CurrentTimeMs;
        Check(s1 > s0 && s1 - s0 <= 120, $"→ 下一帧（{s0} → {s1}，{s1 - s0} ms）");
        Key(VK_RIGHT);
        await Task.Delay(260);
        long s2 = cut.CurrentTimeMs;
        Check(s2 > s1 && s2 - s1 <= 120, $"→ 再下一帧（{s1} → {s2}）");
        Key(VK_LEFT);
        await Task.Delay(260);
        long s3 = cut.CurrentTimeMs;
        Check(s3 == s1, $"← 回到上一帧（{s3}，期望 {s1}）");

        // Shift+→ 快进 1 秒 / Shift+← 快退 1 秒
        long j0 = cut.CurrentTimeMs;
        await KeyChordAsync(VK_RIGHT, VK_SHIFT);
        await Task.Delay(300);
        Check(Math.Abs(cut.CurrentTimeMs - (j0 + 1000)) <= 45, $"Shift+→ 快进 1 秒（{j0} → {cut.CurrentTimeMs}）");
        await KeyChordAsync(VK_LEFT, VK_SHIFT);
        await Task.Delay(300);
        Check(Math.Abs(cut.CurrentTimeMs - j0) <= 45, $"Shift+← 快退 1 秒（回到 {cut.CurrentTimeMs}，期望约 {j0}）");

        // 从未设过 I / O：先按 O 自动把入点补到开头 0
        Key(VK_O);
        await Task.Delay(220);
        Check(cut.InPointMs == 0 && cut.OutPointMs.HasValue && cut.StatusMessage.Contains("入点自动"),
            "无入点时按 O 自动把入点补到开头：" + cut.StatusMessage);

        // Esc 在没有标记时安全
        Key(VK_ESCAPE);
        await Task.Delay(150);

        // 从未设过 I / O：先按 I 自动把出点补到结尾（总时长）
        Key(VK_I);
        await Task.Delay(220);
        Check(cut.InPointMs.HasValue && cut.OutPointMs == cut.DurationMs && cut.StatusMessage.Contains("出点自动"),
            "无出点时按 I 自动把出点补到结尾：" + cut.StatusMessage);
        Key(VK_ESCAPE);
        await Task.Delay(150);

        // ---------- 时间轴拖动逻辑（TimelineControl 调用到的 VM 接口）----------
        cut.ScrubStart();
        cut.ScrubTo(1200);
        cut.ScrubEnd(1250);
        await Task.Delay(350);
        Check(Math.Abs(cut.CurrentTimeMs - 1250) <= 1, $"时间轴点击/拖动定位到 1250 ms（实际 {cut.CurrentTimeMs}）");
        Key(VK_I);
        await Task.Delay(200);
        Check(cut.InPointMs == cut.CurrentTimeMs, $"I 设置入点（{cut.InPointMs}）");
        cut.DragOut(4000);
        await Task.Delay(120);
        Check(cut.OutPointMs == 4000, $"拖动出点握柄到 4000 ms（实际 {cut.OutPointMs}）");
        cut.DragIn(3900);
        cut.DragIn(5200);
        await Task.Delay(120);
        Check(cut.InPointMs == 3999, $"入点握柄不能越过出点（被夹到 {cut.InPointMs}，出点 {cut.OutPointMs}）");
        cut.DragEnded(3999);
        await Task.Delay(350);
        await ShotAsync("05_axis_drag_marked");
        Key(VK_ESCAPE);
        await Task.Delay(250);
        Check(cut.InPointMs is null && cut.OutPointMs is null, "Esc 取消标记（入点、出点清空）");

        // ---------- 标记片段 1 并确认（Enter → 确认窗）----------
        cut.RequestSeek(2000);
        await Task.Delay(450);
        Key(VK_I);
        await Task.Delay(220);
        Check(cut.InPointMs == 2000, $"I 入点 = 2000（实际 {cut.InPointMs}）");
        cut.RequestSeek(6000);
        await Task.Delay(450);
        // 出点早于等于入点应被拒绝（先测试把入点往后设的情况放到后面）
        Key(VK_O);
        await Task.Delay(220);
        Check(cut.OutPointMs == 6000 && cut.HasCompleteRange, $"O 出点 = 6000，区间就绪（实际 {cut.OutPointMs}）");
        await ShotAsync("06_cut_marked");

        Key(VK_RETURN);
        bool added1 = await WaitUntilAsync(() => cut.Clips.Count == 1, 5000, "Enter 直接加入待导出片段列表");
        Check(added1, "Enter 直接加入待导出片段列表（不弹确认窗）");
        if (!added1) return;
        Check(Application.Current.Windows.OfType<ClipConfirmWindow>().All(w => !w.IsVisible), "Enter 后不弹出确认窗");
        Check(cut.Clips[0].FileName == "1_重庆旅游_001.mp4", "未选标签时自动文件名 = " + cut.Clips[0].FileName);
        Check(cut.InPointMs is null && cut.OutPointMs is null, "加入后入出点清空");
        Check(cut.Clips[0].Status == ClipExportStatus.NotExported, "加入后只是待导出状态，尚未导出文件");
        await WaitUntilAsync(() => cut.Clips[0].HasThumbnail, 8000, "片段缩略图生成", reportTimeout: false);

        // 点击片段卡片 → 打开编辑窗修改标签与文件名
        await FireAsync(() => cut.EditClipCommand.Execute(cut.Clips[0]));
        var dlg = await WaitForWindowAsync<ClipConfirmWindow>(4000);
        Check(dlg is not null, "点击片段卡片打开编辑窗口");
        if (dlg is null) return;
        var cvm = (ClipConfirmViewModel)dlg.DataContext;
        await Task.Delay(500);
        Check(cvm.IsEditMode && cvm.ClipNumberText == "#001", $"编辑窗模式：{cvm.WindowTitle} {cvm.ClipNumberText}");
        Check(cvm.StartText == "00:00:02.000" && cvm.EndText == "00:00:06.000" && cvm.DurationText.Contains("4.000"),
            $"编辑窗时间信息：{cvm.StartText} – {cvm.EndText}，时长 {cvm.DurationText}");
        Check(cvm.FileName == "1_重庆旅游_001.mp4", "编辑窗初始自动文件名 = " + cvm.FileName);
        Check(cvm.KeyframeNote.Contains("关键帧"), "编辑窗展示关键帧说明");
        Check(!cvm.HasOverlapWarning, "第一个片段没有重叠提示");
        await ShotAsync(dlg, "07_confirm_dialog");

        var chipScenery = cvm.VisibleTags.FirstOrDefault(c => c.Name == "风景");
        var chipNight = cvm.VisibleTags.FirstOrDefault(c => c.Name == "夜景");
        Check(chipScenery is not null && chipNight is not null, "标签选择区包含默认标签 风景 / 夜景");
        if (chipScenery is not null) chipScenery.IsSelected = true;
        if (chipNight is not null) chipNight.IsSelected = true;
        await Task.Delay(200);
        Check(cvm.FileName == "1_重庆旅游_风景_夜景_001.mp4", "多选标签后自动文件名 = " + cvm.FileName);
        cvm.TagSearch = "美";
        await Task.Delay(250);
        Check(cvm.VisibleTags.Count == 1 && cvm.VisibleTags[0].Name == "美食", $"标签搜索“美”过滤到 {cvm.VisibleTags.Count} 个：{(cvm.VisibleTags.Count > 0 ? cvm.VisibleTags[0].Name : "无")}");
        await ShotAsync(dlg, "08_confirm_dialog_tags");
        cvm.TagSearch = "";
        await Task.Delay(200);

        dlg.SimulateConfirm();
        await WaitUntilAsync(() => Application.Current.Windows.OfType<ClipConfirmWindow>().All(w => !w.IsVisible), 4000, "编辑窗关闭");
        await Task.Delay(400);
        Check(cut.Clips.Count == 1 && cut.Clips[0].FileName == "1_重庆旅游_风景_夜景_001.mp4", "编辑保存后片段 #001 文件名：" + (cut.Clips.Count > 0 ? cut.Clips[0].FileName : "无"));
        Check(cut.Clips.Count == 1 && cut.Clips[0].Tags.Count == 2, "编辑保存后片段 #001 标签数 = " + (cut.Clips.Count > 0 ? cut.Clips[0].Tags.Count : 0));
        await Task.Delay(500);
        await ShotAsync("09_cut_clip_added");

        // ---------- 片段 2：与 #001 重叠 + 上次标签自动沿用 ----------
        Key(VK_RETURN); // 没有完整标记时按 Enter 不应加入片段
        await Task.Delay(350);
        Check(cut.Clips.Count == 1, "未标记完整区间时 Enter 不新增片段");
        Check(Application.Current.Windows.OfType<ClipConfirmWindow>().All(w => !w.IsVisible), "未标记完整区间时 Enter 不打开任何窗口");
        Check(cut.StatusMessage.Contains("入点"), "Enter 未标记时提示：" + cut.StatusMessage);

        cut.RequestSeek(5000);
        await Task.Delay(450);
        Key(VK_I);
        await Task.Delay(220);
        cut.RequestSeek(8000);
        await Task.Delay(450);
        Key(VK_O);
        await Task.Delay(220);
        Key(VK_RETURN);
        bool added2 = await WaitUntilAsync(() => cut.Clips.Count == 2, 5000, "片段 002 直接加入列表");
        Check(added2, "再次 Enter 直接加入片段 002");
        if (added2)
        {
            Check(cut.Clips[1].Number == 2, "片段编号按加入顺序递增（002）");
            Check(cut.Clips[1].FileName == "1_重庆旅游_风景_夜景_002.mp4", "自动沿用上次标签（风景、夜景），片段 002 自动文件名 = " + cut.Clips[1].FileName);
            await Task.Delay(300);
            await FireAsync(() => cut.EditClipCommand.Execute(cut.Clips[1]));
            var dlg2 = await WaitForWindowAsync<ClipConfirmWindow>(4000);
            Check(dlg2 is not null, "点击片段 002 打开编辑窗");
            if (dlg2 is not null)
            {
                var cvm2 = (ClipConfirmViewModel)dlg2.DataContext;
                await Task.Delay(450);
                Check(cvm2.OverlapWarning.Contains("#001"), "重叠提示（允许创建）：" + cvm2.OverlapWarning);
                bool remembered = cvm2.VisibleTags.Where(c => c.IsSelected).Select(c => c.Name).OrderBy(n => n).SequenceEqual(new[] { "夜景", "风景" }.OrderBy(n => n));
                Check(remembered, "片段 002 编辑窗回显上次选择的标签（风景、夜景）");
                await ShotAsync(dlg2, "10_confirm_overlap");
                dlg2.SimulateCancel();
                await WaitUntilAsync(() => Application.Current.Windows.OfType<ClipConfirmWindow>().All(w => !w.IsVisible), 4000, "关闭编辑窗");
                await Task.Delay(300);
            }
        }

        // ---------- 删除片段：编号不重排、不重排后续编号 ----------
        var card2 = cut.Clips.FirstOrDefault(c => c.Number == 2);
        if (card2 is not null)
        {
            await FireAsync(() => cut.DeleteClipCommand.Execute(card2));
            var msg = await WaitForWindowAsync<MessageWindow>(4000);
            Check(msg is not null, "删除片段弹出确认对话框");
            if (msg is not null)
            {
                await Task.Delay(250);
                await ShotAsync(msg, "11_delete_confirm");
                msg.SimulateCancel();
                await Task.Delay(350);
                Check(cut.Clips.Count == 2, "取消删除后片段数量不变");
            }
            await FireAsync(() => cut.DeleteClipCommand.Execute(card2));
            var msg2 = await WaitForWindowAsync<MessageWindow>(4000);
            if (msg2 is not null)
            {
                msg2.SimulateOk();
                await WaitUntilAsync(() => cut.Clips.Count == 1, 4000, "确认删除后片段移除");
                Check(cut.Clips.Count == 1 && cut.Clips[0].Number == 1, "删除 #002 后 #001 保持不变");
            }
        }

        // ---------- 片段 3：删除后新片段编号继续递增为 003 ----------
        cut.RequestSeek(9000);
        await Task.Delay(450);
        Key(VK_I);
        await Task.Delay(220);
        cut.RequestSeek(11000);
        await Task.Delay(450);
        Key(VK_O);
        await Task.Delay(220);
        Key(VK_RETURN);
        bool addedClip3 = await WaitUntilAsync(() => cut.Clips.Count == 2, 5000, "片段 003 直接加入列表");
        if (addedClip3)
        {
            Check(cut.Clips.Any(c => c.Number == 3) && cut.Clips.All(c => c.Number != 2), "删除后编号不重排，新片段为 #003（列表：" + string.Join(",", cut.Clips.Select(c => c.Number)) + "）");
        }
        await Task.Delay(600);
        await ShotAsync("12_cut_before_export");

        // ---------- 视频 1：点「放弃」只记录决定，不操作文件夹 ----------
        await SetDecisionAsync(false, "13_decision_drop_no_io");
        Check(cut.Videos[0].Video.ResultKind == VideoResultKind.Trimmed && cut.Videos[0].Video.IsTrimFinished && !cut.Videos[0].Video.IsCompleted,
            "视频 1 已粗剪（放弃原片段），等待确认处理");
        Check(!Directory.Exists(outputDir), "点击放弃后不创建输出文件夹、不生成任何文件");
        await SelectVideoAsync("2_葛仙村.mp4");
        bool advanced = cut.CurrentVideo is not null && cut.CurrentVideo.FileName == "2_葛仙村.mp4";
        if (!advanced) return;
        await WaitUntilAsync(() => cut.IsPlaying && cut.CurrentTimeMs > 300, 8000, "下一个视频自动播放");
        await Task.Delay(300);
        await ShotAsync("15_next_video_autoplay");

        // ---------- 视频 2：HEVC + 文件名冲突自动追加后缀、不覆盖 ----------
        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停视频 2");
        cut.RequestSeek(1000);
        await Task.Delay(500);
        Key(VK_I);
        await Task.Delay(220);
        cut.RequestSeek(4000);
        await Task.Delay(500);
        Key(VK_O);
        await Task.Delay(220);
        Key(VK_RETURN);
        bool added4 = await WaitUntilAsync(() => cut.Clips.Count == 1, 5000, "视频 2 片段直接加入列表");
        if (added4)
        {
            Check(cut.Clips[0].FileName == "2_葛仙村_风景_夜景_001.mp4", "视频 2 片段默认沿用上次标签：" + cut.Clips[0].FileName);
            await Task.Delay(300);
            await FireAsync(() => cut.EditClipCommand.Execute(cut.Clips[0]));
            var dlg4 = await WaitForWindowAsync<ClipConfirmWindow>(4000);
            if (dlg4 is not null)
            {
                var cvm4 = (ClipConfirmViewModel)dlg4.DataContext;
                await Task.Delay(400);
                // 只保留“风景”：先清空再勾选
                foreach (var c in cvm4.VisibleTags) c.IsSelected = c.Name == "风景";
                await Task.Delay(200);
                Check(cvm4.FileName == "2_葛仙村_风景_001.mp4", "视频 2 片段编辑后自动文件名 = " + cvm4.FileName);
                if (cvm4.HasKeyframeNote) Note("视频 2 关键帧说明：" + cvm4.KeyframeNote.Replace("\n", " "));
                await ShotAsync(dlg4, "16_hevc_confirm");
                dlg4.SimulateConfirm();
                await WaitUntilAsync(() => Application.Current.Windows.OfType<ClipConfirmWindow>().All(w => !w.IsVisible), 4000, "视频 2 编辑窗关闭");
                await Task.Delay(350);
                Check(cut.Clips.Count == 1 && cut.Clips[0].FileName == "2_葛仙村_风景_001.mp4", "视频 2 片段保存修改：" + (cut.Clips.Count > 0 ? cut.Clips[0].FileName : "无"));
            }
        }
        // 保留 / 放弃可以重复点、随意切换，每次都不碰文件夹
        await SetDecisionAsync(true, "17_decision_keep");
        Check(cut.Videos[1].Video.ResultKind == VideoResultKind.FullSaved, "切到「保留原片段」");
        await SetDecisionAsync(false, "17_decision_drop_again");
        Check(cut.Videos[1].Video.ResultKind == VideoResultKind.Trimmed, "再切回「放弃原片段」（可重复切换）");
        Check(!Directory.Exists(outputDir), "反复切换决定过程中依然没有输出文件夹");
        await SelectVideoAsync("3_山城步道.mov");

        // ---------- 视频 3（MOV）：导出失败 → 结果面板 → 修复后重新导出成功 ----------
        await WaitUntilAsync(() => cut.IsPlaying && cut.CurrentTimeMs > 300, 8000, "视频 3 自动播放");
        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停视频 3");
        bool added3 = await AddClipAsync(1000, 3000, cvm =>
        {
            foreach (var c in cvm.VisibleTags) c.IsSelected = c.Name == "风景";
        }, "18_mov_confirm");
        Check(added3 && cut.Clips.Count == 1 && cut.Clips[0].FileName == "3_山城步道_风景_001.mov", "MOV 片段加入：" + (cut.Clips.Count > 0 ? cut.Clips[0].FileName : "无"));

        await SetDecisionAsync(false, "19_decision_mov");
        await SelectVideoAsync("4_无音轨.mp4");

        // ---------- 视频 4（无音轨）：无筛选片段点「放弃」→ 记录决定，原视频留原位 ----------
        await Task.Delay(500);
        await SetDecisionAsync(false, "21_drop_no_clips_toast");
        Check(cut.Videos[3].Video.ResultKind == VideoResultKind.Trimmed && cut.Videos[3].Video.IsTrimFinished,
            "无筛选片段点放弃 → 已粗剪（trimmed 决定）");
        Check(File.Exists(Path.Combine(mediaDir, "4_无音轨.mp4")), "原视频仍留在原文件夹原位");
        await SelectVideoAsync("5_变帧率.mp4");

        // ---------- 视频 5（VFR 变帧率）：逐帧 + 导出后全部完成 ----------
        await WaitUntilAsync(() => cut.IsPlaying && cut.CurrentTimeMs > 300, 8000, "视频 5 自动播放");
        Check(cut.IsVfr, "识别出 5_变帧率.mp4 为 VFR（变帧率）");
        await ShotAsync("22_vfr_playing");
        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停 VFR 视频");
        long v0 = cut.CurrentTimeMs;
        Key(VK_RIGHT);
        await Task.Delay(320);
        long v1 = cut.CurrentTimeMs;
        Key(VK_RIGHT);
        await Task.Delay(320);
        long v2 = cut.CurrentTimeMs;
        Check(v1 > v0 && v2 > v1 && (v1 - v0) <= 200 && (v2 - v1) <= 200, $"VFR 逐帧按真实帧时间戳前进（{v0} → {v1} → {v2}）");
        Check(cut.StatusMessage.Contains("变帧率"), "VFR 逐帧状态提示：" + cut.StatusMessage);
        await ShotAsync("23_vfr_frame_step");

        bool added5 = await AddClipAsync(1000, 3000, cvm =>
        {
            foreach (var c in cvm.VisibleTags) c.IsSelected = c.Name == "风景";
        });
        Check(added5 && cut.Clips.Count == 1, "VFR 视频片段加入：" + (cut.Clips.Count > 0 ? cut.Clips[0].FileName : "无"));
        await SetDecisionAsync(false, "24_vfr_decision");
        await SelectVideoAsync("10_夜景素材.mkv");
        Check(cut.CurrentVideo is not null && cut.CurrentVideo.FileName == "10_夜景素材.mkv",
            "自然排序 10_夜景素材.mkv 排在 5_变帧率.mp4 之后");
        await WaitUntilAsync(() => cut.IsPlaying && cut.CurrentTimeMs > 300, 8000, "视频 6 自动播放");
        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停视频 6");
        bool added6 = await AddClipAsync(1000, 3000, cvm =>
        {
            foreach (var c in cvm.VisibleTags) c.IsSelected = c.Name == "夜景";
        }, "24b_mkv_confirm");
        Check(added6 && cut.Clips.Count == 1 && cut.Clips[0].FileName == "10_夜景素材_夜景_001.mkv", "MKV 片段加入（扩展名沿用原视频）：" + (cut.Clips.Count > 0 ? cut.Clips[0].FileName : "无"));
        await SetDecisionAsync(false, "24_all_decisions_done");
        Check(cut.Videos.Count == 6 && cut.Videos.All(v => v.Video.IsTrimFinished), "6 个视频全部已粗剪（做出保留/放弃决定）");
        Check(!Directory.Exists(outputDir), "粗剪全过程不创建输出文件夹，全部输出留到确认处理");

        // ---------- 返回首页：点「确认处理」选择输出文件夹，一次性输出 ----------
        await ConfirmProcessAsync(outputDir, "24_confirm_process");
        string outFile1 = Path.Combine(outputDir, "1_重庆旅游_风景_夜景_001.mp4");
        string outFile3 = Path.Combine(outputDir, "1_重庆旅游_风景_夜景_003.mp4");
        string outFileMov = Path.Combine(outputDir, "3_山城步道_风景_001.mov");
        string outFileVfr = Path.Combine(outputDir, "5_变帧率_风景_001.mp4");
        string outFileMkv = Path.Combine(outputDir, "10_夜景素材_夜景_001.mkv");
        foreach (var f in new[] { outFile1, outFile3, outFileMov, outFileVfr, outFileMkv })
            Check(File.Exists(f) && new FileInfo(f).Length > 10_000, "统一输出文件存在且非空：" + Path.GetFileName(f));
        Check(Directory.GetFiles(outputDir, "*.quickcut-tmp-*").Length == 0, "没有残留临时文件");
        Check(File.Exists(Path.Combine(mediaDir, "1_重庆旅游.mp4")) && File.Exists(Path.Combine(mediaDir, "10_夜景素材.mkv")),
            "所有原视频仍留在原文件夹");
        await Task.Delay(700);
        Check(home.ClipCount == baselineClips + 6, $"本次新增已确认片段 = {home.ClipCount - baselineClips}（总数 {home.ClipCount}，基线 {baselineClips}，期望新增 6）");
        await ShotAsync("25_home_completed");

        // ---------- 设置：主题切换 Midnight + 恢复 Dark ----------
        await FireAsync(() => _ = _vm.ShowSettingsAsync());
        var settingsWin = await WaitForWindowAsync<SettingsWindow>(5000);
        Check(settingsWin is not null, "打开设置窗口");
        if (settingsWin is not null)
        {
            var svm = (SettingsViewModel)settingsWin.DataContext;
            Check(svm.DetectMessage.Contains("FFmpeg"), "设置窗口展示 FFmpeg 状态：" + svm.DetectMessage.Replace("\n", " "));
            await ShotAsync(settingsWin, "26_settings_dialog");
            int idxMidnight = svm.ThemeOptions.ToList().FindIndex(t => t.Id == ThemeNames.Midnight);
            svm.SelectedThemeIndex = idxMidnight;
            await Task.Delay(150);
            settingsWin.SimulateSave();
            await WaitUntilAsync(() => !settingsWin.IsVisible, 4000, "保存设置后关闭窗口");
            await WaitUntilAsync(() => ThemeManager.Current == ThemeNames.Midnight, 3000, "主题切换为纯黑（OLED）");
            await Task.Delay(500);
            Check(ThemeManager.Current == ThemeNames.Midnight && _vm.Settings.Theme == ThemeNames.Midnight, "主题已保存并应用为 Midnight");
            await ShotAsync("27_home_midnight");
        }
        await FireAsync(() => _ = _vm.ShowSettingsAsync());
        var settingsWin2 = await WaitForWindowAsync<SettingsWindow>(5000);
        if (settingsWin2 is not null)
        {
            var svm2 = (SettingsViewModel)settingsWin2.DataContext;
            svm2.SelectedThemeIndex = svm2.ThemeOptions.ToList().FindIndex(t => t.Id == ThemeNames.Dark);
            await Task.Delay(150);
            settingsWin2.SimulateSave();
            await WaitUntilAsync(() => ThemeManager.Current == ThemeNames.Dark, 3000, "主题恢复为深色");
            await Task.Delay(300);
            Check(_vm.Settings.Theme == ThemeNames.Dark, "主题恢复为 Dark");
        }

        // ---------- 标签管理：改名、新增、删除、预设 ----------
        await FireAsync(() => _ = _vm.ShowTagManagerAsync());
        var tagWin = await WaitForWindowAsync<TagManagerWindow>(5000);
        Check(tagWin is not null, "打开标签管理窗口");
        if (tagWin is not null)
        {
            var tvm = (TagManagerViewModel)tagWin.DataContext;
            await Task.Delay(300);
            Check(tvm.Tags.Count == 11, $"默认 11 个标签（实际 {tvm.Tags.Count}）");
            // 改名
            tvm.SelectedTag = tvm.Tags.FirstOrDefault(t => t.Name == "风景");
            await Task.Delay(120);
            tvm.EditName = "风景测试";
            tvm.SaveEditCommand.Execute(null);
            await WaitUntilAsync(() => tvm.Tags.Any(t => t.Name == "风景测试"), 4000, "标签改名生效");
            Check(tvm.Tags.Any(t => t.Name == "风景测试"), "标签改名成功：风景 → 风景测试");
            // 改回
            tvm.SelectedTag = tvm.Tags.FirstOrDefault(t => t.Name == "风景测试");
            await Task.Delay(120);
            tvm.EditName = "风景";
            tvm.SaveEditCommand.Execute(null);
            await WaitUntilAsync(() => tvm.Tags.Any(t => t.Name == "风景") && !tvm.Tags.Any(t => t.Name == "风景测试"), 4000, "标签名改回");
            // 新增
            tvm.NewTagName = "测试标签";
            tvm.NewTagColor = tvm.Palette[3];
            tvm.AddTagCommand.Execute(null);
            await WaitUntilAsync(() => tvm.Tags.Any(t => t.Name == "测试标签"), 4000, "新增标签生效");
            Check(tvm.Tags.Count == 12 && tvm.Tags.Any(t => t.Name == "测试标签" && t.ColorHex == tvm.Palette[3].Hex), "新增自定义标签（带所选颜色）");
            // 预设
            tvm.NewPresetCommand.Execute(null);
            tvm.PresetName = "常用组合";
            foreach (var c in tvm.PresetChips) c.IsSelected = c.Name is "Aload" or "风景";
            await Task.Delay(150);
            Check(tvm.PresetChipSummary.Contains("2 个标签"), "预设标签组合摘要：" + tvm.PresetChipSummary);
            tvm.SavePresetCommand.Execute(null);
            await WaitUntilAsync(() => tvm.Presets.Any(p => p.Name == "常用组合"), 4000, "保存预设生效");
            Check(tvm.Presets.Any(p => p.Name == "常用组合"), "保存标签预设「常用组合」");
            await ShotAsync(tagWin, "28_tag_manager");
            // 删除新增的标签 → 确认框
            tvm.SelectedTag = tvm.Tags.FirstOrDefault(t => t.Name == "测试标签");
            await Task.Delay(120);
            await FireAsync(() => tvm.DeleteTagCommand.Execute(null));
            var delDlg = await WaitForWindowAsync<MessageWindow>(4000);
            Check(delDlg is not null, "删除标签弹出确认框");
            if (delDlg is not null)
            {
                delDlg.SimulateOk();
                await WaitUntilAsync(() => !tvm.Tags.Any(t => t.Name == "测试标签"), 4000, "删除标签生效");
                Check(tvm.Tags.Count == 11, "删除自定义标签后恢复 11 个默认标签");
            }
            // 删除预设
            tvm.SelectedPreset = tvm.Presets.FirstOrDefault(p => p.Name == "常用组合");
            await Task.Delay(150);
            await FireAsync(() => tvm.DeletePresetCommand.Execute(null));
            var delDlg2 = await WaitForWindowAsync<MessageWindow>(4000);
            if (delDlg2 is not null)
            {
                delDlg2.SimulateCancel();
                await Task.Delay(300);
                Check(tvm.Presets.Any(p => p.Name == "常用组合"), "取消删除预设后预设仍在");
                await FireAsync(() => tvm.DeletePresetCommand.Execute(null));
                var delDlg3 = await WaitForWindowAsync<MessageWindow>(4000);
                if (delDlg3 is not null)
                {
                    delDlg3.SimulateOk();
                    await WaitUntilAsync(() => !tvm.Presets.Any(p => p.Name == "常用组合"), 4000, "删除预设生效");
                    Check(!tvm.Presets.Any(p => p.Name == "常用组合"), "删除标签预设成功");
                }
            }
            tagWin.SimulateClose();
            await WaitUntilAsync(() => !tagWin.IsVisible, 4000, "关闭标签管理窗口");
        }
    }

    /// <summary>Enter 直接加入片段，再点击片段卡片打开编辑窗设置标签后保存（v1.3.4 新流程）。</summary>
    private async Task<bool> AddClipAsync(long inMs, long outMs, Action<ClipConfirmViewModel> beforeConfirm, string? shotName = null)
    {
        var cut = _vm.Cut;
        int before = cut.Clips.Count;
        cut.RequestSeek(inMs);
        await Task.Delay(500);
        Key(VK_I);
        await Task.Delay(240);
        cut.RequestSeek(outMs);
        await Task.Delay(500);
        Key(VK_O);
        await Task.Delay(240);
        if (cut.InPointMs != inMs || cut.OutPointMs != outMs)
        {
            Check(false, $"标记失败：入点 {cut.InPointMs}（期望 {inMs}）出点 {cut.OutPointMs}（期望 {outMs}）");
            return false;
        }
        Key(VK_RETURN);
        bool added = await WaitUntilAsync(() => cut.Clips.Count == before + 1, 4000, "Enter 直接加入片段");
        if (!added)
        {
            Check(false, "Enter 未直接加入片段");
            return false;
        }
        await Task.Delay(300);
        var card = cut.Clips[^1];
        await FireAsync(() => cut.EditClipCommand.Execute(card));
        var dlg = await WaitForWindowAsync<ClipConfirmWindow>(4000);
        if (dlg is null)
        {
            Check(false, "点击片段卡片未打开编辑窗口");
            return false;
        }
        var cvm = (ClipConfirmViewModel)dlg.DataContext;
        await Task.Delay(400);
        beforeConfirm(cvm);
        await Task.Delay(220);
        if (shotName is not null) await ShotAsync(dlg, shotName);
        dlg.SimulateConfirm();
        await WaitUntilAsync(() => !dlg.IsVisible, 3000, "编辑窗口关闭", reportTimeout: false);
        await Task.Delay(350);
        return cut.Clips.Count == before + 1;
    }

    // =====================================================================
    // 场景 2：意外退出前的准备（写入进度后强制结束进程）
    // =====================================================================
    private async Task RunCrashPart1Async()
    {
        var home = _vm.Home;
        var cut = _vm.Cut;
        string mediaDir = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA") ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string outputDir = Path.Combine(_outDir, "output");
        home.InputDirectory = mediaDir;
        home.OutputDirectory = outputDir;
        home.Recursive = false;
        await Task.Delay(250);
        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && cut.CurrentVideo is not null && !cut.IsLoadingVideo, 20000, "进入粗剪页");
        if (!entered) return;
        await WaitUntilAsync(() => cut.IsPlaying && cut.CurrentTimeMs > 500, 8000, "自动播放");
        Check(cut.CurrentVideo!.FileName == "1_重庆旅游.mp4", "当前视频 = 1_重庆旅游.mp4");

        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停");
        cut.RequestSeek(3000);
        await Task.Delay(500);
        Key(VK_I);
        await Task.Delay(240);
        cut.RequestSeek(7000);
        await Task.Delay(500);
        Key(VK_O);
        await Task.Delay(240);
        Key(VK_RETURN);
        bool crashAdded = await WaitUntilAsync(() => cut.Clips.Count == 1, 4000, "Enter 直接加入片段 001");
        Check(crashAdded, "Enter 直接加入片段 001（不弹确认窗）");
        if (!crashAdded) return;
        await Task.Delay(300);
        Check(cut.Clips.Count == 1 && cut.Clips[0].FileName == "1_重庆旅游_001.mp4", "片段 001 已落库：" + (cut.Clips.Count > 0 ? cut.Clips[0].FileName : "无"));
        await Task.Delay(1200);
        await ShotAsync("crash_01_before_kill");

        // 继续播放，设置一个新的入点（未完成出点），等自动保存把播放位置写库后“崩溃”
        cut.RequestSeek(8000);
        await Task.Delay(350);
        Key(VK_SPACE);
        await WaitUntilAsync(() => cut.IsPlaying, 3000, "恢复播放");
        await Task.Delay(700);
        Key(VK_I);
        await Task.Delay(300);
        long inPoint = cut.InPointMs ?? -1;
        Check(inPoint >= 8000, $"崩溃前入点 = {inPoint}");
        await Task.Delay(2600); // 等待自动保存（每 2 秒）写入播放位置
        long posAtKill = cut.CurrentTimeMs;
        File.WriteAllText(Path.Combine(_outDir, "crash_state.json"), JsonSerializer.Serialize(new { inPoint, posAtKill, fileName = cut.CurrentVideo!.FileName }));
        Note($"模拟强制结束进程：position={posAtKill}, inPoint={inPoint}");
        File.WriteAllLines(Path.Combine(_outDir, "result_crash_part1.txt"), _lines, Encoding.UTF8);
        Serilog.Log.CloseAndFlush();
        Environment.Exit(0); // 不走正常关闭流程：不保存进度、不停止轮询，模拟断电/结束进程
        await Task.CompletedTask;
    }

    // =====================================================================
    // 场景 4：导出中途取消 → 结果面板 → 重试剩余片段（长视频多片段）
    // =====================================================================
    private async Task RunCancelAsync()
    {
        var home = _vm.Home;
        var cut = _vm.Cut;
        string mediaDir = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA") ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string outputDir = Path.Combine(_outDir, "output");
        if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
        home.InputDirectory = mediaDir;
        home.OutputDirectory = outputDir;
        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && cut.CurrentVideo is not null && !cut.IsLoadingVideo && cut.DurationMs > 0, 25000, "进入粗剪页并完成长视频分析");
        if (!entered) return;
        Check(cut.DurationMs >= 119000, $"长视频（120 秒）时长解析正确：{cut.DurationMs} ms");
        await WaitUntilAsync(() => cut.IsPlaying, 8000, "自动播放", reportTimeout: false);
        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停", reportTimeout: false);
        await Task.Delay(200);

        (long InMs, long OutMs)[] ranges = { (0, 20000), (20000, 40000), (40000, 60000), (60000, 80000) };
        for (int i = 0; i < ranges.Length; i++)
        {
            bool ok = await AddClipAsync(ranges[i].InMs, ranges[i].OutMs, cvm =>
            {
                foreach (var c in cvm.VisibleTags) c.IsSelected = c.Name == "风景";
            }, i == 0 ? "cancel_01_clip_confirm" : null);
            if (!ok) return;
        }
        Check(cut.Clips.Count == 4, $"长视频上确认 4 个片段：{cut.Clips.Count}");

        await SetDecisionAsync(false, "cancel_02_decision");
        Check(cut.Clips.Count == 4 && cut.Videos[0].Video.IsTrimFinished && !cut.Videos[0].Video.IsCompleted,
            "4 个片段已标记，视频只记录决定、尚未输出");
        Check(!Directory.Exists(outputDir), "点决定后不创建输出文件夹");

        // ---------- 首页「确认处理」：先制造输出目录不可用，验证失败保持未完成；修复后重试成功 ----------
        File.WriteAllText(outputDir, "blocker");
        await ConfirmProcessAsync(outputDir, "cancel_03_confirm_fail");
        Check(home.ExportResultMessage.Contains("无法创建输出文件夹") || home.ExportResultMessage.Contains("失败"),
            "输出路径被同名文件占用 → 确认处理提示失败：" + home.ExportResultMessage.Replace("\n", " "));
        Check(!Directory.Exists(outputDir), "失败时没有生成伪成功文件或目录");

        File.Delete(outputDir);
        // 第一次 ConfirmProcessAsync 辅助结束后已清空文件夹选择注入，这里重试前重新注入；
        // 并等上一次「确认处理」命令完全结束（命令执行器在异步方法返回后才复位）再重试
        DialogService.FolderPickerOverride = (_, _) => outputDir;
        try
        {
            var retryCard = home.Tasks.FirstOrDefault(c => c.CanConfirmProcess);
            await WaitUntilAsync(() => retryCard is not null && home.ConfirmProcessCommand.CanExecute(retryCard), 4000, "确认处理命令恢复可用", reportTimeout: false);
            await FireAsync(() => home.ConfirmProcessCommand.Execute(retryCard));
            bool retried = await WaitUntilAsync(() => !home.IsExporting && home.HasExportResult, 120000, "修复输出路径后重新确认处理");
            Check(retried && home.ExportResultMessage.Contains("处理完成"), "重试后输出全部成功：" + home.ExportResultMessage.Replace("\n", " "));
        }
        finally
        {
            DialogService.FolderPickerOverride = null;
        }
        Check(Directory.GetFiles(outputDir, "*.quickcut-tmp-*").Length == 0, "完成后不残留任何临时文件");
        foreach (var c in cut.Clips)
        {
            string path = Path.Combine(outputDir, c.FileName);
            Check(File.Exists(path) && new FileInfo(path).Length > 1000, "输出文件完整存在：" + c.FileName);
        }
        await ShotAsync("cancel_04_retry_done");
    }

    // =====================================================================
    // 场景 3：重新启动后恢复未完成项目
    // =====================================================================
    private async Task RunCrashVerifyAsync()
    {
        var home = _vm.Home;
        var cut = _vm.Cut;
        var statePath = Path.Combine(_outDir, "crash_state.json");
        Check(File.Exists(statePath), "找到崩溃前状态文件");
        long inPoint = -1, posAtKill = -1;
        if (File.Exists(statePath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
            inPoint = doc.RootElement.GetProperty("inPoint").GetInt64();
            posAtKill = doc.RootElement.GetProperty("posAtKill").GetInt64();
        }

        await Task.Delay(300);
        Check(home.PendingCount == 6 && home.ProcessedCount == 0, $"重启后首页统计：待处理 {home.PendingCount} / 已处理 {home.ProcessedCount}");
        Check(home.ClipCount == 1, $"重启后首页已确认片段数 = {home.ClipCount}");
        Check(home.InputDirectory.Length > 0 && home.OutputDirectory.Length > 0, "重启后恢复上次的输入/输出文件夹");
        await ShotAsync("rec_01_home_after_restart");

        await _vm.StartCutAsync();
        // 等待分析完成（DurationMs>0）：加载期间会先清空标记再恢复上次的入点/出点，过早断言会读到清空瞬间的 0
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && cut.CurrentVideo is not null && !cut.IsLoadingVideo && cut.DurationMs > 0, 20000, "重启后进入粗剪页");
        if (!entered) return;
        Check(cut.CurrentVideo!.FileName == "1_重庆旅游.mp4", "恢复上次处理的视频：" + cut.CurrentVideo!.FileName);
        Check(cut.Clips.Count == 1 && cut.Clips[0].Number == 1 && cut.Clips[0].FileName == "1_重庆旅游_001.mp4", "恢复已确认片段 #001：" + (cut.Clips.Count > 0 ? cut.Clips[0].FileName : "无"));
        Check(cut.Clips.Count == 1 && cut.Clips[0].Status == ClipExportStatus.NotExported, "未导出的片段保持待导出状态");
        Check(cut.InPointMs == inPoint, $"恢复崩溃前未完成的入点：{cut.InPointMs}（期望 {inPoint}）");
        // v1.4.0 起先按 I 会自动把出点补到视频结尾，所以恢复后出点应等于时长（随入点一起恢复）
        Check(cut.OutPointMs == cut.DurationMs, $"先按 I 时自动补齐的出点（视频结尾）随入点一起恢复：{cut.OutPointMs}（期望 {cut.DurationMs}）");
        Check(cut.CurrentTimeMs >= 8000 && cut.CurrentTimeMs <= posAtKill + 300, $"播放位置恢复到上次自动保存处：{cut.CurrentTimeMs}（崩溃时 {posAtKill}）");
        await WaitUntilAsync(() => cut.IsPlaying, 6000, "恢复后继续播放");
        await Task.Delay(400);
        await ShotAsync("rec_02_cut_restored");
        // 确认恢复后确实在前进（而不是卡在起点）：等待 1 秒后时间应明显大于恢复起点
        long pos0 = cut.CurrentTimeMs;
        await Task.Delay(1000);
        Check(cut.CurrentTimeMs > pos0 + 400 || cut.CurrentTimeMs >= cut.DurationMs - 50, $"恢复后播放继续前进：{pos0} → {cut.CurrentTimeMs}");
        await cut.DeactivateAsync();
        Check(!cut.IsPlaying, "停用粗剪页后播放已停止");
    }

    // =====================================================================
    // 场景 9：v1.3 信息架构交互回归（抽屉不闪现、悬停下拉菜单、弹窗按钮可见）
    // =====================================================================
    private static T? FindVisualByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T fe && fe.Name == name) return fe;
            var nested = FindVisualByName<T>(child, name);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static List<Button> CollectButtons(DependencyObject root)
    {
        var list = new List<Button>();
        void Walk(DependencyObject d)
        {
            int count = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(d, i);
                if (child is Button b) list.Add(b);
                Walk(child);
            }
        }
        Walk(root);
        return list;
    }

    private async Task RunUiV13Async()
    {
        Check(ReferenceEquals(_vm.CurrentPage, _vm.Home), "启动后当前页面为首页（全部任务）");
        Check(!_vm.IsDrawerOpen, "启动后抽屉关闭");
        await ShotAsync("uiv13_01_home");

        // 1) 设置抽屉：滑入后必须稳定停留在屏内，不闪回
        await FireAsync(() => _vm.OpenSettingsDrawerCommand.Execute(null));
        bool settingsOpened = await WaitUntilAsync(() => _vm.DrawerMode == AppDrawerMode.Settings, 4000, "打开设置抽屉");
        if (!settingsOpened) return;
        var drawerTt = (TranslateTransform)_window.DrawerPanel.RenderTransform;
        Check(_window.DrawerPanel.Visibility == Visibility.Visible && _window.DrawerOverlay.Visibility == Visibility.Visible,
            "设置抽屉与遮罩可见");
        await WaitUntilAsync(() => Math.Abs(drawerTt.X) < 1, 2500, "设置抽屉滑入动画完成");
        Check(Math.Abs(drawerTt.X) < 1, $"设置抽屉动画结束后停在屏内（X={drawerTt.X:0.#}）");
        await ShotAsync("uiv13_02_settings_drawer");
        await Task.Delay(600);
        Check(Math.Abs(drawerTt.X) < 1 && _window.DrawerPanel.Visibility == Visibility.Visible,
            $"设置抽屉未闪现/未闪回（延迟 600ms 后 X={drawerTt.X:0.#}）");
        Check(ReferenceEquals(_vm.CurrentPage, _vm.Home), "打开设置抽屉不切换当前页面");

        await FireAsync(() => _vm.CloseDrawerCommand.Execute(null));
        bool closed = await WaitUntilAsync(() => !_vm.IsDrawerOpen && _window.DrawerPanel.Visibility == Visibility.Collapsed, 3000, "关闭设置抽屉");
        Check(closed, "设置抽屉关闭后隐藏");

        // 2) 标签管理抽屉
        await FireAsync(() => _vm.OpenTagManagerDrawerCommand.Execute(null));
        bool tagsOpened = await WaitUntilAsync(() => _vm.DrawerMode == AppDrawerMode.Tags, 4000, "打开标签管理抽屉");
        if (!tagsOpened) return;
        await Task.Delay(420);
        Check(_window.DrawerPanel.Visibility == Visibility.Visible && Math.Abs(drawerTt.X) < 1,
            $"标签管理抽屉稳定停留在屏内（X={drawerTt.X:0.#}）");
        await ShotAsync("uiv13_03_tags_drawer");
        await Task.Delay(600);
        Check(Math.Abs(drawerTt.X) < 1 && _window.DrawerPanel.Visibility == Visibility.Visible,
            "标签管理抽屉未闪现/未闪回");
        Check(ReferenceEquals(_vm.CurrentPage, _vm.Home), "打开标签抽屉不切换当前页面");

        // Esc 关闭抽屉（合成键盘注入偶发被 Windows 吞掉首次按键，最多重试 3 次）
        for (int attempt = 0; attempt < 3 && _vm.IsDrawerOpen; attempt++)
        {
            Key(VK_ESCAPE);
            await Task.Delay(450);
        }
        closed = await WaitUntilAsync(() => !_vm.IsDrawerOpen && _window.DrawerPanel.Visibility == Visibility.Collapsed, 3000, "Esc 关闭标签抽屉");
        Check(closed, "Esc 可关闭抽屉");

        // 3) 新建任务悬停下拉菜单
        var homeView = FindVisualChild<HomeView>(_window);
        var menu = FindVisualByName<Grid>(_window, "NewTaskMenu");
        var popup = FindVisualByName<Popup>(_window, "NewTaskPopup");
        Check(homeView is not null && menu is not null && popup is not null, "找到新建任务入口与下拉 Popup");
        if (menu is null || popup is null) return;

        menu.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
        await Task.Delay(180);
        Check(popup.IsOpen && _vm.Home.IsNewTaskMenuOpen, "鼠标移入新建任务按钮后下拉菜单展开");
        var popupButtons = popup.Child is null ? new List<Button>() : CollectButtons(popup.Child);
        Check(popupButtons.Count == 2, $"下拉菜单有两个来源选项（实际 {popupButtons.Count}）");
        Check(popupButtons.All(b => b.ActualHeight >= 50), "下拉菜单项高度足够、内容不被裁切：" +
            string.Join(" / ", popupButtons.Select(b => $"{b.ActualHeight:0}x{b.ActualWidth:0}")));
        await ShotAsync("uiv13_04_new_task_popup");

        // 4) 从下拉菜单选择在线视频 → 直接进入在线第二步
        await FireAsync(() => _vm.Home.NewOnlineTaskWizardCommand.Execute(null));
        var onlineDlg = await WaitForWindowAsync<NewTaskDialog>(5000);
        Check(onlineDlg is not null, "选择在线视频后打开新建任务弹窗");
        if (onlineDlg is null) return;
        var onlineVm = (NewTaskDialogViewModel)onlineDlg.DataContext;
        Check(onlineVm.IsStep2Online && !onlineVm.IsStep1, "直接进入在线视频配置（跳过来源选择第一步）");
        await ShotAsync(onlineDlg, "uiv13_05_online_step2");
        await FireAsync(() => onlineVm.CancelCommand.Execute(null));
        await WaitUntilAsync(() => !onlineDlg.IsVisible, 3000, "关闭在线新建弹窗");

        // 5) 第一步来源选择按钮可见、高度充足
        await FireAsync(() => { _ = _vm.NewTaskAsync(); });
        var step1Dlg = await WaitForWindowAsync<NewTaskDialog>(5000);
        Check(step1Dlg is not null, "新建任务弹窗可打开");
        if (step1Dlg is null) return;
        var step1Vm = (NewTaskDialogViewModel)step1Dlg.DataContext;
        Check(step1Vm.IsStep1, "默认展示第一步：选择任务来源");
        await Task.Delay(200);
        var sourceButtons = CollectButtons(step1Dlg).Where(b => b.Command == step1Vm.ChooseLocalCommand || b.Command == step1Vm.ChooseOnlineCommand).ToList();
        Check(sourceButtons.Count == 2, $"第一步有两个来源按钮（实际 {sourceButtons.Count}）");
        Check(sourceButtons.All(b => b.ActualHeight >= 150), "来源按钮高度充足、文字不隐形：" +
            string.Join(" / ", sourceButtons.Select(b => $"{b.ActualHeight:0}x{b.ActualWidth:0}")));
        await ShotAsync(step1Dlg, "uiv13_06_step1_sources");
        await FireAsync(() => step1Vm.ChooseLocalCommand.Execute(null));
        await Task.Delay(200);
        Check(step1Vm.IsStep2Local, "选择本地视频后进入本地文件夹配置");
        await ShotAsync(step1Dlg, "uiv13_07_local_step2");
        await FireAsync(() => step1Vm.CancelCommand.Execute(null));
        await WaitUntilAsync(() => !step1Dlg.IsVisible, 3000, "关闭本地新建弹窗");
        Check(_vm.Home.IsNewTaskMenuOpen == false, "关闭弹窗后下拉菜单状态复位");
    }

    // =====================================================================
    // 场景 10：v1.3.1 交互修复（无返回上一步、确认免弹开关与会话勾选、删除视频进回收站）
    // =====================================================================
    private static List<CheckBox> CollectCheckBoxes(DependencyObject root)
    {
        var list = new List<CheckBox>();
        void Walk(DependencyObject d)
        {
            int count = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(d, i);
                if (child is CheckBox cb) list.Add(cb);
                Walk(child);
            }
        }
        Walk(root);
        return list;
    }

    private async Task RunUiV131Async()
    {
        ConfirmPolicy.ResetSession();

        // 1) 新建任务弹窗不再有「返回上一步」，输出目录为只读派生路径
        await FireAsync(() => { _ = _vm.NewTaskAsync("local"); });
        var dlg = await WaitForWindowAsync<NewTaskDialog>(5000);
        Check(dlg is not null, "打开新建本地任务弹窗");
        if (dlg is null) return;
        var dialogButtons = CollectButtons(dlg);
        Check(dialogButtons.All(b => !((b.Content?.ToString() ?? "").Contains("返回上一步"))),
            "新建任务弹窗已去掉「返回上一步」按钮");
        await FireAsync(() => ((NewTaskDialogViewModel)dlg.DataContext).CancelCommand.Execute(null));
        await WaitUntilAsync(() => !dlg.IsVisible, 3000, "关闭新建任务弹窗");

        // 2) 准备 3 个测试视频，进入粗剪页
        string srcMedia = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA")
            ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string mediaDir = Path.Combine(_outDir, "media_readonly");
        if (Directory.Exists(mediaDir)) Directory.Delete(mediaDir, true);
        Directory.CreateDirectory(mediaDir);
        string[] sources = { "1_重庆旅游.mp4", "2_葛仙村.mp4", "3_山城步道.mov" };
        foreach (var name in sources)
        {
            string src = Path.Combine(srcMedia, name);
            Check(File.Exists(src), "找到测试素材：" + name);
            if (!File.Exists(src)) return;
            File.Copy(src, Path.Combine(mediaDir, name), true);
        }
        var before = Directory.GetFiles(mediaDir).OrderBy(f => f, StringComparer.Ordinal).ToList();

        _vm.Home.InputDirectory = mediaDir;
        _vm.Home.OutputDirectory = "";
        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && _vm.Cut.CurrentVideo is not null && !_vm.Cut.IsLoadingVideo, 25000, "进入粗剪页");
        if (!entered) return;
        await ShotAsync("uiv131_01_cut_no_delete_button");

        // 3) 粗剪页不再提供删除视频入口；原始文件夹原样保留
        var cutButtons = CollectButtons(_window);
        Check(cutButtons.All(b => !((b.Content?.ToString() ?? "").Contains("删除视频")) || b.Visibility != Visibility.Visible),
            "粗剪页已移除「删除视频」按钮（不再提供回收站/删除原始视频入口）");
        var after = Directory.GetFiles(mediaDir).OrderBy(f => f, StringComparer.Ordinal).ToList();
        Check(before.SequenceEqual(after), "扫描/进入粗剪后原始文件夹保持原样，没有任何文件被删除、移动或重命名");
        string derivedOutput = Path.Combine(Path.GetDirectoryName(mediaDir)!, Path.GetFileName(mediaDir) + "_处理后");
        Check(!Directory.Exists(derivedOutput), "粗剪阶段不创建输出目录，留到任务列表「确认处理」时由用户选择：" + derivedOutput);
    }

    // =====================================================================
    // 场景 11：v1.3.3 体验优化（平滑进度条、去掉放弃按钮、FFmpeg 路径预填、一键获取 Cookie）
    // =====================================================================
    private static string CollectText(DependencyObject root)
    {
        var sb = new StringBuilder();
        void Walk(DependencyObject d)
        {
            if (d is TextBlock tb) sb.Append(tb.Text).Append('|');
            if (d is ContentControl cc && cc.Content is string s) sb.Append(s).Append('|');
            int count = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < count; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(root);
        return sb.ToString();
    }

    private async Task RunUiV133Async()
    {
        // 若提供测试用 yt-dlp，则让「从浏览器获取 Cookie」走真实探测
        string? testYtDlp = Environment.GetEnvironmentVariable("QUICKCUT_ONLINE_YTDLP") ?? Environment.GetEnvironmentVariable("QUICKCUT_TEST_YTDLP");
        if (!string.IsNullOrWhiteSpace(testYtDlp) && File.Exists(testYtDlp))
        {
            _vm.Settings.YtDlpPath = testYtDlp;
            _vm.ApplyOnlineTools();
        }

        // 1) 设置抽屉：FFmpeg / FFprobe 路径已预填；一键获取 Cookie 按钮可执行
        await FireAsync(() => _vm.OpenSettingsDrawerCommand.Execute(null));
        bool opened = await WaitUntilAsync(() => _vm.DrawerMode == AppDrawerMode.Settings && _vm.SettingsDrawerViewModel is not null, 4000, "打开设置抽屉");
        if (!opened) return;
        var svm = _vm.SettingsDrawerViewModel!;
        Check(!string.IsNullOrWhiteSpace(svm.FfmpegPath), "设置中已预填 FFmpeg 路径：" + svm.FfmpegPath);
        Check(!string.IsNullOrWhiteSpace(svm.FfprobePath), "设置中已预填 FFprobe 路径：" + svm.FfprobePath);
        Check(svm.FfmpegPath == _vm.Settings.FfmpegPath || File.Exists(svm.FfmpegPath), "预填路径来自当前实际使用的 FFmpeg");

        var drawerButtons = CollectButtons(_window.DrawerPanel);
        var fetchBtn = drawerButtons.FirstOrDefault(b => (b.Content?.ToString() ?? "").Contains("从浏览器获取 Cookie"));
        Check(fetchBtn is not null, "设置抽屉包含「从浏览器获取 Cookie」按钮");
        if (fetchBtn is not null)
        {
            await FireAsync(() => fetchBtn.Command?.Execute(null));
            bool done = await WaitUntilAsync(() => svm.HasCookieMessage && !svm.IsFetchingCookie && !svm.CookieMessage.StartsWith("正在"),
                60000, "从浏览器获取 Cookie 完成", reportTimeout: false);
            Check(done, "点击「从浏览器获取 Cookie」后返回结果：" + svm.CookieMessage);
            Check(svm.HasCookieMessage && svm.CookieMessage.Length > 0, "Cookie 获取结果已显示在设置中");

            // 明确选择 Google Chrome 时只读取 Chrome，失败也不能改用其它浏览器
            svm.SelectedCookieBrowserIndex = 2; // Google Chrome
            await FireAsync(() => fetchBtn.Command?.Execute(null));
            bool done2 = await WaitUntilAsync(() => svm.HasCookieMessage && !svm.IsFetchingCookie && !svm.CookieMessage.StartsWith("正在"),
                60000, "从所选浏览器（Google Chrome）获取 Cookie 完成", reportTimeout: false);
            Check(done2, "选择 Google Chrome 后获取结果：" + svm.CookieMessage);
            Check(svm.SelectedCookieBrowserIndex == 2, "明确选择的浏览器不会被自动改成其它浏览器（仍为 Google Chrome）");
            Check(svm.CookieMessage.Contains("Google Chrome"), "获取结果只针对所选的 Google Chrome");
            Check(svm.CookieBrowserOptions.Any(o => o.Id == CookieBrowsers.QuickCutChrome), "提供「QuickCut 专用 Chrome（登录窗口）」选项");
            Check(drawerButtons.Any(b => (b.Content?.ToString() ?? "").Contains("打开登录窗口")), "设置抽屉包含「打开登录窗口」按钮");
            var sv = FindVisualChild<ScrollViewer>(_window.DrawerPanel);
            if (sv is not null) { sv.ScrollToEnd(); await Task.Delay(350); }
            await ShotAsync("uiv133_01_cookie_fetch");
        }
        await FireAsync(() => _vm.CloseDrawerCommand.Execute(null));
        await WaitUntilAsync(() => !_vm.IsDrawerOpen, 3000, "关闭设置抽屉");

        // 2) 粗剪页：不再有「放弃当前视频」按钮，进度条为平滑进度条
        string srcMedia = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA")
            ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string outputDir = Path.Combine(_outDir, "output_cut");
        Directory.CreateDirectory(outputDir);
        string source = Path.Combine(srcMedia, "1_重庆旅游.mp4");
        if (!File.Exists(source)) { Check(false, "找不到测试素材：" + source); return; }
        _vm.Home.InputDirectory = Path.GetDirectoryName(source)!;
        _vm.Home.OutputDirectory = outputDir;
        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && _vm.Cut.CurrentVideo is not null && !_vm.Cut.IsLoadingVideo, 25000, "进入粗剪页");
        if (!entered) return;
        var cutView = FindVisualChild<CutView>(_window);
        Check(cutView is not null, "找到粗剪页面");
        if (cutView is null) return;
        string cutText = CollectText(cutView);
        Check(!cutText.Contains("放弃当前视频"), "粗剪页已去掉「放弃当前视频」按钮");
        Check(!cutText.Contains("删除视频"), "粗剪页已去掉「删除视频」按钮（原文件夹只读）");
        Check(FindVisualChild<SmoothProgressBar>(cutView) is not null, "粗剪页使用平滑进度条（SmoothProgressBar）");
        Check(FindVisualChild<ProgressBar>(cutView) is null, "粗剪页不再使用普通 ProgressBar");
        await ShotAsync("uiv133_02_cut_no_abandon");
    }

    // =====================================================================
    // 场景 12：v1.3.4 体验优化（进度条波形、任务封面与点击进入、回车直加片段、点击编辑、窗内新建标签）
    // =====================================================================
    private async Task RunUiV134Async()
    {
        string srcMedia = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA")
            ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string outputDir = Path.Combine(_outDir, "output_v134");
        if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
        Directory.CreateDirectory(outputDir);
        string source = Path.Combine(srcMedia, "1_重庆旅游.mp4");
        if (!File.Exists(source)) { Check(false, "找不到测试素材：" + source); return; }

        // 1) 进入粗剪页
        _vm.Home.InputDirectory = Path.GetDirectoryName(source)!;
        _vm.Home.OutputDirectory = outputDir;
        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && _vm.Cut.CurrentVideo is not null && !_vm.Cut.IsLoadingVideo && _vm.Cut.DurationMs > 0, 25000, "进入粗剪页");
        if (!entered) return;
        var cut = _vm.Cut;
        var cutView = FindVisualChild<CutView>(_window);
        Check(cutView is not null, "找到粗剪页面");
        if (cutView is null) return;

        // 2) 进度条轨道显示音频波形
        bool waveReady = await WaitUntilAsync(() => cut.WaveformImage is not null, 20000, "生成音频波形", reportTimeout: false);
        Check(waveReady, "粗剪页已生成音频波形");
        var timeline = FindVisualChild<TimelineControl>(cutView);
        Check(timeline is not null && timeline.Waveform is not null, "进度条（时间轴）已绑定音频波形");
        await ShotAsync("uiv134_01_cut_waveform");

        // 3) I/O + Enter 直接加入右侧待导出列表（不弹窗）
        Key(VK_SPACE);
        await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停", reportTimeout: false);
        cut.RequestSeek(1000);
        await Task.Delay(450);
        Key(VK_I);
        await Task.Delay(220);
        cut.RequestSeek(3000);
        await Task.Delay(450);
        Key(VK_O);
        await Task.Delay(220);
        Key(VK_RETURN);
        bool added = await WaitUntilAsync(() => cut.Clips.Count == 1, 5000, "Enter 直接加入片段");
        Check(added, "I/O 后按 Enter 直接加入右侧待导出列表");
        await Task.Delay(400);
        Check(Application.Current.Windows.OfType<ClipConfirmWindow>().All(w => !w.IsVisible), "Enter 后不弹确认窗");
        if (!added) return;
        Check(cut.Clips[0].FileName == "1_重庆旅游_001.mp4", "直接加入片段自动命名：" + cut.Clips[0].FileName);
        await WaitUntilAsync(() => cut.Clips[0].HasThumbnail, 8000, "片段缩略图", reportTimeout: false);
        await ShotAsync("uiv134_02_clip_added");

        // 4) 点击片段卡片进入编辑窗；标签区可以直接新建标签；保存后片段标签与文件名更新
        await FireAsync(() => cut.EditClipCommand.Execute(cut.Clips[0]));
        var dlg = await WaitForWindowAsync<ClipConfirmWindow>(4000);
        Check(dlg is not null, "点击片段卡片打开编辑窗口");
        if (dlg is null) return;
        var cvm = (ClipConfirmViewModel)dlg.DataContext;
        await Task.Delay(500);
        Check(cvm.IsEditMode && cvm.WindowTitle == "编辑片段", "窗口标题为「编辑片段」");
        Check(cvm.Presets.Count > 0 && cvm.Presets[0].Name == "不使用预设", "预设下拉首项为「不使用预设」");
        var addTagBtn = FindVisualByName<Button>(dlg, "AddTagButton");
        Check(addTagBtn is not null && (addTagBtn.Content?.ToString() ?? "").Contains("新建标签"), "标签区有「＋ 新建标签」按钮");
        string newTagName = "自动化标签" + DateTime.Now.ToString("HHmmss");
        cvm.StartAddTagCommand.Execute(null);
        await Task.Delay(250);
        cvm.NewTagName = newTagName;
        await Task.Delay(120);
        await FireAsync(() => cvm.ConfirmAddTagCommand.Execute(null));
        bool tagAdded = await WaitUntilAsync(() => cvm.VisibleTags.Any(t => t.Name == newTagName && t.IsSelected), 4000, "新建标签并选中");
        Check(tagAdded, "编辑窗内直接新建标签并自动选中：" + newTagName);
        await Task.Delay(250);
        Check(cvm.FileName.Contains(newTagName), "新标签参与自动命名：" + cvm.FileName);
        await ShotAsync(dlg, "uiv134_03_edit_add_tag");
        dlg.SimulateConfirm();
        await WaitUntilAsync(() => Application.Current.Windows.OfType<ClipConfirmWindow>().All(w => !w.IsVisible), 4000, "编辑窗关闭");
        await Task.Delay(400);
        Check(cut.Clips[0].Tags.Any(t => t.Name == newTagName), "片段已保存新标签");
        Check(cut.Clips[0].FileName.Contains(newTagName), "片段文件名已更新：" + cut.Clips[0].FileName);
        await ShotAsync("uiv134_04_clip_edited");

        // 5) 返回首页：本地任务卡片生成预览封面，点击卡片可再次进入任务
        await FireAsync(() => _vm.NavigateHomeCommand.Execute(null));
        bool home = await WaitUntilAsync(() => !_vm.IsCutPage && _vm.Home.Tasks.Count > 0, 6000, "返回首页");
        if (!home) return;
        var card = _vm.Home.Tasks.FirstOrDefault(c => c.IsLegacy) ?? _vm.Home.Tasks[0];
        bool cover = await WaitUntilAsync(() => card.HasCover, 15000, "任务卡片生成预览封面", reportTimeout: false);
        Check(cover, "任务卡片显示视频预览封面");
        await Task.Delay(500);
        await ShotAsync("uiv134_05_home_cover");

        var homeView = FindVisualChild<HomeView>(_window);
        var cardBorder = homeView is null ? null : FindTaskCardBorder(homeView, card);
        Check(cardBorder is not null, "找到任务卡片");
        if (cardBorder is not null)
        {
            cardBorder.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                Source = cardBorder
            });
            bool reentered = await WaitUntilAsync(() => _vm.IsCutPage && cut.CurrentVideo is not null && !cut.IsLoadingVideo, 15000, "点击任务卡片进入任务");
            Check(reentered, "点击任务卡片可进入该任务");
            await ShotAsync("uiv134_06_card_click_enter");
        }
    }

    // =====================================================================
    // 场景 13：v1.3.5 清理重复入口与多余说明（粗剪页去掉重复的标签管理/设置按钮，首页去掉底部状态条与提示文案）
    // =====================================================================
    private async Task RunUiV135Async()
    {
        string srcMedia = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA")
            ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string outputDir = Path.Combine(_outDir, "output_v135");
        if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
        Directory.CreateDirectory(outputDir);
        string source = Path.Combine(srcMedia, "1_重庆旅游.mp4");
        if (!File.Exists(source)) { Check(false, "找不到测试素材：" + source); return; }

        // 1) 粗剪页：不再有重复的「标签管理」「设置」按钮，也不再有重复的提示文案
        _vm.Home.InputDirectory = Path.GetDirectoryName(source)!;
        _vm.Home.OutputDirectory = outputDir;
        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && _vm.Cut.CurrentVideo is not null && !_vm.Cut.IsLoadingVideo && _vm.Cut.DurationMs > 0, 25000, "进入粗剪页");
        if (!entered) return;
        var cutView = FindVisualChild<CutView>(_window);
        Check(cutView is not null, "找到粗剪页面");
        if (cutView is null) return;
        await Task.Delay(700);
        string cutText = CollectText(cutView);
        var cutButtonTexts = CollectButtons(cutView).Select(b => CollectText(b).Replace("|", "").Trim()).ToList();
        Check(!cutButtonTexts.Contains("标签管理"), "粗剪页不再有重复的「标签管理」按钮");
        Check(!cutButtonTexts.Contains("设置"), "粗剪页不再有重复的「设置」按钮");
        Check(!cutText.Contains("点击定位"), "粗剪页不再显示预览操作提示文案");
        Check(!cutText.Contains("导出使用 Stream Copy"), "粗剪页不再显示底部 Stream Copy 说明");
        Check(!cutText.Contains("保持原编码与画质"), "导出进度面板不再显示多余副标题");
        Check(!cutText.Contains("Space 播放/暂停"), "粗剪页状态栏不再重复快捷键说明");
        Check(cutText.Contains("原片段") && cutButtonTexts.Any(t => t.Contains("保留")) && cutButtonTexts.Any(t => t.Contains("放弃"))
              && !cutText.Contains("删除视频") && !cutText.Contains("完成当前视频"),
            "粗剪页右下角为「原片段」+ 保留/放弃两个选项，不再有删除视频/完成当前视频按钮");
        await ShotAsync("uiv135_01_cut_clean");

        // 2) 首页：去掉底部 FFmpeg 状态条、辅助按钮与提示文案
        await FireAsync(() => _vm.NavigateHomeCommand.Execute(null));
        bool home = await WaitUntilAsync(() => !_vm.IsCutPage && _vm.Home.Tasks.Count > 0, 6000, "返回首页");
        if (!home) return;
        await Task.Delay(700);
        var homeView = FindVisualChild<HomeView>(_window);
        Check(homeView is not null, "找到首页");
        if (homeView is null) return;
        string homeText = CollectText(homeView);
        Check(!homeText.Contains("重新检测"), "首页不再显示底部「重新检测」按钮");
        Check(!homeText.Contains("刷新列表"), "首页不再显示底部「刷新列表」按钮");
        Check(!homeText.Contains("在线下载与缓存"), "首页不再显示底部「在线下载与缓存」按钮");
        Check(!homeText.Contains("FFprobe"), "首页不再显示底部 FFmpeg 状态条");
        Check(!homeText.Contains("提示：任务按最近操作时间排序"), "首页不再显示底部提示文案");
        Check(!homeText.Contains("本地与在线任务统一在这里排队"), "首页标题下不再显示副标题说明");
        Check(homeText.Contains("我的处理任务") && homeText.Contains("新建任务"), "首页标题与「新建任务」入口保留");
        await ShotAsync("uiv135_02_home_clean");

        // 3) 设置抽屉：提供「在线下载与缓存」入口，点击后关闭抽屉并进入在线下载队列页
        await FireAsync(() => _vm.OpenSettingsDrawerCommand.Execute(null));
        bool drawer = await WaitUntilAsync(() => _vm.DrawerMode == AppDrawerMode.Settings && _vm.SettingsDrawerViewModel is not null, 4000, "打开设置抽屉");
        if (!drawer) return;
        await Task.Delay(400);
        var drawerButtons = CollectButtons(_window.DrawerPanel);
        var cacheBtn = drawerButtons.FirstOrDefault(b => (b.Content?.ToString() ?? "").Contains("在线下载与缓存"));
        Check(cacheBtn is not null, "设置抽屉包含「在线下载与缓存」入口");
        if (cacheBtn is not null)
        {
            await FireAsync(() => cacheBtn.Command?.Execute(null));
            bool online = await WaitUntilAsync(() => !_vm.IsDrawerOpen && _vm.IsOnlinePage, 6000, "从设置打开在线下载与缓存页");
            Check(online, "点击设置里的「在线下载与缓存」后关闭抽屉并进入在线页");
            await Task.Delay(700);
            var onlineView = FindVisualChild<OnlineView>(_window);
            Check(onlineView is not null, "找到在线下载与缓存页");
            if (onlineView is not null)
            {
                var onlineButtons = CollectButtons(onlineView).Select(b => b.Content?.ToString() ?? "").ToList();
                Check(!onlineButtons.Contains("设置"), "在线页不再有重复的「设置」按钮");
                Check(!onlineButtons.Contains("Cookie 设置"), "在线页不再有重复的「Cookie 设置」按钮");
                string onlineText = CollectText(onlineView);
                Check(!onlineText.Contains("支持 YouTube、Bilibili"), "在线页不再显示平台支持说明长文案");
                Check(!onlineText.Contains("缓存保存在数据目录"), "在线页不再显示缓存说明长文案");
                Check(!onlineText.Contains("视频模式：下载视频"), "在线页不再显示模式说明长文案");
                await ShotAsync("uiv135_03_online_clean");
            }
        }
    }

    private static Border? FindTaskCardBorder(DependencyObject root, TaskCardViewModel card)
    {
        Border? found = null;
        void Walk(DependencyObject d)
        {
            if (found is not null) return;
            if (d is Border b && ReferenceEquals(b.DataContext, card) && b.Cursor == Cursors.Hand) { found = b; return; }
            int count = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < count; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(root);
        return found;
    }

    private static T? FindVisualParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T t) return t;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    private static bool BrushColorEquals(Brush? brush, Color color) =>
        brush is SolidColorBrush s && s.Color == color;

    /// <summary>按钮所在的原片段卡片（右栏内层 3 行 Grid 的直接子 Border）。</summary>
    private static Border? FindOriginalCardBorder(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is Border b && VisualTreeHelper.GetParent(b) is Grid g && g.ColumnDefinitions.Count == 0 && g.RowDefinitions.Count == 3)
                return b;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    // =====================================================================
    // 场景 14：v1.4.1 粗剪页体验修复
    //   1) 进入粗剪页后不点任何地方，「保留 / 放弃」按钮也可用（不再发灰）
    //   2) 播放控制条居中，左侧新增播放模式（播放一次 / 单条循环 / 顺序播放）按钮
    //   3) 「保留 / 放弃」选中态各自高亮（保留紫色带勾、放弃红色带叉）
    //   4) 「原片段」移到右侧片段区域最底部，去掉底部整条栏；去掉中间底部的视频信息卡
    //   5) 后台预加载后续最多 10 条视频的分析结果与波形，切换下一条更快
    // =====================================================================
    private async Task RunUiV141Async()
    {
        string srcMedia = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA")
            ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string outputDir = Path.Combine(_outDir, "output_v141");
        if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
        Directory.CreateDirectory(outputDir);
        string source = Path.Combine(srcMedia, "1_重庆旅游.mp4");
        if (!File.Exists(source)) { Check(false, "找不到测试素材：" + source); return; }

        _vm.Home.InputDirectory = Path.GetDirectoryName(source)!;
        _vm.Home.OutputDirectory = outputDir;
        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && _vm.Cut.CurrentVideo is not null && !_vm.Cut.IsLoadingVideo && _vm.Cut.DurationMs > 0, 25000, "进入粗剪页");
        if (!entered) return;
        var cut = _vm.Cut;
        var cutView = FindVisualChild<CutView>(_window);
        Check(cutView is not null, "找到粗剪页面");
        if (cutView is null) return;

        // 故意不注入任何点击 / 按键：等加载完成后按钮应自己恢复可用
        await Task.Delay(500);
        var buttons = CollectButtons(cutView);
        Button? FindButtonByText(string text) => buttons.FirstOrDefault(b => CollectText(b).Replace("|", "").Trim().Contains(text));
        var keepBtn = FindButtonByText("保留");
        var dropBtn = FindButtonByText("放弃");
        Check(keepBtn is not null && dropBtn is not null, "找到「保留」「放弃」按钮");
        Check(cut.KeepOriginalCommand.CanExecute(null) && cut.DropOriginalCommand.CanExecute(null), "加载完成后保留/放弃命令可用");
        Check(keepBtn?.IsEnabled == true && dropBtn?.IsEnabled == true, "进入粗剪页后无需点击，「保留 / 放弃」按钮不再发灰");
        await ShotAsync("uiv141_01_cut_entered");

        // 播放控制条：居中 + 左侧播放模式按钮
        var playBtn = buttons.FirstOrDefault(b => ReferenceEquals(b.Command, cut.PlayPauseCommand));
        Check(playBtn is not null, "找到播放按钮");
        var bar = playBtn is null ? null : FindVisualParent<StackPanel>(playBtn);
        Check(bar is not null && bar.HorizontalAlignment == HorizontalAlignment.Center, "播放控制条已居中");
        var modeBtn = buttons.FirstOrDefault(b => ReferenceEquals(b.Command, cut.CyclePlayModeCommand));
        Check(modeBtn is not null, "播放条上有播放模式（循环）按钮");
        Check(bar is not null && modeBtn is not null && playBtn is not null
              && bar.Children.IndexOf(modeBtn) >= 0 && bar.Children.IndexOf(playBtn) >= 0
              && bar.Children.IndexOf(modeBtn) < bar.Children.IndexOf(playBtn),
            "播放模式按钮位于播放按钮左侧（控制条最左）");
        Check(cut.PlayMode == PlaybackEndModes.Once && cut.PlayModeText == "播放一次", "默认播放模式为「播放一次」：" + cut.PlayModeText);

        // 中间底部的视频信息卡已移除，视频参数（分辨率 / 帧率 / 编码 / 时长）与序号改为显示在预览画面顶部参数条
        string cutText = CollectText(cutView);
        string overlayText = CollectOtherWindowsText();
        Check(!string.IsNullOrEmpty(cut.VideoMetaText) && overlayText.Contains(cut.VideoMetaText), "预览画面顶部显示视频参数（分辨率 / 帧率 / 编码 / 时长）");
        Check(!string.IsNullOrEmpty(cut.VideoIndexText) && overlayText.Contains(cut.VideoIndexText), "预览画面顶部显示「第 N / M 个」序号");
        Check(cutText.Contains("原片段") && cutText.Contains("保留") && cutText.Contains("放弃"), "「原片段」保留/放弃入口仍在");

        // 原片段卡片在右侧片段区域最底部
        var cardBorder = FindOriginalCardBorder(keepBtn);
        Check(cardBorder is not null && Grid.GetRow(cardBorder) == 2, "「原片段」卡片位于右侧片段区域底部（右栏第 3 行）");
        var rightBorder = cardBorder is null ? null : FindVisualParent<Border>(VisualTreeHelper.GetParent(cardBorder));
        Check(rightBorder is not null && VisualTreeHelper.GetParent(rightBorder) is Grid outerGrid
              && outerGrid.ColumnDefinitions.Count == 3 && Grid.GetColumn(rightBorder) == 2,
            "原片段卡片位于右侧栏内部（不再占用整条底部栏）");

        // 预加载：进入页面后后台分析后续视频
        bool preloaded = await WaitUntilAsync(() => cut.PreloadedVideoCount >= 1, 20000, "后台预加载后续视频", reportTimeout: false);
        Check(preloaded, $"后台已预加载后续视频的分析结果（{cut.PreloadedVideoCount} 条）");
        var secondRow = cut.Videos.Count > 1 ? cut.Videos[1] : null;
        Check(secondRow is not null && cut.IsVideoPreloaded(secondRow.Video), "下一条视频的分析结果已进入内存缓存");

        // 手动点下一条：命中预加载缓存，加载很快
        if (secondRow is not null)
        {
            var sw = Stopwatch.StartNew();
            await FireAsync(() => cut.SelectedVideoRow = secondRow);
            bool switched = await WaitUntilAsync(() => cut.CurrentVideo is not null && cut.CurrentVideo.Id == secondRow.Video.Id
                && !cut.IsLoadingVideo && cut.DurationMs > 0, 10000, "切换到下一条视频");
            sw.Stop();
            Check(switched, $"点击下一条视频可正常加载（耗时 {sw.ElapsedMilliseconds} ms）");
            Check(sw.ElapsedMilliseconds < 5000, $"已预加载的下一条视频切换很快（{sw.ElapsedMilliseconds} ms < 5000 ms）");
        }
        // 暂停，准备测试播放模式与保留/放弃
        if (cut.IsPlaying)
        {
            await FireAsync(() => cut.PlayPauseCommand.Execute(null));
            await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停播放", reportTimeout: false);
        }

        // 播放模式切换：播放一次 → 单条循环 → 顺序播放 → 播放一次
        await FireAsync(() => cut.CyclePlayModeCommand.Execute(null));
        Check(cut.PlayMode == PlaybackEndModes.LoopOne && cut.PlayModeText == "单条循环", "点击切换到「单条循环」：" + cut.PlayModeText);
        await FireAsync(() => cut.CyclePlayModeCommand.Execute(null));
        Check(cut.PlayMode == PlaybackEndModes.Next && cut.PlayModeText == "顺序播放", "再点击切换到「顺序播放」：" + cut.PlayModeText);

        // 顺序播放：播完当前视频后自动切到下一条
        string currentId = cut.CurrentVideo!.Id;
        await FireAsync(() => cut.RequestSeek(Math.Max(0, cut.DurationMs - 500)));
        await FireAsync(() => cut.PlayPauseCommand.Execute(null));
        bool autoNext = await WaitUntilAsync(() => cut.CurrentVideo is not null && cut.CurrentVideo.Id != currentId
            && !cut.IsLoadingVideo && cut.DurationMs > 0, 15000, "播完自动播放下一条", reportTimeout: false);
        Check(autoNext, "「顺序播放」模式下播完当前视频会自动播放下一条");
        await FireAsync(() => cut.CyclePlayModeCommand.Execute(null));
        Check(cut.PlayMode == PlaybackEndModes.Once && cut.PlayModeText == "播放一次", "再点击回到「播放一次」");
        if (cut.IsPlaying)
        {
            await FireAsync(() => cut.PlayPauseCommand.Execute(null));
            await WaitUntilAsync(() => !cut.IsPlaying, 3000, "暂停播放", reportTimeout: false);
        }

        // 保留 / 放弃选中态颜色与图标（v1.4.2：未选中也带各自语义色，选中后整块高亮）
        var successBrush = _window.TryFindResource("SuccessBrush") as SolidColorBrush;
        var successSoftBrush = _window.TryFindResource("SuccessSoftBrush") as SolidColorBrush;
        var dangerBrush = _window.TryFindResource("DangerBrush") as SolidColorBrush;
        var dangerSoftBrush = _window.TryFindResource("DangerSoftBrush") as SolidColorBrush;
        Check(successBrush is not null && dangerBrush is not null && successSoftBrush is not null && dangerSoftBrush is not null, "找到主题语义色");
        Check(keepBtn is not null && successSoftBrush is not null && BrushColorEquals(keepBtn.Background, successSoftBrush.Color), "未选中的「保留」带绿色底色（不再是无色）");
        Check(dropBtn is not null && dangerSoftBrush is not null && BrushColorEquals(dropBtn.Background, dangerSoftBrush.Color), "未选中的「放弃」带红色底色（不再是无色）");
        await FireAsync(() => cut.KeepOriginalCommand.Execute(null));
        bool keepOk = await WaitUntilAsync(() => cut.IsKeepOriginalSelected, 5000, "记录保留决定");
        await Task.Delay(250);
        Check(keepOk, "点击「保留」后进入选中态");
        Check(keepBtn is not null && successBrush is not null && BrushColorEquals(keepBtn.Background, successBrush.Color), "「保留」选中时按钮高亮（绿色）");
        Check(dropBtn is not null && dangerSoftBrush is not null && BrushColorEquals(dropBtn.Background, dangerSoftBrush.Color), "未选中的「放弃」保持红色浅底（未选中态）");
        await ShotAsync("uiv141_02_keep_selected");

        await FireAsync(() => cut.DropOriginalCommand.Execute(null));
        bool dropOk = await WaitUntilAsync(() => cut.IsDropOriginalSelected, 5000, "记录放弃决定");
        await Task.Delay(250);
        Check(dropOk, "点击「放弃」后进入选中态");
        Check(dropBtn is not null && dangerBrush is not null && BrushColorEquals(dropBtn.Background, dangerBrush.Color), "「放弃」选中时按钮高亮（红色）");
        Check(keepBtn is not null && successSoftBrush is not null && BrushColorEquals(keepBtn.Background, successSoftBrush.Color), "未选中的「保留」回到绿色浅底（未选中态）");
        Check(keepBtn is not null && CollectText(keepBtn).Contains("\uE73E") && dropBtn is not null && CollectText(dropBtn).Contains("\uE711"),
            "「保留」带勾图标、「放弃」带叉图标");
        await ShotAsync("uiv141_03_drop_selected");
    }

    // =====================================================================
    // 场景 15：v1.4.2 细节打磨
    //   1) 播放控制条参考播放器样式：上一帧 / 大圆播放 / 下一帧 / 循环模式，快进快退与倍速弱化在右侧
    //   2) 「保留 / 放弃」未选中也带绿色 / 红色语义色，选中后整块高亮
    //   3) 预览画面顶部参数条显示分辨率 / 帧率 / 编码 / 时长 + 第 N / M 个
    //   4) 侧边栏去掉重复的品牌副标题「视频粗剪工作台」，窗口标题栏保留 QuickCut
    // =====================================================================
    private async Task RunUiV142Async()
    {
        string srcMedia = Path.GetFullPath(Environment.GetEnvironmentVariable("QUICKCUT_TEST_MEDIA")
            ?? Path.Combine(AppContext.BaseDirectory, "testdata"));
        string outputDir = Path.Combine(_outDir, "output_v142");
        if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
        Directory.CreateDirectory(outputDir);
        string source = Path.Combine(srcMedia, "1_重庆旅游.mp4");
        if (!File.Exists(source)) { Check(false, "找不到测试素材：" + source); return; }

        // 侧边栏：重复的品牌区已删除，窗口标题栏仍保留 QuickCut
        var sidebar = _window.FindName("Sidebar") as FrameworkElement;
        Check(sidebar is not null, "找到左侧侧边栏");
        string sidebarText = sidebar is null ? "" : CollectText(sidebar);
        Check(!sidebarText.Contains("视频粗剪工作台"), "侧边栏不再显示重复的品牌副标题「视频粗剪工作台」");
        Check(!sidebarText.Contains("QuickCut"), "侧边栏不再重复显示「QuickCut」（窗口标题栏已有）");
        Check(sidebarText.Contains("全部任务") && sidebarText.Contains("标签管理") && sidebarText.Contains("设置"), "侧边栏导航入口完整（全部任务 / 标签管理 / 设置）");
        string windowText = CollectText(_window);
        Check(windowText.Contains("QuickCut"), "窗口标题栏仍显示 QuickCut");
        Check(!windowText.Contains("视频粗剪工作台"), "窗口内不再出现「视频粗剪工作台」字样");

        _vm.Home.InputDirectory = Path.GetDirectoryName(source)!;
        _vm.Home.OutputDirectory = outputDir;
        await _vm.StartCutAsync();
        bool entered = await WaitUntilAsync(() => _vm.IsCutPage && _vm.Cut.CurrentVideo is not null && !_vm.Cut.IsLoadingVideo && _vm.Cut.DurationMs > 0, 25000, "进入粗剪页");
        if (!entered) return;
        var cut = _vm.Cut;
        var cutView = FindVisualChild<CutView>(_window);
        Check(cutView is not null, "找到粗剪页面");
        if (cutView is null) return;
        await Task.Delay(400);
        var buttons = CollectButtons(cutView);
        Button? FindButtonByText(string text) => buttons.FirstOrDefault(b => CollectText(b).Replace("|", "").Trim().Contains(text));
        var keepBtn = FindButtonByText("保留");
        var dropBtn = FindButtonByText("放弃");

        // 1) 预览画面顶部参数条（分辨率 / 帧率 / 编码 / 时长 + 序号）
        //    注意：VideoView 的 Content 由 LibVLCSharp 放进独立的覆盖层窗口（ForegroundWindow），
        //    因此文本不在 CutView 的可视树里，需要到覆盖层窗口里找。
        string cutText = CollectText(cutView);
        Window? overlay = null;
        TextBlock? metaTb = null;
        TextBlock? indexTb = null;
        foreach (Window w in Application.Current.Windows)
        {
            if (ReferenceEquals(w, _window) || !w.IsVisible) continue;
            var tb = FindTextBlockByText(w, cut.VideoMetaText);
            if (tb is null) continue;
            overlay = w;
            metaTb = tb;
            indexTb = FindTextBlockByText(w, cut.VideoIndexText);
            break;
        }
        Check(overlay is not null && metaTb is not null, "预览顶部参数条显示分辨率 / 帧率 / 编码 / 时长：" + cut.VideoMetaText);
        Check(indexTb is not null, "预览顶部参数条显示序号：" + cut.VideoIndexText);
        var videoView = cutView.FindName("Video") as FrameworkElement;
        if (metaTb is not null && videoView is not null && videoView.IsLoaded)
        {
            try
            {
                var vp = videoView.PointToScreen(new Point(0, 0));
                var mp = metaTb.PointToScreen(new Point(0, 0));
                Check(mp.Y >= vp.Y - 2 && mp.Y < vp.Y + 40, $"参数条贴在预览画面顶部（相对画面 y={mp.Y - vp.Y:0.#}）");
                Check(mp.X >= vp.X - 2 && mp.X < vp.X + videoView.ActualWidth, "参数条位于预览画面内部左侧");
            }
            catch (Exception ex) { Check(false, "参数条位置检查异常：" + ex.Message); }
        }
        else
        {
            Check(false, "未能定位预览画面或参数条");
        }
        Border? metaBar = metaTb is null ? null : FindVisualParent<Border>(metaTb);
        Check(metaBar is not null && metaBar.VerticalAlignment == VerticalAlignment.Top, "参数条容器贴顶对齐");
        Check(metaBar?.Background is SolidColorBrush mb && mb.Color.A > 0 && mb.Color.R < 40 && mb.Color.G < 40 && mb.Color.B < 40,
            "参数条使用半透明深色底，保证在画面上可读");
        Check(indexTb is not null && indexTb.HorizontalAlignment == HorizontalAlignment.Right, "序号靠参数条右侧显示");
        await ShotScreenAsync("uiv142_01_meta_bar");

        // 2) 播放控制条：上一帧 / 播放 / 下一帧 / 循环模式 / −1s / +1s / 倍速 的顺序与图标
        var playBtn = buttons.FirstOrDefault(b => ReferenceEquals(b.Command, cut.PlayPauseCommand));
        var stepBackBtn = buttons.FirstOrDefault(b => ReferenceEquals(b.Command, cut.StepBackCommand));
        var stepForwardBtn = buttons.FirstOrDefault(b => ReferenceEquals(b.Command, cut.StepForwardCommand));
        var modeBtn = buttons.FirstOrDefault(b => ReferenceEquals(b.Command, cut.CyclePlayModeCommand));
        var jumpBackBtn = buttons.FirstOrDefault(b => ReferenceEquals(b.Command, cut.JumpBackCommand));
        var jumpForwardBtn = buttons.FirstOrDefault(b => ReferenceEquals(b.Command, cut.JumpForwardCommand));
        Check(playBtn is not null && stepBackBtn is not null && stepForwardBtn is not null && modeBtn is not null
              && jumpBackBtn is not null && jumpForwardBtn is not null, "播放控制条按钮齐全（上一帧 / 播放 / 下一帧 / 循环 / −1s / +1s）");
        if (playBtn is null || stepBackBtn is null || stepForwardBtn is null || modeBtn is null) return;
        var bar = FindVisualParent<StackPanel>(playBtn);
        Check(bar is not null && bar.HorizontalAlignment == HorizontalAlignment.Center, "播放控制条居中");
        if (bar is null) return;
        int iBack = bar.Children.IndexOf(stepBackBtn), iPlay = bar.Children.IndexOf(playBtn), iFwd = bar.Children.IndexOf(stepForwardBtn);
        int iMode = bar.Children.IndexOf(modeBtn), iJb = bar.Children.IndexOf(jumpBackBtn), iJf = bar.Children.IndexOf(jumpForwardBtn);
        Check(iMode >= 0 && iBack > iMode && iPlay > iBack && iFwd > iPlay && iJb > iFwd && iJf > iJb,
            "按钮顺序为 循环模式（最左）→ 上一帧 → 播放 → 下一帧 → −1s → +1s");
        Check((stepBackBtn.Content as string) == "\uE892", "上一帧使用播放器上一帧图标（\\uE892）");
        Check((stepForwardBtn.Content as string) == "\uE893", "下一帧使用播放器下一帧图标（\\uE893）");
        Check(stepBackBtn.Width == 40 && stepBackBtn.Height == 40 && stepForwardBtn.Width == 40 && stepForwardBtn.Height == 40,
            "上一帧 / 下一帧为无边框大图标按钮");
        Check(playBtn.Width >= 48 && playBtn.Height >= 48, $"播放键为大圆按钮（{playBtn.Width}×{playBtn.Height}）");
        Check(modeBtn.Width == 40 && modeBtn.Height == 40, "循环模式按钮为纯图标按钮（40×40）");
        Check((modeBtn.Content as string) == cut.PlayModeGlyph && !string.IsNullOrEmpty(cut.PlayModeGlyph), "循环模式按钮只显示图标：" + cut.PlayModeGlyph);
        string modeBtnText = CollectText(modeBtn).Replace("|", "").Trim();
        Check(modeBtnText.Length > 0 && modeBtnText.Replace(cut.PlayModeGlyph, "").Length == 0, "循环模式按钮只含图标、不带任何文字");
        Check((modeBtn.ToolTip as string)?.Contains(cut.PlayModeText) == true, "循环模式按钮 ToolTip 说明当前模式：" + modeBtn.ToolTip);
        var combo = bar.Children.OfType<ComboBox>().FirstOrDefault();
        Check(combo is not null && bar.Children.IndexOf(combo) > iJf, "倍速下拉位于控制条最右侧");

        // 3) 保留 / 放弃：未选中也带绿色 / 红色语义色，选中后整块高亮
        var successBrush = _window.TryFindResource("SuccessBrush") as SolidColorBrush;
        var successSoftBrush = _window.TryFindResource("SuccessSoftBrush") as SolidColorBrush;
        var successBorderBrush = _window.TryFindResource("SuccessBorderBrush") as SolidColorBrush;
        var dangerBrush = _window.TryFindResource("DangerBrush") as SolidColorBrush;
        var dangerSoftBrush = _window.TryFindResource("DangerSoftBrush") as SolidColorBrush;
        var dangerBorderBrush = _window.TryFindResource("DangerBorderBrush") as SolidColorBrush;
        Check(successBrush is not null && successSoftBrush is not null && successBorderBrush is not null
              && dangerBrush is not null && dangerSoftBrush is not null && dangerBorderBrush is not null, "找到保留 / 放弃语义色资源");
        Check(keepBtn is not null && dropBtn is not null, "找到「保留」「放弃」按钮");
        if (keepBtn is null || dropBtn is null) return;
        Check(CollectText(keepBtn).Contains("\uE73E") && CollectText(dropBtn).Contains("\uE711"), "保留带勾 ✓、放弃带叉 ✕");
        Check(successSoftBrush is not null && BrushColorEquals(keepBtn.Background, successSoftBrush.Color), "未选中「保留」：绿色浅底");
        Check(successBrush is not null && BrushColorEquals(keepBtn.Foreground, successBrush.Color), "未选中「保留」：绿色文字");
        Check(successBorderBrush is not null && BrushColorEquals(keepBtn.BorderBrush, successBorderBrush.Color), "未选中「保留」：绿色描边");
        Check(dangerSoftBrush is not null && BrushColorEquals(dropBtn.Background, dangerSoftBrush.Color), "未选中「放弃」：红色浅底");
        Check(dangerBrush is not null && BrushColorEquals(dropBtn.Foreground, dangerBrush.Color), "未选中「放弃」：红色文字");
        Check(dangerBorderBrush is not null && BrushColorEquals(dropBtn.BorderBrush, dangerBorderBrush.Color), "未选中「放弃」：红色描边");
        await ShotScreenAsync("uiv142_02_choice_unselected");

        await FireAsync(() => cut.KeepOriginalCommand.Execute(null));
        await WaitUntilAsync(() => cut.IsKeepOriginalSelected, 5000, "记录保留决定");
        await Task.Delay(250);
        Check(successBrush is not null && BrushColorEquals(keepBtn.Background, successBrush.Color), "选中「保留」：整块绿色高亮");
        Check(dangerSoftBrush is not null && BrushColorEquals(dropBtn.Background, dangerSoftBrush.Color), "选中「保留」时「放弃」仍为红色浅底");
        await ShotScreenAsync("uiv142_03_keep_selected");

        await FireAsync(() => cut.DropOriginalCommand.Execute(null));
        await WaitUntilAsync(() => cut.IsDropOriginalSelected, 5000, "记录放弃决定");
        await Task.Delay(250);
        Check(dangerBrush is not null && BrushColorEquals(dropBtn.Background, dangerBrush.Color), "选中「放弃」：整块红色高亮");
        Check(successSoftBrush is not null && BrushColorEquals(keepBtn.Background, successSoftBrush.Color), "选中「放弃」时「保留」仍为绿色浅底");
        await ShotScreenAsync("uiv142_04_drop_selected");
    }
}
