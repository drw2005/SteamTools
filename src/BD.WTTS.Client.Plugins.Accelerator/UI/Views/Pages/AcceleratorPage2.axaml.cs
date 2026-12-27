using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BD.WTTS.UI.Views.Pages;

/// <summary>
/// GitHub 加速页面（裁剪版精简界面）。
/// </summary>
public partial class AcceleratorPage2 : PageBase<AcceleratorPageViewModel>
{
    public AcceleratorPage2()
    {
        // TabStrip 有 BUG 会导致界面初始化后值被重置，所以这里先保存一下
        var mode = ProxySettings.ProxyMode.Value;

        InitializeComponent();
        this.SetViewModel<AcceleratorPageViewModel>(true);

        // 重置回保存的值
        ProxySettings.ProxyMode.Value = mode;
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
    }
}
