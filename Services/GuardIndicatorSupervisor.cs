using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

public sealed class GuardIndicatorSupervisor : IDisposable
{
    private static readonly TimeSpan PublishInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IndicatorStartGrace = TimeSpan.FromSeconds(5);

    private readonly Func<SmartLockGuardStatus> _getGuardStatus;
    private readonly Action<TimeSpan> _pauseProtection;
    private readonly Action _resumeProtection;
    private readonly Action _openConfigWindow;
    private readonly Dispatcher _dispatcher;
    private readonly RestartLimiter _restartLimiter = new();
    private readonly string _executablePath;
    private GuardIndicatorServer? _server;
    private DispatcherTimer? _timer;
    private Process? _indicatorProcess;
    private long _lastIndicatorPingTimestamp;
    private long _indicatorStartTimestamp;
    private long _lastSequence;
    private DateTime _nextRestartExecutionUtc;
    private DateTime _restartBlockedUntilUtc;
    private DateTime _lastPublishErrorLogUtc;
    private bool _restartExecutionScheduled;
    private bool _started;
    private bool _shutdown;

    public GuardIndicatorSupervisor(
        Func<SmartLockGuardStatus> getGuardStatus,
        Action<TimeSpan> pauseProtection,
        Action resumeProtection,
        Action openConfigWindow,
        string? executablePath = null)
    {
        _getGuardStatus = getGuardStatus ?? throw new ArgumentNullException(nameof(getGuardStatus));
        _pauseProtection = pauseProtection ?? throw new ArgumentNullException(nameof(pauseProtection));
        _resumeProtection = resumeProtection ?? throw new ArgumentNullException(nameof(resumeProtection));
        _openConfigWindow = openConfigWindow ?? throw new ArgumentNullException(nameof(openConfigWindow));
        _dispatcher = Dispatcher.CurrentDispatcher;
        _executablePath = string.IsNullOrWhiteSpace(executablePath)
            ? Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序可执行文件路径")
            : executablePath;
    }

    public bool IsRunning => _started && !_shutdown;
    public int? IndicatorProcessId => _indicatorProcess?.Id;

