# Smart Lock Camera Failure Safety Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 普通摄像头持续异常时确保离席锁屏在限定时间内发生，同时保留确认的视频会议占用兼容性，并移除后台 JPEG 拍照依赖。

**Architecture:** 用 `FaceDetectionResult.IsCameraBusy` 明确区分确认的外部占用与普通故障。定时巡检的普通故障复用现有倒计时安全闭环；后台采集统一使用 FrameReader，交互录入的 JPEG 兜底独立隔离异常。

**Tech Stack:** C#、.NET 10、WPF、WinRT MediaCapture/MediaFrameReader、项目内置 DEBUG 自测套件。

## Global Constraints

- 设计依据：`docs/superpowers/specs/2026-11-24-smart-lock-camera-failure-design.md`。
- 保留工作区已有修改，不重置、不覆盖、不提交 Git。
- 不新增依赖，不新增用户配置，不修改人脸模型和阈值。
- 只有确认其他进程使用摄像头时才能设置 `IsCameraBusy=true`；禁止通过错误文案推断。
- 零帧或单帧不得作为“已确认无人”的成功结果。
- 保留 `OperationCanceledException`、操作代数和锁屏状态保护。
- 测试命令统一为 `dotnet run --configuration Debug --project RestoreDesktopIcons.csproj -- test-smartlock`，构建命令为 `dotnet build RestoreDesktopIcons.csproj --configuration Debug`。

---

### Task 1: 用状态机回归测试锁定安全失败策略

**Files:**
- Modify: `Tests/SmartLockStateMachineTests.cs:229-245,255-281,538-554,990-1031`
- Modify: `Services/CameraFaceDetectionService.cs:40-70`（仅增加结果属性）
- Modify: `Services/SmartLockService.cs:1986-2016`

**Interfaces:**
- Consumes: 现有 `StartCountdown(int, bool, bool, string?, bool?)`、`LockWorkStationNow(string)`、`OnRetryBackoff(uint)`。
- Produces: `FaceDetectionResult.IsCameraBusy: bool`，以及普通故障进入倒计时、确认占用退避的状态机行为。

- [ ] **Step 1: 增加可区分的结果工厂与四个回归场景**

在结果模型增加默认值为 `false` 的属性，使测试能够编译：

```csharp
public bool IsCameraBusy { get; init; }
```

将普通错误与确认占用分开：

```csharp
private static FaceDetectionResult MakeDeviceErrorResult() => new()
{
    IsSuccess = false,
    UsedOwnerVerification = true,
    Message = "摄像头抽帧失败: 媒体类型不受支持"
};

private static FaceDetectionResult MakeCameraBusyResult() => new()
{
    IsSuccess = false,
    IsCameraBusy = true,
    UsedOwnerVerification = true,
    Message = "摄像头正被其他应用独占占用"
};
```

新增持续普通异常测试，使用现有连续核验返回值模拟截止仍失败：

```csharp
private static async Task T23_CameraFailureSafety_PersistentFailureLocksAsync()
{
    var h = new FakeSmartLockHarness
    {
        OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeDeviceErrorResult()),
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
        "普通摄像头异常必须进入倒计时，不得无限退避");

    h.AdvanceMilliseconds(250);
    await SmartLockService.ProcessMonitorTickAsync();
    Assert(h.LockCallCount == 1 && !SmartLockService.IsCountingDown,
        "倒计时结束摄像头仍不可用必须安全锁屏一次");
}
```

新增零倒计时与短暂恢复测试：

