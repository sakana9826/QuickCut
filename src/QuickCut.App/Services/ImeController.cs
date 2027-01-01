using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Serilog;

namespace QuickCut.App.Services;

/// <summary>
/// 全局输入法控制（Win32 IMM32）：
/// 应用窗口默认与输入法解绑，按键直达窗口（英文直通），避免中文输入法弹候选框吞掉
/// Space / I / O / Enter / Esc 等单键快捷键；只有键盘焦点进入文本输入框
/// （TextBox / RichTextBox / 可编辑 ComboBox 的内部文本框）时才重新关联当前键盘布局的默认输入法
/// 并切到中文模式，离开文本框立即恢复英文直通。
/// </summary>
public static class ImeController
{
    private const uint IACE_DEFAULT = 0x0010;
    private const int IME_CMODE_NATIVE = 0x0001;
    private const int WM_INPUTLANGCHANGE = 0x0051;

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmAssociateContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmAssociateContextEx(IntPtr hWnd, IntPtr hIMC, uint dwFlags);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmGetConversionStatus(IntPtr hIMC, out int conversion, out int sentence);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmSetConversionStatus(IntPtr hIMC, int conversion, int sentence);

    [DllImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmSetOpenStatus(IntPtr hIMC, bool fOpen);

    private static bool _installed;

    /// <summary>各窗口（hwnd）当前的输入法状态：true = 已启用（中文），false = 英文直通。</summary>
    private static readonly Dictionary<IntPtr, bool> ImeStates = new();

    private static readonly Dictionary<IntPtr, HwndSource> HookedWindows = new();

    /// <summary>在应用启动、创建任何窗口之前调用一次。</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        try
        {
            // 所有窗口（主窗口、设置 / 标签管理 / 新建任务 / 片段确认 / 消息弹窗）加载时挂接，之后激活 / 切换输入法时自动同步
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(OnWindowLoaded), true);
            // 所有文本输入控件（TextBox / RichTextBox / 可编辑 ComboBox 内部文本框）获得焦点时才启用输入法
            EventManager.RegisterClassHandler(typeof(TextBoxBase), Keyboard.GotKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(OnTextGotFocus), true);
            EventManager.RegisterClassHandler(typeof(TextBoxBase), Keyboard.LostKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(OnTextLostFocus), true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "安装输入法控制失败");
        }
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window w) return;
        try
        {
            SyncWindow(w);
            w.Activated -= OnWindowActivated;
            w.Activated += OnWindowActivated;
            w.Closed -= OnWindowClosed;
            w.Closed += OnWindowClosed;

            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd != IntPtr.Zero && !HookedWindows.ContainsKey(hwnd) &&
                HwndSource.FromHwnd(hwnd) is { } source)
            {
                source.AddHook(WndProc);
                HookedWindows[hwnd] = source;
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "挂接输入法控制失败");
        }
    }

    /// <summary>
    /// 窗口激活时延迟到消息处理完再同步，避免在激活过程中调用 IMM 干扰键盘焦点。
    /// </summary>
    private static void OnWindowActivated(object? sender, EventArgs e)
    {
        if (sender is not Window w) return;
        w.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => SyncWindow(w)));
    }

    private static void OnWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not Window w) return;
        try
        {
            w.Activated -= OnWindowActivated;
            w.Closed -= OnWindowClosed;
            var hwnd = new WindowInteropHelper(w).Handle;
            if (HookedWindows.Remove(hwnd, out var source))
                source.RemoveHook(WndProc);
            ImeStates.Remove(hwnd);
        }
        catch { /* 忽略 */ }
    }

    /// <summary>用户切换输入法 / 键盘布局时重新同步（英文直通或文本框中文模式）。</summary>
    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_INPUTLANGCHANGE)
        {
            try
            {
                if (HookedWindows.TryGetValue(hwnd, out var source) && source.RootVisual is Window w)
                {
                    w.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        // 输入法 / 键盘布局变了：文本框里按新布局重新切到中文，其他位置继续保持英文直通
                        if (Keyboard.FocusedElement is TextBoxBase tb && Window.GetWindow(tb) == w)
                            EnableIme(hwnd, force: true);
                        else
                            DisableIme(hwnd);
                    }));
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "切换输入法后同步失败");
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>按当前焦点同步窗口的输入法状态：焦点在文本框才启用，否则英文直通。</summary>
    private static void SyncWindow(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var focused = Keyboard.FocusedElement as DependencyObject;
            if (focused is TextBoxBase && Window.GetWindow(focused) == window)
                EnableIme(hwnd);
            else
                DisableIme(hwnd);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "同步窗口输入法状态失败");
        }
    }

    private static void OnTextGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not DependencyObject d) return;
        try
        {
            var hwnd = GetHwnd(d);
            if (hwnd == IntPtr.Zero) return;
            // WPF 层也同步标记为允许输入法（粗剪页等曾用 InputMethod.SetIsInputMethodEnabled 关闭）
            InputMethod.SetIsInputMethodEnabled(d, true);
            EnableIme(hwnd);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "启用输入法失败");
        }
    }

    private static void OnTextLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not DependencyObject d) return;
        try
        {
            var hwnd = GetHwnd(d);
            if (hwnd == IntPtr.Zero) return;
            // 焦点只是在同一窗口的两个文本输入框之间移动时保持启用
            if (e.NewFocus is DependencyObject next && GetHwnd(next) == hwnd) return;
            DisableIme(hwnd);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "关闭输入法失败");
        }
    }

    private static IntPtr GetHwnd(DependencyObject d)
    {
        if (PresentationSource.FromVisual(d as Visual) is HwndSource src && src.Handle != IntPtr.Zero)
            return src.Handle;
        var window = Window.GetWindow(d);
        return window is null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
    }

    /// <summary>启用输入法：重新关联当前键盘布局的默认输入法上下文，并切到中文模式。</summary>
    private static void EnableIme(IntPtr hwnd, bool force = false)
    {
        if (!force && ImeStates.TryGetValue(hwnd, out var enabled) && enabled) return;
        ImeStates[hwnd] = true;
        try
        {
            // 即使用户切换过输入法 / 键盘布局，IACE_DEFAULT 也能拿到当前布局最新的默认上下文
            ImmAssociateContextEx(hwnd, IntPtr.Zero, IACE_DEFAULT);
            var himc = ImmGetContext(hwnd);
            if (himc != IntPtr.Zero)
            {
                ImmGetConversionStatus(himc, out _, out int sentence);
                ImmSetConversionStatus(himc, IME_CMODE_NATIVE, sentence);
                ImmSetOpenStatus(himc, true);
                ImmReleaseContext(hwnd, himc);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "启用输入法失败");
        }
        Log.Debug("输入法：焦点进入文本框，已启用中文输入法（hwnd={Hwnd}）", hwnd);
    }

    /// <summary>关闭输入法：解除窗口与输入法上下文的关联，按键不再被输入法拦截（英文直通）。</summary>
    private static void DisableIme(IntPtr hwnd)
    {
        if (ImeStates.TryGetValue(hwnd, out var enabled) && !enabled) return;
        ImeStates[hwnd] = false;
        try
        {
            ImmAssociateContext(hwnd, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "关闭输入法失败");
        }
        Log.Debug("输入法：已切换为英文直通（hwnd={Hwnd}）", hwnd);
    }
}
