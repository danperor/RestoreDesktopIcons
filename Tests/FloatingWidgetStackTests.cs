#if DEBUG
using System.Text;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 多提醒浮窗递进向上堆叠协调器单元测试（FloatingWidgetStackCoordinator / FloatingWidgetStackTracker）：
/// 零 UI、零 Win32 依赖，全面验证触发先后顺序递进堆叠、并发冲突零重叠、下方关闭自动补位、
/// 重新触发顺序反转、动态高度重排、触顶换列与用户自定义拖拽坐标避让。
/// </summary>
internal static class FloatingWidgetStackTests
{
    private static readonly StackWorkArea StandardScreen = new(0, 0, 1920, 1040);
    private const double Margin = FloatingWidgetStackCoordinator.DefaultEdgeMargin; // 16
    private const double Gap = FloatingWidgetStackCoordinator.DefaultStackGap;      // 12
    private const double WidgetWidth = 404;

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void AssertNear(double actual, double expected, string message, double eps = 0.01)
    {
        if (Math.Abs(actual - expected) > eps)
            throw new InvalidOperationException($"{message} (expected={expected:F2}, actual={actual:F2})");
    }

    private static void AssertNoOverlapsAndInsideWorkArea(
        IReadOnlyDictionary<string, FloatingWidgetPlacement> layout,
        StackWorkArea workArea,
        string context)
    {
        var list = layout.Values.ToList();
        foreach (var p in list)
        {
            Assert(p.Left >= workArea.Left - 0.01 && p.Right <= workArea.Right + 0.01,
                $"{context}: {p.WidgetKey} 水平超出工作区 [{workArea.Left}, {workArea.Right}], actual=[{p.Left}, {p.Right}]");
            Assert(p.Top >= workArea.Top - 0.01 && p.Bottom <= workArea.Bottom + 0.01,
                $"{context}: {p.WidgetKey} 垂直超出工作区 [{workArea.Top}, {workArea.Bottom}], actual=[{p.Top}, {p.Bottom}]");
        }

        for (int i = 0; i < list.Count; i++)
        {
            for (int j = i + 1; j < list.Count; j++)
            {
                var a = list[i];
                var b = list[j];
                bool overlap = FloatingWidgetStackCoordinator.RectsOverlap(
                    a.Left, a.Top, a.Width, a.Height,
                    b.Left, b.Top, b.Width, b.Height);
                Assert(!overlap,
                    $"{context}: {a.WidgetKey}({a.Left},{a.Top},{a.Width}x{a.Height}) 与 {b.WidgetKey}({b.Left},{b.Top},{b.Width}x{b.Height}) 发生重叠");
            }
        }
    }

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("S01_单浮窗默认右下角基准位与WorkArea边距校验", S01_SingleWidgetDefaultBottomRightAnchor),
            ("S02_信用先弹_备忘后弹_备忘自动递进叠在信用正上方", S02_CreditFirstThenTodoStacksAbove),
            ("S03_备忘先弹_信用后弹_严格按触发先后顺序反转堆叠", S03_TodoFirstThenCreditStacksAbove),
            ("S04_并发同时触发确定性排序与三浮窗连续递进向上", S04_SimultaneousAndThreeWidgetProgressiveStack),
            ("S05_下方先触发浮窗关闭后_上方浮窗自动下沉补位到底部基准位", S05_BottomClosesUpperSettlesDownToBase),
            ("S06_下方关闭后再次重新触发_成为后触发者并弹至当前浮窗上方", S06_ReTriggeredWidgetBecomesLaterAndStacksAbove),
            ("S07_下方浮窗卡片增减导致高度动态变化_上方浮窗同步保持固定间距", S07_DynamicHeightChangePreservesExactStackGap),
            ("S08_上方空间不足触顶时_自动向左换列停靠并夹紧不溢出屏幕", S08_CeilingOverflowWrapsToLeftColumnInsideWorkArea),
            ("S09_用户手动拖拽至无冲突区域_互不干扰且另一方关闭时不误移动", S09_NonCollidingCustomDragPositionRespected),
            ("S10_用户手动拖拽仍产生碰撞_后触发者向上避让并在阻挡消失后回归原位", S10_CollidingCustomPositionDisplacesAndRestores),
            ("S11_负坐标副屏WorkArea多屏坐标适配与夹紧不越界", S11_NegativeCoordinateWorkAreaClamping),
            ("S12_隐私遮罩挂起后恢复_严格保留原触发先后顺序不颠倒", S12_PrivacySuspendAndResumePreservesOriginalOrder),
            ("S13_手动拖回右下角磁吸区_自动判定吸附复位默认堆叠", S13_SnapBackToDefaultDockWithinRadius),
            ("S14_高DPI笔记本多浮窗自适应卡片区最大高度防过度换列", S14_AdaptiveCardsMaxHeightForHighDpiStacking),
            ("S15_隐私挂起期间待办清零后显式清槽_后续新弹绝不复用幽灵旧序号", S15_ClearedSuspendedSlotDoesNotReuseStaleSequence)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"FloatingWidgetStackCoordinator 纯堆叠算法单元测试报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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
        sb.AppendLine($"浮窗堆叠测试总计: {tests.Length} 项 | 通过: {passed} | 失败: {failed}");
        sb.AppendLine("============================================================");
        return (passed, failed, sb.ToString());
    }

    private static void S01_SingleWidgetDefaultBottomRightAnchor()
    {
        var tracker = new FloatingWidgetStackTracker();
        var layout = tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 200, null, null, StandardScreen);

        Assert(layout.Count == 1, "应只包含 1 个浮窗");
        var p = layout["CreditGuard"];
        AssertNear(p.Left, 1920 - WidgetWidth - Margin, "默认 Left 应贴右边缘留 16px");
        AssertNear(p.Top, 1040 - 200 - Margin, "默认 Top 应贴底边缘留 16px");
        Assert(!p.WasDisplacedByCollision, "单浮窗不应触发碰撞避让");
        AssertNoOverlapsAndInsideWorkArea(layout, StandardScreen, nameof(S01_SingleWidgetDefaultBottomRightAnchor));
    }

    private static void S02_CreditFirstThenTodoStacksAbove()
    {
        var tracker = new FloatingWidgetStackTracker();

        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 220, null, null, StandardScreen);
        var layout = tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, null, null, StandardScreen);

        var credit = layout["CreditGuard"];
        var todo = layout["TodoMemo"];

        double expectedLeft = 1920 - WidgetWidth - Margin;
        double expectedCreditTop = 1040 - 220 - Margin; // 804
        double expectedTodoTop = expectedCreditTop - Gap - 180; // 612

        AssertNear(credit.Left, expectedLeft, "信用浮窗 Left 应在默认右侧基准列");
        AssertNear(credit.Top, expectedCreditTop, "先触发的信用浮窗应稳居底部基准位");
        Assert(!credit.WasDisplacedByCollision, "先触发者不应被推开");

        AssertNear(todo.Left, expectedLeft, "后触发的备忘浮窗应与信用浮窗垂直对齐");
        AssertNear(todo.Top, expectedTodoTop, "后触发的备忘浮窗应递进排在信用浮窗正上方留 12px");
        Assert(todo.WasDisplacedByCollision, "后触发者应标记发生碰撞避让");
        Assert(todo.Bottom + Gap <= credit.Top + 0.01, "备忘底边与信用顶边间距必须 >= 12px");

        AssertNoOverlapsAndInsideWorkArea(layout, StandardScreen, nameof(S02_CreditFirstThenTodoStacksAbove));
    }

    private static void S03_TodoFirstThenCreditStacksAbove()
    {
        var tracker = new FloatingWidgetStackTracker();

        // 触发顺序反转：备忘先弹，信用后弹
        tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, null, null, StandardScreen);
        var layout = tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 220, null, null, StandardScreen);

        var todo = layout["TodoMemo"];
        var credit = layout["CreditGuard"];

        double expectedTodoTop = 1040 - 180 - Margin;      // 844
        double expectedCreditTop = expectedTodoTop - Gap - 220; // 612

        AssertNear(todo.Top, expectedTodoTop, "先触发的备忘浮窗应占据底部基准位");
        AssertNear(credit.Top, expectedCreditTop, "后触发的信用浮窗应递进排在备忘浮窗正上方");
        Assert(!todo.WasDisplacedByCollision, "备忘先触发不应被位移");
        Assert(credit.WasDisplacedByCollision, "信用后触发应被向上避让");

        AssertNoOverlapsAndInsideWorkArea(layout, StandardScreen, nameof(S03_TodoFirstThenCreditStacksAbove));
    }

    private static void S04_SimultaneousAndThreeWidgetProgressiveStack()
    {
        // 1. 相同 TriggerSequence 并发触发时仍应确定性无重叠
        var concurrentSlots = new List<FloatingWidgetSlot>
        {
            new("TodoMemo", 1, WidgetWidth, 160),
            new("CreditGuard", 1, WidgetWidth, 200)
        };
        var concurrentLayout = FloatingWidgetStackCoordinator.ComputeLayout(concurrentSlots, StandardScreen);
        AssertNoOverlapsAndInsideWorkArea(concurrentLayout, StandardScreen, "并发触发");
        // 同序号按 WidgetKey 字典序：CreditGuard 在底，TodoMemo 在上
        Assert(concurrentLayout["TodoMemo"].Bottom + Gap <= concurrentLayout["CreditGuard"].Top + 0.01,
            "并发同序号触发时应确定性自下而上排布");

        // 2. 三个浮窗连续递增触发，验证持续向桌面上方递进堆叠
        var tracker = new FloatingWidgetStackTracker();
        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 180, null, null, StandardScreen);
        tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 160, null, null, StandardScreen);
        var layout3 = tracker.ShowOrUpdate("ExtraAlert", WidgetWidth, 140, null, null, StandardScreen);

        var p1 = layout3["CreditGuard"];
        var p2 = layout3["TodoMemo"];
        var p3 = layout3["ExtraAlert"];

        AssertNear(p1.Top, 1040 - 180 - Margin, "第 1 个应在最底");
        AssertNear(p2.Top, p1.Top - Gap - 160, "第 2 个应叠在第 1 个上方");
        AssertNear(p3.Top, p2.Top - Gap - 140, "第 3 个应继续叠在第 2 个上方");
        AssertNoOverlapsAndInsideWorkArea(layout3, StandardScreen, "三浮窗递进");
    }

    private static void S05_BottomClosesUpperSettlesDownToBase()
    {
        var tracker = new FloatingWidgetStackTracker();
        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 220, null, null, StandardScreen);
        var stacked = tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, null, null, StandardScreen);

        double elevatedTop = stacked["TodoMemo"].Top;
        double baseTodoTop = 1040 - 180 - Margin;
        Assert(elevatedTop < baseTodoTop - 100, "堆叠期间备忘浮窗应显著位于基准位上方");

        // 关闭下方先触发的信用浮窗 -> 上方备忘浮窗应自动补位回落至底部基准位
        var afterClose = tracker.Hide("CreditGuard", StandardScreen);
        Assert(afterClose.Count == 1, "关闭后应只剩 1 个浮窗");
        AssertNear(afterClose["TodoMemo"].Top, baseTodoTop, "下方关闭后，上方备忘浮窗目标 Top 应下沉补位到底部基准位");
        Assert(!afterClose["TodoMemo"].WasDisplacedByCollision, "补位后不再存在碰撞避让");
    }

    private static void S06_ReTriggeredWidgetBecomesLaterAndStacksAbove()
    {
        var tracker = new FloatingWidgetStackTracker();

        // 1. 信用先弹，备忘后弹
        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 200, null, null, StandardScreen);
        tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 160, null, null, StandardScreen);
        long todoSeq = tracker.GetTriggerSequence("TodoMemo")!.Value;

        // 2. 信用处理关闭，备忘下沉到底部
        var mid = tracker.Hide("CreditGuard", StandardScreen);
        AssertNear(mid["TodoMemo"].Top, 1040 - 160 - Margin, "备忘应先落回底部");

        // 3. 稍后信用再次触发 -> 获得更大序号，应反过来弹到备忘正上方！
        var reTriggered = tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 200, null, null, StandardScreen);
        long newCreditSeq = tracker.GetTriggerSequence("CreditGuard")!.Value;

        Assert(newCreditSeq > todoSeq, "重新触发的信用浮窗应获得更新的触发序号");
        AssertNear(reTriggered["TodoMemo"].Top, 1040 - 160 - Margin, "一直在线的备忘浮窗继续稳居底部");
        AssertNear(reTriggered["CreditGuard"].Top, reTriggered["TodoMemo"].Top - Gap - 200,
            "再次触发的信用浮窗应递进弹到备忘正上方");
        AssertNoOverlapsAndInsideWorkArea(reTriggered, StandardScreen, nameof(S06_ReTriggeredWidgetBecomesLaterAndStacksAbove));
    }

    private static void S07_DynamicHeightChangePreservesExactStackGap()
    {
        var tracker = new FloatingWidgetStackTracker();
        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 150, null, null, StandardScreen);
        var initial = tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 160, null, null, StandardScreen);
        AssertNear(initial["TodoMemo"].Top, initial["CreditGuard"].Top - Gap - 160, "初始间距应为 12px");

        // 下方信用浮窗新增一张卡片，高度由 150 涨到 290（序号不变！）
        long seqBefore = tracker.GetTriggerSequence("CreditGuard")!.Value;
        var grown = tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 290, null, null, StandardScreen);
        Assert(tracker.GetTriggerSequence("CreditGuard") == seqBefore, "仅尺寸刷新不应改变触发顺序");

        AssertNear(grown["CreditGuard"].Top, 1040 - 290 - Margin, "下方浮窗底部紧贴底边距向上伸展");
        AssertNear(grown["TodoMemo"].Top, grown["CreditGuard"].Top - Gap - 160, "上方浮窗应随之下方变高而上推保持 12px");
        AssertNoOverlapsAndInsideWorkArea(grown, StandardScreen, "变高重排");

        // 下方信用浮窗划掉一张卡片，高度缩回 140 -> 上方浮窗随之平滑下沉保持 12px 间距
        var shrunk = tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 140, null, null, StandardScreen);
        AssertNear(shrunk["TodoMemo"].Top, shrunk["CreditGuard"].Top - Gap - 160, "下方变矮后上方浮窗应跟进下沉保持 12px");
        AssertNoOverlapsAndInsideWorkArea(shrunk, StandardScreen, "变矮重排");
    }

    private static void S08_CeilingOverflowWrapsToLeftColumnInsideWorkArea()
    {
        // 小屏幕 1280x680，两个 380 高的浮窗无法在同一列垂直叠放（380 + 12 + 380 + 16 = 788 > 680）
        var smallScreen = new StackWorkArea(0, 0, 1280, 680);
        var tracker = new FloatingWidgetStackTracker();

        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 380, null, null, smallScreen);
        var layout = tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 380, null, null, smallScreen);

        var credit = layout["CreditGuard"];
        var todo = layout["TodoMemo"];

        AssertNear(credit.Left, 1280 - WidgetWidth - Margin, "先触发者仍在右下角基准位");
        AssertNear(todo.Left, credit.Left - Gap - WidgetWidth, "上方触顶时后触发者应自动向左换列并保持 12px 水平间距");
        AssertNear(todo.Top, 680 - 380 - Margin, "向左换列后应从新列底部基准位起排");
        AssertNoOverlapsAndInsideWorkArea(layout, smallScreen, nameof(S08_CeilingOverflowWrapsToLeftColumnInsideWorkArea));
    }

    private static void S09_NonCollidingCustomDragPositionRespected()
    {
        var tracker = new FloatingWidgetStackTracker();

        // 信用浮窗在默认右下角，用户曾把备忘浮窗手动拖到屏幕左上角 (40, 120)
        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 220, null, null, StandardScreen);
        var layout = tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, 40, 120, StandardScreen);

        AssertNear(layout["TodoMemo"].Left, 40, "无冲突时应严格保留用户拖拽的 Left");
        AssertNear(layout["TodoMemo"].Top, 120, "无冲突时应严格保留用户拖拽的 Top");
        Assert(!layout["TodoMemo"].WasDisplacedByCollision, "无碰撞不应触发避让");

        // 关闭信用浮窗时，已自定义位置的备忘浮窗纹丝不动
        var afterClose = tracker.Hide("CreditGuard", StandardScreen);
        AssertNear(afterClose["TodoMemo"].Left, 40, "另一浮窗关闭不应误拉动已拖到他处的浮窗 Left");
        AssertNear(afterClose["TodoMemo"].Top, 120, "另一浮窗关闭不应误拉动已拖到他处的浮窗 Top");
    }

    private static void S10_CollidingCustomPositionDisplacesAndRestores()
    {
        var tracker = new FloatingWidgetStackTracker();

        // 两个浮窗恰好保存了高度重叠的自定义坐标 (900, 600) 与 (920, 620)
        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 200, 900, 600, StandardScreen);
        var layout = tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, 920, 620, StandardScreen);

        var credit = layout["CreditGuard"];
        var todo = layout["TodoMemo"];

        AssertNear(credit.Left, 900, "先触发者守住其保存位 Left");
        AssertNear(credit.Top, 600, "先触发者守住其保存位 Top");
        AssertNear(todo.Left, 920, "后触发者保持自定义列偏移");
        AssertNear(todo.Top, 600 - Gap - 180, "与先触发者冲突时，后触发者应递进向上推至其正上方");
        Assert(todo.WasDisplacedByCollision, "应标记为碰撞避让");
        AssertNoOverlapsAndInsideWorkArea(layout, StandardScreen, nameof(S10_CollidingCustomPositionDisplacesAndRestores));

        // 先触发者关闭后，后触发者恢复回归其原本保存的 (920, 620)
        var afterClose = tracker.Hide("CreditGuard", StandardScreen);
        AssertNear(afterClose["TodoMemo"].Left, 920, "阻挡解除后应回到原保存 Left");
        AssertNear(afterClose["TodoMemo"].Top, 620, "阻挡解除后应平滑回落到原保存 Top");
    }

    private static void S11_NegativeCoordinateWorkAreaClamping()
    {
        // 主屏左侧扩展副屏可能具有负 X 坐标 WorkArea (-1920, 0, 1920, 1040)
        var negArea = new StackWorkArea(-1920, 0, 1920, 1040);
        var tracker = new FloatingWidgetStackTracker();

        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 200, -2500, 1200, negArea);
        var layout = tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, -2500, 1200, negArea);

        AssertNoOverlapsAndInsideWorkArea(layout, negArea, nameof(S11_NegativeCoordinateWorkAreaClamping));
        AssertNear(layout["CreditGuard"].Left, -1920, "超界负坐标应被夹紧至副屏左边缘");
        Assert(layout["TodoMemo"].Bottom + Gap <= layout["CreditGuard"].Top + 0.01, "夹紧后仍应递进向上无重叠");
    }

    private static void S12_PrivacySuspendAndResumePreservesOriginalOrder()
    {
        var tracker = new FloatingWidgetStackTracker();

        // 1. 备忘先弹（底部 seq=1），信用后弹（上方 seq=2）
        tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, null, null, StandardScreen);
        var beforePrivacy = tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 220, null, null, StandardScreen);
        long todoSeqBefore = tracker.GetTriggerSequence("TodoMemo")!.Value;
        long creditSeqBefore = tracker.GetTriggerSequence("CreditGuard")!.Value;
        Assert(todoSeqBefore < creditSeqBefore, "初始序号应满足备忘 < 信用");
        Assert(beforePrivacy["CreditGuard"].Bottom + Gap <= beforePrivacy["TodoMemo"].Top + 0.01, "初始状态信用在备忘上方");

        // 2. 隐私遮罩激活：挂起两套浮窗（隐藏但保留序号）
        tracker.Suspend("CreditGuard", StandardScreen);
        var whileSuspended = tracker.Suspend("TodoMemo", StandardScreen);
        Assert(whileSuspended.Count == 0, "挂起期间活跃布局应为空");
        Assert(tracker.IsSuspended("TodoMemo") && tracker.IsSuspended("CreditGuard"), "两者均应处于隐私挂起态");

        // 3. 隐私遮罩撤除：刻意让信用先调用 ShowOrUpdate，备忘后调用（模拟服务订阅顺序）
        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 220, null, null, StandardScreen);
        var afterResume = tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, null, null, StandardScreen);

        Assert(tracker.GetTriggerSequence("TodoMemo") == todoSeqBefore, "恢复后备忘原触发序号必须保持不变");
        Assert(tracker.GetTriggerSequence("CreditGuard") == creditSeqBefore, "恢复后信用原触发序号必须保持不变");
        AssertNear(afterResume["TodoMemo"].Top, 1040 - 180 - Margin, "恢复后备忘必须依然稳居底部基准位");
        AssertNear(afterResume["CreditGuard"].Top, afterResume["TodoMemo"].Top - Gap - 220, "恢复后信用必须依然叠在备忘正上方，绝不翻转");
        AssertNoOverlapsAndInsideWorkArea(afterResume, StandardScreen, nameof(S12_PrivacySuspendAndResumePreservesOriginalOrder));
    }

    private static void S13_SnapBackToDefaultDockWithinRadius()
    {
        double w = WidgetWidth;
        double h = 200;
        double defaultLeft = 1920 - w - Margin;
        double defaultTop = 1040 - h - Margin;

        Assert(FloatingWidgetStackCoordinator.ShouldSnapBackToDefaultDock(defaultLeft + 20, defaultTop - 15, w, h, StandardScreen),
            "距默认右下角 20px 内应触发自动吸附复位");
        Assert(FloatingWidgetStackCoordinator.ShouldSnapBackToDefaultDock(defaultLeft - 36, defaultTop - 36, w, h, StandardScreen),
            "恰好在 36px 磁吸边界上应触发吸附复位");
        Assert(!FloatingWidgetStackCoordinator.ShouldSnapBackToDefaultDock(defaultLeft - 80, defaultTop, w, h, StandardScreen),
            "明显拖离默认位 80px 不应误吸附");
    }

    private static void S14_AdaptiveCardsMaxHeightForHighDpiStacking()
    {
        // 150% DPI 笔记本（WorkArea 高度 680）
        double singleLaptop = FloatingWidgetStackCoordinator.ComputeAdaptiveCardsMaxHeight(680, visibleWidgetCount: 1);
        double dualLaptop = FloatingWidgetStackCoordinator.ComputeAdaptiveCardsMaxHeight(680, visibleWidgetCount: 2);

        Assert(singleLaptop >= 400, "单浮窗时应给足卡片可视空间");
        Assert(dualLaptop < singleLaptop, "双浮窗时应适当压缩每窗卡片滚动区上限以便单列上下齐整堆叠");
        Assert(dualLaptop >= 150 && (dualLaptop + 84) * 2 + Gap + Margin * 2 <= 680 + 1,
            "压缩后双浮窗总高度应能在 680px 高屏内优雅单列叠放");
    }

    private static void S15_ClearedSuspendedSlotDoesNotReuseStaleSequence()
    {
        var tracker = new FloatingWidgetStackTracker();

        // 1. 备忘先弹（seq=1），随后隐私遮罩激活挂起
        tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, null, null, StandardScreen);
        long oldTodoSeq = tracker.GetTriggerSequence("TodoMemo")!.Value;
        tracker.Suspend("TodoMemo", StandardScreen);
        Assert(tracker.IsSuspended("TodoMemo"), "备忘应处于挂起态");

        // 2. 撤罩后发现备忘已无到期提醒（或原为预览态），服务层调用 Hide 彻底清槽
        tracker.Hide("TodoMemo", StandardScreen);
        Assert(!tracker.IsSuspended("TodoMemo") && !tracker.IsActive("TodoMemo"), "清槽后不应残留任何幽灵挂起态");

        // 3. 之后信用守护先弹出（seq=2），再过一会儿备忘有新提醒弹出（应拿 seq=3，排在信用上方，不能复用旧 seq=1！）
        tracker.ShowOrUpdate("CreditGuard", WidgetWidth, 220, null, null, StandardScreen);
        var layout = tracker.ShowOrUpdate("TodoMemo", WidgetWidth, 180, null, null, StandardScreen);

        long newTodoSeq = tracker.GetTriggerSequence("TodoMemo")!.Value;
        long creditSeq = tracker.GetTriggerSequence("CreditGuard")!.Value;
        Assert(newTodoSeq > oldTodoSeq && newTodoSeq > creditSeq, "清槽后新弹出的备忘必须获得比信用更新的序号");
        AssertNear(layout["CreditGuard"].Top, 1040 - 220 - Margin, "先弹出的信用守护必须稳居底部");
        AssertNear(layout["TodoMemo"].Top, layout["CreditGuard"].Top - Gap - 180, "后弹出的备忘必须递进排在信用上方");
    }
}
#endif