```csharp
private static async Task T24_CameraFailureSafety_ZeroCountdownAndRecoveryAsync()
{
    var immediate = new FakeSmartLockHarness
    {
        OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeDeviceErrorResult())
    };
    SmartLockService.InstallTestHooksAndReset(immediate.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 0));
    immediate.AdvanceSeconds(60);
    await SmartLockService.ProcessMonitorTickAsync();
    Assert(immediate.LockCallCount == 1, "零倒计时配置下普通摄像头异常必须立即锁屏");

    var recovered = new FakeSmartLockHarness
    {
        OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeDeviceErrorResult()),
        OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
        {
            CompletedByMatch = true,
            FinalResult = MakeOwnerResult(0.82)
        })
    };
    SmartLockService.InstallTestHooksAndReset(recovered.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5));
    recovered.AdvanceSeconds(60);
    await SmartLockService.ProcessMonitorTickAsync();
    recovered.AdvanceMilliseconds(250);
    await SmartLockService.ProcessMonitorTickAsync();
    Assert(recovered.LockCallCount == 0 && !SmartLockService.IsCountingDown,
        "倒计时内确认主人必须取消锁屏");
}
```

新增确认占用退避测试：

```csharp
private static async Task T25_CameraFailureSafety_KnownBusyRetriesWithoutLockAsync()
{
    var h = new FakeSmartLockHarness
    {
        OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeCameraBusyResult())
    };
    SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120));

    h.AdvanceSeconds(60);
    await SmartLockService.ProcessMonitorTickAsync();
    Assert(!SmartLockService.IsCountingDown && h.LockCallCount == 0,
        "确认的视频占用不得触发锁屏倒计时");
    Assert(SmartLockService.GetRuntimeSnapshot().Phase == SmartLockMonitorPhase.RetryBackoff,
        "确认的视频占用应保持默认复检退避");

    h.AdvanceSeconds(120);
    await SmartLockService.ProcessMonitorTickAsync();
    Assert(h.DetectPresenceCallCount == 2 && h.LockCallCount == 0,
        "确认的视频占用应按默认间隔再次检测");
}
```

注册 T23–T25；T04 的退避用例和 T14 的视频会议用例改用 `MakeCameraBusyResult()`，普通错误工厂不得再冒充外部占用。

- [ ] **Step 2: 运行测试并确认新安全用例失败**

Run: `dotnet run --configuration Debug --project RestoreDesktopIcons.csproj -- test-smartlock`

Expected: T23、T24 失败，因为当前普通异常只退避；T25 通过，因为旧代码本来就退避。不得出现编译错误。

- [ ] **Step 3: 实现普通故障的倒计时安全闭环**

在定时巡检 `!result.IsSuccess` 分支保留取消、遮挡和硬件缺失前置逻辑，然后将原统一退避改为：

```csharp
if (result.IsCameraBusy)
{
    _timing.OnRetryBackoff(currentIdleAfterCheck);
    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 摄像头被外部应用占用: {result.Message}";
    AddHistoryLog("设备占用", "#FEF3C7", "#B45309",
        $"空闲 {currentIdleAfterCheck}s · {result.Message}（将在默认 {RecheckIntervalSeconds}s 后重试）");
    return;
}

_lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 摄像头未就绪，进入安全核验: {result.Message}";
if (_countdownSeconds <= 0)
{
    AddHistoryLog("设备异常锁屏", "#FEE2E2", "#B91C1C",
        $"空闲 {currentIdleAfterCheck}s · {result.Message}，零倒计时配置下按安全策略锁屏");
    LockWorkStationNow($"空闲 {currentIdleAfterCheck} 秒且摄像头不可用 ({result.Message})");
    return;
}

AddHistoryLog("设备异常复核", "#FEF3C7", "#B45309",
    $"空闲 {currentIdleAfterCheck}s · {result.Message}，启动 {_countdownSeconds}s 安全核验，截止仍不可用将锁屏");
StartCountdown(
    _countdownSeconds,
    requireOwnerVerification: ownerMode,
    isWakeInputPrompt: false,
    initialHint: "摄像头暂时不可用：系统将继续尝试核验，截止时间仍无法确认在岗将自动锁屏");
return;
```

- [ ] **Step 4: 运行全部自测**

Run: `dotnet run --configuration Debug --project RestoreDesktopIcons.csproj -- test-smartlock`

