using System.Windows.Controls;

namespace QuickCut.App.Views;

/// <summary>标签管理面板：供标签管理窗（兼容旧自动化）与右侧标签抽屉共用，复用 TagManagerViewModel。</summary>
public partial class TagManagerPanel : UserControl
{
    public TagManagerPanel() => InitializeComponent();
}
