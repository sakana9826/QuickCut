using System.Windows.Controls;

namespace QuickCut.App.Views;

/// <summary>设置面板：供设置窗（兼容旧自动化）与右侧设置抽屉共用，复用 SettingsViewModel。</summary>
public partial class SettingsPanel : UserControl
{
    public SettingsPanel() => InitializeComponent();
}