Expected: 所有时间策略与 T01–T25 通过，真实锁屏和真实摄像头均不被测试调用。

---

### Task 2: 后台移除 JPEG 兜底并传递结构化占用状态

**Files:**
- Modify: `Services/CameraFaceDetectionService.cs:289-314,417-1099`
- Test: `Tests/SmartLockStateMachineTests.cs`（复用 T23–T25）

**Interfaces:**
- Consumes: Task 1 的 `IsCameraBusy` 和状态机分类。
- Produces: 后台仅 FrameReader 的 `DetectPresenceCoreAsync`；明确的有效帧不足失败；确认外部占用时的 `IsCameraBusy=true`。

- [ ] **Step 1: 在预览结果复制中保留占用属性**

在 `DetectPresenceAsync` 重建带标注结果的代码中加入：

```csharp
IsCameraBusy = rawOutput.Result.IsCameraBusy,
```

确保 `includePreviewImage=true` 不会丢失分类。

- [ ] **Step 2: 删除后台 JPEG 拍照路径**

从 `DetectPresenceCoreAsync` 删除 `usedPhotoFallback` 变量以及 `frameReaderInsufficient` 后的整个 `CapturePhotoToStreamAsync` 块。保留 `CaptureAndEnrollOwnerCoreAsync` 的交互录入拍照路径。

后台不再出现以下调用：

```csharp
// 此调用只能保留在 CaptureAndEnrollOwnerCoreAsync，不得保留在 DetectPresenceCoreAsync。
await mediaCapture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), stream);
```

- [ ] **Step 3: 统一校验后台有效帧并设置确认占用**

将后台采集后的无帧/共享帧不足分支合并为统一规则：未满足提前完成条件且有效帧少于两帧时返回失败；只有 `proactiveSharedAppKey` 非空且当前确为共享读取时才标记确认占用。

```csharp
bool attemptSatisfied = useOnnxOwnerVerify
    ? (isOwnerMatched || (detectedBoxes.Count > 0 && FaceOwnerRecognitionService.EnrolledSampleCount == 0))
    : detectedBoxes.Count > 0;

if (!attemptSatisfied && analyzedDistinctFrames < 2)
{
    bool knownExternalOccupancy = isSharedReadOnly && !string.IsNullOrEmpty(proactiveSharedAppKey);
    string occupancyNote = knownExternalOccupancy
        ? $"摄像头正被其他应用 ({Path.GetFileName(proactiveSharedAppKey)}) 使用，"
        : string.Empty;
    return new RawCaptureOutput
    {
        Result = new FaceDetectionResult
        {
            IsSuccess = false,
            IsCameraBusy = knownExternalOccupancy,
            UsedOwnerVerification = useOnnxOwnerVerify,
            ElapsedMilliseconds = sw.ElapsedMilliseconds,
            DeviceName = deviceName,
            Message = analyzedDistinctFrames == 0
                ? $"{occupancyNote}摄像头未输出有效视频帧。"
                : $"{occupancyNote}摄像头有效视频帧不足（仅 {analyzedDistinctFrames} 帧），本次无法安全判定。"
        }
    };
}
```

在主动共享后回退独占仍被已知外部进程冲突的返回结果中设置：

```csharp
IsCameraBusy = true,
```

不得给普通 catch、权限失败、硬件缺失或未知无帧设置该属性。

- [ ] **Step 4: 静态检查与完整回归**

Run: `dotnet run --configuration Debug --project RestoreDesktopIcons.csproj -- test-smartlock`

Expected: 全部自测通过。

Run: `git diff --check`

Expected: 无空白错误。检查后台方法不存在 JPEG 拍照调用，交互录入仍保留一处。

---

### Task 3: 隔离交互录入拍照异常并增强现场诊断

**Files:**
- Modify: `Services/CameraFaceDetectionService.cs:417-1099,1760-2150`
- Modify: `docs/superpowers/specs/2026-11-24-smart-lock-camera-failure-design.md`（仅实际行为与确认设计有偏差时同步）

