using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

public sealed class GuardIndicatorServer : IDisposable
{
    public const string PipeName = "RestoreDesktopIcons.SmartLockGuard.v1";

    private readonly object _sync = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private Task? _listenTask;
    private GuardIndicatorPipeConnection? _activeConnection;
    private string? _latestStatusLine;
    private readonly string _pipeName;
    private bool _started;
    private bool _disposed;

    public GuardIndicatorServer(string? pipeName = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? PipeName : pipeName;
    }

    public event Action<SmartLockGuardCommand>? CommandReceived;

    public bool IsClientConnected
    {
        get
        {
            lock (_sync)
            {
                return _activeConnection is { IsDisposed: false };
            }
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            _started = true;
            _listenTask = Task.Run(() => ListenAsync(_lifetimeCts.Token));
        }
    }

    public void Publish(SmartLockGuardStatus status)
    {
        Task task;
        try
        {
            task = PublishAsync(status);
        }
        catch (Exception ex)
        {
            AppLogger.Error("守护指示器状态发布失败", ex);
            return;
        }

        GuardIndicatorIpcDiagnostics.Observe(task, "守护指示器状态发布失败");
    }

    public async Task PublishAsync(SmartLockGuardStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        string line = GuardIndicatorJson.Serialize(status);
        GuardIndicatorPipeConnection? connection;

        lock (_sync)
        {
            if (_disposed) return;
            _latestStatusLine = line;
            connection = _activeConnection;
        }

        if (connection is null) return;

        try
        {
            await connection.WriteLineAsync(line, _lifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn("向守护指示器写入状态失败，将断开当前客户端", ex);
            DropConnection(connection);
        }
    }

    public void Dispose()
    {
        Task? listenTask;
        GuardIndicatorPipeConnection? connection;

        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            listenTask = _listenTask;
            connection = _activeConnection;
            _activeConnection = null;
        }

        _lifetimeCts.Cancel();
        connection?.Dispose();
        GuardIndicatorIpcDiagnostics.WaitForCompletion(listenTask, _lifetimeCts, "守护指示器 IPC 服务端停止异常");
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            GuardIndicatorPipeConnection? connection = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                connection = new GuardIndicatorPipeConnection(pipe);
                pipe = null;

                string? latestStatusLine;
                lock (_sync)
                {
                    if (_disposed)
                    {
                        connection.Dispose();
                        return;
                    }
                    _activeConnection = connection;
                    latestStatusLine = _latestStatusLine;
                }

                AppLogger.Info("守护指示器 IPC 客户端已连接");
                if (latestStatusLine is not null)
                {
                    await connection.WriteLineAsync(latestStatusLine, cancellationToken).ConfigureAwait(false);
                }

                await ReadCommandsAsync(connection, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                AppLogger.Debug($"守护指示器 IPC 连接已断开: {ex.Message}");
            }
            catch (Exception ex)
            {
                AppLogger.Error("守护指示器 IPC 监听循环异常", ex);
                await GuardIndicatorIpcDiagnostics.DelayAfterFailureAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                pipe?.Dispose();
                if (connection is not null)
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_activeConnection, connection))
                        {
                            _activeConnection = null;
                        }
                    }
                    connection.Dispose();
                }
            }
        }
    }

    private async Task ReadCommandsAsync(GuardIndicatorPipeConnection connection, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && !connection.IsDisposed)
        {
            string? line = await connection.Reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) return;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!GuardIndicatorJson.TryDeserialize<SmartLockGuardCommand>(line, out SmartLockGuardCommand? command) || command is null)
            {
                AppLogger.Warn("守护指示器 IPC 收到无法解析的命令行");
                continue;
            }
            if (string.IsNullOrWhiteSpace(command.Command))
            {
                AppLogger.Warn("守护指示器 IPC 收到空命令");
                continue;
            }

            try
            {
                CommandReceived?.Invoke(command);
            }
            catch (Exception ex)
            {
                AppLogger.Error("守护指示器命令订阅者执行异常", ex);
            }
        }
    }

    private void DropConnection(GuardIndicatorPipeConnection connection)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_activeConnection, connection))
            {
                _activeConnection = null;
            }
        }
        connection.Dispose();
    }
}

