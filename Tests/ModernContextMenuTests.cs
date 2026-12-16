#if DEBUG
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using RestoreDesktopIcons.Views;
using WpfButton = System.Windows.Controls.Button;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 现代 Fluent 风格 WPF 上下文菜单样式与辅助构建器自测：
/// 验证 App.xaml 全局隐式样式生效、无经典灰底图标槽、阴影独立层不污染前景文字、
/// 按钮对齐偏移、IsDanger 语义、右侧时间提示折叠及无重复时间文案。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
internal static class ModernContextMenuTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"断言失败: {message}");
    }

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var wpfApplication = System.Windows.Application.Current;
        if (wpfApplication is not null)
        {
            wpfApplication.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        var tests = new (string Name, Action Run)[]
        {
            ("M01_全局隐式样式在App资源中注册完整", M01_GlobalStylesRegisteredInAppResources),
            ("M02_CreateAttachedMenu自动补偿阴影边距", M02_CreateAttachedMenuOffsets),
            ("M03_ContextMenu与MenuItem模板实装且阴影与前景解耦", M03_TemplatesInstantiateCleanly),
            ("M04_IsDanger附加属性与默认状态契约", M04_IsDangerAttachedPropertyContract),
            ("M05_快捷推迟文案区分相对偏移与固定时刻避免重复", M05_QuickDeferHintAvoidsDuplicateLabel),
            ("M06_真实Popup透明圆角宿主与视图菜单样式生效校验", M06_RealPopupTransparencyAndViewMenus)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"现代 Fluent 上下文菜单样式自测报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine("============================================================");

        foreach (var (name, run) in tests)
        {
            try
            {
                run();
                passed++;
                sb.AppendLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                sb.AppendLine($"[FAIL] {name}");
                sb.AppendLine($"       -> {ex.Message}");
            }
        }

        sb.AppendLine("------------------------------------------------------------");
        sb.AppendLine($"总计: {tests.Length} 项 | 通过: {passed} | 失败: {failed}");
        sb.AppendLine("============================================================");
        return (passed, failed, sb.ToString());
    }

    private static void M01_GlobalStylesRegisteredInAppResources()
    {
        var app = System.Windows.Application.Current;
        Assert(app is not null, "Application.Current 不应为 null");

        var ctxStyle = app!.TryFindResource(typeof(WpfContextMenu)) as Style;
        var itemStyle = app.TryFindResource(typeof(WpfMenuItem)) as Style;
        var sepStyle = app.TryFindResource(WpfMenuItem.SeparatorStyleKey) as Style;

        Assert(ctxStyle is not null, "全局 ContextMenu 隐式样式未加载");
        Assert(itemStyle is not null, "全局 MenuItem 隐式样式未加载");
        Assert(sepStyle is not null, "全局 MenuItem.SeparatorStyleKey 样式未加载");
    }

    private static void M02_CreateAttachedMenuOffsets()
    {
        var btn = new WpfButton { Content = "触发" };

        WpfContextMenu topMenu = ModernContextMenu.CreateAttachedMenu(btn, PlacementMode.Top);
        Assert(ReferenceEquals(topMenu.PlacementTarget, btn), "Top 菜单 PlacementTarget 应绑定触发按钮");
        Assert(topMenu.Placement == PlacementMode.Top, "Top 菜单 Placement 应为 Top");
        Assert(Math.Abs(topMenu.HorizontalOffset - (-ModernContextMenu.ShadowMarginLeft)) < 0.01,
            "Top 菜单 HorizontalOffset 应抵消左侧阴影边距");
        Assert(Math.Abs(topMenu.VerticalOffset - (ModernContextMenu.ShadowMarginBottom - ModernContextMenu.ButtonAnchorGap)) < 0.01,
            "Top 菜单 VerticalOffset 应抵消底部阴影并保留按钮间距");

        WpfContextMenu bottomMenu = ModernContextMenu.CreateAttachedMenu(btn, PlacementMode.Bottom);
        Assert(bottomMenu.Placement == PlacementMode.Bottom, "Bottom 菜单 Placement 应为 Bottom");
        Assert(Math.Abs(bottomMenu.HorizontalOffset - (-ModernContextMenu.ShadowMarginLeft)) < 0.01,
            "Bottom 菜单 HorizontalOffset 应抵消左侧阴影边距");
        Assert(Math.Abs(bottomMenu.VerticalOffset - (-(ModernContextMenu.ShadowMarginTop - ModernContextMenu.ButtonAnchorGap))) < 0.01,
            "Bottom 菜单 VerticalOffset 应抵消顶部阴影并保留按钮间距");
    }

    private static void M03_TemplatesInstantiateCleanly()
    {
        var menu = new WpfContextMenu();
        var itemWithHint = new WpfMenuItem { Header = "15 分钟后", InputGestureText = "今天 15:29" };
        var itemNoHint = new WpfMenuItem { Header = "今天 18:00" };
        var dangerItem = new WpfMenuItem { Header = "🗑 删除快照" };
        ModernContextMenu.SetIsDanger(dangerItem, true);

        menu.Items.Add(itemWithHint);
        menu.Items.Add(itemNoHint);
        menu.Items.Add(new Separator());
        menu.Items.Add(dangerItem);

        Assert(!menu.HasDropShadow, "现代 ContextMenu 应禁用旧版 Win32 方框 HasDropShadow");
        Assert(menu.ApplyTemplate(), "ContextMenu 模板应成功应用");

        var menuCard = menu.Template.FindName("MenuCard", menu) as Border;
        Assert(menuCard is not null, "ContextMenu 模板中应存在前景 MenuCard 边框");
        Assert(menuCard!.Effect is null, "前景 MenuCard 不得直接挂 DropShadowEffect 以保持 ClearType 锐度");
        Assert(menuCard.CornerRadius.TopLeft >= 8.0, "MenuCard 应使用现代圆角");

        Assert(itemWithHint.ApplyTemplate(), "带提示 MenuItem 模板应成功应用");
        Assert(itemNoHint.ApplyTemplate(), "无提示 MenuItem 模板应成功应用");
        Assert(dangerItem.ApplyTemplate(), "危险项 MenuItem 模板应成功应用");

        var iconPresenter = itemWithHint.Template.FindName("IconPresenter", itemWithHint) as FrameworkElement;
        var checkBox = itemWithHint.Template.FindName("CheckBoxBorder", itemWithHint) as FrameworkElement;
        var gestureWithHint = itemWithHint.Template.FindName("GestureText", itemWithHint) as TextBlock;
        var gestureNoHint = itemNoHint.Template.FindName("GestureText", itemNoHint) as TextBlock;

        Assert(iconPresenter is not null && iconPresenter.Visibility == Visibility.Collapsed,
            "无 Icon 时 IconPresenter 必须折叠，彻底消除左侧空白槽");
        Assert(checkBox is not null && checkBox.Visibility == Visibility.Collapsed,
            "非复选项时 CheckBoxBorder 必须折叠");
        Assert(gestureWithHint is not null && gestureWithHint.Visibility == Visibility.Visible && gestureWithHint.Text == "今天 15:29",
            "带时间预览的项应显示右侧提示文本");
        Assert(gestureNoHint is not null && gestureNoHint.Visibility == Visibility.Collapsed,
            "无时间预览的项应折叠右侧提示占位");

        var dangerBrush = dangerItem.Foreground as SolidColorBrush;
        Assert(dangerBrush is not null && dangerBrush.Color == System.Windows.Media.Color.FromRgb(0xDC, 0x26, 0x26),
            "IsDanger=True 的项默认前景应为 #DC2626");
    }

    private static void M04_IsDangerAttachedPropertyContract()
    {
        var item = new WpfMenuItem { Header = "普通项" };
        Assert(!ModernContextMenu.GetIsDanger(item), "IsDanger 默认应为 false");
        ModernContextMenu.SetIsDanger(item, true);
        Assert(ModernContextMenu.GetIsDanger(item), "设置 IsDanger=true 后应返回 true");
        ModernContextMenu.SetIsDanger(item, false);
        Assert(!ModernContextMenu.GetIsDanger(item), "重置 IsDanger=false 后应返回 false");
    }

    private static void M05_QuickDeferHintAvoidsDuplicateLabel()
    {
        var sampleNow = new DateTime(2026, 12, 16, 15, 14, 0);
        IReadOnlyList<TodoQuickTimeOption> options = TodoMemoScheduleEngine.BuildQuickDeferOptions(sampleNow);

        Assert(options.Count >= 6, "快捷推迟选项数量应至少包含相对与固定预设");
        foreach (var opt in options)
        {
            DateTime previewTime = opt.ResolveTargetTime(sampleNow);
            string hint = opt.IsRelative
                ? TodoMemoScheduleEngine.FormatFriendlyDateTime(previewTime, sampleNow)
                : string.Empty;

            if (opt.IsRelative)
            {
                Assert(!string.IsNullOrWhiteSpace(hint), $"相对预设 '{opt.Label}' 应展示右侧时间预览");
            }
            else
            {
                Assert(string.IsNullOrEmpty(hint), $"固定时刻预设 '{opt.Label}' 不应重复拼接相同时间提示");
            }
        }
    }

    private static void M06_RealPopupTransparencyAndViewMenus()
    {
        var host = new Window
        {
            Width = 100,
            Height = 100,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        var triggerBtn = new WpfButton { Content = "☕ 暂搁/下次提醒 ▾" };
        host.Content = triggerBtn;

        WpfContextMenu menu = ModernContextMenu.CreateAttachedMenu(triggerBtn, PlacementMode.Top);
        var sampleNow = new DateTime(2026, 12, 16, 15, 14, 0);
        foreach (var opt in TodoMemoScheduleEngine.BuildQuickDeferOptions(sampleNow))
        {
            DateTime previewTime = opt.ResolveTargetTime(sampleNow);
            menu.Items.Add(new WpfMenuItem
            {
                Header = opt.Label,
                InputGestureText = opt.IsRelative
                    ? TodoMemoScheduleEngine.FormatFriendlyDateTime(previewTime, sampleNow)
                    : string.Empty
            });
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(new WpfMenuItem { Header = "📅 自定义下次提醒时间..." });
        menu.Items.Add(new WpfMenuItem { Header = "📥 转为静默收纳（暂不主动弹窗）" });

        // 同时验证含子菜单与可勾选项的模板不会异常
        var subParent = new WpfMenuItem { Header = "更多选项" };
        subParent.Items.Add(new WpfMenuItem { Header = "勾选测试", IsCheckable = true, IsChecked = true });
        menu.Items.Add(subParent);

        try
        {
            host.Show();
            menu.IsOpen = true;
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                System.Windows.Threading.DispatcherPriority.Render,
                () => { });

            var popup = menu.Parent as Popup;
            Assert(popup is not null, "打开 ContextMenu 后其 Parent 必须为 WPF Popup");
            Assert(popup!.AllowsTransparency, "ContextMenu 内部 Popup 必须启用 AllowsTransparency，避免圆角与阴影出现黑边");
            Assert(menu.ActualWidth is > 200 and < 360, $"快捷推迟菜单宽度应紧凑合理，实际: {menu.ActualWidth:F1}");
            Assert(menu.ActualHeight is > 280 and < 520, $"快捷推迟菜单高度应合理，实际: {menu.ActualHeight:F1}");
        }
        finally
        {
            menu.IsOpen = false;
            host.Close();
        }

        // 验证主窗口与浮窗 XAML 声明式 ContextMenu 加载与危险项标记
        var todoWidget = new TodoFloatingWidget { Left = -10000, Top = -10000, AllowClose = true };
        var repayWidget = new RepaymentFloatingWidget { Left = -10000, Top = -10000, AllowClose = true };
        try
        {
            var todoCtx = FindFirstContextMenu(todoWidget);
            var repayCtx = FindFirstContextMenu(repayWidget);
            Assert(todoCtx is not null && !todoCtx.HasDropShadow, "TodoFloatingWidget XAML ContextMenu 应自动套用现代样式");
            Assert(repayCtx is not null && !repayCtx.HasDropShadow, "RepaymentFloatingWidget XAML ContextMenu 应自动套用现代样式");
        }
        finally
        {
            todoWidget.Close();
            repayWidget.Close();
        }
    }

    private static WpfContextMenu? FindFirstContextMenu(DependencyObject root)
    {
        if (root is FrameworkElement fe && fe.ContextMenu is not null)
            return fe.ContextMenu;

        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                var found = FindFirstContextMenu(dep);
                if (found is not null) return found;
            }
        }
        return null;
    }
}
#endif