**Interfaces:**
- Consumes: 现有 `OwnerEnrollmentResult`、`RawEnrollOutput`、`AppLogger.Warn(string, Exception)`。
- Produces: 可转换为录入失败的局部拍照异常，以及带 HRESULT 和采集上下文的日志。

- [ ] **Step 1: 局部捕获交互录入的拍照/解码异常**

仅包围 `CaptureAndEnrollOwnerCoreAsync` 的 JPEG 拍照与解码块；`OperationCanceledException` 必须继续抛出。其他异常记录后让既有 `capturedBgra == null` 分支返回录入失败：

```csharp
if (capturedBgra == null && !isSharedReadOnly && mediaCapture != null)
{
    try
    {
        using var stream = new InMemoryRandomAccessStream();
        await mediaCapture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), stream).AsTask(token).ConfigureAwait(false);
        stream.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        using var rawBitmap = await decoder.GetSoftwareBitmapAsync().AsTask(token).ConfigureAwait(false);
        imgWidth = rawBitmap.PixelWidth;
        imgHeight = rawBitmap.PixelHeight;
        capturedBgra = ExtractBgra32Pixels(rawBitmap);
    }
    catch (OperationCanceledException)
    {
        throw;
    }
    catch (Exception ex)
    {
        AppLogger.Warn($"[SmartLock] 主人录入 JPEG 拍照兜底失败 (HRESULT=0x{ex.HResult:X8}, 设备={deviceName})", ex);
    }
}
```

- [ ] **Step 2: 给后台异常增加采集上下文**

把后台 `deviceName`、共享状态、首帧/有效帧和 FrameReader 状态保存在 catch 可访问的局部变量中，在普通异常日志加入：

```csharp
AppLogger.Warn(
    $"[SmartLock] 摄像头抽帧或人脸检测异常 " +
    $"(HRESULT=0x{ex.HResult:X8}, 设备={deviceName}, 模式={(isSharedReadOnly ? "SharedReadOnly" : "ExclusiveControl")}, " +
    $"首帧={capturedViaFrameReader}, 有效帧={analyzedDistinctFrames}, Reader={frameReaderStartStatus})",
    ex);
```

`frameReaderStartStatus` 使用字符串局部变量，初始为 `NotStarted`，在每次 `StartAsync` 后记录实际枚举值；视频格式能取得时追加分辩率、帧率和 subtype。不得记录人脸像素、特征或完整设备 ID。

- [ ] **Step 3: 更新过时注释并自审差异**

检查修改区域的注释，确保不再描述后台“回退至内存流抓拍”，并确认交互录入注释仍准确。对照设计逐项检查普通故障、确认占用、零/单帧和取消行为。

- [ ] **Step 4: 运行最终自动化验证**

Run: `dotnet run --configuration Debug --project RestoreDesktopIcons.csproj -- test-smartlock`

Expected: 全部自测通过，退出码 0。

Run: `dotnet build RestoreDesktopIcons.csproj --configuration Debug`

Expected: 构建成功，无新增编译警告。

Run: `git diff --check && git status --short`

Expected: 无空白错误；只出现用户已有修改、本任务源码/测试和两份 Superpowers 文档，不保留测试输出文件。

- [ ] **Step 5: 真实设备端到端验证**

在不向真实测试钩子注入结果的正常程序中：

1. 摄像头正常工作且离席，确认首检后进入倒计时并锁屏。
2. 倒计时期间回到镜头前，确认识别主人后取消锁屏。
3. 打开实际视频应用，确认共享检测不干扰画面，明确占用时按退避处理。
4. 若可安全复现摄像头无帧/媒体类型异常，确认截止后锁屏且日志含 HRESULT 与帧上下文；无法复现时在交付说明中明确此项未实测，不能用单元测试冒充真实驱动验证。
