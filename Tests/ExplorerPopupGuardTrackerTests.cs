#if DEBUG
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 资源管理器点击失灵守护（PopupWindowSiteBridge）纯逻辑状态机与截屏留存策略单元测试
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
internal static class ExplorerPopupGuardTrackerTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static ExplorerPopupGuardTracker.PopupSnapshot MakePopup(
        nint hwnd = 2296456,
        int left = 390,
        int top = 186,
        int right = 943,
        int bottom = 587,
        bool centerHitSelf = true,
        nint ownerHwnd = 2228970,
        string ownerTitle = "新软件 - 文件资源管理器") =>
        new(hwnd, left, top, right, bottom, centerHitSelf, ownerHwnd, ownerTitle);

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("E01_正常弹窗短时消失不误触且超过1秒后重置旧点击数", E01_NormalShortLivedPopupNoTriggerAndResetsAfterMissing),
            ("E02_小尺寸提示条严格过滤不触发", E02_SmallTooltipPopupFilteredOut),
            ("E03_中心点未命中自身不触发", E03_CenterNotHitSelfNeverTriggers),
            ("E04_两次点击间隔超过6秒重置计数不触发", E04_AdjacentClickGapOver6SecondsResetsCount),
            ("E05_标准滞留弹窗满足全部条件精确触发1次", E05_StandardStuckPopupTriggersExactlyOnce),
            ("E06_60秒冷却期防重复触发_持续可见场景", E06_Cooldown60SecondsBlocksRepeatWhileVisible),
            ("E07_60秒冷却期在隐藏超过1秒后依然生效", E07_Cooldown60SecondsSurvivesMissingOver1Second),
            ("E08_消失宽限期内绝不误记点击", E08_NoClicksRecordedDuringMissingGracePeriod),
            ("E09_区域外点击不计入不触发", E09_ClicksOutsideRectNotCounted),
            ("E10_取证截图最多保留10张清理策略验证", E10_EvidenceScreenshotPruningKeepsLatest10)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"ExplorerPopupGuardTracker 资源管理器点击守护单元测试报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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
        sb.AppendLine($"资源管理器点击守护测试总计: {tests.Length} 项 | 通过: {passed} | 失败: {failed}");
        sb.AppendLine("============================================================");
        return (passed, failed, sb.ToString());
    }

    private static void E01_NormalShortLivedPopupNoTriggerAndResetsAfterMissing()
    {
        var tracker = new ExplorerPopupGuardTracker();
        var popup = MakePopup();

        // t=0..1000 可见 1 秒，期间在弹窗内点击 1 次
        Assert(tracker.UpdateAndEvaluate([popup], 0).Count == 0, "刚出现不应触发");
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 500);
        Assert(tracker.GetClickCount(popup.Hwnd) == 1, "首次点击应计为 1 次");
        Assert(tracker.UpdateAndEvaluate([popup], 1000).Count == 0, "仅点击 1 次且未满 1.5s 不应触发");

        // 弹窗随后消失超过 1 秒（1000 -> 2100 消失 1100ms > MissingResetMs）
        Assert(tracker.UpdateAndEvaluate([], 1200).Count == 0, "消失初期不应触发");
        Assert(tracker.UpdateAndEvaluate([], 2100).Count == 0, "消失超过 1s 不应触发");
        Assert(tracker.ActiveStateCount == 0, "消失超过 1s 后应从活跃状态表移除");

        // 重新弹出时，旧点击数必须已归零：再点 1 次并等待 2 秒仍只有 1 次点击，绝不误触发
        Assert(tracker.UpdateAndEvaluate([popup], 2500).Count == 0, "重新弹出时不应触发");
        Assert(tracker.GetClickCount(popup.Hwnd) == 0, "重新弹出后旧点击数应归零");
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 2700);
        Assert(tracker.GetClickCount(popup.Hwnd) == 1, "重新弹出后仅点击 1 次应计为 1");
        Assert(tracker.UpdateAndEvaluate([popup], 4700).Count == 0, "重新弹出后仅点击 1 次等待 2s 不应触发");
    }

    private static void E02_SmallTooltipPopupFilteredOut()
    {
        var tracker = new ExplorerPopupGuardTracker();
        var smallPopup = MakePopup(left: 100, top: 100, right: 220, bottom: 180); // 120x80 < 150x100

        Assert(tracker.UpdateAndEvaluate([smallPopup], 0).Count == 0, "小尺寸弹窗不应建档触发");
        Assert(tracker.ActiveStateCount == 0, "小于 150x100 的提示条不应进入活跃跟踪表");

        tracker.RecordLeftClick(160, 140, 500);
        tracker.RecordLeftClick(160, 140, 800);
        tracker.RecordLeftClick(160, 140, 1100);

        Assert(tracker.UpdateAndEvaluate([smallPopup], 3100).Count == 0, "小尺寸提示条连点多次并等待 2s 仍绝不能触发");
    }

    private static void E03_CenterNotHitSelfNeverTriggers()
    {
        var tracker = new ExplorerPopupGuardTracker();
        var occludedPopup = MakePopup(centerHitSelf: false);

        Assert(tracker.UpdateAndEvaluate([occludedPopup], 0).Count == 0, "中心未命中自身不应触发");
        Assert(tracker.ActiveStateCount == 0, "CenterHitSelf=false 不应进入活跃追踪表");

        tracker.RecordLeftClick(occludedPopup.CenterX, occludedPopup.CenterY, 1000);
        tracker.RecordLeftClick(occludedPopup.CenterX, occludedPopup.CenterY, 1300);

        Assert(tracker.UpdateAndEvaluate([occludedPopup], 3500).Count == 0, "CenterHitSelf=false 即使满足尺寸时长点击也不得触发");
    }

    private static void E04_AdjacentClickGapOver6SecondsResetsCount()
    {
        var tracker = new ExplorerPopupGuardTracker();
        var popup = MakePopup();

        Assert(tracker.UpdateAndEvaluate([popup], 0).Count == 0, "t=0 建档不应触发");
        Assert(tracker.UpdateAndEvaluate([popup], 1800).Count == 0, "无点击不应触发");

        // t=2000 点第 1 次
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 2000);
        Assert(tracker.GetClickCount(popup.Hwnd) == 1, "t=2000 首次点击应计为 1");

        // t=8500 点第 2 次（间隔 6500ms > 6000ms）-> 计数重置为 1
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 8500);
        Assert(tracker.GetClickCount(popup.Hwnd) == 1, "间隔超过 6 秒后点击计数应重置为 1");

        // 等待 1s 至 t=9500 -> 计数仅 1，不应触发
        Assert(tracker.UpdateAndEvaluate([popup], 9500).Count == 0, "两次点击间隔超过 6 秒重置计数后不应触发");
    }

    private static void E05_StandardStuckPopupTriggersExactlyOnce()
    {
        var tracker = new ExplorerPopupGuardTracker();
        var popup = MakePopup();

        Assert(tracker.UpdateAndEvaluate([popup], 0).Count == 0, "t=0 初次出现不应触发");
        Assert(tracker.UpdateAndEvaluate([popup], 1000).Count == 0, "t=1000 尚未满足时长与点击不应触发");

        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 1000);
        tracker.RecordLeftClick(popup.CenterX + 10, popup.CenterY - 10, 1400);

        // 第 2 次点击后仅过 600ms (< 800ms) -> 尚不触发
        Assert(tracker.UpdateAndEvaluate([popup], 2000).Count == 0, "末次点击后不足 0.8s 尚不应触发");

        // 第 2 次点击后满 800ms 且持续可见 2200ms (>= 1500ms) -> 精确触发 1 次
        var decisions = tracker.UpdateAndEvaluate([popup], 2200);
        Assert(decisions.Count == 1, $"满足全部条件应精确触发 1 次，实际={decisions.Count}");
        Assert(decisions[0].Popup.Hwnd == popup.Hwnd, "触发决策的窗口句柄应匹配");
        Assert(decisions[0].ClickCount == 2, $"触发决策应记录点击次数 2，实际={decisions[0].ClickCount}");
        Assert(decisions[0].VisibleSeconds >= 2.2 - 0.001, $"触发决策可见时长应 >= 2.2s，实际={decisions[0].VisibleSeconds:F3}s");

        // 触发后紧接着再次评估，计数已归零且进入冷却，不再重复触发
        Assert(tracker.UpdateAndEvaluate([popup], 2400).Count == 0, "触发后下一轮轮询不得重复触发");
    }

    private static void E06_Cooldown60SecondsBlocksRepeatWhileVisible()
    {
        var tracker = new ExplorerPopupGuardTracker();
        var popup = MakePopup();

        // 1. 首次触发在 t=2200（冷却至 t=62200）
        tracker.UpdateAndEvaluate([popup], 0);
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 1000);
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 1400);
        var first = tracker.UpdateAndEvaluate([popup], 2200);
        Assert(first.Count == 1, "首次满足条件应触发 1 次");

        // 2. 触发后 10 秒内再次连点 2 次并等待 1 秒 -> 仍在 60s 冷却期内，不触发
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 10000);
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 10300);
        Assert(tracker.UpdateAndEvaluate([popup], 11300).Count == 0, "冷却期内 10s 再次连点并等待 1s 不应触发");

        // 3. 超过 60 秒后（t >= 62200）再次满足条件 -> 再次触发
        Assert(tracker.UpdateAndEvaluate([popup], 62500).Count == 0, "刚过冷却尚未重新连点不应触发");
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 63000);
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 63300);
        var second = tracker.UpdateAndEvaluate([popup], 64200);
        Assert(second.Count == 1, $"超过 60 秒冷却期后再次满足条件应触发 1 次，实际={second.Count}");
    }

    private static void E07_Cooldown60SecondsSurvivesMissingOver1Second()
    {
        var tracker = new ExplorerPopupGuardTracker();
        var popup = MakePopup();

        // 1. 首次触发在 t=2200（冷却至 t=62200）
        tracker.UpdateAndEvaluate([popup], 0);
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 1000);
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 1400);
        Assert(tracker.UpdateAndEvaluate([popup], 2200).Count == 1, "首次应触发");

        // 2. 弹窗隐藏消失 3 秒（超过 MissingResetMs=1000），活跃状态被移除
        Assert(tracker.UpdateAndEvaluate([], 2400).Count == 0, "隐藏后 t=2400 不应触发");
        Assert(tracker.UpdateAndEvaluate([], 3600).Count == 0, "隐藏超过 1s 后状态应移除");
        Assert(tracker.ActiveStateCount == 0, "前置验证：活跃状态表应已移除该句柄");

        // 3. t=5200 同一句柄重现（仍在 60s 冷却内），连点 2 次并等待 2 秒 -> 冷却期依然有效，绝不触发
        Assert(tracker.UpdateAndEvaluate([popup], 5200).Count == 0, "重现首帧不应触发");
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 7000);
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 7300);
        Assert(tracker.UpdateAndEvaluate([popup], 9300).Count == 0, "隐藏超 1s 重现后仍在 60s 冷却期内，不得误触发");

        // 4. 超过 60s 冷却期（t=62500）后再次连点并等待 >=0.8s -> 再次正常触发
        Assert(tracker.UpdateAndEvaluate([popup], 62500).Count == 0, "冷却过期后未重新点击不应触发");
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 63000);
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 63400);
        var afterCooldown = tracker.UpdateAndEvaluate([popup], 64300);
        Assert(afterCooldown.Count == 1, $"60s 冷却期结束后应允许再次触发，实际={afterCooldown.Count}");
    }

    private static void E08_NoClicksRecordedDuringMissingGracePeriod()
    {
        var tracker = new ExplorerPopupGuardTracker();
        var popup = MakePopup();

        // t=1000 可见
        Assert(tracker.UpdateAndEvaluate([popup], 1000).Count == 0, "t=1000 初次可见不应触发");

        // t=1200 消失（处于 1 秒宽限期内，尚未从活跃表移除）
        Assert(tracker.UpdateAndEvaluate([], 1200).Count == 0, "t=1200 消失不应触发");
        Assert(tracker.ActiveStateCount == 1, "消失仅 200ms 仍处于 1s 宽限期内");

        // t=1400 在原矩形内连点 2 次 -> 弹窗当前不可见，点击必须被忽略
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 1400);
        tracker.RecordLeftClick(popup.CenterX, popup.CenterY, 1450);
        Assert(tracker.GetClickCount(popup.Hwnd) == 0, "消失宽限期内的点击绝不能被计入");

        // t=1600 弹窗重新出现并等待 1 秒至 t=2600 -> 不触发
        Assert(tracker.UpdateAndEvaluate([popup], 1600).Count == 0, "t=1600 重新出现不应触发");
        Assert(tracker.UpdateAndEvaluate([popup], 2600).Count == 0, "消失宽限期内点击未计入，等待 1s 后绝不应触发");
    }

    private static void E09_ClicksOutsideRectNotCounted()
    {
        var tracker = new ExplorerPopupGuardTracker();
        var popup = MakePopup(left: 390, top: 186, right: 943, bottom: 587);

        tracker.UpdateAndEvaluate([popup], 0);
        tracker.UpdateAndEvaluate([popup], 1600);

        // 在矩形外及右/下开边界点击多次
        tracker.RecordLeftClick(389, 300, 1700);
        tracker.RecordLeftClick(500, 185, 1800);
        tracker.RecordLeftClick(943, 300, 1900); // Right 为开区间边界
        tracker.RecordLeftClick(500, 587, 2000); // Bottom 为开区间边界
        tracker.RecordLeftClick(100, 100, 2100);

        Assert(tracker.GetClickCount(popup.Hwnd) == 0, $"区域外点击不应计入，实际={tracker.GetClickCount(popup.Hwnd)}");
        Assert(tracker.UpdateAndEvaluate([popup], 3200).Count == 0, "仅有区域外点击绝不应触发");
    }

    private static void E10_EvidenceScreenshotPruningKeepsLatest10()
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "RestoreDesktopIcons_PopupEvidenceTest_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDir);
        try
        {
            DateTime baseUtc = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
            for (int i = 1; i <= 13; i++)
            {
                string filePath = Path.Combine(tempDir, $"popup_evidence_{i:D2}.png");
                File.WriteAllBytes(filePath, [(byte)i]);
                File.SetLastWriteTimeUtc(filePath, baseUtc.AddSeconds(i * 10));
            }

            ExplorerPopupGuardService.PruneEvidenceScreenshots(tempDir, 10);

            var remaining = new DirectoryInfo(tempDir)
                .GetFiles("*.png")
                .Select(f => f.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            Assert(remaining.Length == 10, $"清理后应恰好保留 10 张截图，实际={remaining.Length}");

            string[] expected = Enumerable.Range(4, 10)
                .Select(i => $"popup_evidence_{i:D2}.png")
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            for (int i = 0; i < expected.Length; i++)
            {
                Assert(
                    string.Equals(remaining[i], expected[i], StringComparison.Ordinal),
                    $"保留文件不匹配：索引 {i} 期望 {expected[i]}，实际 {remaining[i]}");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
            }
        }
    }
}
#endif
