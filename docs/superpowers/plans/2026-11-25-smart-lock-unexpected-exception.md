# Smart Lock Unexpected Exception Safety Deadline Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** 定时巡检发生未预期异常时，在现有倒计时截止时间后安全锁屏，同时保持确认视频占用的结构化退避例外。

**Architecture:** 将结构化 `!IsSuccess` 与最外层 `catch` 的零倒计时/限时倒计时处理收敛到同一私有辅助方法。`IsCameraBusy=true` 仍在进入辅助方法前返回，意外异常不得通过异常文本推断外部占用。

**Tech Stack:** C#、.NET 10、WPF、现有 `test-smartlock` 自测入口。

## Global Constraints

- 不新增依赖，不修改摄像头共享、录入、主人阈值或倒计时配置。
- 确认视频占用继续由 `FaceDetectionResult.IsCameraBusy` 表达。
- 未预期异常不得无限停留于 `RetryBackoff`。
- 本次不自动提交 Git；完成后报告变更与验证结果。

---

### Task 1: 定时巡检意外异常进入现有安全截止时间

**Files:**
- Modify: `Tests/SmartLockStateMachineTests.cs`
- Modify: `Services/SmartLockService.cs:1986-2034,2188-2192`

**Interfaces:**
- Consumes: `FakeSmartLockHarness.OnDetectPresence`、`SmartLockService.ProcessMonitorTickAsync()`、现有 `StartCountdown` 和 `FinalVerifyAndLockAsync`。
- Produces: `HandleScheduledCameraFailureSafety(uint currentIdleSeconds, bool ownerMode, string message)`，统一普通故障与意外异常的安全倒计时行为。

- [x] **Step 1: 注册并编写 T26 失败测试**

新增 `T26_定时巡检未预期异常_限时截止锁屏与零倒计时立即锁屏`，使用 `Task.FromException<FaceDetectionResult>(new InvalidOperationException("unexpected native failure"))`：

```csharp
var h = new FakeSmartLockHarness
{
    OnDetectPresence = (_, _, _, _) => Task.FromException<FaceDetectionResult>(
        new InvalidOperationException("unexpected native failure")),
    OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
    {
        CompletedByDeadline = true,
        FinalResult = MakeDeviceErrorResult()
    })
};
SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5));
h.AdvanceSeconds(60);
await SmartLockService.ProcessMonitorTickAsync();
Assert(SmartLockService.IsCountingDown && h.LockCallCount == 0,
    "定时巡检未预期异常必须进入安全倒计时，不得无限退避");
h.AdvanceMilliseconds(250);
await SmartLockService.ProcessMonitorTickAsync();
Assert(h.LockCallCount == 1 && !SmartLockService.IsCountingDown,
    "未预期异常在倒计时截止仍未恢复时必须锁屏一次");
```

再用同一异常工厂和 `countdownSec: 0` 验证第一次巡检立即锁屏。现有 T25 不改，持续验证确认占用不启动倒计时且按默认间隔复检。

- [x] **Step 2: 运行测试并确认 T26 按预期失败**

Run:

```bash
dotnet build RestoreDesktopIcons.csproj --configuration Debug -p:OutputPath=bin/x64/DebugTests/net10.0-windows/
dotnet run --configuration Debug --project RestoreDesktopIcons.csproj --no-build -p:OutputPath=bin/x64/DebugTests/net10.0-windows/ -- test-smartlock
```

Expected: T26 第一条断言失败，因为旧 `catch` 只调用 `_timing.OnRetryBackoff(...)`；T25 保持通过。

- [x] **Step 3: 实现统一故障安全辅助方法**

在 `SmartLockService` 中添加：

```csharp
private static void HandleScheduledCameraFailureSafety(
    uint currentIdleSeconds,
    bool ownerMode,
    string message)
{
    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 摄像头未就绪，进入安全核验: {message}";
    if (_countdownSeconds <= 0)
    {
        AddHistoryLog("设备异常锁屏", "#FEE2E2", "#B91C1C",
            $"空闲 {currentIdleSeconds}s · {message}，零倒计时配置下按安全策略锁屏");
        LockWorkStationNow($"空闲 {currentIdleSeconds} 秒且摄像头不可用 ({message})");
        return;
    }

    AddHistoryLog("设备异常复核", "#FEF3C7", "#B45309",
        $"空闲 {currentIdleSeconds}s · {message}，启动 {_countdownSeconds}s 安全核验，截止仍不可用将锁屏");
    StartCountdown(
        _countdownSeconds,
        requireOwnerVerification: ownerMode,
        isWakeInputPrompt: false,
        initialHint: "摄像头暂时不可用：系统将继续尝试核验，截止时间仍无法确认在岗将自动锁屏");
}
```

结构化 `!result.IsSuccess && !result.IsCameraBusy` 分支调用该辅助方法。最外层 `catch` 记录原异常后调用同一辅助方法；`result.IsCameraBusy` 分支保持原样并先于辅助方法返回。

- [x] **Step 4: 运行完整测试与构建**

Run: Step 2 的两条命令。

Expected: 34/34 通过，构建 0 警告、0 错误；T23–T25 均保持通过。

- [x] **Step 5: 清理并检查交付物**

删除 `bin/x64/DebugTests`，运行 `git status --short` 和 `git diff --check`。确认没有临时相机入口、截图或测试输出进入工作区。

- [x] **Step 6: 真实进程异常注入与系统锁屏回归**

临时 Debug 构建通过进程级环境变量，仅对本次测试进程的初次巡检、倒计时核验和终检抛出 `InvalidOperationException`。2026-11-25 10:16:39.968 捕获 `RunScheduledCameraCheckAsync` 最外层异常并启动 5 秒复核；倒计时核验与终检持续异常，10:16:45.037 实际调用 `LockWorkStation`；10:16:50 检测到真实解锁恢复。测试后已删除全部注入代码、重建并启动正常版本，再次运行 34/34 自测通过。未对真实摄像头驱动进行破坏性操作。
