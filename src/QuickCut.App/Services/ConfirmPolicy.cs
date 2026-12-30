namespace QuickCut.App.Services;

/// <summary>
/// 确认弹窗抑制策略：
/// - SuppressBySettings：设置中持久保存的「跳过确认弹窗」开关；
/// - SuppressForSession：在任意确认弹窗中勾选「本次软件运行期间不再弹出」后的会话级开关（重启后恢复）。
/// 仅影响二次确认弹窗，错误提示（Info）不受影响。
/// </summary>
public static class ConfirmPolicy
{
    public static bool SuppressForSession { get; set; }
    public static Func<bool>? SuppressBySettings { get; set; }
    public static bool IsSuppressed => SuppressForSession || (SuppressBySettings?.Invoke() ?? false);

    public static void ResetSession() => SuppressForSession = false;
}
