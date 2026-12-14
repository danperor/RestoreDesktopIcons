#if DEBUG
using System.Text;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 主进程侧指示器监督器的命令入口边界自测：来自独立指示器进程的暂停请求
/// 必须在进入两态状态机之前完成时长合法性校验，杜绝越界与无限期暂停。
/// 进程拉起/双向存活监督与真实窗口行为属于真实环境故障注入验收范围，不在此处伪造。
/// </summary>
internal static class GuardIndicatorSupervisorTest
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"断言失败: {message}");
    }

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("G01_指示器暂停命令时长边界_缺失零负与超24小时一律拒绝", G01_PauseCommandMinutesBoundaries)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"守护指示器监督器命令入口自测报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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

    private static void G01_PauseCommandMinutesBoundaries()
    {
        Assert(!GuardIndicatorSupervisor.TryValidatePauseMinutes(null, out int missing) && missing == 0,
            "缺失时长必须被拒绝且输出值归零");
        Assert(!GuardIndicatorSupervisor.TryValidatePauseMinutes(0, out _), "零时长必须被拒绝");
        Assert(!GuardIndicatorSupervisor.TryValidatePauseMinutes(-30, out _), "负时长必须被拒绝");

        Assert(GuardIndicatorSupervisor.TryValidatePauseMinutes(1, out int minimum) && minimum == 1,
            "最小 1 分钟必须被接受并原样输出");
        Assert(GuardIndicatorSupervisor.TryValidatePauseMinutes(30, out int normal) && normal == 30,
            "常规档位时长必须被接受");
        Assert(GuardIndicatorSupervisor.TryValidatePauseMinutes(SmartLockGuardLimits.MaxPauseMinutes, out int maximum)
            && maximum == SmartLockGuardLimits.MaxPauseMinutes,
            "24 小时上限边界必须被接受");
        Assert(!GuardIndicatorSupervisor.TryValidatePauseMinutes(SmartLockGuardLimits.MaxPauseMinutes + 1, out _),
            "超过 24 小时必须被拒绝");
        Assert(!GuardIndicatorSupervisor.TryValidatePauseMinutes(int.MaxValue, out _),
            "极端大值不得溢出或被解释为无限期暂停");
    }
}
#endif