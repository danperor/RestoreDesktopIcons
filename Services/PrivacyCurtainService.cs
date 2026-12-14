using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Threading;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Views;
using WpfApplication = System.Windows.Application;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 多屏瞬时隐私毛玻璃遮罩协同调度器：
/// - 复用 TopologyService 按物理像素为每块显示器独立铺满遮罩，完美适配混合 DPI 多屏；
/// - 核验通过时 120ms 平滑淡出；触发锁屏时保持遮罩直到系统 SessionLock 完成，彻底杜绝锁屏前原桌面闪现；
/// - 内置应急安全看门狗定时器，极端异常下自动触发恢复或锁屏，绝不出现永久遮屏卡死。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class PrivacyCurtainService
{
    private const int DefaultVerifyWatchdogSeconds = 12;
    private const double HoldForLockFallbackSeconds = 1.8;

    private static readonly List<SmartLockPrivacyCurtainWindow> _activeWindows = [];
    private static readonly List<SmartLockPrivacyCurtainWindow> _fadingWindows = [];
    private static SmartLockPrivacyCurtainWindow? _primaryWindow;

    private static DispatcherTimer? _watchdogTimer;
    private static DispatcherTimer? _holdLockFallbackTimer;
    private static volatile bool _isHoldingForLock;
    private static bool _lastNotifiedActive;

    /// <summary>
    /// 隐私遮罩激活状态变化事件（true=展开遮罩，false=完全撤除；供提醒浮窗自动避让防窥视）
    /// </summary>
    public static event Action<bool>? ActiveStateChanged;

    /// <summary>
    /// 主屏遮罩倒计时模式下的按钮点击事件（「立即核验主人」或「我在电脑前 (取消)」）
    /// </summary>
    public static event Action? ActionButtonClicked;

    /// <summary>
    /// 安全看门狗超时事件（上层状态机超过安全时间未关闭遮罩时触发）
    /// </summary>
    public static event Action? WatchdogExpired;

    public static bool IsActive => _activeWindows.Count > 0;
    public static bool IsHoldingForLock => _isHoldingForLock;

    /// <summary>
    /// 立即在所有物理屏幕上展开隐私毛玻璃罩并显示自动核验胶囊（无多余按钮）
    /// </summary>
    public static void ShowVerifying(
        string title = "正在核验原主人身份...",
        string subtitle = "请保持面向摄像头，核验通过后立即恢复桌面",
        string icon = "🛡️")
    {
        RunOnUiThread(() =>
        {
            StopHoldLockFallbackTimer();
            _isHoldingForLock = false;

            EnsureCurtainsOpen();
            _primaryWindow?.SetVerifyingMode(title, subtitle, icon);
            ArmWatchdog(DefaultVerifyWatchdogSeconds);
        });
    }

    /// <summary>
    /// 在所有物理屏幕上展开（或无缝切换）隐私毛玻璃罩为倒计时交互模式
    /// </summary>
    public static void ShowCountdown(
        bool requireOwnerVerification,
        bool isWakeInputPrompt,
        int remainingSeconds,
        string? extraHint = null)
    {
        RunOnUiThread(() =>
        {
            StopHoldLockFallbackTimer();
            _isHoldingForLock = false;

            EnsureCurtainsOpen();
            _primaryWindow?.SetCountdownMode(requireOwnerVerification, isWakeInputPrompt, remainingSeconds, extraHint);
            ArmWatchdog(Math.Max(DefaultVerifyWatchdogSeconds, Math.Max(1, remainingSeconds) + 10));
        });
    }

    /// <summary>
    /// 刷新主屏毛玻璃罩上的倒计时秒数与提示文案
    /// </summary>
    public static void UpdateCountdown(int remainingSeconds, string? extraHint = null)
    {
        RunOnUiThread(() =>
        {
            if (_isHoldingForLock || _primaryWindow == null) return;
            _primaryWindow.UpdateCountdown(remainingSeconds, extraHint);
        });
    }

    /// <summary>
    /// 触发系统锁屏时保持现有遮罩不撤除，直至收到 SessionLock（或保底 1.8 秒后自动关闭），杜绝锁屏瞬间桌面一闪而过
    /// </summary>
    public static void HoldUntilSystemLocked(
        string title = "已触发安全锁屏保护...",
        string subtitle = "正在进入 Windows 锁屏界面，请稍候")
    {
        RunOnUiThread(() =>
        {
            StopWatchdog();
            if (_activeWindows.Count == 0)
            {
                _isHoldingForLock = false;
                return;
            }

            _isHoldingForLock = true;
            _primaryWindow?.SetLockingMode(title, subtitle);

            StopHoldLockFallbackTimer();
            _holdLockFallbackTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(HoldForLockFallbackSeconds)
            };
            _holdLockFallbackTimer.Tick += (_, _) =>
            {
                StopHoldLockFallbackTimer();
                if (_isHoldingForLock)
                {
                    ForceCloseImmediate();
                }
            };
            _holdLockFallbackTimer.Start();
        });
    }

    /// <summary>
    /// 平滑淡出并撤除所有屏幕上的毛玻璃遮罩（约 120ms）
    /// </summary>
    public static void DismissWithFade(int durationMs = 120)
    {
        RunOnUiThread(() =>
        {
            StopWatchdog();
            StopHoldLockFallbackTimer();
            _isHoldingForLock = false;

            if (_activeWindows.Count == 0) return;

            var snapshot = _activeWindows.ToList();
            _activeWindows.Clear();
            _primaryWindow = null;

            foreach (var win in snapshot)
            {
                win.ActionRequested -= OnPrimaryActionRequested;
                _fadingWindows.Add(win);
                win.Closed += (_, _) => _fadingWindows.Remove(win);
                win.BeginFadeOutAndClose(durationMs);
            }

            NotifyActiveStateIfChanged();
        });
    }

    /// <summary>
    /// 立即强制销毁所有活动及淡出中的遮罩窗体（用于 SessionLock、Suspend、Shutdown 或看门狗应急恢复）
    /// </summary>
    public static void ForceCloseImmediate()
    {
        RunOnUiThread(() =>
        {
            StopWatchdog();
            StopHoldLockFallbackTimer();
            _isHoldingForLock = false;

            var all = new List<SmartLockPrivacyCurtainWindow>(_activeWindows.Count + _fadingWindows.Count);
            all.AddRange(_activeWindows);
            all.AddRange(_fadingWindows);

            _activeWindows.Clear();
            _fadingWindows.Clear();
            _primaryWindow = null;

            foreach (var win in all)
            {
                win.ActionRequested -= OnPrimaryActionRequested;
                win.ForceClose();
            }

            NotifyActiveStateIfChanged();
        });
    }

    private static void EnsureCurtainsOpen()
    {
        // 若上一轮淡出动画尚未结束又立即触发了新一轮遮罩，先强制回收淡出中的旧窗口，杜绝双层全屏窗体短暂叠加
        if (_fadingWindows.Count > 0)
        {
            foreach (var fading in _fadingWindows.ToList())
            {
                fading.ForceClose();
            }
            _fadingWindows.Clear();
        }

        // 若已有全屏遮罩处于活跃且未淡出状态，直接原地复用（零闪烁无缝切换，避免同帧 ShowVerifying -> ShowCountdown 触发重复重建）
        if (_activeWindows.Count > 0 && _primaryWindow != null && !_primaryWindow.IsClosingOrFading)
        {
            return;
        }

        // 先清理残留窗口，避免双层叠加
        if (_activeWindows.Count > 0)
        {
            foreach (var old in _activeWindows)
            {
                old.ActionRequested -= OnPrimaryActionRequested;
                old.ForceClose();
            }
            _activeWindows.Clear();
            _primaryWindow = null;
        }

        var topology = TopologyService.GetCurrentTopology();
        var monitors = topology.Monitors;

        if (monitors.Count == 0)
        {
            // 极端降级：若显示器拓扑枚举为空，按主屏像素构建单屏兜底遮罩
            int w = Math.Max(800, (int)Math.Round(SystemParameters.PrimaryScreenWidth * 2));
            int h = Math.Max(600, (int)Math.Round(SystemParameters.PrimaryScreenHeight * 2));
            monitors =
            [
                new MonitorInfoModel
                {
                    DeviceName = "PRIMARY_FALLBACK",
                    IsPrimary = true,
                    Bounds = new RectModel(0, 0, w, h)
                }
            ];
        }

        // 先确定主屏再创建副屏，避免极端虚拟屏拓扑下所有屏幕 IsPrimary 均为 false 时 monitors[0] 被重复叠两层遮罩
        var primaryMon = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
        foreach (var mon in monitors.Where(m => !ReferenceEquals(m, primaryMon)))
        {
            var secWin = new SmartLockPrivacyCurtainWindow(mon.Bounds, isPrimary: false);
            _activeWindows.Add(secWin);
            secWin.Show();
        }

        var primaryWin = new SmartLockPrivacyCurtainWindow(primaryMon.Bounds, isPrimary: true);
        primaryWin.ActionRequested += OnPrimaryActionRequested;
        _activeWindows.Add(primaryWin);
        _primaryWindow = primaryWin;
        primaryWin.Show();

        NotifyActiveStateIfChanged();
    }

    private static void NotifyActiveStateIfChanged()
    {
        bool current = IsActive;
        if (current == _lastNotifiedActive)
            return;

        _lastNotifiedActive = current;
        try
        {
            ActiveStateChanged?.Invoke(current);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock-Curtain] 广播隐私遮罩状态变更异常", ex);
        }
    }

    private static void OnPrimaryActionRequested()
    {
        ActionButtonClicked?.Invoke();
    }

    private static void ArmWatchdog(int timeoutSeconds)
    {
        StopWatchdog();
        _watchdogTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Max(DefaultVerifyWatchdogSeconds, timeoutSeconds))
        };
        _watchdogTimer.Tick += (_, _) =>
        {
            StopWatchdog();
            if (_activeWindows.Count == 0 || _isHoldingForLock) return;

            AppLogger.Warn("[SmartLock-Curtain] 多屏隐私毛玻璃罩触发应急看门狗超时，自动执行恢复保护");
            try
            {
                WatchdogExpired?.Invoke();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[SmartLock-Curtain] 看门狗回调异常", ex);
            }

            if (_activeWindows.Count > 0 && !_isHoldingForLock)
            {
                ForceCloseImmediate();
            }
        };
        _watchdogTimer.Start();
    }

    private static void StopWatchdog()
    {
        if (_watchdogTimer != null)
        {
            _watchdogTimer.Stop();
            _watchdogTimer = null;
        }
    }

    private static void StopHoldLockFallbackTimer()
    {
        if (_holdLockFallbackTimer != null)
        {
            _holdLockFallbackTimer.Stop();
            _holdLockFallbackTimer = null;
        }
    }

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            try
            {
                dispatcher.Invoke(action);
            }
            catch (OperationCanceledException)
            {
                // 应用退出期间 Dispatcher 终止，安全忽略
            }
        }
    }
}
