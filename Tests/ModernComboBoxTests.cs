#if DEBUG
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using RestoreDesktopIcons.Views;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfComboBoxItem = System.Windows.Controls.ComboBoxItem;
using WpfScrollBar = System.Windows.Controls.Primitives.ScrollBar;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfTextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 现代 Fluent 风格 WPF ComboBox 全局样式自测：
/// 验证隐式样式加载、只读/可编辑双模板切换、DisplayMemberPath、长列表细滚动条、
/// Popup 透明圆角与独立阴影层、左侧 Fluent 选中指示条、禁用态与多视图实装兼容性。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
internal static class ModernComboBoxTests
{
    private sealed record SampleDevice(string DeviceId, string Name);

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
            ("B01_全局ComboBox与ComboBoxItem隐式样式注册完整", B01_GlobalStylesRegisteredInAppResources),
            ("B02_只读ComboBox透明圆角Popup与DisplayMemberPath及细滚动条校验", B02_ReadOnlyPopupDisplayMemberAndScrollBar),
            ("B03_可编辑ComboBox输入联动TextChanged与下拉共存", B03_EditableComboBoxTypingAndDropDown),
            ("B04_只读与可编辑ComboBox禁用态语义色正确", B04_DisabledStateMutedForeground),
            ("B05_各业务弹窗ComboBox实例与PauseDialog琥珀样式互不冲突", B05_AllDialogsInstantiateCleanly)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"现代 Fluent ComboBox 全局样式自测报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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

    private static void B01_GlobalStylesRegisteredInAppResources()
    {
        var app = System.Windows.Application.Current;
        Assert(app is not null, "Application.Current 不应为 null");

        var comboStyle = app!.TryFindResource(typeof(WpfComboBox)) as Style;
        var itemStyle = app.TryFindResource(typeof(WpfComboBoxItem)) as Style;

        Assert(comboStyle is not null, "全局 ComboBox 隐式样式未加载");
        Assert(itemStyle is not null, "全局 ComboBoxItem 隐式样式未加载");

        var probeCombo = new WpfComboBox();
        var probeItem = new WpfComboBoxItem { Content = "120 秒 (2分)" };
        probeCombo.Items.Add(probeItem);
        var host = CreateOffscreenHost(probeCombo);
        try
        {
            host.Show();
            FlushRender();
            Assert(probeCombo.FocusVisualStyle is null, "ComboBox 应移除经典虚线 FocusVisualStyle");
            Assert(probeItem.FocusVisualStyle is null, "ComboBoxItem 应移除经典虚线 FocusVisualStyle");
        }
        finally
        {
            host.Close();
        }
    }

    private static void B02_ReadOnlyPopupDisplayMemberAndScrollBar()
    {
        var devices = Enumerable.Range(1, 24)
            .Select(i => new SampleDevice($"dev-{i}", $"摄像头设备 #{i:D2}"))
            .ToList();

        var combo = new WpfComboBox
        {
            Width = 180,
            Height = 28,
            FontSize = 12,
            DisplayMemberPath = nameof(SampleDevice.Name),
            SelectedValuePath = nameof(SampleDevice.DeviceId),
            ItemsSource = devices,
            SelectedIndex = 2
        };

        var host = CreateOffscreenHost(combo);
        try
        {
            host.Show();
            FlushRender();

            combo.ApplyTemplate();
            Assert(combo.Template is not null, "只读 ComboBox 模板应已加载");
            var popup = combo.Template!.FindName("PART_Popup", combo) as Popup;
            var dropDownBorder = combo.Template.FindName("DropDownBorder", combo) as Border;
            var scrollViewer = combo.Template.FindName("DropDownScrollViewer", combo) as ScrollViewer;

            Assert(popup is not null && popup.AllowsTransparency, "ComboBox 下拉 Popup 必须启用 AllowsTransparency 防止黑边");
            Assert(dropDownBorder is not null && dropDownBorder.Effect is null, "前景 DropDownBorder 不得直接挂 DropShadowEffect");
            Assert(dropDownBorder!.CornerRadius.TopLeft >= 8.0, "DropDownBorder 应为现代圆角卡片");
            Assert(scrollViewer is not null, "下拉列表应存在 DropDownScrollViewer");

            combo.IsDropDownOpen = true;
            FlushRender();

            scrollViewer!.ApplyTemplate();
            Assert(scrollViewer.Template is not null, "DropDownScrollViewer 模板应已加载");
            var contentPresenter = scrollViewer.Template!.FindName("PART_ScrollContentPresenter", scrollViewer) as ScrollContentPresenter;
            var vBar = scrollViewer.Template.FindName("PART_VerticalScrollBar", scrollViewer) as WpfScrollBar;
            Assert(contentPresenter is not null, "ScrollViewer 必须声明 PART_ScrollContentPresenter 以支持虚拟化滚动");
            Assert(vBar is not null && vBar.Width <= 10, "下拉列表滚动条应为现代纤细样式");

            var selectedContainer = combo.ItemContainerGenerator.ContainerFromIndex(2) as WpfComboBoxItem;
            var unselectedContainer = combo.ItemContainerGenerator.ContainerFromIndex(0) as WpfComboBoxItem;
            Assert(selectedContainer is not null && unselectedContainer is not null, "可见区间内选项容器应已生成");
            selectedContainer!.ApplyTemplate();
            unselectedContainer!.ApplyTemplate();
            Assert(selectedContainer.Template is not null && unselectedContainer.Template is not null, "ComboBoxItem 模板应已加载");

            var selectedPill = selectedContainer.Template!.FindName("SelectedPill", selectedContainer) as FrameworkElement;
            var unselectedPill = unselectedContainer.Template!.FindName("SelectedPill", unselectedContainer) as FrameworkElement;
            Assert(selectedPill is not null && selectedPill.Visibility == Visibility.Visible, "选中项应展示左侧主题蓝短胶囊指示条");
            Assert(unselectedPill is not null && unselectedPill.Visibility == Visibility.Collapsed, "未选中项左侧指示条应折叠");
        }
        finally
        {
            combo.IsDropDownOpen = false;
            host.Close();
        }
    }

