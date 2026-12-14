using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Views;

namespace RestoreDesktopIcons.Services;

public static class GuardIndicatorProcess
{
    public static int Run(int parentPid)
    {
        if (parentPid <= 0)
        {
            AppLogger.Error($"守护指示器父进程 PID 无效: {parentPid}");
            return 2;
        }

        using var singleInstance = new Mutex(
            true,
            "Local\\RestoreDesktopIcons_GuardIndicator_SingleInstance",
            out bool isNewInstance);
        if (!isNewInstance) return 0;
        return new IndicatorSession(parentPid).Run();
    }

    private sealed class IndicatorSession
    {
        private static readonly TimeSpan HealthTickInterval = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan StartupStatusTimeout = TimeSpan.FromSeconds(60);

        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly RestartLimiter _restartLimiter = new();
        private readonly string _executablePath;
        private GuardIndicatorWindow? _window;
        private GuardIndicatorClient? _client;
        private DispatcherTimer? _timer;
        private DispatcherFrame? _frame;
        private Process? _parentProcess;
        private SmartLockGuardStatus? _latestStatus;
        private int _parentPid;
        private long _lastSequence;
        private DateTime _parentStartedUtc;
        private DateTime _nextRestartExecutionUtc;
        private DateTime _recoveryBlockedUntilUtc;
        private DateTime _lastParentAccessWarningUtc;
        private bool _lastKnownParentAlive = true;
        private bool _restartPending;
        private bool _isRecovering;
        private bool _recoveryFailed;
        private bool _explicitShutdown;
        private string? _recoveryDetail;

        public IndicatorSession(int parentPid)
        {
            _parentPid = parentPid;
            _executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序可执行文件路径");
        }

        public int Run()
        {
            try
            {
                _parentStartedUtc = DateTime.UtcNow;
                _window = new GuardIndicatorWindow();
                _window.RestartRequested += OnManualRestart;
                _window.ShowConfigRequested += OnShowConfig;
                _window.Closed += OnWindowClosed;

                _client = new GuardIndicatorClient();
                _client.StatusReceived += OnStatusReceived;

                _timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
                {
                    Interval = HealthTickInterval
                };
                _timer.Tick += OnHealthTick;

                _window.Show();
                UpdateVisualState();
                _client.Start();
                _timer.Start();

                _frame = new DispatcherFrame();
                Dispatcher.PushFrame(_frame);
                return 0;
            }
            catch (Exception ex)
            {
                AppLogger.Error("守护指示器轻量进程运行失败", ex);
                return 1;
            }
            finally
            {
                Cleanup();
            }
        }

