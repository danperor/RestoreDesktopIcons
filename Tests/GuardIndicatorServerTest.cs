#if DEBUG
using System.IO;
using System.Text;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 守护指示器 IPC 服务端自测：真实 NamedPipe 回环（独立随机管道名，绝不连接或干扰正在运行的生产实例）、
/// 最新状态缓存下发、命令接收、JSON 协议边界与释放幂等。
/// </summary>
internal static class GuardIndicatorServerTest
{
    private static readonly DateTime BaseUtc = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"断言失败: {message}");
    }

    internal static async Task WaitUntilAsync(Func<bool> condition, string description, int timeoutMs = 10000)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"等待超时: {description}");
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private static SmartLockGuardStatus MakeStatus(long sequence, SmartLockProtectionState state, bool paused) => new()
    {
        Sequence = sequence,
        HeartbeatUtc = BaseUtc,
        MonitorLoopLastTickUtc = BaseUtc,
        ProcessId = 4321,
        ProtectionState = state,
        PauseUntilUtc = paused ? BaseUtc.AddMinutes(15) : null,
        SelfCheckPassed = true,
        DegradedReason = null,
        ExplicitShutdown = false
    };

    public static async Task<(int Passed, int Failed, string Report)> RunAllAsync()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("S01_回环连接建立后应立即收到连接前缓存的最新快照", S01_LatestStatusReplayedOnConnectAsync),
            ("S02_暂停命令接收与后续状态帧按序发布", S02_CommandReceiveAndOrderedStatusFramesAsync),
            ("S03_重复Start与重复Dispose幂等_释放后发布静默忽略", S03_StartDisposeIdempotentAsync),
            ("S04_JSON协议_枚举字符串_大小写不敏感_非法与超长行拒绝", S04_JsonProtocolBoundariesAsync),
            ("S05_空行非法JSON与空命令名被忽略_合法命令仍处理且连接不断开", S05_InvalidCommandLinesIgnoredAndConnectionSurvivesAsync),
            ("S06_同步Publish包装可用_对端不读取写超时后必须断开当前连接", S06_PublishSyncWrapperAndWriteTimeoutDropsConnectionAsync),
            ("S07_诊断辅助_完成失败异步观察_失败退避_停止等待各分支", S07_DiagnosticsBranchesAsync)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"守护指示器 IPC 服务端自测报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine("============================================================");

        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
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

    private static async Task S01_LatestStatusReplayedOnConnectAsync()
    {
        string pipeName = $"RestoreDesktopIcons.Test.Guard.S01.{Guid.NewGuid():N}";
        using var server = new GuardIndicatorServer(pipeName);
        Assert(!server.IsClientConnected, "初始状态不得存在客户端连接");

        // 监听启动前发布的快照必须被缓存，供后连接的指示器立即获得最新状态
        await server.PublishAsync(MakeStatus(7, SmartLockProtectionState.Paused, paused: true));
        server.Start();

        using var client = new GuardIndicatorClient(pipeName);
        var frames = new List<SmartLockGuardStatus>();
        client.StatusReceived += status => { lock (frames) frames.Add(status); };
        client.Start();

        await WaitUntilAsync(() => server.IsClientConnected && client.IsConnected, "IPC 回环连接建立");
        await WaitUntilAsync(() => { lock (frames) return frames.Count >= 1; }, "连接后立即下发缓存快照");

        SmartLockGuardStatus first;
        lock (frames) first = frames[0];
        Assert(first.Sequence == 7 && first.ProcessId == 4321, "缓存快照的心跳序号与主进程 PID 必须完整保真");
        Assert(first.ProtectionState == SmartLockProtectionState.Paused && first.PauseUntilUtc == BaseUtc.AddMinutes(15),
            "缓存快照必须保真发布暂停状态与截止时刻");
        Assert(first.SelfCheckPassed && !first.ExplicitShutdown, "自检与显式退出标记必须保真");
    }

    private static async Task S02_CommandReceiveAndOrderedStatusFramesAsync()
    {
        string pipeName = $"RestoreDesktopIcons.Test.Guard.S02.{Guid.NewGuid():N}";
        using var server = new GuardIndicatorServer(pipeName);
        var commands = new List<SmartLockGuardCommand>();
        server.CommandReceived += command => { lock (commands) commands.Add(command); };
        server.Start();

        using var client = new GuardIndicatorClient(pipeName);
        var frames = new List<SmartLockGuardStatus>();
        client.StatusReceived += status => { lock (frames) frames.Add(status); };
        client.Start();
        await WaitUntilAsync(() => server.IsClientConnected && client.IsConnected, "IPC 回环连接建立");

        await client.SendCommandAsync(new SmartLockGuardCommand { Command = "pause", PauseMinutes = 15, ProcessId = 999 });
        await WaitUntilAsync(() => { lock (commands) return commands.Count >= 1; }, "服务端收到暂停命令");
        SmartLockGuardCommand received;
        lock (commands) received = commands[0];
        Assert(received.Command == "pause" && received.PauseMinutes == 15 && received.ProcessId == 999,
            "暂停命令的名称、时长与指示器 PID 必须完整保真");

        await server.PublishAsync(MakeStatus(1, SmartLockProtectionState.Paused, paused: true));
        await server.PublishAsync(MakeStatus(2, SmartLockProtectionState.Guarding, paused: false));
        await WaitUntilAsync(() => { lock (frames) return frames.Count >= 2; }, "客户端收到两帧状态");
        lock (frames)
        {
            Assert(frames[0].Sequence == 1 && frames[1].Sequence == 2, "状态帧必须按发布顺序到达");
            Assert(frames[1].ProtectionState == SmartLockProtectionState.Guarding && frames[1].PauseUntilUtc is null,
                "恢复后的快照必须清空暂停截止");
        }
    }

    private static async Task S03_StartDisposeIdempotentAsync()
    {
        string pipeName = $"RestoreDesktopIcons.Test.Guard.S03.{Guid.NewGuid():N}";
        var server = new GuardIndicatorServer(pipeName);
        server.Start();
        server.Start();
        server.Dispose();
        server.Dispose();

        // 释放后发布必须静默忽略，绝不抛出导致主进程退出路径二次故障
        await server.PublishAsync(MakeStatus(1, SmartLockProtectionState.Guarding, paused: false));
        Assert(!server.IsClientConnected, "释放后不得报告仍存在客户端连接");

        var neverStarted = new GuardIndicatorServer(pipeName + ".Never");
        neverStarted.Dispose();
        await neverStarted.PublishAsync(MakeStatus(2, SmartLockProtectionState.Guarding, paused: false));
    }

    private static async Task S04_JsonProtocolBoundariesAsync()
    {
        var status = MakeStatus(11, SmartLockProtectionState.Paused, paused: true);
        string line = GuardIndicatorJson.Serialize(status);
        Assert(line.Contains("\"Paused\"", StringComparison.Ordinal), "枚举必须以字符串序列化，保证协议可读与向后兼容");

        Assert(GuardIndicatorJson.TryDeserialize<SmartLockGuardStatus>(line, out SmartLockGuardStatus? parsed) && parsed is not null,
            "合法状态行必须可反序列化");
        Assert(parsed!.Sequence == 11 && parsed.ProtectionState == SmartLockProtectionState.Paused
            && parsed.PauseUntilUtc == status.PauseUntilUtc && parsed.ProcessId == 4321,
            "JSON 往返必须保真全部关键字段");

        string lowerCaseEnum = line.Replace("\"Paused\"", "\"paused\"", StringComparison.Ordinal);
        Assert(GuardIndicatorJson.TryDeserialize<SmartLockGuardStatus>(lowerCaseEnum, out SmartLockGuardStatus? tolerant)
            && tolerant!.ProtectionState == SmartLockProtectionState.Paused,
            "协议反序列化必须大小写不敏感");

        Assert(!GuardIndicatorJson.TryDeserialize<SmartLockGuardStatus>("{ this is not valid json", out _),
            "非法 JSON 必须返回失败而不是抛出导致监听循环崩溃");
        string oversized = new('x', GuardIndicatorJson.MaxLineLength + 1);
        Assert(!GuardIndicatorJson.TryDeserialize<SmartLockGuardStatus>(oversized, out _),
            "超长行必须被拒绝，防止异常对端造成内存压力");
        await Task.CompletedTask;
    }

    private static async Task S05_InvalidCommandLinesIgnoredAndConnectionSurvivesAsync()
    {
        string pipeName = $"RestoreDesktopIcons.Test.Guard.S05.{Guid.NewGuid():N}";
        using var server = new GuardIndicatorServer(pipeName);
        var commands = new List<SmartLockGuardCommand>();
        server.CommandReceived += command => { lock (commands) commands.Add(command); };
        server.Start();

        // 使用原始管道客户端直接写入恶意/损坏输入，验证服务端命令解析的鲁棒性
        using var rawClient = new System.IO.Pipes.NamedPipeClientStream(
            ".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await rawClient.ConnectAsync(5000);
        var writer = new StreamWriter(rawClient, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };

        await writer.WriteLineAsync(string.Empty);
        await writer.WriteLineAsync("this-is-not-json");
        await writer.WriteLineAsync("{}");
        await writer.WriteLineAsync(GuardIndicatorJson.Serialize(new SmartLockGuardCommand { Command = "resume", ProcessId = 77 }));

        await WaitUntilAsync(() => { lock (commands) return commands.Count >= 1; }, "非法输入之后合法命令仍被处理");
        lock (commands)
        {
            Assert(commands.Count == 1, $"空行、非法 JSON 与空命令名都不得触发命令事件，实际触发 {commands.Count} 条");
            Assert(commands[0].Command == "resume" && commands[0].ProcessId == 77, "唯一被接受的必须是合法恢复命令");
        }
        Assert(server.IsClientConnected, "非法输入不得破坏已建立的 IPC 连接");
    }

    private static async Task S06_PublishSyncWrapperAndWriteTimeoutDropsConnectionAsync()
    {
        // A. 生产主循环使用的同步 Publish 包装（fire-and-forget）必须真正送达状态帧
        string pipeName = $"RestoreDesktopIcons.Test.Guard.S06A.{Guid.NewGuid():N}";
        using (var server = new GuardIndicatorServer(pipeName))
        {
            server.Start();
            using var client = new GuardIndicatorClient(pipeName);
            var frames = new List<SmartLockGuardStatus>();
            client.StatusReceived += status => { lock (frames) frames.Add(status); };
            client.Start();
            await WaitUntilAsync(() => server.IsClientConnected && client.IsConnected, "同步发布回环连接建立");

            server.Publish(MakeStatus(21, SmartLockProtectionState.Guarding, paused: false));
            await WaitUntilAsync(() => { lock (frames) return frames.Count >= 1; }, "同步 Publish 状态帧送达");
            lock (frames) Assert(frames[0].Sequence == 21, "同步 Publish 包装必须真实发布状态而非丢弃");
        }

        // B. 对端完全不读取时，8MB 状态帧必然超出管道缓冲并触发 1.5s 写超时，必须断开当前连接并保留缓存能力
        string stalledPipe = $"RestoreDesktopIcons.Test.Guard.S06B.{Guid.NewGuid():N}";
        using var stalledServer = new GuardIndicatorServer(stalledPipe);
        stalledServer.Start();
        using var rawClient = new System.IO.Pipes.NamedPipeClientStream(
            ".", stalledPipe, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await rawClient.ConnectAsync(5000);
        await WaitUntilAsync(() => stalledServer.IsClientConnected, "不读取的原始客户端已接入");

        var oversizedStatus = MakeStatus(30, SmartLockProtectionState.Guarding, paused: false);
        oversizedStatus.DegradedReason = new string('x', 8 * 1024 * 1024);
        await stalledServer.PublishAsync(oversizedStatus);
        Assert(!stalledServer.IsClientConnected, "写入超时后必须断开失效连接，绝不能无限阻塞主进程发布");

        await stalledServer.PublishAsync(MakeStatus(31, SmartLockProtectionState.Guarding, paused: false));
        Assert(!stalledServer.IsClientConnected, "断开后发布应仅更新缓存并等待指示器重连");
    }

    private static async Task S07_DiagnosticsBranchesAsync()
    {
        GuardIndicatorIpcDiagnostics.Observe(Task.CompletedTask, "已完成任务不得记录错误");
        GuardIndicatorIpcDiagnostics.Observe(Task.FromException(new InvalidOperationException("模拟同步失败")), "模拟同步失败");

        var faultedLater = Task.Run(async () =>
        {
            await Task.Delay(100).ConfigureAwait(false);
            throw new InvalidOperationException("模拟异步发布失败");
        });
        GuardIndicatorIpcDiagnostics.Observe(faultedLater, "模拟异步失败");
        try { await faultedLater; } catch (InvalidOperationException) { }

        await GuardIndicatorIpcDiagnostics.DelayAfterFailureAsync(CancellationToken.None);
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await GuardIndicatorIpcDiagnostics.DelayAfterFailureAsync(canceled.Token);
        }

        using (var nullTask = new CancellationTokenSource())
        {
            GuardIndicatorIpcDiagnostics.WaitForCompletion(null, nullTask, "空任务直接释放");
        }
        using (var completed = new CancellationTokenSource())
        {
            GuardIndicatorIpcDiagnostics.WaitForCompletion(Task.CompletedTask, completed, "已完成任务直接释放");
        }
        using (var canceledWait = new CancellationTokenSource())
        {
            GuardIndicatorIpcDiagnostics.WaitForCompletion(Task.FromCanceled(new CancellationToken(true)), canceledWait, "取消异常属正常停止");
        }
        using (var faultedWait = new CancellationTokenSource())
        {
            GuardIndicatorIpcDiagnostics.WaitForCompletion(Task.FromException(new InvalidOperationException("停止异常")), faultedWait, "停止异常必须被记录而非抛出");
        }

        // 超时分支：2 秒等待后仍未完成，必须告警并在任务结束后延迟释放生命周期令牌
        var slowLifetime = new CancellationTokenSource();
        var slowTask = Task.Delay(3000);
        GuardIndicatorIpcDiagnostics.WaitForCompletion(slowTask, slowLifetime, "停止等待超时");
        await slowTask;
        await Task.Delay(100);
    }
}
#endif