public sealed class GuardIndicatorClient : IDisposable
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private Task? _connectionTask;
    private Task? _pingTask;
    private GuardIndicatorPipeConnection? _activeConnection;
    private readonly string _pipeName;
    private bool _started;
    private bool _disposed;

    public GuardIndicatorClient(string? pipeName = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? GuardIndicatorServer.PipeName : pipeName;
    }

    public event Action<SmartLockGuardStatus>? StatusReceived;

    public bool IsConnected
    {
        get
        {
            lock (_sync)
            {
                return _activeConnection is { IsDisposed: false };
            }
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            _started = true;
            _connectionTask = Task.Run(() => ConnectLoopAsync(_lifetimeCts.Token));
            _pingTask = Task.Run(() => PingLoopAsync(_lifetimeCts.Token));
        }
    }

    public void SendCommand(SmartLockGuardCommand command)
    {
        Task task;
        try
        {
            task = SendCommandAsync(command);
        }
        catch (Exception ex)
        {
            AppLogger.Error("守护指示器命令发送失败", ex);
            return;
        }

        GuardIndicatorIpcDiagnostics.Observe(task, "守护指示器命令发送失败");
    }

    public async Task SendCommandAsync(SmartLockGuardCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.Command))
            throw new ArgumentException("命令名称不能为空", nameof(command));

        string line = GuardIndicatorJson.Serialize(command);
        GuardIndicatorPipeConnection? connection;
        lock (_sync)
        {
            if (_disposed) return;
            connection = _activeConnection;
        }

        if (connection is null)
        {
            if (!string.Equals(command.Command, "indicator_ping", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Warn($"守护指示器尚未连接，命令 {command.Command} 未能发送");
            }
            return;
        }

        try
        {
            await connection.WriteLineAsync(line, _lifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"守护指示器命令 {command.Command} 写入失败", ex);
            DropConnection(connection);
        }
    }

    public void Dispose()
    {
        Task? connectionTask;
        Task? pingTask;
        GuardIndicatorPipeConnection? connection;

        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            connectionTask = _connectionTask;
            pingTask = _pingTask;
            connection = _activeConnection;
            _activeConnection = null;
        }

        _lifetimeCts.Cancel();
        connection?.Dispose();
        Task? completion = connectionTask is null && pingTask is null
            ? null
            : Task.WhenAll(new[] { connectionTask, pingTask }.Where(static task => task is not null).Cast<Task>());
        GuardIndicatorIpcDiagnostics.WaitForCompletion(completion, _lifetimeCts, "守护指示器 IPC 客户端停止异常");
    }

    private async Task ConnectLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeClientStream? pipe = null;
            GuardIndicatorPipeConnection? connection = null;
            try
            {
                pipe = new NamedPipeClientStream(
                    ".",
                    _pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);
                await pipe.ConnectAsync(1000, cancellationToken).ConfigureAwait(false);
                connection = new GuardIndicatorPipeConnection(pipe);
                pipe = null;

                lock (_sync)
                {
                    if (_disposed)
                    {
                        connection.Dispose();
                        return;
                    }
                    _activeConnection = connection;
                }

                AppLogger.Info("守护指示器已连接主进程 IPC");
                await ReadStatusesAsync(connection, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
            {
                AppLogger.Debug($"守护指示器 IPC 连接不可用: {ex.Message}");
            }
            catch (Exception ex)
            {
                AppLogger.Error("守护指示器 IPC 客户端连接异常", ex);
            }
            finally
            {
                pipe?.Dispose();
                if (connection is not null)
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_activeConnection, connection))
                        {
                            _activeConnection = null;
                        }
                    }
                    connection.Dispose();
                }
            }

            await GuardIndicatorIpcDiagnostics.DelayAfterFailureAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReadStatusesAsync(GuardIndicatorPipeConnection connection, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && !connection.IsDisposed)
        {
            string? line = await connection.Reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) return;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!GuardIndicatorJson.TryDeserialize<SmartLockGuardStatus>(line, out SmartLockGuardStatus? status) || status is null)
            {
                AppLogger.Warn("守护指示器 IPC 收到无法解析的状态行");
                continue;
            }

            try
            {
                StatusReceived?.Invoke(status);
            }
            catch (Exception ex)
            {
                AppLogger.Error("守护指示器状态订阅者执行异常", ex);
            }
        }
    }

    private async Task PingLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await SendCommandAsync(new SmartLockGuardCommand
                {
                    Command = "indicator_ping",
                    ProcessId = Environment.ProcessId
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Error("守护指示器 ping 循环异常", ex);
        }
    }

    private void DropConnection(GuardIndicatorPipeConnection connection)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_activeConnection, connection))
            {
                _activeConnection = null;
            }
        }
        connection.Dispose();
    }
}