        private void OnStatusReceived(SmartLockGuardStatus status)
        {
            if (_explicitShutdown || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
            try
            {
                _dispatcher.BeginInvoke(DispatcherPriority.Normal, () => ApplyStatus(status));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("守护指示器状态投递到 UI 线程失败", ex);
            }
        }

        private void ApplyStatus(SmartLockGuardStatus status)
        {
            if (_explicitShutdown) return;
            GuardSnapshotDecision decision = GuardIndicatorHealthPolicy.EvaluateSnapshot(
                _latestStatus,
                _lastSequence,
                _parentPid,
                status);

            if (decision == GuardSnapshotDecision.ExplicitShutdown)
            {
                AppLogger.Info("守护指示器收到主程序显式退出状态，不执行重启");
                _explicitShutdown = true;
                _restartPending = false;
                _frame?.Continue = false;
                return;
            }

            if (decision == GuardSnapshotDecision.RejectInvalidProcessId)
            {
                AppLogger.Warn("守护指示器忽略了 ProcessId 无效的状态快照");
                return;
            }

            if (decision == GuardSnapshotDecision.RejectStaleSnapshot)
            {
                AppLogger.Debug($"忽略乱序或重复守护快照，Sequence: {status.Sequence}，LastSequence: {_lastSequence}");
                return;
            }

            if (decision == GuardSnapshotDecision.AcceptNewParent)
            {
                AppLogger.Info($"守护指示器切换到新主进程 PID: {status.ProcessId}");
                _parentProcess?.Dispose();
                _parentProcess = null;
                _parentPid = status.ProcessId;
                _parentStartedUtc = DateTime.UtcNow;
                _lastKnownParentAlive = true;
            }

            _latestStatus = status;
            _lastSequence = status.Sequence;
            _recoveryFailed = false;
            _recoveryBlockedUntilUtc = default;
            _restartPending = false;

            if (status.SelfCheckPassed ||
                status.ProtectionState == SmartLockProtectionState.Paused ||
                !string.IsNullOrWhiteSpace(status.DegradedReason))
            {
                _isRecovering = false;
                _recoveryDetail = null;
            }
            else
            {
                _recoveryDetail = "主程序已响应，等待保护自检通过";
            }

            UpdateVisualState();
        }

        private void OnHealthTick(object? sender, EventArgs e)
        {
            if (_explicitShutdown) return;
            DateTime nowUtc = DateTime.UtcNow;
            bool parentAlive = IsParentAlive();
            UpdateVisualState(parentAlive, nowUtc);

            if (_restartPending)
            {
                if (nowUtc >= _nextRestartExecutionUtc) ExecuteMainProcessRestart();
                return;
            }

            if (_recoveryFailed)
            {
                if (_recoveryBlockedUntilUtc != default && nowUtc >= _recoveryBlockedUntilUtc)
                {
                    _recoveryFailed = false;
                    _recoveryBlockedUntilUtc = default;
                    RequestRecovery("重启限流窗口已重置", nowUtc, false);
                }
                return;
            }

            if (!parentAlive)
            {
                RequestRecovery("主程序进程已退出", nowUtc, false);
                return;
            }

            if (_latestStatus is null)
            {
                if (nowUtc - _parentStartedUtc >= StartupStatusTimeout)
                {
                    RequestRecovery("主程序启动后长期未发布状态", nowUtc, false);
                }
                return;
            }

            if (nowUtc - _parentStartedUtc < StartupStatusTimeout)
            {
                return;
            }

            if (!GuardIndicatorHealthPolicy.IsHeartbeatFresh(_latestStatus, nowUtc))
            {
                RequestRecovery("主程序心跳租约已过期", nowUtc, false);
                return;
            }

            if (!GuardIndicatorHealthPolicy.IsMonitorLoopFresh(_latestStatus, nowUtc))
            {
                RequestRecovery("主程序 MonitorLoop 已停止推进", nowUtc, false);
            }
        }

        private bool IsParentAlive()
        {
            try
            {
                _parentProcess ??= Process.GetProcessById(_parentPid);
                bool alive = !_parentProcess.HasExited;
                _lastKnownParentAlive = alive;
                if (!alive)
                {
                    _parentProcess.Dispose();
                    _parentProcess = null;
                }
                return alive;
            }
            catch (ArgumentException)
            {
                _lastKnownParentAlive = false;
                _parentProcess?.Dispose();
                _parentProcess = null;
                return false;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                DateTime nowUtc = DateTime.UtcNow;
                if (nowUtc - _lastParentAccessWarningUtc >= TimeSpan.FromSeconds(10))
                {
                    _lastParentAccessWarningUtc = nowUtc;
                    AppLogger.Warn("读取主程序进程状态失败，本次沿用最近已知存活状态", ex);
                }
                return _lastKnownParentAlive;
            }
        }

        private void RequestRecovery(string reason, DateTime nowUtc, bool manual)
        {
            if (_explicitShutdown || _restartPending) return;
            if (manual) _restartLimiter.Reset();
            if (_recoveryFailed && !manual && (_recoveryBlockedUntilUtc == default || nowUtc < _recoveryBlockedUntilUtc)) return;

            GuardRestartDecision decision = _restartLimiter.TryAcquire(nowUtc);
            if (!decision.IsAllowed)
            {
                _recoveryFailed = true;
                _isRecovering = false;
                _recoveryBlockedUntilUtc = decision.WindowResetUtc;
                _recoveryDetail = $"自动恢复在 60 秒内已达 3 次上限，将于 {decision.WindowResetUtc.ToLocalTime():HH:mm:ss} 后允许重试";
                AppLogger.Error($"主程序自动恢复被限流；原因: {reason}；窗口重置: {decision.WindowResetUtc:O}");
                UpdateVisualState();
                return;
            }

            _recoveryFailed = false;
            _isRecovering = true;
            _restartPending = true;
            _nextRestartExecutionUtc = nowUtc.Add(decision.BackoffDelay);
            _recoveryDetail = $"将在 {Math.Max(1, (int)Math.Ceiling(decision.BackoffDelay.TotalSeconds))} 秒后重启主程序；窗口内第 {decision.AttemptsInWindow} 次尝试";
            AppLogger.Warn($"主程序恢复已排队；原因: {reason}；退避: {decision.BackoffDelay.TotalSeconds:0} 秒");
            UpdateVisualState();
        }

        private void ExecuteMainProcessRestart()
        {
            _restartPending = false;
            if (_explicitShutdown) return;

            try
            {
                if (IsParentAlive() && _parentProcess is not null)
                {
                    AppLogger.Warn("主程序假活或未响应，恢复前仅终止主程序进程，不终止指示器自身");
                    _parentProcess.Kill(false);
                    if (!_parentProcess.WaitForExit(2000))
                        throw new TimeoutException("主程序未在 2 秒内退出，取消本次新实例启动");
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = _executablePath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(_executablePath) ?? AppContext.BaseDirectory
                };
                startInfo.ArgumentList.Add("--minimized");

                Process newParent = Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start 返回空主程序进程");
                _parentProcess?.Dispose();
                _parentProcess = newParent;
                _parentPid = newParent.Id;
                _parentStartedUtc = DateTime.UtcNow;
                _lastKnownParentAlive = true;
                _latestStatus = null;
                _lastSequence = 0;
                _recoveryFailed = false;
                _recoveryBlockedUntilUtc = default;
                _isRecovering = true;
                _recoveryDetail = "主程序已重新启动，正在等待心跳和保护自检";
                AppLogger.Info($"主程序恢复实例已启动，PID: {_parentPid}");
                UpdateVisualState();
            }
            catch (Exception ex)
            {
                AppLogger.Error("重启主程序失败", ex);
                _latestStatus = null;
                _recoveryDetail = $"主程序重启失败: {ex.Message}";
                RequestRecovery("主程序重启执行失败", DateTime.UtcNow, false);
                UpdateVisualState();
            }
        }

        private void OnManualRestart()
        {
            if (_explicitShutdown || _client is null) return;
            _client.SendCommand(new SmartLockGuardCommand { Command = "restart" });
            RequestRecovery("用户点击立即重启", DateTime.UtcNow, true);
        }

        private void OnShowConfig()
        {
            if (_explicitShutdown || _client is null) return;
            _client.SendCommand(new SmartLockGuardCommand { Command = "show_config" });
        }

        private void UpdateVisualState()
        {
            UpdateVisualState(IsParentAlive(), DateTime.UtcNow);
        }

        private void UpdateVisualState(bool parentAlive, DateTime nowUtc)
        {
            if (_window is null || _explicitShutdown) return;
            SmartLockGuardVisualState state = GuardIndicatorHealthPolicy.Evaluate(
                _latestStatus,
                nowUtc,
                parentAlive,
                _isRecovering,
                _recoveryFailed);
            _window.SetStatus(state, _latestStatus, nowUtc, BuildDetail(state, nowUtc));
        }

        private string? BuildDetail(SmartLockGuardVisualState state, DateTime nowUtc)
        {
            if (state == SmartLockGuardVisualState.Recovering && _restartPending)
            {
                int seconds = Math.Max(1, (int)Math.Ceiling((_nextRestartExecutionUtc - nowUtc).TotalSeconds));
                return $"将在 {seconds} 秒后重启主程序";
            }
            return state switch
            {
                SmartLockGuardVisualState.Starting => _latestStatus is null ? "正在等待主程序状态与首次自检" : "主程序已响应，等待保护自检通过",
                SmartLockGuardVisualState.Recovering => _recoveryDetail ?? "正在恢复主程序并等待自检",
                SmartLockGuardVisualState.Failed => _recoveryDetail ?? "主程序失联，自动恢复失败，可手动重试",
                SmartLockGuardVisualState.Unknown => "心跳或状态快照已过期，正在确认保护状态",
                _ => _recoveryDetail
            };
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            if (_frame is not null) _frame.Continue = false;
        }

        private void Cleanup()
        {
            if (_timer is not null)
            {
                _timer.Stop();
                _timer.Tick -= OnHealthTick;
                _timer = null;
            }
            if (_client is not null)
            {
                _client.StatusReceived -= OnStatusReceived;
                _client.Dispose();
                _client = null;
            }
            if (_window is not null)
            {
                _window.RestartRequested -= OnManualRestart;
                _window.ShowConfigRequested -= OnShowConfig;
                _window.Closed -= OnWindowClosed;
                _window.AllowClose = true;
                if (_window.IsLoaded) _window.Close();
                _window = null;
            }
            _parentProcess?.Dispose();
            _parentProcess = null;
        }
    }
}