    public void Start()
    {
        if (!_dispatcher.CheckAccess())
            throw new InvalidOperationException("GuardIndicatorSupervisor.Start 必须在创建它的 UI 线程调用");
        ObjectDisposedException.ThrowIf(_shutdown, this);
        if (_started) return;

        _started = true;
        _server = new GuardIndicatorServer();
        _server.CommandReceived += OnCommandReceived;
        _server.Start();
        _lastIndicatorPingTimestamp = Stopwatch.GetTimestamp();
        StartIndicatorProcess();

        _timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = PublishInterval
        };
        _timer.Tick += OnTimerTick;
        _timer.Start();
        PublishStatus();
    }

    public void Shutdown()
    {
        if (!_dispatcher.CheckAccess())
            throw new InvalidOperationException("GuardIndicatorSupervisor.Shutdown 必须在创建它的 UI 线程调用");
        if (_shutdown) return;
        _shutdown = true;
        _timer?.Stop();
        if (_timer is not null) _timer.Tick -= OnTimerTick;

        Process? indicator = _indicatorProcess;
        if (_server is not null)
        {
            _server.CommandReceived -= OnCommandReceived;
            try
            {
                SmartLockGuardStatus shutdownStatus = CreateExplicitShutdownStatus();
                _server.PublishAsync(shutdownStatus).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                AppLogger.Error("发送守护指示器显式退出状态失败", ex);
            }
            _server.Dispose();
            _server = null;
        }

        if (indicator is not null)
        {
            try
            {
                if (!indicator.HasExited && !indicator.WaitForExit(1000))
                {
                    AppLogger.Warn("守护指示器未在显式退出等待期内结束，将终止该子进程");
                    indicator.Kill(false);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                AppLogger.Warn("等待或终止守护指示器子进程失败", ex);
            }
            finally
            {
                indicator.Dispose();
            }
            _indicatorProcess = null;
        }
    }

    public void Dispose() => Shutdown();

    public void PublishNow()
    {
        if (_shutdown || !_started) return;
        if (_dispatcher.CheckAccess())
        {
            PublishStatus();
        }
        else
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, PublishStatus);
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (_shutdown) return;
        PublishStatus();
        CheckIndicatorHealth();
    }

    private void PublishStatus()
    {
        if (_shutdown || _server is null) return;
        try
        {
            SmartLockGuardStatus status = _getGuardStatus() ?? throw new InvalidOperationException("GetGuardStatus 返回了空快照");
            _lastSequence = Math.Max(_lastSequence, status.Sequence);
            _server.Publish(status);
        }
        catch (Exception ex)
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (nowUtc - _lastPublishErrorLogUtc >= TimeSpan.FromSeconds(10))
            {
                _lastPublishErrorLogUtc = nowUtc;
                AppLogger.Error("获取或发布 SmartLock 守护状态失败", ex);
            }
        }
    }

    private void OnCommandReceived(SmartLockGuardCommand command)
    {
        if (_shutdown) return;
        if (_dispatcher.CheckAccess())
        {
            HandleCommand(command);
        }
        else
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, () => HandleCommand(command));
        }
    }

    private void HandleCommand(SmartLockGuardCommand command)
    {
        if (_shutdown) return;
        _lastIndicatorPingTimestamp = Stopwatch.GetTimestamp();
        _restartBlockedUntilUtc = default;
        if (string.Equals(command.Command, "indicator_ping", StringComparison.OrdinalIgnoreCase))
        {
            TryAttachIndicatorProcess(command.ProcessId);
        }

        try
        {
            switch (command.Command.Trim().ToLowerInvariant())
            {
                case "pause":
                    if (!TryValidatePauseMinutes(command.PauseMinutes, out int minutes))
                    {
                        AppLogger.Warn($"忽略无效的守护暂停时长: {command.PauseMinutes?.ToString() ?? "null"}");
                        return;
                    }
                    _pauseProtection(TimeSpan.FromMinutes(minutes));
                    PublishStatus();
                    break;
                case "resume":
                    _resumeProtection();
                    PublishStatus();
                    break;
                case "show_config":
                    _openConfigWindow();
                    break;
                case "indicator_ping":
                    break;
                case "restart":
                    AppLogger.Info("收到指示器手动重启通知，实际主进程重启由指示器恢复流程执行");
                    break;
                default:
                    AppLogger.Warn($"收到未知守护指示器命令: {command.Command}");
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"执行守护指示器命令 {command.Command} 失败", ex);
        }
    }

    /// <summary>
    /// 指示器命令入口的暂停时长边界：缺失、零、负数与超过 24 小时的请求一律拒绝，绝不放行无限期暂停。
    /// </summary>
    internal static bool TryValidatePauseMinutes(int? pauseMinutes, out int minutes)
    {
        minutes = pauseMinutes ?? 0;
        return minutes >= SmartLockGuardLimits.MinPauseMinutes && minutes <= SmartLockGuardLimits.MaxPauseMinutes;
    }

    private void TryAttachIndicatorProcess(int processId)
    {
        if (processId <= 0) return;
        try
        {
            if (_indicatorProcess is not null && !_indicatorProcess.HasExited)
            {
                return;
            }

            Process process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                process.Dispose();
                return;
            }

            _indicatorProcess?.Dispose();
            _indicatorProcess = process;
            _indicatorStartTimestamp = Stopwatch.GetTimestamp();
            AppLogger.Info($"已接管现有守护指示器进程，PID: {processId}");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            AppLogger.Debug($"接管守护指示器进程失败: {ex.Message}");
        }
    }

    private void CheckIndicatorHealth()
    {
        DateTime nowUtc = DateTime.UtcNow;
        if (_restartExecutionScheduled)
        {
            if (nowUtc >= _nextRestartExecutionUtc)
            {
                StartIndicatorProcess();
            }
            return;
        }

        if (_restartBlockedUntilUtc != default)
        {
            if (nowUtc < _restartBlockedUntilUtc) return;
            _restartBlockedUntilUtc = default;
        }

        if (_indicatorProcess is null)
        {
            ScheduleIndicatorRestart(nowUtc, "指示器进程句柄为空");
            return;
        }

        try
        {
            if (_indicatorProcess.HasExited)
            {
                AppLogger.Warn("守护指示器进程已退出");
                ScheduleIndicatorRestart(nowUtc, "指示器进程退出");
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            AppLogger.Warn("读取守护指示器进程状态失败", ex);
            ScheduleIndicatorRestart(nowUtc, "指示器进程状态不可读取");
            return;
        }

        long nowTimestamp = Stopwatch.GetTimestamp();
        bool pingExpired = Stopwatch.GetElapsedTime(_lastIndicatorPingTimestamp, nowTimestamp) > PingTimeout;
        bool graceExpired = Stopwatch.GetElapsedTime(_indicatorStartTimestamp, nowTimestamp) > IndicatorStartGrace;
        if (pingExpired && graceExpired)
        {
            AppLogger.Warn("守护指示器 ping 已超时，准备重启指示器");
            ScheduleIndicatorRestart(nowUtc, "指示器 ping 超时");
        }
    }

    private void StartIndicatorProcess()
    {
        if (_shutdown) return;
        _restartExecutionScheduled = false;
        if (_indicatorProcess is not null)
        {
            try
            {
                if (!_indicatorProcess.HasExited) return;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                AppLogger.Warn("启动前检查守护指示器进程失败", ex);
            }
            StopIndicatorProcess();
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = _executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(_executablePath) ?? AppContext.BaseDirectory
            };
            startInfo.ArgumentList.Add("--guard-indicator");
            startInfo.ArgumentList.Add("--parent-pid");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());

            _indicatorProcess = Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start 返回空进程");
            _indicatorStartTimestamp = Stopwatch.GetTimestamp();
            _lastIndicatorPingTimestamp = _indicatorStartTimestamp;
            AppLogger.Info($"守护指示器进程已启动，PID: {_indicatorProcess.Id}");
        }
        catch (Exception ex)
        {
            AppLogger.Error("启动守护指示器进程失败", ex);
            ScheduleIndicatorRestart(DateTime.UtcNow, "指示器启动失败");
        }
    }

    private void ScheduleIndicatorRestart(DateTime nowUtc, string reason)
    {
        if (_shutdown) return;
        StopIndicatorProcess();
        GuardRestartDecision decision = _restartLimiter.TryAcquire(nowUtc);
        if (!decision.IsAllowed)
        {
            _restartBlockedUntilUtc = decision.WindowResetUtc;
            AppLogger.Error($"守护指示器重启已达到窗口上限；原因: {reason}；窗口重置: {decision.WindowResetUtc:O}");
            return;
        }

        _nextRestartExecutionUtc = nowUtc.Add(decision.BackoffDelay);
        _restartExecutionScheduled = true;
        AppLogger.Warn($"守护指示器将在 {decision.BackoffDelay.TotalSeconds:0} 秒后重启；原因: {reason}；窗口内第 {decision.AttemptsInWindow} 次");
    }

    private void StopIndicatorProcess()
    {
        Process? process = _indicatorProcess;
        _indicatorProcess = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            AppLogger.Warn("停止守护指示器进程失败", ex);
        }
        finally
        {
            process.Dispose();
        }
    }

    private SmartLockGuardStatus CreateExplicitShutdownStatus()
    {
        SmartLockGuardStatus? current = null;
        try
        {
            current = _getGuardStatus();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("显式退出前无法读取最新守护状态，将发送最小退出快照", ex);
        }

        return new SmartLockGuardStatus
        {
            Sequence = Math.Max(current?.Sequence ?? 0, _lastSequence + 1),
            HeartbeatUtc = DateTime.UtcNow,
            MonitorLoopLastTickUtc = current?.MonitorLoopLastTickUtc ?? DateTime.UtcNow,
            ProcessId = Environment.ProcessId,
            ProtectionState = current?.ProtectionState ?? SmartLockProtectionState.Guarding,
            PauseStartedUtc = current?.PauseStartedUtc,
            PauseUntilUtc = current?.PauseUntilUtc,
            SelfCheckPassed = current?.SelfCheckPassed ?? false,
            DegradedReason = current?.DegradedReason,
            ExplicitShutdown = true
        };
    }
}