    private static void B03_EditableComboBoxTypingAndDropDown()
    {
        var combo = new WpfComboBox
        {
            Width = 64,
            Height = 32,
            FontSize = 12,
            IsEditable = true
        };
        for (int h = 0; h < 24; h++)
            combo.Items.Add(h.ToString("D2"));

        int textChangedCount = 0;
        combo.AddHandler(WpfTextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => textChangedCount++));

        var host = CreateOffscreenHost(combo);
        try
        {
            host.Show();
            FlushRender();

            combo.ApplyTemplate();
            Assert(combo.Template is not null, "可编辑 ComboBox 模板应已加载");
            var editBox = combo.Template!.FindName("PART_EditableTextBox", combo) as WpfTextBox;
            var popup = combo.Template.FindName("PART_Popup", combo) as Popup;

            Assert(editBox is not null, "IsEditable=True 模板必须提供 PART_EditableTextBox");
            Assert(popup is not null && popup.AllowsTransparency, "可编辑 ComboBox 下拉 Popup 必须启用 AllowsTransparency");

            combo.Text = "09";
            FlushRender();
            Assert(editBox!.Text == "09", $"ComboBox.Text 应同步到 PART_EditableTextBox，实际: '{editBox.Text}'");

            editBox.Text = "18";
            FlushRender();
            Assert(combo.Text == "18", $"编辑 PART_EditableTextBox 应回写 ComboBox.Text，实际: '{combo.Text}'");
            Assert(textChangedCount > 0, "编辑 PART_EditableTextBox 必须正常触发 TextBoxBase.TextChanged 路由事件");

            combo.IsDropDownOpen = true;
            FlushRender();
            Assert(combo.IsDropDownOpen, "可编辑 ComboBox 下拉列表应可正常展开");
        }
        finally
        {
            combo.IsDropDownOpen = false;
            host.Close();
        }
    }

    private static void B04_DisabledStateMutedForeground()
    {
        var readOnlyCombo = new WpfComboBox { Width = 120, Height = 28, IsEnabled = false };
        var editableCombo = new WpfComboBox { Width = 64, Height = 30, IsEditable = true, IsEnabled = false };
        var panel = new StackPanel();
        panel.Children.Add(readOnlyCombo);
        panel.Children.Add(editableCombo);

        var host = CreateOffscreenHost(panel);
        try
        {
            host.Show();
            FlushRender();

            var roFg = readOnlyCombo.Foreground as SolidColorBrush;
            var edFg = editableCombo.Foreground as SolidColorBrush;
            Assert(roFg is not null && roFg.Color == System.Windows.Media.Color.FromRgb(0x94, 0xA3, 0xB8),
                "禁用态只读 ComboBox 前景应为柔和灰 #94A3B8");
            Assert(edFg is not null && edFg.Color == System.Windows.Media.Color.FromRgb(0x94, 0xA3, 0xB8),
                "禁用态可编辑 ComboBox 前景应为柔和灰 #94A3B8");
        }
        finally
        {
            host.Close();
        }
    }

    private static void B05_AllDialogsInstantiateCleanly()
    {
        var deferDialog = new TodoDeferTimeDialog("样式测试", DateTime.Now.AddHours(1), showSilentButton: true)
        {
            Left = -10000,
            Top = -10000
        };
        var editDialog = new TodoItemEditDialog(null)
        {
            Left = -10000,
            Top = -10000
        };
        var quickDialog = new TodoQuickAddWindow
        {
            Left = -10000,
            Top = -10000
        };
        var repayDialog = new RepaymentItemEditDialog(null)
        {
            Left = -10000,
            Top = -10000
        };
        var pauseDialog = new SmartLockPauseDialog
        {
            Left = -10000,
            Top = -10000
        };

        try
        {
            Assert(CountLogicalComboBoxes(deferDialog) == 2, "TodoDeferTimeDialog 应包含 2 个 ComboBox");
            Assert(CountLogicalComboBoxes(editDialog) == 7, "TodoItemEditDialog 应包含 7 个 ComboBox");
            Assert(CountLogicalComboBoxes(quickDialog) == 2, "TodoQuickAddWindow 应包含 2 个 ComboBox");
            Assert(CountLogicalComboBoxes(repayDialog) == 3, "RepaymentItemEditDialog 应包含 3 个 ComboBox");
            Assert(CountLogicalComboBoxes(pauseDialog) == 1, "SmartLockPauseDialog 应包含 1 个独立琥珀风格 ComboBox");
        }
        finally
        {
            deferDialog.Close();
            editDialog.Close();
            quickDialog.Close();
            repayDialog.Close();
            pauseDialog.Close();
        }
    }

    private static Window CreateOffscreenHost(object content) => new()
    {
        Width = 300,
        Height = 140,
        Left = -10000,
        Top = -10000,
        ShowInTaskbar = false,
        ShowActivated = false,
        Content = content
    };

    private static void FlushRender()
    {
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
            System.Windows.Threading.DispatcherPriority.Render,
            () => { });
    }

    private static int CountLogicalComboBoxes(DependencyObject root)
    {
        int count = root is WpfComboBox ? 1 : 0;
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
                count += CountLogicalComboBoxes(dep);
        }
        return count;
    }
}
#endif
