#if DEBUG
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using RestoreDesktopIcons.Views;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 暂停对话框 Owner 崩溃根因实证：--minimized 启动时主窗口从未 Show，没有 Win32 句柄，
/// 直接设为 Owner 必抛 InvalidOperationException；EnsureHandle 补建句柄后 Owner 关系恢复合法。
/// 对照实验证明 EnsureHandle 不影响后续 Show/Hide 生命周期；曾 Show 后 Hide 的窗口句柄保留，仍是合法 Owner。
/// 测试窗口均位于屏幕外，不产生视觉干扰；入口固定 OnExplicitShutdown 隔离默认关闭模式污染。
/// </summary>
internal static class SmartLockPauseDialogOwnerTest
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"断言失败: {message}");
    }

    private static Window CreateOwner() => new()
    {
        Width = 10,
        Height = 10,
        Left = -10000,
        Top = -10000,
        ShowInTaskbar = false
    };

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var wpfApplication = System.Windows.Application.Current;
        if (wpfApplication is not null)
        {
            wpfApplication.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        var tests = new (string Name, Action Run)[]
        {
            ("W01_从未显示主窗口设Owner必现异常_补建句柄后合法", W01_NeverShownOwnerReproAndHandleFix),
            ("W02_Show后Hide主窗口句柄保留_Owner直接合法且AttachOwner幂等", W02_ShownThenHiddenOwnerKeepsHandle),
            ("W03_暂停对话框AttachOwner契约为未显示owner补建句柄", W03_AttachOwnerContract),
            ("W04_可见主窗口保持WPF_Owner与CenterOwner定位", W04_VisibleOwnerKeepsWpfOwnerAndCenterOwner),
            ("W05_EnsureHandle后Show正常显示_句柄复用且事件不重复", W05_ShowAfterEnsureHandleReusesHandle)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"暂停对话框 Owner 根因实证自测报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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

    private static void W01_NeverShownOwnerReproAndHandleFix()
    {
        var owner = CreateOwner();
        var dialog = new Window();
        try
        {
            Assert(new WindowInteropHelper(owner).Handle == IntPtr.Zero,
                "复现前提：从未 Show 的窗口不应有 Win32 句柄");
            bool threw = false;
            try { dialog.Owner = owner; }
            catch (InvalidOperationException) { threw = true; }
            Assert(threw, "未显示且无句柄的 owner 必须复现原始 InvalidOperationException，否则根因定位不成立");

            new WindowInteropHelper(owner).EnsureHandle();
            Assert(new WindowInteropHelper(owner).Handle != IntPtr.Zero, "EnsureHandle 必须真正创建 Win32 句柄");
            Assert(!owner.IsVisible, "补建句柄不得把最小化启动的主窗口显示出来");
            dialog.Owner = owner;
            Assert(ReferenceEquals(dialog.Owner, owner), "补建句柄后 Owner 必须可正常设置，模态关系不再被丢弃");
        }
        finally
        {
            dialog.Close();
            owner.Close();
        }
    }

    private static void W02_ShownThenHiddenOwnerKeepsHandle()
    {
        var owner = CreateOwner();
        var dialog = new SmartLockPauseDialog();
        var dialog2 = new SmartLockPauseDialog();
        try
        {
            owner.Show();
            owner.Hide();
            IntPtr handle = new WindowInteropHelper(owner).Handle;
            Assert(handle != IntPtr.Zero,
                "干净环境下 WPF 正常行为：Hide 只隐藏窗口，不销毁 Win32 句柄");

            dialog.Owner = owner;
            Assert(ReferenceEquals(dialog.Owner, owner),
                "Show 后 Hide 的主窗口句柄仍在，可直接设 Owner；正常启动关闭到托盘后点自定义暂停本就不会崩溃");
            Assert(!owner.IsVisible, "前置条件：owner 当前处于隐藏状态");

            SmartLockPauseDialog.AttachOwner(dialog2, owner);
            Assert(ReferenceEquals(dialog2.Owner, owner),
                "AttachOwner 对已隐藏但有句柄的 owner 必须幂等合法，EnsureHandle 不得破坏既有句柄");
            Assert(new WindowInteropHelper(owner).Handle == handle, "AttachOwner 后 owner 句柄保持不变");
            Assert(!owner.IsVisible, "AttachOwner 不得把隐藏的主窗口重新显示");
        }
        finally
        {
            dialog.Close();
            dialog2.Close();
            owner.Close();
        }
    }

    private static void W03_AttachOwnerContract()
    {
        var owner = CreateOwner();
        var dialog = new SmartLockPauseDialog();
        try
        {
            SmartLockPauseDialog.AttachOwner(dialog, null);
            Assert(dialog.Owner is null, "owner 为 null 时保持无 Owner，不得补建任何句柄");

            SmartLockPauseDialog.AttachOwner(dialog, owner);
            Assert(ReferenceEquals(dialog.Owner, owner), "从未显示的 owner 经 AttachOwner 补建句柄后必须可直接设为 Owner");
            Assert(!owner.IsVisible, "AttachOwner 不得显示主窗口");
        }
        finally
        {
            dialog.Close();
            owner.Close();
        }
    }
    private static void W04_VisibleOwnerKeepsWpfOwnerAndCenterOwner()
    {
        var owner = CreateOwner();
        var dialog = new SmartLockPauseDialog();
        try
        {
            owner.Show();
            SmartLockPauseDialog.AttachOwner(dialog, owner);
            Assert(ReferenceEquals(dialog.Owner, owner), "可见 owner 必须保留 WPF Owner 引用");
            Assert(dialog.WindowStartupLocation == WindowStartupLocation.CenterOwner,
                "可见 owner 必须保持 CenterOwner 定位，主窗口与配置页内打开行为不变");
        }
        finally
        {
            dialog.Close();
            owner.Close();
        }
    }
    private static void W05_ShowAfterEnsureHandleReusesHandle()
    {
        var owner = CreateOwner();
        var control = CreateOwner();
        int sourceInitializedCount = 0;
        owner.SourceInitialized += (_, _) => sourceInitializedCount++;
        try
        {
            IntPtr handle = new WindowInteropHelper(owner).EnsureHandle();
            Assert(handle != IntPtr.Zero && !owner.IsVisible, "EnsureHandle 只创建句柄，不得显示窗口");
            Assert(!IsWindowVisible(handle), "EnsureHandle 创建的句柄不得带 WS_VISIBLE，操作系统层确认未显示");
            Assert(sourceInitializedCount == 1, "SourceInitialized 随句柄创建触发且仅触发一次");

            control.Show();
            owner.Show();
            IntPtr controlHandle = new WindowInteropHelper(control).Handle;
            Assert(owner.Visibility == Visibility.Visible, "Show 必须正常设置 Visibility=Visible");
            Assert(new WindowInteropHelper(owner).Handle == handle,
                "Show 必须复用 EnsureHandle 已创建的句柄，不得重建");
            Assert(sourceInitializedCount == 1, "Show 不得重复触发 SourceInitialized");

            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Render, () => { });
            Assert(IsWindowVisible(handle) == IsWindowVisible(controlHandle) && owner.IsVisible == control.IsVisible,
                $"Show 后可见性必须与未 EnsureHandle 对照组一致（Win32: {IsWindowVisible(handle)}/{IsWindowVisible(controlHandle)}，WPF: {owner.IsVisible}/{control.IsVisible}）；自测进程不做真实窗口呈现，组间一致即证明无副作用");

            owner.Hide();
            control.Hide();
            owner.Show();
            control.Show();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Render, () => { });
            Assert(IsWindowVisible(handle) == IsWindowVisible(controlHandle) && owner.IsVisible == control.IsVisible,
                "Hide 后再次 Show 的可见性必须与对照组一致");
            Assert(sourceInitializedCount == 1, "反复显示隐藏不得重复触发 SourceInitialized");
        }
        finally
        {
            owner.Close();
            control.Close();
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
}
#endif