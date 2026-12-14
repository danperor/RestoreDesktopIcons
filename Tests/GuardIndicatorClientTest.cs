#if DEBUG
using System.IO;
using System.Text;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 守护指示器 IPC 客户端自测：命令入参校验、未连接/已释放时的静默降级、
/// 回环状态接收与命令上报、服务端断连后的掉线识别。
/// 全部使用独立随机管道名，绝不触碰生产管道与正在运行的真实守护实例。
/// </summary>
internal static class GuardIndicatorClientTest
{
    private static readonly DateTime BaseUtc = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"断言失败: {message}");
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action, string message) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException($"断言失败: {message}");
    }

    public static async Task<(int Passed, int Failed, string Report)> RunAllAsync()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("C01_命令入参校验_空命令与空对象必须抛参数异常", C01_CommandArgumentValidationAsync),
            ("C02_未启动未连接时发送命令静默降级不抛出", C02_DisconnectedSendIsSilentAsync),
            ("C03_回环接收守护状态并上报恢复命令", C03_LoopbackStatusAndResumeCommandAsync),
            ("C04_释放幂等且释放后发送与连接状态安全", C04_DisposeIdempotentAndSafeAsync),
            ("C05_服务端断连后客户端必须识别掉线", C05_ServerDisconnectDetectedAsync),
            ("C06_非法状态行被忽略_后续合法状态帧仍接收且不掉线", C06_InvalidStatusLinesIgnoredAndValidFrameProcessedAsync),
            ("C07_同步SendCommand包装可用_对端不读取写超时后掉线并重连", C07_SendCommandSyncWrapperAndWriteTimeoutDropsConnectionAsync)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"守护指示器 IPC 客户端自测报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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

    private static async Task C01_CommandArgumentValidationAsync()
    {
        using var client = new GuardIndicatorClient($"RestoreDesktopIcons.Test.Guard.C01.{Guid.NewGuid():N}");
        await AssertThrowsAsync<ArgumentNullException>(
            () => client.SendCommandAsync(null!),
            "空命令对象必须抛 ArgumentNullException");
        await AssertThrowsAsync<ArgumentException>(
            () => client.SendCommandAsync(new SmartLockGuardCommand { Command = "   " }),
            "空白命令名必须抛 ArgumentException");
    }

    private static async Task C02_DisconnectedSendIsSilentAsync()
    {
        using var client = new GuardIndicatorClient($"RestoreDesktopIcons.Test.Guard.C02.{Guid.NewGuid():N}");
        Assert(!client.IsConnected, "未启动客户端不得报告已连接");

        // 未连接时业务命令与 ping 都必须静默返回，绝不能让指示器因发送失败而崩溃
        await client.SendCommandAsync(new SmartLockGuardCommand { Command = "pause", PauseMinutes = 30 });
        await client.SendCommandAsync(new SmartLockGuardCommand { Command = "indicator_ping", ProcessId = 123 });
        Assert(!client.IsConnected, "静默降级后仍应保持未连接状态");
    }

    private static async Task C03_LoopbackStatusAndResumeCommandAsync()
    {
        string pipeName = $"RestoreDesktopIcons.Test.Guard.C03.{Guid.NewGuid():N}";
        using var server = new GuardIndicatorServer(pipeName);
        var commands = new List<SmartLockGuardCommand>();
        server.CommandReceived += command => { lock (commands) commands.Add(command); };
        server.Start();

        using var client = new GuardIndicatorClient(pipeName);
        var frames = new List<SmartLockGuardStatus>();
        client.StatusReceived += status => { lock (frames) frames.Add(status); };
        client.Start();
        await GuardIndicatorServerTest.WaitUntilAsync(() => client.IsConnected, "客户端连接建立");

        await server.PublishAsync(new SmartLockGuardStatus
        {
            Sequence = 3,
            HeartbeatUtc = BaseUtc,
            MonitorLoopLastTickUtc = BaseUtc,
            ProcessId = 5150,
            ProtectionState = SmartLockProtectionState.Guarding,
            SelfCheckPassed = true
        });
        await GuardIndicatorServerTest.WaitUntilAsync(() => { lock (frames) return frames.Count >= 1; }, "客户端收到守护状态");
        lock (frames)
        {
            Assert(frames[0].Sequence == 3 && frames[0].ProcessId == 5150
                && frames[0].ProtectionState == SmartLockProtectionState.Guarding && frames[0].SelfCheckPassed,
                "客户端必须完整还原主进程健康快照");
        }

        await client.SendCommandAsync(new SmartLockGuardCommand { Command = "resume", ProcessId = 5151 });
        await GuardIndicatorServerTest.WaitUntilAsync(() => { lock (commands) return commands.Count >= 1; }, "服务端收到恢复命令");
        lock (commands)
        {
            Assert(commands[0].Command == "resume" && commands[0].ProcessId == 5151, "恢复命令必须保真送达主进程");
        }
    }

    private static async Task C04_DisposeIdempotentAndSafeAsync()
    {
        var client = new GuardIndicatorClient($"RestoreDesktopIcons.Test.Guard.C04.{Guid.NewGuid():N}");
        client.Start();
        client.Dispose();
        client.Dispose();

        Assert(!client.IsConnected, "释放后不得报告已连接");
        await client.SendCommandAsync(new SmartLockGuardCommand { Command = "resume" });

        var neverStarted = new GuardIndicatorClient($"RestoreDesktopIcons.Test.Guard.C04.Never.{Guid.NewGuid():N}");
        neverStarted.Dispose();
    }

    private static async Task C05_ServerDisconnectDetectedAsync()
    {
        string pipeName = $"RestoreDesktopIcons.Test.Guard.C05.{Guid.NewGuid():N}";
        var server = new GuardIndicatorServer(pipeName);
        server.Start();

        using var client = new GuardIndicatorClient(pipeName);
        client.Start();
        await GuardIndicatorServerTest.WaitUntilAsync(() => client.IsConnected && server.IsClientConnected, "回环连接建立");

        server.Dispose();
        await GuardIndicatorServerTest.WaitUntilAsync(() => !client.IsConnected, "服务端断连后客户端掉线识别", timeoutMs: 15000);
        Assert(!client.IsConnected, "主进程管道消失后客户端必须掉线，交由心跳租约判定状态未知");
    }

    private static async Task C06_InvalidStatusLinesIgnoredAndValidFrameProcessedAsync()
    {
        string pipeName = $"RestoreDesktopIcons.Test.Guard.C06.{Guid.NewGuid():N}";
        using var rawServer = new System.IO.Pipes.NamedPipeServerStream(
            pipeName,
            System.IO.Pipes.PipeDirection.InOut,
            1,
            System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);

        using var client = new GuardIndicatorClient(pipeName);
        var frames = new List<SmartLockGuardStatus>();
        client.StatusReceived += status => { lock (frames) frames.Add(status); };
        client.Start();

        using var connectTimeout = new CancellationTokenSource(10000);
        await rawServer.WaitForConnectionAsync(connectTimeout.Token);
        var writer = new StreamWriter(rawServer, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };

        // 原始对端写入损坏状态流：非法 JSON 与空行都必须被忽略，绝不能进入状态缩减
        await writer.WriteLineAsync("not-a-status-json");
        await writer.WriteLineAsync(string.Empty);
        await writer.WriteLineAsync(GuardIndicatorJson.Serialize(new SmartLockGuardStatus
        {
            Sequence = 5,
            HeartbeatUtc = BaseUtc,
            MonitorLoopLastTickUtc = BaseUtc,
            ProcessId = 6060,
            ProtectionState = SmartLockProtectionState.Guarding,
            SelfCheckPassed = true
        }));

        await GuardIndicatorServerTest.WaitUntilAsync(() => { lock (frames) return frames.Count >= 1; }, "非法状态行之后合法状态帧仍被接收");
        lock (frames)
        {
            Assert(frames.Count == 1, $"非法状态行与空行不得触发状态事件，实际触发 {frames.Count} 次");
            Assert(frames[0].Sequence == 5 && frames[0].ProcessId == 6060 && frames[0].SelfCheckPassed,
                "唯一进入状态缩减的必须是完整合法的守护快照");
        }
        Assert(client.IsConnected, "非法状态行不得导致客户端掉线");
    }

    private static async Task C07_SendCommandSyncWrapperAndWriteTimeoutDropsConnectionAsync()
    {
        // A. 指示器 UI 使用的同步 SendCommand 包装必须真正送达命令
        string pipeName = $"RestoreDesktopIcons.Test.Guard.C07A.{Guid.NewGuid():N}";
        using (var server = new GuardIndicatorServer(pipeName))
        {
            var commands = new List<SmartLockGuardCommand>();
            server.CommandReceived += command => { lock (commands) commands.Add(command); };
            server.Start();

            using var client = new GuardIndicatorClient(pipeName);
            client.Start();
            await GuardIndicatorServerTest.WaitUntilAsync(() => client.IsConnected && server.IsClientConnected, "同步命令回环连接建立");

            client.SendCommand(new SmartLockGuardCommand { Command = "pause", PauseMinutes = 45, ProcessId = 88 });
            await GuardIndicatorServerTest.WaitUntilAsync(() => { lock (commands) return commands.Count >= 1; }, "同步 SendCommand 命令送达");
            lock (commands) Assert(commands[0].PauseMinutes == 45 && commands[0].ProcessId == 88, "同步发送包装不得丢弃命令参数");
        }

        // B. 主进程侧对端不读取时，超大命令写超时必须让客户端掉线，避免指示器卡死
        string stalledPipe = $"RestoreDesktopIcons.Test.Guard.C07B.{Guid.NewGuid():N}";
        using var rawServer = new System.IO.Pipes.NamedPipeServerStream(
            stalledPipe,
            System.IO.Pipes.PipeDirection.InOut,
            1,
            System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        using var stalledClient = new GuardIndicatorClient(stalledPipe);
        stalledClient.Start();
        using var connectTimeout = new CancellationTokenSource(10000);
        await rawServer.WaitForConnectionAsync(connectTimeout.Token);
        await GuardIndicatorServerTest.WaitUntilAsync(() => stalledClient.IsConnected, "客户端已连接不读取的原始服务端");

        await stalledClient.SendCommandAsync(new SmartLockGuardCommand { Command = new string('x', 8 * 1024 * 1024), ProcessId = 1 });
        Assert(!stalledClient.IsConnected, "写超时后客户端必须掉线并回到重连循环，不得无限阻塞");
    }
}
#endif