internal static class GuardIndicatorJson
{
    public const int MaxLineLength = 256 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static bool TryDeserialize<T>(string line, out T? value)
    {
        value = default;
        if (line.Length > MaxLineLength) return false;
        try
        {
            value = JsonSerializer.Deserialize<T>(line, Options);
            return true;
        }
        catch (JsonException ex)
        {
            AppLogger.Warn($"守护指示器 JSON 解析失败: {ex.Message}");
            return false;
        }
        catch (NotSupportedException ex)
        {
            AppLogger.Error("守护指示器 JSON 类型不受支持", ex);
            return false;
        }
    }
}

internal sealed class GuardIndicatorPipeConnection : IDisposable
{

    private readonly Stream _pipe;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private int _disposed;

    public GuardIndicatorPipeConnection(NamedPipeServerStream pipe)
    {
        _pipe = pipe;
        Reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        Writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };
    }

    public GuardIndicatorPipeConnection(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        Reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        Writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };
    }

    public StreamReader Reader { get; }
    public StreamWriter Writer { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            await Writer.WriteLineAsync(line.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            await Writer.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Reader.Dispose(); } catch (Exception ex) { AppLogger.Debug($"释放守护指示器读取器异常: {ex.Message}"); }
        try { Writer.Dispose(); } catch (Exception ex) { AppLogger.Debug($"释放守护指示器写入器异常: {ex.Message}"); }
        try { _pipe.Dispose(); } catch (Exception ex) { AppLogger.Debug($"释放守护指示器管道异常: {ex.Message}"); }
    }
}

internal static class GuardIndicatorIpcDiagnostics
{
    public static void Observe(Task task, string message)
    {
        if (task.IsCompleted)
        {
            if (task.IsFaulted && task.Exception is not null)
            {
                AppLogger.Error(message, task.Exception.GetBaseException());
            }
            return;
        }

        _ = task.ContinueWith(
            completed => AppLogger.Error(message, completed.Exception!.GetBaseException()),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public static async Task DelayAfterFailureAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public static void WaitForCompletion(Task? task, CancellationTokenSource lifetimeCts, string message)
    {
        if (task is not null)
        {
            try
            {
                if (!task.Wait(TimeSpan.FromSeconds(2)) && !task.IsCompleted)
                {
                    AppLogger.Warn("守护指示器 IPC 停止等待超时");
                }
            }
            catch (AggregateException ex) when (ex.InnerExceptions.All(static inner => inner is OperationCanceledException))
            {
            }
            catch (Exception ex)
            {
                AppLogger.Error(message, ex);
            }
        }

        if (task is null || task.IsCompleted)
        {
            lifetimeCts.Dispose();
        }
        else
        {
            _ = task.ContinueWith(
                _ => lifetimeCts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}