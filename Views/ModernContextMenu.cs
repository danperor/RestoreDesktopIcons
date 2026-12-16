using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls.Primitives;
using WpfContextMenu = System.Windows.Controls.ContextMenu;

namespace RestoreDesktopIcons.Views;

/// <summary>
/// 现代 Fluent 风格 WPF 上下文菜单扩展属性与辅助构建器（与 ModernTrayMenuRenderer 保持统一视觉规范）：
/// 1. 通过附加属性 IsDanger 标记危险操作项（红色语义与淡红悬停胶囊）；
/// 2. 提供 CreateAttachedMenu 辅助方法，为按钮触发的弹出菜单自动补偿阴影外边距，实现与按钮边缘对齐。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class ModernContextMenu
{
    /// <summary>
    /// 与 ModernContextMenuStyles.xaml 中卡片阴影 Margin="10,8,10,12" 对应的边距常量
    /// </summary>
    internal const double ShadowMarginLeft = 10.0;
    internal const double ShadowMarginTop = 8.0;
    internal const double ShadowMarginBottom = 12.0;
    internal const double ButtonAnchorGap = 4.0;

    public static readonly DependencyProperty IsDangerProperty = DependencyProperty.RegisterAttached(
        "IsDanger",
        typeof(bool),
        typeof(ModernContextMenu),
        new FrameworkPropertyMetadata(false));

    public static bool GetIsDanger(DependencyObject element) =>
        (bool)element.GetValue(IsDangerProperty);

    public static void SetIsDanger(DependencyObject element, bool value) =>
        element.SetValue(IsDangerProperty, value);

    /// <summary>
    /// 创建挂靠在按钮上方或下方的现代 Fluent 上下文菜单，
    /// 自动抵消阴影透明留白，使可见卡片左侧与按钮左对齐并与按钮保持柔和间距。
    /// </summary>
    public static WpfContextMenu CreateAttachedMenu(UIElement placementTarget, PlacementMode placement)
    {
        double verticalOffset = placement switch
        {
            PlacementMode.Top => ShadowMarginBottom - ButtonAnchorGap,
            PlacementMode.Bottom => -(ShadowMarginTop - ButtonAnchorGap),
            _ => 0.0
        };

        return new WpfContextMenu
        {
            PlacementTarget = placementTarget,
            Placement = placement,
            HorizontalOffset = -ShadowMarginLeft,
            VerticalOffset = verticalOffset
        };
    }
}
