using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using WpfButton = System.Windows.Controls.Button;

namespace RestoreDesktopIcons.Views;

[SupportedOSPlatform("windows6.0.6000")]
public partial class SmartLockConfigWindow : Window
{
    private sealed class IntruderRowViewModel
    {
        public required IntruderEvidenceRecord Record { get; init; }
        public string Id => Record.Id;
        public string TimeText => Record.TimeText;
        public string TriggerScene => Record.TriggerScene;
        public string ScoreSummary => Record.ScoreSummary;
        public Visibility UnreadDotVisibility => Record.IsRead ? Visibility.Collapsed : Visibility.Visible;
        public string TagText => Record.IsPoseUnconfirmed ? "姿态未确认" : "非主人拦截";
        public SolidColorBrush TagBg => Record.IsPoseUnconfirmed ? BadgeWarnBg : BadgeErrBg;
        public SolidColorBrush TagFg => Record.IsPoseUnconfirmed ? BadgeWarnFg : BadgeErrFg;
    }

    private static readonly SolidColorBrush BadgeGrayBg = CreateFrozenBrush(241, 245, 249);
    private static readonly SolidColorBrush BadgeGrayDot = CreateFrozenBrush(148, 163, 184);
    private static readonly SolidColorBrush BadgeGrayFg = CreateFrozenBrush(71, 85, 105);

    private static readonly SolidColorBrush BadgeWarnBg = CreateFrozenBrush(254, 243, 199);
    private static readonly SolidColorBrush BadgeWarnDot = CreateFrozenBrush(217, 119, 6);
    private static readonly SolidColorBrush BadgeWarnFg = CreateFrozenBrush(180, 83, 9);

    private static readonly SolidColorBrush BadgeErrBg = CreateFrozenBrush(254, 226, 226);
    private static readonly SolidColorBrush BadgeErrDot = CreateFrozenBrush(220, 38, 38);
    private static readonly SolidColorBrush BadgeErrFg = CreateFrozenBrush(185, 28, 28);

    private static readonly SolidColorBrush BadgeOkBg = CreateFrozenBrush(220, 252, 231);
    private static readonly SolidColorBrush BadgeOkDot = CreateFrozenBrush(34, 197, 94);
    private static readonly SolidColorBrush BadgeOkFg = CreateFrozenBrush(21, 128, 61);
    private static readonly SolidColorBrush ProtectionNormalFg = CreateFrozenBrush(29, 78, 216);

    private static readonly SolidColorBrush ChipActiveBg = CreateFrozenBrush(219, 234, 254);
    private static readonly SolidColorBrush ChipActiveBorder = CreateFrozenBrush(37, 99, 235);
    private static readonly SolidColorBrush ChipActiveFg = CreateFrozenBrush(29, 78, 216);

    private static readonly SolidColorBrush ChipNormalBg = CreateFrozenBrush(248, 250, 252);
    private static readonly SolidColorBrush ChipNormalBorder = CreateFrozenBrush(203, 213, 225);
    private static readonly SolidColorBrush ChipNormalFg = CreateFrozenBrush(71, 85, 105);

    private static readonly SolidColorBrush TimelineNormalBg = CreateFrozenBrush(248, 250, 252);
    private static readonly SolidColorBrush TimelineNormalBorder = CreateFrozenBrush(226, 232, 240);
    private static readonly SolidColorBrush TimelineNormalFg = CreateFrozenBrush(71, 85, 105);

    private static readonly SolidColorBrush TimelineWarnBg = CreateFrozenBrush(255, 251, 235);
    private static readonly SolidColorBrush TimelineWarnBorder = CreateFrozenBrush(253, 230, 138);

    private static readonly SolidColorBrush TimelineActiveBg = CreateFrozenBrush(239, 246, 255);
    private static readonly SolidColorBrush TimelineActiveBorder = CreateFrozenBrush(147, 197, 253);
    private static readonly SolidColorBrush TimelineActiveFg = CreateFrozenBrush(30, 64, 175);

    private static readonly SolidColorBrush TimelineOkBg = CreateFrozenBrush(240, 253, 244);
    private static readonly SolidColorBrush TimelineOkBorder = CreateFrozenBrush(187, 247, 208);
    private static readonly SolidColorBrush TimelineOkFg = CreateFrozenBrush(21, 128, 61);

    private static readonly SolidColorBrush TabActiveBg = CreateFrozenBrush(239, 246, 255);
    private static readonly SolidColorBrush TabActiveBorder = CreateFrozenBrush(147, 197, 253);
    private static readonly SolidColorBrush TabActiveFg = CreateFrozenBrush(29, 78, 216);
    private static readonly SolidColorBrush TabInactiveFg = CreateFrozenBrush(100, 116, 139);

    private static readonly SolidColorBrush TextErrorFg = CreateFrozenBrush(220, 38, 38);
    private static readonly SolidColorBrush TextInfoFg = CreateFrozenBrush(37, 99, 235);

    private const double DuplicatePoseSimilarityWarningThreshold = 0.93;

    private bool _isInitializing = true;
    private bool _isWindowInitialized;
    private bool _isRefreshingCameras;
    private bool _isBusyCameraAction;
    private bool _isClosed;
    private bool _pendingSwitchToIntruderTab;
    private bool _isUpdatingIntruderSelection;
    private bool _isCustomEditMode;
    private string? _currentlyPreviewedIntruderId;
    private string? _lastCapturedPhotoPath;
    private long _lastRenderedLogVersion = -1;
    private long _lastRenderedEvidenceVersion = -1;
    private readonly CancellationTokenSource _windowCts = new();

    public SmartLockConfigWindow(bool openIntruderTab = false)
    {
        _pendingSwitchToIntruderTab = openIntruderTab;
        InitializeComponent();
        SmartLockService.StateChanged += OnSmartLockStateChanged;
        SmartLockService.StatusTicked += OnSmartLockStatusTicked;
        IntruderEvidenceService.EvidenceChanged += OnIntruderEvidenceChanged;
        Loaded += OnWindowLoaded;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        SmartLockService.StateChanged -= OnSmartLockStateChanged;
        SmartLockService.StatusTicked -= OnSmartLockStatusTicked;
        IntruderEvidenceService.EvidenceChanged -= OnIntruderEvidenceChanged;
        try { _windowCts.Cancel(); } catch { }
        _windowCts.Dispose();
        base.OnClosed(e);
    }

    /// <summary>
    /// 切换到右侧【🚨 入侵留证】标签页并自动在左侧预览台展示最新一条留证大图
    /// </summary>
    public void SwitchToIntruderTab()
    {
        if (!_isWindowInitialized)
        {
            _pendingSwitchToIntruderTab = true;
            return;
        }

        ActivateRightTab(intruderTab: true, autoPreviewLatest: true);
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        // 高 DPI / 小屏自适应保护（如 1080p @ 150% 或 768p 笔记本），防止底部控件裁切并保持居中
        var workArea = SystemParameters.WorkArea;
        double maxWorkHeight = workArea.Height - 20;
        if (maxWorkHeight > 360)
        {
            if (MinHeight > maxWorkHeight) MinHeight = maxWorkHeight;
            if (Height > maxWorkHeight)
            {
                Height = maxWorkHeight;
                Top = Math.Max(workArea.Top + 8, workArea.Top + (workArea.Height - Height) / 2);
            }
        }

        await LoadCameraDevicesAsync();
        if (_isClosed) return;
        SyncControlsFromService();
        RefreshLiveStatusAndLogs();
        RefreshIntruderListAndBadge(forceReload: true);
        _isWindowInitialized = true;
        ActivateRightTab(intruderTab: _pendingSwitchToIntruderTab, autoPreviewLatest: _pendingSwitchToIntruderTab);
        _pendingSwitchToIntruderTab = false;
        _isInitializing = false;
    }

    private void OnSmartLockStateChanged()
    {
        if (_isClosed) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isClosed) RefreshLiveStatusAndLogs();
        });
    }

    private void OnSmartLockStatusTicked()
    {
        if (_isClosed) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isClosed) RefreshLiveStatusOnly();
        });
    }

    private void OnIntruderEvidenceChanged()
    {
        if (_isClosed) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isClosed) RefreshIntruderListAndBadge(forceReload: false);
        });
    }

    private async Task LoadCameraDevicesAsync()
    {
        _isRefreshingCameras = true;
        try
        {
            var cameras = await CameraFaceDetectionService.GetAvailableCamerasAsync();
            if (_isClosed) return;

            CmbCameras.ItemsSource = cameras;

            string currentId = SmartLockService.CameraDeviceId;
            var matched = cameras.FirstOrDefault(c => string.Equals(c.DeviceId, currentId, StringComparison.OrdinalIgnoreCase))
                          ?? cameras[0];
            CmbCameras.SelectedItem = matched;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLockUI] 加载摄像头列表失败", ex);
        }
        finally
        {
            _isRefreshingCameras = false;
        }
    }

    private void SyncProtectionStateControls()
    {
        bool isPaused = SmartLockService.ProtectionState == SmartLockProtectionState.Paused;
        string? degradedReason = SmartLockService.DegradedReason;
        bool isDegraded = !isPaused && !string.IsNullOrWhiteSpace(degradedReason);

        TimeSpan pauseRemaining = SmartLockService.PauseRemaining ?? TimeSpan.Zero;
        string remainingText = $"{(int)pauseRemaining.TotalHours:00}:{pauseRemaining.Minutes:00}:{pauseRemaining.Seconds:00}";
        string resumeAtLocal = SmartLockService.PauseUntilUtc.HasValue
            ? SmartLockService.PauseUntilUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : DateTime.Now.Add(pauseRemaining).ToString("yyyy-MM-dd HH:mm:ss");

        if (isPaused)
        {
            string stateText = $"⏸ 限时暂停：剩余 {remainingText} · {resumeAtLocal} 恢复";
            TxtProtectionState.Text = stateText;
            TxtProtectionState.Foreground = BadgeWarnFg;
            TxtProtectionState.ToolTip = stateText;
        }
        else if (isDegraded)
        {
            TxtProtectionState.Text = "⚠️ 离席自动锁屏：保护退化";
            TxtProtectionState.Foreground = BadgeWarnFg;
            TxtProtectionState.ToolTip = $"{degradedReason}\n（将在下次摄像头成功检测后自动恢复为正常守护）";
        }
        else
        {
            TxtProtectionState.Text = "🔒 离席自动锁屏：守护中";
            TxtProtectionState.Foreground = ProtectionNormalFg;
            TxtProtectionState.ToolTip = null;
        }

        BtnPauseProtection.IsEnabled = !isPaused;
        BtnResumeProtection.IsEnabled = isPaused;
    }

    private void SyncControlsFromService(bool forceSyncTextBoxes = false)
    {
        _isInitializing = true;
        try
        {
            var cfg = SmartLockService.TimingConfig;
            SyncProtectionStateControls();

            HighlightScenePreset(cfg);

            int idleSec = cfg.IdleThresholdSeconds;
            if (forceSyncTextBoxes || !TxtCustomIdleSeconds.IsKeyboardFocused)
            {
                TxtCustomIdleSeconds.Text = idleSec.ToString();
            }
            HighlightIdlePresetButton(idleSec);

            SelectComboByTagOrCustom(CmbRecheckInterval, cfg.RecheckIntervalSeconds.ToString());
            if (forceSyncTextBoxes || !TxtCustomRecheckSeconds.IsKeyboardFocused)
            {
                TxtCustomRecheckSeconds.Text = cfg.RecheckIntervalSeconds.ToString();
            }

            SelectComboByTagOrCustom(CmbMaxBackoff, cfg.MaxRecheckBackoffSeconds.ToString());
            if (forceSyncTextBoxes || !TxtCustomMaxBackoffSeconds.IsKeyboardFocused)
            {
                TxtCustomMaxBackoffSeconds.Text = cfg.MaxRecheckBackoffSeconds.ToString();
            }

            SelectComboByTag(CmbCountdown, SmartLockService.CountdownSeconds.ToString());

            if (CmbCameras.ItemsSource is IEnumerable<CameraDeviceItem> cameras)
            {
                var matchedCam = cameras.FirstOrDefault(c => string.Equals(c.DeviceId, SmartLockService.CameraDeviceId, StringComparison.OrdinalIgnoreCase))
                                 ?? cameras.FirstOrDefault();
                if (matchedCam != null && !ReferenceEquals(CmbCameras.SelectedItem, matchedCam))
                {
                    CmbCameras.SelectedItem = matchedCam;
                }
            }

            ChkOwnerVerify.IsChecked = SmartLockService.OwnerVerifyEnabled;
            ChkVerifyOnInput.IsChecked = SmartLockService.VerifyOnInputAfterIdle;
            SelectComboByTagOrCustom(CmbInputAlertIdle, cfg.InputAlertIdleSeconds.ToString());
            if (forceSyncTextBoxes || !TxtCustomAlertSeconds.IsKeyboardFocused)
            {
                TxtCustomAlertSeconds.Text = cfg.InputAlertIdleSeconds.ToString();
            }
            SelectComboByTag(CmbOwnerStrictness, SmartLockService.OwnerSimilarityThreshold.ToString("0.00", CultureInfo.InvariantCulture));
            ChkStrictNoFaceOnInput.IsChecked = SmartLockService.StrictNoFaceOnInput;
            ChkPrivacyCurtain.IsChecked = SmartLockService.PrivacyCurtainEnabled;
            ChkIntruderCapture.IsChecked = SmartLockService.IntruderCaptureEnabled;

            RefreshOwnerProfileStatusUI();
            RefreshGuardTimelineUI();
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void RefreshGuardTimelineUI()
    {
        var snap = SmartLockService.GetRuntimeSnapshot();
        var cfg = snap.TimingConfig;
        int idleSec = snap.DefaultIdleThresholdSeconds;
        int defaultRecheckSec = snap.DefaultRecheckIntervalSeconds;
        int effectiveRecheckSec = snap.EffectiveRecheckIntervalSeconds;
        int capSec = snap.MaxRecheckBackoffSeconds;
        int triggerCnt = snap.BackoffTriggerConfirmations;
        int countdownSec = snap.CountdownSeconds;
        int alertSec = snap.InputAlertIdleSeconds;
        bool ownerChecked = snap.OwnerVerifyEnabled;
        bool ownerActive = snap.IsOwnerVerificationActive;
        bool wakeVerifyChecked = ownerChecked && snap.VerifyOnInputAfterIdle;
        bool wakeVerifyActive = ownerActive && snap.VerifyOnInputAfterIdle;
        bool curtain = snap.PrivacyCurtainEnabled;

        // 0. 刷新场景策略预设胶囊高亮 & 预计下次巡检倒计时胶囊
        HighlightScenePreset(cfg);
        RefreshNextCheckCountdownBadge(snap);

        // 1. 刷新“默认复检时长 vs 平滑退避后时长”全宽状态条
        if (!ownerActive)
        {
            string capSummary = capSec <= 0
                ? "已关闭退避"
                : (capSec <= defaultRecheckSec
                    ? $"上限 {capSec}s ≤ 默认复检，固定执行"
                    : $"连续 {triggerCnt} 次独处后平滑 ×1.5 退避至≤{capSec}s");
            TxtRecheckBackoffStatus.Text = ownerChecked
                ? $"默认 {defaultRecheckSec}s（录入主人样本后生效：{capSummary}）"
                : $"默认 {defaultRecheckSec}s 固定复检（仅认主模式启用在岗平滑退避）";
            TxtRecheckBackoffStatus.Foreground = BadgeGrayFg;
            TxtRecheckBackoffStatus.FontWeight = FontWeights.Normal;
        }
        else if (capSec <= 0)
        {
            TxtRecheckBackoffStatus.Text = $"默认 {defaultRecheckSec}s 固定复检（已手动关闭退避）";
            TxtRecheckBackoffStatus.Foreground = BadgeGrayFg;
            TxtRecheckBackoffStatus.FontWeight = FontWeights.Normal;
        }
        else if (defaultRecheckSec >= capSec)
        {
            TxtRecheckBackoffStatus.Text = $"默认 {defaultRecheckSec}s（已 ≥ {capSec}s 退避上限，按硬规则不缩短，固定执行）";
            TxtRecheckBackoffStatus.Foreground = BadgeWarnFg;
            TxtRecheckBackoffStatus.FontWeight = FontWeights.Medium;
        }
        else if (snap.IsRecheckBackoffActive)
        {
            string capTag = snap.IsAtBackoffCap
                ? " · 已达上限"
                : $" · 下步 {snap.NextBackoffStepSeconds}s";
            TxtRecheckBackoffStatus.Text = $"⚡ 平滑退避当前复检: {effectiveRecheckSec}s{capTag}（默认 {defaultRecheckSec}s / 上限 {capSec}s · 连续 {snap.ConsecutiveSoloOwnerConfirmations} 次独处）";
            TxtRecheckBackoffStatus.Foreground = TabActiveFg;
            TxtRecheckBackoffStatus.FontWeight = FontWeights.SemiBold;
        }
        else if (snap.LastPresenceHadMultiNearFaces && snap.Phase == SmartLockMonitorPhase.InPresenceHolding)
        {
            TxtRecheckBackoffStatus.Text = $"⚠️ 同框多脸暂停退避 · 当前恢复默认 {defaultRecheckSec}s（上限 {capSec}s）";
            TxtRecheckBackoffStatus.Foreground = BadgeWarnFg;
            TxtRecheckBackoffStatus.FontWeight = FontWeights.SemiBold;
        }
        else if (snap.IsEnabled && snap.Phase == SmartLockMonitorPhase.InPresenceHolding)
        {
            TxtRecheckBackoffStatus.Text = $"当前按默认 {defaultRecheckSec}s 复检（连续 {snap.ConsecutiveSoloOwnerConfirmations}/{triggerCnt} 次独处，下步 {snap.NextBackoffStepSeconds}s / 上限 {capSec}s）";
            TxtRecheckBackoffStatus.Foreground = TimelineOkFg;
            TxtRecheckBackoffStatus.FontWeight = FontWeights.Medium;
        }
        else
        {
            TxtRecheckBackoffStatus.Text = $"当前未退避 · 默认 {defaultRecheckSec}s（连续 {triggerCnt} 次独处后平滑 ×1.5 退避至≤{capSec}s）";
            TxtRecheckBackoffStatus.Foreground = BadgeGrayFg;
            TxtRecheckBackoffStatus.FontWeight = FontWeights.Normal;
        }

        // 2. 刷新右侧精简缓冲核验提示
        if (countdownSec <= 0)
        {
            TxtCountdownPollHint.Text = curtain
                ? "无人即锁（认主非正脸仍有 5s 毛玻璃每秒核验）"
                : "无人即锁（无缓冲倒计时）";
        }
        else if (curtain)
        {
            TxtCountdownPollHint.Text = $"🪟 {countdownSec}s 毛玻璃倒计时内每秒自动核验";
        }
        else
        {
            TxtCountdownPollHint.Text = $"悬浮条：{countdownSec}s 倒计时缓冲";
        }

        string countdownDesc = countdownSec <= 0
            ? "0s 立即锁屏"
            : $"{countdownSec}s 缓冲{(curtain ? "(毛玻璃每秒核验)" : "")}";

        string backoffPlanDesc = capSec <= 0
            ? $"固定复检 {defaultRecheckSec}s(退避关)"
            : (defaultRecheckSec < capSec
                ? $"默认复检 {defaultRecheckSec}s (×1.5平滑退避≤{capSec}s)"
                : $"默认复检 {defaultRecheckSec}s (≥上限{capSec}s不退避)");

        // 3. 统一消费 SmartLockTimingPolicy.ValidateRelations 产出的跨参数校验提示（单一真值来源，绝不冻结运行态时间轴）
        var notices = snap.ValidationNotices;
        var warningNotices = notices.Where(n => n.Severity == SmartLockTimingNoticeSeverity.Warning).ToList();
        string noticeSuffix = notices.Count > 0
            ? " · " + string.Join(" / ", notices.Select(n => (n.Severity == SmartLockTimingNoticeSeverity.Warning ? "⚠️ " : "ℹ️ ") + n.ShortTag))
            : string.Empty;

        if (!snap.IsEnabled)
        {
            if (warningNotices.Count > 0)
            {
                ApplyTimelineStyle(TimelineWarnBg, TimelineWarnBorder, BadgeWarnFg);
                TxtGuardTimeline.Text = "⚠️ 参数联动提醒：" + string.Join(" ", warningNotices.Select(n => n.Message));
                return;
            }

            ApplyTimelineStyle(TimelineNormalBg, TimelineNormalBorder, TimelineNormalFg);
            if (wakeVerifyChecked)
            {
                string enrollTip = ownerActive ? string.Empty : " [待录入样本]";
                TxtGuardTimeline.Text =
                    $"⏸ 未启用{enrollTip}（预设时间轴）：0s 活跃 ──▶ {alertSec}s 警戒(动键鼠必先验主·不退避) ──▶ 默认首检 {idleSec}s ──▶ {backoffPlanDesc} ──▶ {countdownDesc}{noticeSuffix}";
            }
            else if (ownerChecked)
            {
                TxtGuardTimeline.Text =
                    $"⏸ 未启用（预设时间轴）：0s 活跃 ──▶ 默认首检 {idleSec}s ──▶ {backoffPlanDesc} ──▶ {countdownDesc}{noticeSuffix}";
            }
            else
            {
                TxtGuardTimeline.Text =
                    $"⏸ 未启用（预设时间轴）：0s 活跃 ──▶ 默认首检 {idleSec}s ──▶ 固定每 {defaultRecheckSec}s 复检 ──▶ {countdownDesc}";
            }
            return;
        }

        if (snap.IsSessionLocked)
        {
            ApplyTimelineStyle(TimelineNormalBg, TimelineNormalBorder, TimelineNormalFg);
            TxtGuardTimeline.Text =
                $"🔒 【当前：系统已锁屏】暂停巡检，复检退避已归零（解锁后从 0s 重新进入默认首检 {idleSec}s / 默认复检 {defaultRecheckSec}s 流程）";
            return;
        }

        if (snap.IsSuspended)
        {
            ApplyTimelineStyle(TimelineNormalBg, TimelineNormalBorder, TimelineNormalFg);
            TxtGuardTimeline.Text =
                $"🌙 【当前：系统睡眠中】暂停巡检，复检退避已归零（唤醒后从 0s 重新进入守护时间轴）";
            return;
        }

        if (snap.IsCountingDown)
        {
            ApplyTimelineStyle(TimelineWarnBg, TimelineWarnBorder, BadgeWarnFg);
            if (snap.IsSilentCountdown)
            {
                string modeTag = snap.CountdownRequiresOwner ? "静默每秒自动验主" : "静默每秒自动检测回座";
                string flipTag = snap.IsSilentVerifyShieldFlipActive ? " · 右下角盾牌翻转提示中" : string.Empty;
                TxtGuardTimeline.Text =
                    $"🛡️ 【进行中：静默复核中（未遮屏{flipTag}）· 剩余 {snap.RemainingCountdownSeconds}s】{modeTag}，面向镜头即保持不锁屏 / 超时自动锁屏（退避已归零至默认 {defaultRecheckSec}s）";
            }
            else if (curtain)
            {
                string modeTag = snap.CountdownRequiresOwner ? "每秒自动验主" : "每秒自动检测回座";
                TxtGuardTimeline.Text =
                    $"🛡️ 【进行中：毛玻璃遮屏倒计时 · 剩余 {snap.RemainingCountdownSeconds}s】{modeTag}，通过即刻撤罩恢复 / 超时自动锁屏（退避已归零至默认 {defaultRecheckSec}s）";
            }
            else
            {
                string cancelRule = snap.CountdownRequiresOwner ? "需验明原主人取消" : "动键鼠即可取消";
                TxtGuardTimeline.Text =
                    $"⏳ 【进行中：锁屏缓冲倒计时 · 剩余 {snap.RemainingCountdownSeconds}s】{cancelRule} / 超时自动锁屏（退避已归零至默认 {defaultRecheckSec}s）";
            }
            return;
        }

        if (snap.IsCheckingCamera)
        {
            ApplyTimelineStyle(TimelineActiveBg, TimelineActiveBorder, TimelineActiveFg);
            TxtGuardTimeline.Text = ownerActive
                ? $"📸 【进行中：{snap.CheckingDescription}】确认原主人后享 {alertSec}s 信任期；发现非主人立即瞬锁"
                : $"📸 【进行中：{snap.CheckingDescription}】检测到在岗人脸即保持不锁屏，否则进入 {countdownDesc}";
            return;
        }

        if (snap.Phase == SmartLockMonitorPhase.RetryBackoff)
        {
            ApplyTimelineStyle(TimelineWarnBg, TimelineWarnBorder, BadgeWarnFg);
            TxtGuardTimeline.Text =
                $"⚠️ 【当前：设备异常重试等待】已空闲 {snap.CurrentIdleSeconds}s · 退避已归零，将在 {snap.SecondsUntilNextScheduledCheck}s 后按默认 {defaultRecheckSec}s 重试";
            return;
        }

        if (snap.Phase == SmartLockMonitorPhase.InPresenceHolding)
        {
            if (ownerActive)
            {
                string alertPart = !wakeVerifyActive
                    ? "动键鼠验主未开启"
                    : (snap.IsWakeInputAlertArmed
                        ? $"🛡️ {alertSec}s 警戒已武装(动键鼠必先验主·不退避)"
                        : $"✅ 刚认主 {alertSec}s 信任期(余 {snap.SecondsUntilWakeInputAlert}s 重入警戒)");

                string recheckPart;
                if (snap.IsRecheckBackoffActive)
                {
                    ApplyTimelineStyle(TimelineActiveBg, TimelineActiveBorder, TimelineActiveFg);
                    string capNote = snap.IsAtBackoffCap ? "(上限)" : $"→下步{snap.NextBackoffStepSeconds}s";
                    recheckPart = $"平滑退避 {effectiveRecheckSec}s{capNote} [默认 {defaultRecheckSec}s · 上限 {capSec}s]";
                }
                else if (snap.LastPresenceHadMultiNearFaces)
                {
                    ApplyTimelineStyle(TimelineWarnBg, TimelineWarnBorder, BadgeWarnFg);
                    recheckPart = $"同框多脸暂停退避 · 恢复默认 {defaultRecheckSec}s";
                }
                else
                {
                    ApplyTimelineStyle(TimelineOkBg, TimelineOkBorder, TimelineOkFg);
                    recheckPart = snap.IsBackoffConfiguredActive
                        ? $"默认复检 {defaultRecheckSec}s (连续 {snap.ConsecutiveSoloOwnerConfirmations}/{triggerCnt} 次独处)"
                        : $"默认复检 {defaultRecheckSec}s";
                }

                TxtGuardTimeline.Text =
                    $"📍 【当前：主人在岗保持 · 空闲 {snap.CurrentIdleSeconds}s】{alertPart} ──▶ {recheckPart}（{snap.SecondsUntilNextScheduledCheck}s 后复检）──▶ {countdownDesc}{noticeSuffix}";
            }
            else
            {
                ApplyTimelineStyle(TimelineOkBg, TimelineOkBorder, TimelineOkFg);
                TxtGuardTimeline.Text =
                    $"📍 【当前：在岗保持 · 空闲 {snap.CurrentIdleSeconds}s】默认首检 {idleSec}s ──▶ 固定每 {defaultRecheckSec}s 复检（{snap.SecondsUntilNextScheduledCheck}s 后复检）──▶ {countdownDesc}";
            }
            return;
        }

        // IdleWaiting 阶段（等待首次默认巡检）
        if (wakeVerifyActive)
        {
            if (snap.IsWakeInputAlertArmed)
            {
                ApplyTimelineStyle(TimelineActiveBg, TimelineActiveBorder, TimelineActiveFg);
                TxtGuardTimeline.Text =
                    $"🛡️ 【当前：认主警戒已武装 · 空闲 {snap.CurrentIdleSeconds}s/{idleSec}s】动键鼠必先验主(不退避) ──▶ {snap.SecondsUntilNextScheduledCheck}s 后默认首检 ──▶ {backoffPlanDesc} ──▶ {countdownDesc}{noticeSuffix}";
            }
            else
            {
                bool hasWarn = warningNotices.Count > 0;
                ApplyTimelineStyle(hasWarn ? TimelineWarnBg : TimelineNormalBg,
                    hasWarn ? TimelineWarnBorder : TimelineNormalBorder,
                    hasWarn ? BadgeWarnFg : TimelineNormalFg);
                string trustLabel = snap.IsInPostCameraVerifyTrustWindow
                    ? $"刚认主信任期 · 余 {snap.SecondsUntilWakeInputAlert}s 进警戒"
                    : $"活跃信任期 · 空闲 {snap.CurrentIdleSeconds}s/{alertSec}s";
                TxtGuardTimeline.Text =
                    $"📍 【当前：{trustLabel}】──▶ 满 {alertSec}s 进警戒(动键鼠先验·不退避) ──▶ 默认首检 {idleSec}s ──▶ {backoffPlanDesc} ──▶ {countdownDesc}{noticeSuffix}";
            }
        }
        else if (ownerActive)
        {
            ApplyTimelineStyle(TimelineNormalBg, TimelineNormalBorder, TimelineNormalFg);
            TxtGuardTimeline.Text =
                $"📍 【当前：空闲等待 {snap.CurrentIdleSeconds}s/{idleSec}s】──▶ 默认首检 {idleSec}s ({snap.SecondsUntilNextScheduledCheck}s 后) ──▶ {backoffPlanDesc} ──▶ {countdownDesc}{noticeSuffix}";
        }
        else
        {
            ApplyTimelineStyle(TimelineNormalBg, TimelineNormalBorder, TimelineNormalFg);
            string pendingNote = ownerChecked ? " [待录入主人样本，当前基础模式]" : string.Empty;
            TxtGuardTimeline.Text =
                $"📍 【当前：空闲等待 {snap.CurrentIdleSeconds}s/{idleSec}s{pendingNote}】──▶ 默认首检 {idleSec}s ({snap.SecondsUntilNextScheduledCheck}s 后) ──▶ 固定每 {defaultRecheckSec}s 复检 ──▶ {countdownDesc}";
        }
    }

    private void RefreshNextCheckCountdownBadge(SmartLockRuntimeSnapshot snap)
    {
        if (!snap.IsEnabled)
        {
            ApplyNextCheckBadgeStyle(TimelineNormalBg, TimelineNormalBorder, BadgeGrayFg);
            TxtNextCheckCountdown.Text = "⏸ 下次巡检: 未启用";
            NextCheckBadge.ToolTip = "启用智能离席守护后，将在此实时显示距离下一次定时巡检的倒计时与预计时刻。";
            return;
        }

        if (snap.IsSessionLocked)
        {
            ApplyNextCheckBadgeStyle(TimelineNormalBg, TimelineNormalBorder, BadgeGrayFg);
            TxtNextCheckCountdown.Text = "🔒 巡检暂停 (已锁屏)";
            NextCheckBadge.ToolTip = "系统处于锁屏状态，巡检已暂停；解锁后将从 0s 重新开始计时。";
            return;
        }

        if (snap.IsSuspended)
        {
            ApplyNextCheckBadgeStyle(TimelineNormalBg, TimelineNormalBorder, BadgeGrayFg);
            TxtNextCheckCountdown.Text = "🌙 巡检暂停 (睡眠中)";
            NextCheckBadge.ToolTip = "系统处于睡眠/休眠状态，巡检已暂停；唤醒后将重置计时。";
            return;
        }

        if (snap.IsCountingDown)
        {
            ApplyNextCheckBadgeStyle(TimelineWarnBg, TimelineWarnBorder, BadgeWarnFg);
            TxtNextCheckCountdown.Text = $"⚠️ 锁屏倒计时 {snap.RemainingCountdownSeconds}s";
            NextCheckBadge.ToolTip = "当前正在执行锁屏前缓冲倒计时（开启毛玻璃罩时每秒自动核验）。";
            return;
        }

        if (snap.IsCheckingCamera)
        {
            ApplyNextCheckBadgeStyle(TimelineActiveBg, TimelineActiveBorder, TimelineActiveFg);
            TxtNextCheckCountdown.Text = "📸 正在巡检中...";
            NextCheckBadge.ToolTip = string.IsNullOrWhiteSpace(snap.CheckingDescription)
                ? "正在调用摄像头执行人脸巡检..."
                : snap.CheckingDescription;
            return;
        }

        uint remainSec = snap.SecondsUntilNextScheduledCheck;
        string etaClock = snap.EstimatedNextScheduledCheckUtc.HasValue
            ? snap.EstimatedNextScheduledCheckUtc.Value.ToLocalTime().ToString("HH:mm:ss")
            : "--:--:--";

        if (snap.Phase == SmartLockMonitorPhase.RetryBackoff)
        {
            ApplyNextCheckBadgeStyle(TimelineWarnBg, TimelineWarnBorder, BadgeWarnFg);
            TxtNextCheckCountdown.Text = $"⏳ 下次重试: {remainSec}s ({etaClock})";
            NextCheckBadge.ToolTip = $"摄像头暂不可用，将在 {remainSec} 秒后（预计 {etaClock}）按默认复检间隔 {snap.DefaultRecheckIntervalSeconds}s 重试。";
            return;
        }

        if (snap.Phase == SmartLockMonitorPhase.InPresenceHolding)
        {
            if (snap.IsRecheckBackoffActive)
            {
                ApplyNextCheckBadgeStyle(TimelineActiveBg, TimelineActiveBorder, TimelineActiveFg);
                TxtNextCheckCountdown.Text = $"⚡ 下次复检: {remainSec}s ({etaClock})";
                NextCheckBadge.ToolTip = $"在岗保持中（已退避至 {snap.EffectiveRecheckIntervalSeconds}s / 默认 {snap.DefaultRecheckIntervalSeconds}s），预计 {etaClock}（{remainSec} 秒后）执行下次复检。";
            }
            else
            {
                ApplyNextCheckBadgeStyle(TimelineOkBg, TimelineOkBorder, TimelineOkFg);
                TxtNextCheckCountdown.Text = $"⏳ 下次复检: {remainSec}s ({etaClock})";
                NextCheckBadge.ToolTip = snap.LastPresenceHadMultiNearFaces
                    ? $"同框多脸暂停退避，恢复默认 {snap.DefaultRecheckIntervalSeconds}s 复检，预计 {etaClock}（{remainSec} 秒后）复检。"
                    : $"主人在岗保持中（当前默认复检 {snap.DefaultRecheckIntervalSeconds}s），预计 {etaClock}（{remainSec} 秒后）执行下次复检。";
            }
            return;
        }

        // IdleWaiting 阶段（等待首次默认空闲巡检）
        if (snap.CurrentIdleSeconds == 0)
        {
            ApplyNextCheckBadgeStyle(TimelineNormalBg, TimelineNormalBorder, TimelineNormalFg);
            TxtNextCheckCountdown.Text = $"⏳ 下次巡检: {remainSec}s 后 (活跃中)";
            NextCheckBadge.ToolTip = $"检测到正在操作键鼠，松手无操作满 {snap.DefaultIdleThresholdSeconds} 秒后将触发首次定时巡检。";
        }
        else if (snap.IsWakeInputAlertArmed)
        {
            ApplyNextCheckBadgeStyle(TimelineActiveBg, TimelineActiveBorder, TimelineActiveFg);
            TxtNextCheckCountdown.Text = $"⏳ 下次首检: {remainSec}s ({etaClock})";
            NextCheckBadge.ToolTip = $"当前已进入警戒态（动键鼠立即验主），若持续无操作将于 {etaClock}（{remainSec} 秒后）触发首次定时巡检。";
        }
        else
        {
            ApplyNextCheckBadgeStyle(TimelineNormalBg, TimelineNormalBorder, TimelineNormalFg);
            TxtNextCheckCountdown.Text = $"⏳ 下次首检: {remainSec}s ({etaClock})";
            NextCheckBadge.ToolTip = $"已空闲 {snap.CurrentIdleSeconds}s / 默认首检 {snap.DefaultIdleThresholdSeconds}s，预计 {etaClock}（{remainSec} 秒后）触发首次定时巡检。";
        }
    }

    private void ApplyNextCheckBadgeStyle(SolidColorBrush bg, SolidColorBrush border, SolidColorBrush fg)
    {
        NextCheckBadge.Background = bg;
        NextCheckBadge.BorderBrush = border;
        TxtNextCheckCountdown.Foreground = fg;
    }

    private void ApplyTimelineStyle(SolidColorBrush bg, SolidColorBrush border, SolidColorBrush fg)
    {
        TimelineBarBorder.Background = bg;
        TimelineBarBorder.BorderBrush = border;
        TxtGuardTimeline.Foreground = fg;
    }

    private void RefreshOwnerProfileStatusUI()
    {
        bool modelsReady = FaceOwnerRecognitionService.IsModelAvailable;
        int sampleCount = FaceOwnerRecognitionService.EnrolledSampleCount;

        if (!modelsReady)
        {
            OwnerProfileBadge.Background = BadgeErrBg;
            OwnerProfileBadge.Cursor = System.Windows.Input.Cursors.Arrow;
            OwnerProfileDot.Fill = BadgeErrDot;
            TxtOwnerProfileStatus.Foreground = BadgeErrFg;
            TxtOwnerProfileStatus.Text = "缺少本地 ONNX 模型文件";
        }
        else if (sampleCount <= 0)
        {
            OwnerProfileBadge.Background = BadgeWarnBg;
            OwnerProfileBadge.Cursor = System.Windows.Input.Cursors.Arrow;
            OwnerProfileDot.Fill = BadgeWarnDot;
            TxtOwnerProfileStatus.Foreground = BadgeWarnFg;
            TxtOwnerProfileStatus.Text = "未录入主人样本（请先录入）";
        }
        else
        {
            OwnerProfileBadge.Background = BadgeOkBg;
            OwnerProfileBadge.Cursor = System.Windows.Input.Cursors.Hand;
            OwnerProfileDot.Fill = BadgeOkDot;
            TxtOwnerProfileStatus.Foreground = BadgeOkFg;
            TxtOwnerProfileStatus.Text = $"已录入 {sampleCount}/{FaceOwnerRecognitionService.MaxEnrolledSamples} 个样本 · 管理 ▾";
        }

        bool ownerChecked = SmartLockService.OwnerVerifyEnabled;
        bool wakeControlsEnabled = ownerChecked && SmartLockService.VerifyOnInputAfterIdle;
        OwnerPolicyPanel.IsEnabled = ownerChecked;
        CmbInputAlertIdle.IsEnabled = wakeControlsEnabled;
        TxtCustomAlertSeconds.IsEnabled = wakeControlsEnabled;
        BtnApplyAlert.IsEnabled = wakeControlsEnabled;
        ChkStrictNoFaceOnInput.IsEnabled = wakeControlsEnabled;

        BtnEnrollSingle.IsEnabled = !_isBusyCameraAction && modelsReady;
        BtnEnrollBurst.IsEnabled = !_isBusyCameraAction && modelsReady;
        BtnClearOwnerSamples.IsEnabled = !_isBusyCameraAction && sampleCount > 0;
        BtnTestCamera.IsEnabled = !_isBusyCameraAction;
        BtnTakePhoto.IsEnabled = !_isBusyCameraAction;
    }

    private void ActivateRightTab(bool intruderTab, bool autoPreviewLatest)
    {
        LogsTabPanel.Visibility = intruderTab ? Visibility.Collapsed : Visibility.Visible;
        BtnClearLogs.Visibility = intruderTab ? Visibility.Collapsed : Visibility.Visible;

        IntruderTabPanel.Visibility = intruderTab ? Visibility.Visible : Visibility.Collapsed;
        IntruderActionButtons.Visibility = intruderTab ? Visibility.Visible : Visibility.Collapsed;

        ApplyTabStyle(BtnTabLogs, active: !intruderTab);
        ApplyTabStyle(BtnTabIntruder, active: intruderTab);

        if (intruderTab)
        {
            RefreshIntruderListAndBadge(forceReload: true);

            if (autoPreviewLatest && IntruderListBox.Items.Count > 0)
            {
                IntruderListBox.SelectedIndex = 0;
            }

            if (IntruderEvidenceService.GetUnreadCount() > 0)
            {
                IntruderEvidenceService.MarkAllAsRead();
                TrayIconService.UpdateMenuStates();
            }
        }
    }

    private static void ApplyTabStyle(WpfButton btn, bool active)
    {
        if (active)
        {
            btn.Background = TabActiveBg;
            btn.BorderBrush = TabActiveBorder;
            btn.Foreground = TabActiveFg;
        }
        else
        {
            btn.Background = System.Windows.Media.Brushes.Transparent;
            btn.BorderBrush = System.Windows.Media.Brushes.Transparent;
            btn.Foreground = TabInactiveFg;
        }
    }

    private void RefreshIntruderListAndBadge(bool forceReload = false)
    {
        long currentVer = IntruderEvidenceService.EvidenceVersion;
        if (!forceReload && _lastRenderedEvidenceVersion == currentVer) return;
        _lastRenderedEvidenceVersion = currentVer;

        var records = IntruderEvidenceService.GetRecords();
        int unread = records.Count(r => !r.IsRead);

        if (unread > 0)
        {
            IntruderUnreadBadge.Visibility = Visibility.Visible;
            TxtIntruderUnreadCount.Text = unread > 99 ? "99+" : unread.ToString();
        }
        else
        {
            IntruderUnreadBadge.Visibility = Visibility.Collapsed;
        }

        string? prevSelectedId = (IntruderListBox.SelectedItem as IntruderRowViewModel)?.Id ?? _currentlyPreviewedIntruderId;
        var rows = records.Select(r => new IntruderRowViewModel { Record = r }).ToList();
        IntruderListBox.ItemsSource = rows;
        EmptyIntruderHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnClearIntruders.IsEnabled = rows.Count > 0;

        if (!string.IsNullOrEmpty(prevSelectedId))
        {
            var stillThere = rows.FirstOrDefault(r => string.Equals(r.Id, prevSelectedId, StringComparison.OrdinalIgnoreCase));
            if (stillThere != null)
            {
                _isUpdatingIntruderSelection = true;
                try
                {
                    IntruderListBox.SelectedItem = stillThere;
                }
                finally
                {
                    _isUpdatingIntruderSelection = false;
                }
            }
            else if (string.Equals(_currentlyPreviewedIntruderId, prevSelectedId, StringComparison.OrdinalIgnoreCase))
            {
                ResetPreviewToDefault("所选入侵抓拍记录已删除。");
            }
        }
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tagValue)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tagValue, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
        if (combo.Items.Count > 0 && combo.SelectedIndex < 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private static void SelectComboByTagOrCustom(System.Windows.Controls.ComboBox combo, string tagValue)
    {
        ComboBoxItem? customItem = null;
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi)
            {
                string? tag = cbi.Tag?.ToString();
                if (string.Equals(tag, tagValue, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = cbi;
                    return;
                }
                if (string.Equals(tag, "custom", StringComparison.OrdinalIgnoreCase))
                {
                    customItem = cbi;
                }
            }
        }

        if (customItem != null)
        {
            combo.SelectedItem = customItem;
        }
        else if (combo.Items.Count > 0 && combo.SelectedIndex < 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void HighlightScenePreset(SmartLockTimingConfig cfg)
    {
        SmartLockTimingPreset activePreset = cfg.MatchPreset();
        bool customHighlighted = activePreset == SmartLockTimingPreset.Custom || _isCustomEditMode;

        (WpfButton Btn, SmartLockTimingPreset Preset)[] sceneButtons =
        [
            (BtnSceneOffice, SmartLockTimingPreset.OfficeBalanced),
            (BtnSceneStrict, SmartLockTimingPreset.HighSecurity),
            (BtnSceneMedia, SmartLockTimingPreset.MediaRelaxed)
        ];

        foreach (var (btn, preset) in sceneButtons)
        {
            bool isMatch = !customHighlighted && activePreset == preset;
            btn.Background = isMatch ? ChipActiveBg : ChipNormalBg;
            btn.BorderBrush = isMatch ? ChipActiveBorder : ChipNormalBorder;
            btn.Foreground = isMatch ? ChipActiveFg : ChipNormalFg;
            btn.FontWeight = isMatch ? FontWeights.Bold : FontWeights.Medium;
        }

        BtnSceneCustom.Background = customHighlighted ? ChipActiveBg : ChipNormalBg;
        BtnSceneCustom.BorderBrush = customHighlighted ? ChipActiveBorder : ChipNormalBorder;
        BtnSceneCustom.Foreground = customHighlighted ? ChipActiveFg : ChipNormalFg;
        BtnSceneCustom.FontWeight = customHighlighted ? FontWeights.Bold : FontWeights.Medium;

        if (SmartLockService.SavedCustomTimingConfig is SmartLockTimingConfig savedCustom)
        {
            string savedBackoff = savedCustom.MaxRecheckBackoffSeconds <= 0
                ? "退避关"
                : $"退避≤{savedCustom.MaxRecheckBackoffSeconds}s";
            BtnSceneCustom.ToolTip = activePreset == SmartLockTimingPreset.Custom
                ? $"当前正使用并已自动保存此自定义策略（警戒 {savedCustom.InputAlertIdleSeconds}s · 首检 {savedCustom.IdleThresholdSeconds}s · 复检 {savedCustom.RecheckIntervalSeconds}s · {savedBackoff}）；点击可快速定位编辑或一键提交输入框修改"
                : $"点击立即切回您已保存的自定义策略（警戒 {savedCustom.InputAlertIdleSeconds}s · 首检 {savedCustom.IdleThresholdSeconds}s · 复检 {savedCustom.RecheckIntervalSeconds}s · {savedBackoff}）";
        }
        else
        {
            BtnSceneCustom.ToolTip = "点击进入自定义模式，修改下方任意时间参数并点 应用/✓ 后自动保存为您的「自定义」策略";
        }

        string backoffCompact = cfg.MaxRecheckBackoffSeconds <= 0
            ? $"{cfg.RecheckIntervalSeconds}s(不退避)"
            : (cfg.IsBackoffConfiguredActive
                ? $"{cfg.RecheckIntervalSeconds}s→≤{cfg.MaxRecheckBackoffSeconds}s"
                : $"{cfg.RecheckIntervalSeconds}s(限{cfg.MaxRecheckBackoffSeconds}s)");
        string fullSummary = $"警戒 {cfg.InputAlertIdleSeconds}s · 首检 {cfg.IdleThresholdSeconds}s · 复检 {backoffCompact}";

        if (_isCustomEditMode && activePreset != SmartLockTimingPreset.Custom)
        {
            TxtScenePresetHint.Text = "✏️ 改下方秒数后点 应用/✓ 保存";
            TxtScenePresetHint.Foreground = TextInfoFg;
            TxtScenePresetHint.ToolTip = $"自定义编辑中：修改下方任意时间参数后，按回车或点 应用/✓ 即可自动保存为您的自定义策略（当前生效：{fullSummary}）";
        }
        else if (activePreset == SmartLockTimingPreset.Custom)
        {
            TxtScenePresetHint.Text = $"✓ 自定义生效 · {cfg.InputAlertIdleSeconds}s/{cfg.IdleThresholdSeconds}s/{backoffCompact}";
            TxtScenePresetHint.Foreground = BadgeOkFg;
            TxtScenePresetHint.ToolTip = $"已自动保存并生效「自定义」策略：{fullSummary}";
        }
        else
        {
            string presetName = SmartLockTimingConfig.GetPresetDisplayName(activePreset);
            TxtScenePresetHint.Text = $"✓ {presetName} · {cfg.InputAlertIdleSeconds}s/{cfg.IdleThresholdSeconds}s/{backoffCompact}";
            TxtScenePresetHint.Foreground = BadgeGrayFg;
            TxtScenePresetHint.ToolTip = $"当前生效「{presetName}」预设：{fullSummary}";
        }
    }

    private void ShowTimingSavedFeedback(string actionLabel)
    {
        var cfg = SmartLockService.TimingConfig;
        string presetName = SmartLockTimingConfig.GetPresetDisplayName(cfg.MatchPreset());
        string backoffDesc = cfg.MaxRecheckBackoffSeconds <= 0
            ? "退避关闭"
            : $"退避≤{cfg.MaxRecheckBackoffSeconds}s";
        TxtTestResult.Text = $"✅ {actionLabel}（当前生效：{presetName} · 警戒 {cfg.InputAlertIdleSeconds}s · 首检 {cfg.IdleThresholdSeconds}s · 复检 {cfg.RecheckIntervalSeconds}s · {backoffDesc}）";
        TxtTestResult.Foreground = BadgeOkFg;
    }

    private void HighlightIdlePresetButton(int activeSeconds)
    {
        WpfButton[] presetButtons = [BtnPreset30, BtnPreset60, BtnPreset120, BtnPreset180, BtnPreset300, BtnPreset600];
        foreach (var btn in presetButtons)
        {
            bool isMatch = int.TryParse(btn.Tag?.ToString(), out int tagSec) && tagSec == activeSeconds;
            if (isMatch)
            {
                btn.Background = ChipActiveBg;
                btn.BorderBrush = ChipActiveBorder;
                btn.Foreground = ChipActiveFg;
                btn.FontWeight = FontWeights.Bold;
            }
            else
            {
                btn.Background = ChipNormalBg;
                btn.BorderBrush = ChipNormalBorder;
                btn.Foreground = ChipNormalFg;
                btn.FontWeight = FontWeights.Medium;
            }
        }
    }

    private void RefreshLiveStatusOnly()
    {
        SyncProtectionStateControls();

        bool isPaused = SmartLockService.ProtectionState == SmartLockProtectionState.Paused;
        string? degradedReason = SmartLockService.DegradedReason;
        bool isDegraded = !isPaused && !string.IsNullOrWhiteSpace(degradedReason);

        if (isPaused)
        {
            TxtLiveStatus.Text = SmartLockService.LiveStatusText;
            TxtLiveStatus.ToolTip = null;
            StatusBadgeBorder.Background = BadgeWarnBg;
            StatusDot.Fill = BadgeWarnDot;
            TxtLiveStatus.Foreground = BadgeWarnFg;
        }
        else if (SmartLockService.IsCountingDown)
        {
            TxtLiveStatus.Text = SmartLockService.LiveStatusText;
            TxtLiveStatus.ToolTip = isDegraded
                ? $"{degradedReason}\n{SmartLockService.LiveStatusText}"
                : null;
            StatusBadgeBorder.Background = BadgeWarnBg;
            StatusDot.Fill = BadgeWarnDot;
            TxtLiveStatus.Foreground = BadgeWarnFg;
        }
        else if (isDegraded)
        {
            TxtLiveStatus.Text = "保护退化 · 待下次检测恢复";
            TxtLiveStatus.ToolTip = $"{degradedReason}\n{SmartLockService.LiveStatusText}";
            StatusBadgeBorder.Background = BadgeWarnBg;
            StatusDot.Fill = BadgeWarnDot;
            TxtLiveStatus.Foreground = BadgeWarnFg;
        }
        else
        {
            TxtLiveStatus.Text = SmartLockService.LiveStatusText;
            TxtLiveStatus.ToolTip = null;
            StatusBadgeBorder.Background = BadgeOkBg;
            StatusDot.Fill = BadgeOkDot;
            TxtLiveStatus.Foreground = BadgeOkFg;
        }

        RefreshGuardTimelineUI();
    }

    private void RefreshLiveStatusAndLogs()
    {
        if (!_isInitializing)
        {
            SyncControlsFromService();
        }
        RefreshLiveStatusOnly();
        RefreshIntruderListAndBadge();

        long currentVersion = SmartLockService.LogVersion;
        if (_lastRenderedLogVersion != currentVersion)
        {
            _lastRenderedLogVersion = currentVersion;
            var logs = SmartLockService.GetHistoryLogs();
            LogsListBox.ItemsSource = logs;
            EmptyLogHint.Visibility = logs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void BtnPauseProtection_Click(object sender, RoutedEventArgs e)
    {
        TimeSpan? duration = SmartLockPauseDialog.Prompt(this);
        if (duration.HasValue)
        {
            SmartLockService.PauseProtection(duration.Value);
        }

        SyncControlsFromService();
        RefreshLiveStatusOnly();
        TrayIconService.UpdateMenuStates();
    }

    private void BtnResumeProtection_Click(object sender, RoutedEventArgs e)
    {
        SmartLockService.ResumeProtection();
        SyncControlsFromService();
        RefreshLiveStatusOnly();
        TrayIconService.UpdateMenuStates();
    }

    private void ChkOwnerVerify_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool wantEnable = ChkOwnerVerify.IsChecked == true;
        if (wantEnable && !FaceOwnerRecognitionService.IsModelAvailable)
        {
            ChkOwnerVerify.IsChecked = false;
            ModernMessageBox.ShowWarning(
                $"当前未能找到本地 ONNX 认主模型文件（{FaceOwnerRecognitionService.GetModelStatusSummary()}），请检查程序目录下 Assets\\Models\\ 文件夹。",
                "模型未就绪",
                this);
            return;
        }

        SmartLockService.OwnerVerifyEnabled = wantEnable;
        ChkOwnerVerify.IsChecked = SmartLockService.OwnerVerifyEnabled;
        RefreshOwnerProfileStatusUI();
        RefreshGuardTimelineUI();
        TrayIconService.UpdateMenuStates();

        if (SmartLockService.OwnerVerifyEnabled && FaceOwnerRecognitionService.EnrolledSampleCount == 0)
        {
            TxtTestResult.Text = "💡 提示：已勾选认主模式，请点击上方【⚡ 连拍 3 张录入】登记您本人的人脸特征后即刻生效。";
            TxtTestResult.Foreground = BadgeWarnFg;
        }
    }

    private void OwnerProfileBadge_Click(object sender, MouseButtonEventArgs e)
    {
        if (_isBusyCameraAction) return;
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间管理主人样本。";
            TxtTestResult.Foreground = TextErrorFg;
            return;
        }
        if (!FaceOwnerRecognitionService.IsModelAvailable || FaceOwnerRecognitionService.EnrolledSampleCount <= 0)
        {
            return;
        }

        var dlg = new OwnerSamplesManagerWindow
        {
            Owner = this
        };
        dlg.ShowDialog();
        if (dlg.HasChanges)
        {
            RefreshOwnerProfileStatusUI();
            RefreshGuardTimelineUI();
            RefreshLiveStatusAndLogs();
        }
    }

    private void ChkVerifyOnInput_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SmartLockService.VerifyOnInputAfterIdle = ChkVerifyOnInput.IsChecked == true;
        ChkVerifyOnInput.IsChecked = SmartLockService.VerifyOnInputAfterIdle;
        RefreshOwnerProfileStatusUI();
        RefreshGuardTimelineUI();
    }

    private void BtnScenePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (sender is not WpfButton btn ||
            !Enum.TryParse<SmartLockTimingPreset>(btn.Tag?.ToString(), ignoreCase: true, out var preset))
        {
            return;
        }

        if (!SmartLockService.ApplyTimingPreset(preset))
        {
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间切换场景策略预设。";
            TxtTestResult.Foreground = TextErrorFg;
            return;
        }

        _isCustomEditMode = false;
        SyncControlsFromService(forceSyncTextBoxes: true);
        TrayIconService.UpdateMenuStates();
        ShowTimingSavedFeedback($"已切换并保存「{SmartLockTimingConfig.GetPresetDisplayName(preset)}」预设");
    }

    private void BtnSceneCustom_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止切换自定义守护策略");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间切换自定义策略。";
            TxtTestResult.Foreground = TextErrorFg;
            return;
        }

        // 1. 先检查下方输入框是否有有效且尚未提交的新数值；若有则一键校验并原子应用保存
        bool canRestoreSavedCustom = SmartLockService.HasSavedCustomTiming &&
                                     SmartLockService.ActiveTimingPreset != SmartLockTimingPreset.Custom;
        if (TryBuildEditedCustomConfigFromBoxes(out var editedCfg, out bool hasPendingEdits, out string? errorMsg))
        {
            if (hasPendingEdits)
            {
                if (!SmartLockService.ApplyCustomTiming(editedCfg))
                {
                    TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间应用自定义策略。";
                    TxtTestResult.Foreground = TextErrorFg;
                    return;
                }
                _isCustomEditMode = false;
                SyncControlsFromService(forceSyncTextBoxes: true);
                TrayIconService.UpdateMenuStates();
                ShowTimingSavedFeedback("已保存并应用下方自定义参数");
                return;
            }
        }
        else if (!canRestoreSavedCustom && !string.IsNullOrEmpty(errorMsg))
        {
            // 若当前并无可恢复的已保存自定义方案，则给出输入框非法值提示并复原
            ModernMessageBox.ShowWarning(errorMsg, "参数提示", this);
            SyncControlsFromService(forceSyncTextBoxes: true);
            return;
        }

        // 2. 若当前位于内置预设，且用户曾保存过自定义方案 -> 一键恢复并应用已保存的自定义策略
        if (canRestoreSavedCustom)
        {
            if (!SmartLockService.ApplyTimingPreset(SmartLockTimingPreset.Custom))
            {
                TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间切换自定义策略。";
                TxtTestResult.Foreground = TextErrorFg;
                return;
            }
            _isCustomEditMode = false;
            SyncControlsFromService(forceSyncTextBoxes: true);
            TrayIconService.UpdateMenuStates();
            ShowTimingSavedFeedback("已切回并应用您保存的「自定义」策略");
            return;
        }

        // 3. 尚未建立自定义方案（或已在自定义方案中）：高亮“自定义”并定位至首检秒数框，清晰引导用户修改
        _isCustomEditMode = true;
        HighlightScenePreset(SmartLockService.TimingConfig);
        TxtCustomIdleSeconds.Focus();
        TxtCustomIdleSeconds.SelectAll();

        if (SmartLockService.ActiveTimingPreset == SmartLockTimingPreset.Custom)
        {
            ShowTimingSavedFeedback("当前已处于并自动保存「自定义」策略，可继续修改下方任意秒数");
        }
        else
        {
            TxtTestResult.Text = "✏️ 已进入自定义模式：请直接修改下方【首检 / 复检 / 最大退避 / 警戒】任意秒数，按回车或点 应用/✓ 即自动保存并生效。";
            TxtTestResult.Foreground = TextInfoFg;
        }
    }

    private bool TryBuildEditedCustomConfigFromBoxes(
        out SmartLockTimingConfig editedConfig,
        out bool hasPendingEdits,
        out string? errorMessage)
    {
        var cur = SmartLockService.TimingConfig;
        editedConfig = cur;
        hasPendingEdits = false;
        errorMessage = null;

        if (!int.TryParse(TxtCustomIdleSeconds.Text.Trim(), out int idleSec) ||
            idleSec < SmartLockTimingConfig.MinIdleThresholdSeconds ||
            idleSec > SmartLockTimingConfig.MaxIdleThresholdSeconds)
        {
            errorMessage = $"默认空闲巡检时长需在 {SmartLockTimingConfig.MinIdleThresholdSeconds} ~ {SmartLockTimingConfig.MaxIdleThresholdSeconds} 秒之间。";
            return false;
        }

        if (!int.TryParse(TxtCustomRecheckSeconds.Text.Trim(), out int recheckSec) ||
            recheckSec < SmartLockTimingConfig.MinRecheckIntervalSeconds ||
            recheckSec > SmartLockTimingConfig.MaxRecheckIntervalSeconds)
        {
            errorMessage = $"默认在岗复检间隔需在 {SmartLockTimingConfig.MinRecheckIntervalSeconds} ~ {SmartLockTimingConfig.MaxRecheckIntervalSeconds} 秒之间。";
            return false;
        }

        if (!int.TryParse(TxtCustomMaxBackoffSeconds.Text.Trim(), out int maxBackoffSec) ||
            (maxBackoffSec != SmartLockTimingConfig.DisabledBackoffCapSeconds &&
             (maxBackoffSec < SmartLockTimingConfig.MinEnabledBackoffCapSeconds ||
              maxBackoffSec > SmartLockTimingConfig.MaxAllowedBackoffCapSeconds)))
        {
            errorMessage = $"最大退避上限需为 0（关闭退避）或 {SmartLockTimingConfig.MinEnabledBackoffCapSeconds} ~ {SmartLockTimingConfig.MaxAllowedBackoffCapSeconds} 秒之间。";
            return false;
        }

        // 若认主或动键鼠警戒未启用，警戒输入框处于置灰禁用态，直接使用当前服务值，避免对用户无法编辑的禁用框弹窗报错
        int alertSec = cur.InputAlertIdleSeconds;
        if (OwnerPolicyPanel.IsEnabled && TxtCustomAlertSeconds.IsEnabled)
        {
            if (!int.TryParse(TxtCustomAlertSeconds.Text.Trim(), out alertSec) ||
                alertSec < SmartLockTimingConfig.MinInputAlertIdleSeconds ||
                alertSec > SmartLockTimingConfig.MaxInputAlertIdleSeconds)
            {
                errorMessage = $"动键鼠警戒时长需在 {SmartLockTimingConfig.MinInputAlertIdleSeconds} ~ {SmartLockTimingConfig.MaxInputAlertIdleSeconds} 秒之间。";
                return false;
            }
        }

        editedConfig = new SmartLockTimingConfig(
            idleThresholdSeconds: idleSec,
            recheckIntervalSeconds: recheckSec,
            maxRecheckBackoffSeconds: maxBackoffSec,
            inputAlertIdleSeconds: alertSec,
            backoffTriggerConfirmations: cur.BackoffTriggerConfirmations);
        hasPendingEdits = editedConfig != cur;
        return true;
    }

    private void CmbInputAlertIdle_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (CmbInputAlertIdle.SelectedItem is ComboBoxItem cbi)
        {
            string? tag = cbi.Tag?.ToString();
            if (string.Equals(tag, "custom", StringComparison.OrdinalIgnoreCase))
            {
                TxtCustomAlertSeconds.Focus();
                TxtCustomAlertSeconds.SelectAll();
                return;
            }
            if (int.TryParse(tag, out int seconds))
            {
                int prev = SmartLockService.InputAlertIdleSeconds;
                SmartLockService.InputAlertIdleSeconds = seconds;
                bool applied = SmartLockService.InputAlertIdleSeconds == seconds;
                _isCustomEditMode = false;
                SyncControlsFromService();
                TrayIconService.UpdateMenuStates();
                if (!applied)
                {
                    TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改警戒时长。";
                    TxtTestResult.Foreground = TextErrorFg;
                }
                else if (prev != seconds)
                {
                    ShowTimingSavedFeedback($"已保存警戒时长 {seconds}s");
                }
            }
        }
    }

    private void BtnApplyCustomAlert_Click(object sender, RoutedEventArgs e)
    {
        ApplyCustomAlertSeconds();
    }

    private void TxtCustomAlertSeconds_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyCustomAlertSeconds();
            e.Handled = true;
        }
    }

    private void ApplyCustomAlertSeconds()
    {
        if (_isInitializing) return;
        if (int.TryParse(TxtCustomAlertSeconds.Text.Trim(), out int seconds) &&
            seconds >= SmartLockTimingConfig.MinInputAlertIdleSeconds &&
            seconds <= SmartLockTimingConfig.MaxInputAlertIdleSeconds)
        {
            SmartLockService.InputAlertIdleSeconds = seconds;
            bool applied = SmartLockService.InputAlertIdleSeconds == seconds;
            _isCustomEditMode = false;
            SyncControlsFromService(forceSyncTextBoxes: true);
            TrayIconService.UpdateMenuStates();
            if (!applied)
            {
                TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改警戒时长。";
                TxtTestResult.Foreground = TextErrorFg;
            }
            else
            {
                ShowTimingSavedFeedback($"已保存警戒时长 {seconds}s");
            }
        }
        else
        {
            ModernMessageBox.ShowWarning(
                $"请输入 {SmartLockTimingConfig.MinInputAlertIdleSeconds} ~ {SmartLockTimingConfig.MaxInputAlertIdleSeconds} 之间的有效警戒秒数（例如 20 秒）。",
                "参数提示",
                this);
            TxtCustomAlertSeconds.Text = SmartLockService.InputAlertIdleSeconds.ToString();
        }
    }

    private void CmbOwnerStrictness_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (CmbOwnerStrictness.SelectedItem is ComboBoxItem cbi &&
            double.TryParse(cbi.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold))
        {
            SmartLockService.OwnerSimilarityThreshold = threshold;
            if (Math.Abs(SmartLockService.OwnerSimilarityThreshold - threshold) > 0.005)
            {
                SyncControlsFromService();
                TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改认主严格度。";
                TxtTestResult.Foreground = TextErrorFg;
            }
        }
    }

    private void ChkStrictNoFaceOnInput_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SmartLockService.StrictNoFaceOnInput = ChkStrictNoFaceOnInput.IsChecked == true;
        ChkStrictNoFaceOnInput.IsChecked = SmartLockService.StrictNoFaceOnInput;
    }

    private void ChkPrivacyCurtain_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SmartLockService.PrivacyCurtainEnabled = ChkPrivacyCurtain.IsChecked == true;
        ChkPrivacyCurtain.IsChecked = SmartLockService.PrivacyCurtainEnabled;
        RefreshGuardTimelineUI();
    }

    private void ChkIntruderCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SmartLockService.IntruderCaptureEnabled = ChkIntruderCapture.IsChecked == true;
        ChkIntruderCapture.IsChecked = SmartLockService.IntruderCaptureEnabled;
    }

    private void CmbCameras_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isRefreshingCameras) return;
        if (CmbCameras.SelectedItem is CameraDeviceItem item)
        {
            SmartLockService.CameraDeviceId = item.DeviceId;
            if (!string.Equals(SmartLockService.CameraDeviceId, item.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                SyncControlsFromService();
                TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间切换摄像头设备。";
                TxtTestResult.Foreground = TextErrorFg;
            }
        }
    }

    private async void BtnRefreshCameras_Click(object sender, RoutedEventArgs e)
    {
        await LoadCameraDevicesAsync();
    }

    private void BtnIdlePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (sender is WpfButton btn && int.TryParse(btn.Tag?.ToString(), out int seconds))
        {
            SmartLockService.IdleThresholdSeconds = seconds;
            bool applied = SmartLockService.IdleThresholdSeconds == seconds;
            _isCustomEditMode = false;
            SyncControlsFromService(forceSyncTextBoxes: true);
            TrayIconService.UpdateMenuStates();
            if (!applied)
            {
                TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改默认空闲巡检时长。";
                TxtTestResult.Foreground = TextErrorFg;
            }
            else
            {
                ShowTimingSavedFeedback($"已保存默认空闲巡检 {seconds}s");
            }
        }
    }

    private void BtnApplyCustomIdle_Click(object sender, RoutedEventArgs e)
    {
        ApplyCustomIdleSeconds();
    }

    private void TxtCustomIdleSeconds_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyCustomIdleSeconds();
            e.Handled = true;
        }
    }

    private void ApplyCustomIdleSeconds()
    {
        if (_isInitializing) return;
        if (int.TryParse(TxtCustomIdleSeconds.Text.Trim(), out int seconds) &&
            seconds >= SmartLockTimingConfig.MinIdleThresholdSeconds &&
            seconds <= SmartLockTimingConfig.MaxIdleThresholdSeconds)
        {
            SmartLockService.IdleThresholdSeconds = seconds;
            bool applied = SmartLockService.IdleThresholdSeconds == seconds;
            _isCustomEditMode = false;
            SyncControlsFromService(forceSyncTextBoxes: true);
            TrayIconService.UpdateMenuStates();
            if (!applied)
            {
                TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改默认空闲巡检时长。";
                TxtTestResult.Foreground = TextErrorFg;
            }
            else
            {
                ShowTimingSavedFeedback($"已保存默认空闲巡检 {seconds}s");
            }
        }
        else
        {
            ModernMessageBox.ShowWarning(
                $"请输入 {SmartLockTimingConfig.MinIdleThresholdSeconds} ~ {SmartLockTimingConfig.MaxIdleThresholdSeconds} 之间的有效空闲秒数（例如 60 表示 1 分钟）。",
                "参数提示",
                this);
            TxtCustomIdleSeconds.Text = SmartLockService.IdleThresholdSeconds.ToString();
        }
    }

    private void CmbRecheckInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (CmbRecheckInterval.SelectedItem is ComboBoxItem cbi)
        {
            string? tag = cbi.Tag?.ToString();
            if (string.Equals(tag, "custom", StringComparison.OrdinalIgnoreCase))
            {
                TxtCustomRecheckSeconds.Focus();
                TxtCustomRecheckSeconds.SelectAll();
                return;
            }
            if (int.TryParse(tag, out int seconds))
            {
                int prev = SmartLockService.RecheckIntervalSeconds;
                SmartLockService.RecheckIntervalSeconds = seconds;
                bool applied = SmartLockService.RecheckIntervalSeconds == seconds;
                _isCustomEditMode = false;
                SyncControlsFromService();
                TrayIconService.UpdateMenuStates();
                if (!applied)
                {
                    TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改默认复检间隔。";
                    TxtTestResult.Foreground = TextErrorFg;
                }
                else if (prev != seconds)
                {
                    ShowTimingSavedFeedback($"已保存默认在岗复检 {seconds}s");
                }
            }
        }
    }

    private void BtnApplyCustomRecheck_Click(object sender, RoutedEventArgs e)
    {
        ApplyCustomRecheckSeconds();
    }

    private void TxtCustomRecheckSeconds_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyCustomRecheckSeconds();
            e.Handled = true;
        }
    }

    private void ApplyCustomRecheckSeconds()
    {
        if (_isInitializing) return;
        if (int.TryParse(TxtCustomRecheckSeconds.Text.Trim(), out int seconds) &&
            seconds >= SmartLockTimingConfig.MinRecheckIntervalSeconds &&
            seconds <= SmartLockTimingConfig.MaxRecheckIntervalSeconds)
        {
            SmartLockService.RecheckIntervalSeconds = seconds;
            bool applied = SmartLockService.RecheckIntervalSeconds == seconds;
            _isCustomEditMode = false;
            SyncControlsFromService(forceSyncTextBoxes: true);
            TrayIconService.UpdateMenuStates();
            if (!applied)
            {
                TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改默认复检间隔。";
                TxtTestResult.Foreground = TextErrorFg;
            }
            else
            {
                ShowTimingSavedFeedback($"已保存默认在岗复检 {seconds}s");
            }
        }
        else
        {
            ModernMessageBox.ShowWarning(
                $"请输入 {SmartLockTimingConfig.MinRecheckIntervalSeconds} ~ {SmartLockTimingConfig.MaxRecheckIntervalSeconds} 之间的有效默认在岗复检秒数（例如 60 秒）。",
                "参数提示",
                this);
            TxtCustomRecheckSeconds.Text = SmartLockService.RecheckIntervalSeconds.ToString();
        }
    }

    private void CmbMaxBackoff_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (CmbMaxBackoff.SelectedItem is ComboBoxItem cbi)
        {
            string? tag = cbi.Tag?.ToString();
            if (string.Equals(tag, "custom", StringComparison.OrdinalIgnoreCase))
            {
                TxtCustomMaxBackoffSeconds.Focus();
                TxtCustomMaxBackoffSeconds.SelectAll();
                return;
            }
            if (int.TryParse(tag, out int seconds))
            {
                int prev = SmartLockService.MaxRecheckBackoffSeconds;
                SmartLockService.MaxRecheckBackoffSeconds = seconds;
                bool applied = SmartLockService.MaxRecheckBackoffSeconds == seconds;
                _isCustomEditMode = false;
                SyncControlsFromService();
                TrayIconService.UpdateMenuStates();
                if (!applied)
                {
                    TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改最大退避上限。";
                    TxtTestResult.Foreground = TextErrorFg;
                }
                else if (prev != seconds)
                {
                    ShowTimingSavedFeedback(seconds == 0 ? "已保存关闭在岗退避 (0s)" : $"已保存最大退避上限 {seconds}s");
                }
            }
        }
    }

    private void BtnApplyCustomMaxBackoff_Click(object sender, RoutedEventArgs e)
    {
        ApplyCustomMaxBackoffSeconds();
    }

    private void TxtCustomMaxBackoffSeconds_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyCustomMaxBackoffSeconds();
            e.Handled = true;
        }
    }

    private void ApplyCustomMaxBackoffSeconds()
    {
        if (_isInitializing) return;
        if (int.TryParse(TxtCustomMaxBackoffSeconds.Text.Trim(), out int seconds) &&
            (seconds == SmartLockTimingConfig.DisabledBackoffCapSeconds ||
             (seconds >= SmartLockTimingConfig.MinEnabledBackoffCapSeconds &&
              seconds <= SmartLockTimingConfig.MaxAllowedBackoffCapSeconds)))
        {
            SmartLockService.MaxRecheckBackoffSeconds = seconds;
            bool applied = SmartLockService.MaxRecheckBackoffSeconds == seconds;
            _isCustomEditMode = false;
            SyncControlsFromService(forceSyncTextBoxes: true);
            TrayIconService.UpdateMenuStates();
            if (!applied)
            {
                TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改最大退避上限。";
                TxtTestResult.Foreground = TextErrorFg;
            }
            else
            {
                ShowTimingSavedFeedback(seconds == 0 ? "已保存关闭在岗退避 (0s)" : $"已保存最大退避上限 {seconds}s");
            }
        }
        else
        {
            ModernMessageBox.ShowWarning(
                $"请输入 0（关闭退避）或 {SmartLockTimingConfig.MinEnabledBackoffCapSeconds} ~ {SmartLockTimingConfig.MaxAllowedBackoffCapSeconds} 之间的有效最大退避秒数（例如 240 表示 4 分钟）。",
                "参数提示",
                this);
            TxtCustomMaxBackoffSeconds.Text = SmartLockService.MaxRecheckBackoffSeconds.ToString();
        }
    }

    private void CmbCountdown_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (CmbCountdown.SelectedItem is ComboBoxItem cbi &&
            int.TryParse(cbi.Tag?.ToString(), out int seconds))
        {
            SmartLockService.CountdownSeconds = seconds;
            if (SmartLockService.CountdownSeconds != seconds)
            {
                SyncControlsFromService();
                TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间修改离席缓冲倒计时。";
                TxtTestResult.Foreground = TextErrorFg;
                return;
            }
            RefreshGuardTimelineUI();
        }
    }

    private async void BtnEnrollSingle_Click(object sender, RoutedEventArgs e)
    {
        await RunOwnerEnrollmentAsync(shotCount: 1);
    }

    private async void BtnEnrollBurst_Click(object sender, RoutedEventArgs e)
    {
        await RunOwnerEnrollmentAsync(shotCount: 3);
    }

    private async Task RunOwnerEnrollmentAsync(int shotCount)
    {
        if (_isBusyCameraAction) return;
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，请先完成原主人身份验证后再操作。";
            TxtTestResult.Foreground = BadgeWarnFg;
            return;
        }

        _isBusyCameraAction = true;
        _currentlyPreviewedIntruderId = null;
        TxtPreviewHeader.Text = "📸 摄像头检测与主人特征录入预览";
        TxtTestResult.ToolTip = null;
        SmartLockService.BeginInteractiveCameraOperation();
        RefreshOwnerProfileStatusUI();

        string originalSingleText = BtnEnrollSingle.Content?.ToString() ?? "➕ 录入 1 张";
        string originalBurstText = BtnEnrollBurst.Content?.ToString() ?? "⚡ 连拍 3 张录入";

        try
        {
            string[] poseHints = ["正对镜头", "略微偏左", "略微偏右"];
            int succeeded = 0;
            double maxDuplicateSim = -1.0;

            for (int i = 0; i < shotCount; i++)
            {
                if (_isClosed || _windowCts.IsCancellationRequested) return;

                string pose = shotCount > 1 && i < poseHints.Length ? poseHints[i] : "单张采样";
                if (shotCount == 1)
                {
                    BtnEnrollSingle.Content = "⏳ 采集中...";
                }
                else
                {
                    BtnEnrollBurst.Content = $"⏳ 采集 {i + 1}/{shotCount}...";
                }

                TxtTestResult.Text = shotCount > 1
                    ? $"正在采集第 {i + 1}/{shotCount} 张主人样本（建议：{pose}），请保持面向摄像头..."
                    : "正在唤醒摄像头采集主人正脸特征（仅保存加密向量，不存照片）...";
                TxtTestResult.Foreground = TextInfoFg;

                string sampleLabel = $"{pose} ({DateTime.Now:HH:mm:ss})";
                var result = await CameraFaceDetectionService.CaptureAndEnrollOwnerAsync(
                    preferredDeviceId: SmartLockService.CameraDeviceId,
                    sampleLabel: sampleLabel,
                    includePreviewImage: true,
                    cancellationToken: _windowCts.Token);

                if (_isClosed || result.IsCanceled) return;

                if (result.AnnotatedPreview != null)
                {
                    ImgTestPreview.Source = result.AnnotatedPreview;
                    ImgTestPreview.Visibility = Visibility.Visible;
                    PreviewPlaceholder.Visibility = Visibility.Collapsed;
                    BtnClearPreview.Content = "清除画面";
                    BtnClearPreview.Visibility = Visibility.Visible;
                }

                if (result.IsSuccess)
                {
                    succeeded++;
                    if (result.SimilarityWithExisting > maxDuplicateSim)
                    {
                        maxDuplicateSim = result.SimilarityWithExisting;
                    }

                    TxtTestResult.Text = $"✅ {result.Message}";
                    TxtTestResult.Foreground = BadgeOkFg;
                    SmartLockService.AddHistoryLog(
                        "主人录入",
                        "#DCFCE7",
                        "#15803D",
                        $"成功录入主人样本「{sampleLabel}」，当前共 {result.TotalSamples} 个样本 ({result.DeviceName}，耗时 {result.ElapsedMilliseconds}ms)");
                }
                else
                {
                    TxtTestResult.Text = $"⚠️ 录入未成功：{result.Message}";
                    TxtTestResult.Foreground = BadgeWarnFg;
                    SmartLockService.AddHistoryLog(
                        "录入失败",
                        "#FEF3C7",
                        "#B45309",
                        $"主人样本录入失败：{result.Message}");
                    break;
                }

                SmartLockService.NotifyOwnerProfileChanged();
                RefreshOwnerProfileStatusUI();

                if (i + 1 < shotCount)
                {
                    TxtTestResult.Text = $"✅ 第 {i + 1}/{shotCount} 张录入成功！请微微调整角度（下一张：{poseHints[Math.Min(i + 1, poseHints.Length - 1)]}）...";
                    await Task.Delay(750, _windowCts.Token);
                }
            }

            if (succeeded > 0 && !SmartLockService.OwnerVerifyEnabled)
            {
                // 首次成功录入主人样本后，自动开启认主模式开关，省去用户再手动勾选一步
                SmartLockService.OwnerVerifyEnabled = true;
                ChkOwnerVerify.IsChecked = true;
            }

            if (succeeded > 0)
            {
                if (maxDuplicateSim > DuplicatePoseSimilarityWarningThreshold)
                {
                    TxtTestResult.Text = $"✅ 已新增 {succeeded} 个样本 (共 {FaceOwnerRecognitionService.EnrolledSampleCount} 个) · 💡 与已有角度非常接近 ({maxDuplicateSim:F2})，建议下次略微偏头或暗光下录入";
                    TxtTestResult.Foreground = BadgeWarnFg;
                }
                else
                {
                    TxtTestResult.Text = $"✅ 录入完成！本次新增 {succeeded} 个样本，当前共 {FaceOwnerRecognitionService.EnrolledSampleCount} 个主人特征样本。可点击【📸 立即测试识别】检验得分。";
                    TxtTestResult.Foreground = BadgeOkFg;
                }
            }

            SmartLockService.NotifyOwnerProfileChanged();
            TrayIconService.UpdateMenuStates();
            RefreshLiveStatusAndLogs();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                TxtTestResult.Text = $"❌ 录入异常：{ex.Message}";
                TxtTestResult.Foreground = TextErrorFg;
            }
        }
        finally
        {
            SmartLockService.EndInteractiveCameraOperation();
            _isBusyCameraAction = false;
            if (!_isClosed)
            {
                BtnEnrollSingle.Content = originalSingleText;
                BtnEnrollBurst.Content = originalBurstText;
                RefreshOwnerProfileStatusUI();
                RefreshGuardTimelineUI();
            }
        }
    }

    private void BtnClearOwnerSamples_Click(object sender, RoutedEventArgs e)
    {
        if (FaceOwnerRecognitionService.EnrolledSampleCount == 0) return;
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止直接清空主人人脸样本");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间清空主人样本。";
            TxtTestResult.Foreground = TextErrorFg;
            return;
        }

        bool confirm = ModernMessageBox.ConfirmDelete(
            $"确定清空全部 {FaceOwnerRecognitionService.EnrolledSampleCount} 个已录入的主人人脸特征样本吗？\n清空后将自动退回基础人脸检测模式，直到您重新录入。",
            "清空主人样本",
            "确认清空",
            this);
        if (!confirm) return;
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "确认弹窗期间进入认主核验/倒计时/警戒待验，已阻止清空主人样本");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 确认期间已进入认主核验/警戒待验，已阻止清空主人样本。";
            TxtTestResult.Foreground = TextErrorFg;
            return;
        }

        FaceOwnerRecognitionService.ClearOwnerProfile();
        SmartLockService.AddHistoryLog("清空样本", "#F1F5F9", "#64748B", "用户已清空本地全部主人人脸特征样本");
        SmartLockService.NotifyOwnerProfileChanged();
        TrayIconService.UpdateMenuStates();
        RefreshLiveStatusAndLogs();
        TxtTestResult.Text = "已清空本地主人人脸特征样本，请重新录入后再使用认主模式。";
        TxtTestResult.Foreground = BadgeGrayFg;
    }

    private async void BtnTestCamera_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusyCameraAction) return;
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，请先完成原主人身份验证。";
            TxtTestResult.Foreground = BadgeWarnFg;
            return;
        }

        _isBusyCameraAction = true;
        _currentlyPreviewedIntruderId = null;
        TxtPreviewHeader.Text = "📸 摄像头检测与主人特征录入预览";
        TxtTestResult.ToolTip = null;
        SmartLockService.BeginInteractiveCameraOperation();
        RefreshOwnerProfileStatusUI();

        bool testOwnerMode = FaceOwnerRecognitionService.IsModelAvailable &&
                             (SmartLockService.OwnerVerifyEnabled || FaceOwnerRecognitionService.EnrolledSampleCount > 0);

        BtnTestCamera.Content = testOwnerMode ? "⏳ 正在认主测试..." : "⏳ 正在唤醒检测...";
        TxtTestResult.Text = testOwnerMode
            ? "正在唤醒摄像头执行本地 ONNX YuNet + MobileFaceNet 主人 1:1 核验..."
            : "正在唤醒摄像头并执行本地人脸框检测，请稍候...";
        TxtTestResult.Foreground = TextInfoFg;

        try
        {
            var result = await CameraFaceDetectionService.DetectPresenceAsync(
                preferredDeviceId: SmartLockService.CameraDeviceId,
                includePreviewImage: true,
                cancellationToken: _windowCts.Token,
                verifyOwner: testOwnerMode,
                ownerSimilarityThreshold: SmartLockService.OwnerSimilarityThreshold);

            if (_isClosed || result.IsCanceled) return;

            SmartLockService.NotifyManualCameraCheckResult(result);

            if (result.AnnotatedPreview != null)
            {
                ImgTestPreview.Source = result.AnnotatedPreview;
                ImgTestPreview.Visibility = Visibility.Visible;
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
                BtnClearPreview.Content = "清除画面";
                BtnClearPreview.Visibility = Visibility.Visible;
            }

            if (!result.IsSuccess)
            {
                TxtTestResult.Text = result.IsCameraObstructed
                    ? $"⚠️ 镜头疑似遮挡：{result.Message}"
                    : $"❌ 检测失败：{result.Message}";
                TxtTestResult.Foreground = result.IsCameraObstructed ? BadgeWarnFg : TextErrorFg;
                SmartLockService.AddHistoryLog(
                    result.IsCameraObstructed ? "镜头遮挡" : "手动测试",
                    result.IsCameraObstructed ? "#FEF3C7" : "#FEE2E2",
                    result.IsCameraObstructed ? "#B45309" : "#B91C1C",
                    $"手动测试：{result.Message}");
            }
            else if (result.UsedOwnerVerification && FaceOwnerRecognitionService.EnrolledSampleCount > 0)
            {
                string farTip = result.IgnoredFarFaceCount > 0 ? $" [忽略 {result.IgnoredFarFaceCount} 张远景]" : string.Empty;
                if (result.IsOwnerMatched)
                {
                    TxtTestResult.Text = $"✅ 识别为原主人 (相似度 {result.BestOwnerSimilarity:F2} ≥ {SmartLockService.OwnerSimilarityThreshold:F2}) · 推理 {result.InferenceMilliseconds}ms · 总耗时 {result.ElapsedMilliseconds}ms{farTip}";
                    TxtTestResult.Foreground = BadgeOkFg;
                    SmartLockService.AddHistoryLog(
                        "认主测试",
                        "#DCFCE7",
                        "#15803D",
                        $"手动认主测试通过：确认为原主人 (相似度 {result.BestOwnerSimilarity:F2} ≥ {SmartLockService.OwnerSimilarityThreshold:F2}，推理 {result.InferenceMilliseconds}ms，总耗时 {result.ElapsedMilliseconds}ms)");
                }
                else if (result.IsStrangerDetected)
                {
                    TxtTestResult.Text = $"🚨 检测到非主人人脸 (最高相似度 {result.BestOwnerSimilarity:F2} < {SmartLockService.OwnerSimilarityThreshold:F2}) · 实际守护中将立即瞬锁！· 耗时 {result.ElapsedMilliseconds}ms";
                    TxtTestResult.Foreground = TextErrorFg;
                    SmartLockService.AddHistoryLog(
                        "认主测试",
                        "#FEE2E2",
                        "#B91C1C",
                        $"手动认主测试：检测到非主人人脸 (最高相似度 {result.BestOwnerSimilarity:F2} < {SmartLockService.OwnerSimilarityThreshold:F2}，总耗时 {result.ElapsedMilliseconds}ms)");
                }
                else
                {
                    string lightTip = result.IsLowLight ? $" [暗光 {result.AverageLuminance}/255]" : string.Empty;
                    TxtTestResult.Text = $"⚠️ 未检测到近距人脸{farTip}{lightTip} (判定: 离席) · 耗时 {result.ElapsedMilliseconds}ms";
                    TxtTestResult.Foreground = BadgeWarnFg;
                    SmartLockService.AddHistoryLog(
                        "认主测试",
                        "#FEF3C7",
                        "#B45309",
                        $"手动认主测试：屏幕前未检测到人脸{farTip}{lightTip} (总耗时 {result.ElapsedMilliseconds}ms)");
                }
            }
            else
            {
                string farTip = result.IgnoredFarFaceCount > 0
                    ? $" [已忽略 {result.IgnoredFarFaceCount} 张远景人脸]"
                    : string.Empty;

                if (result.HasFace)
                {
                    TxtTestResult.Text = $"✅ 检测到 {result.FaceCount} 张在岗人脸{farTip} (基础模式判定: 保持不锁屏) · {result.DeviceName} ({result.ImageWidth}x{result.ImageHeight}) · 耗时 {result.ElapsedMilliseconds}ms";
                    TxtTestResult.Foreground = BadgeOkFg;
                    SmartLockService.AddHistoryLog(
                        "手动测试",
                        "#DCFCE7",
                        "#15803D",
                        $"手动测试成功：检测到 {result.FaceCount} 张在岗人脸{farTip} ({result.DeviceName}，耗时 {result.ElapsedMilliseconds}ms)");
                }
                else
                {
                    string lightTip = result.IsLowLight ? $" [当前光线偏暗 {result.AverageLuminance}/255]" : string.Empty;
                    TxtTestResult.Text = $"⚠️ 未检测到在岗人脸{farTip}{lightTip} (判定: 离席将锁屏) · {result.DeviceName} ({result.ImageWidth}x{result.ImageHeight}) · 耗时 {result.ElapsedMilliseconds}ms";
                    TxtTestResult.Foreground = BadgeWarnFg;
                    SmartLockService.AddHistoryLog(
                        "手动测试",
                        "#FEF3C7",
                        "#B45309",
                        $"手动测试完成：屏幕前未检测到人脸{farTip}{lightTip} ({result.DeviceName}，耗时 {result.ElapsedMilliseconds}ms)");
                }
            }

            RefreshLiveStatusAndLogs();
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                TxtTestResult.Text = $"❌ 测试异常：{ex.Message}";
                TxtTestResult.Foreground = TextErrorFg;
            }
        }
        finally
        {
            SmartLockService.EndInteractiveCameraOperation();
            _isBusyCameraAction = false;
            if (!_isClosed)
            {
                BtnTestCamera.Content = "📸 立即测试识别";
                RefreshOwnerProfileStatusUI();
            }
        }
    }

    private void BtnTabLogs_Click(object sender, RoutedEventArgs e)
    {
        ActivateRightTab(intruderTab: false, autoPreviewLatest: false);
    }

    private void BtnTabIntruder_Click(object sender, RoutedEventArgs e)
    {
        ActivateRightTab(intruderTab: true, autoPreviewLatest: _currentlyPreviewedIntruderId == null);
    }

    private void IntruderListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingIntruderSelection) return;
        if (IntruderListBox.SelectedItem is not IntruderRowViewModel row) return;

        string? fullPath = IntruderEvidenceService.GetImageFullPath(row.Record);
        var bitmap = IntruderEvidenceService.LoadBitmapForPreview(fullPath);

        _currentlyPreviewedIntruderId = row.Id;
        TxtPreviewHeader.Text = row.Record.IsPoseUnconfirmed
            ? "📸 姿态未确认抓拍留证回看"
            : "🚨 陌生人入侵抓拍证据回看";

        if (bitmap != null)
        {
            ImgTestPreview.Source = bitmap;
            ImgTestPreview.Visibility = Visibility.Visible;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
            BtnClearPreview.Content = "返回预览";
            BtnClearPreview.Visibility = Visibility.Visible;
            string prefixIcon = row.Record.IsPoseUnconfirmed ? "📸" : "🚨";
            TxtTestResult.Text = $"{prefixIcon} {row.Record.FullTimeText} · {row.Record.TriggerScene} · {row.Record.ScoreSummary}";
            TxtTestResult.Foreground = row.Record.IsPoseUnconfirmed ? BadgeWarnFg : TextErrorFg;
            TxtTestResult.ToolTip = null;
        }
        else
        {
            ResetPreviewToDefault($"⚠️ 未找到图片文件 ({row.Record.FileName})，可能已被手动移除。");
        }

        if (!row.Record.IsRead)
        {
            IntruderEvidenceService.MarkAsRead(row.Id);
            TrayIconService.UpdateMenuStates();
        }
    }

    private void BtnDeleteIntruderItem_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止删除入侵抓拍留证");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间删除留证。";
            TxtTestResult.Foreground = TextErrorFg;
            return;
        }

        if (sender is not WpfButton btn || btn.Tag is not string id || string.IsNullOrWhiteSpace(id)) return;

        IntruderEvidenceService.DeleteRecord(id);
        TrayIconService.UpdateMenuStates();
        RefreshIntruderListAndBadge(forceReload: true);
    }

    private void BtnClearIntruders_Click(object sender, RoutedEventArgs e)
    {
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止清空全部入侵抓拍留证");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间清空留证。";
            TxtTestResult.Foreground = TextErrorFg;
            return;
        }

        var records = IntruderEvidenceService.GetRecords();
        if (records.Count == 0) return;

        bool confirm = ModernMessageBox.ConfirmDelete(
            $"确定清空全部 {records.Count} 条陌生人入侵抓拍留证及本地图片文件吗？清空后无法恢复。",
            "清空入侵留证",
            "确认清空",
            this);
        if (!confirm) return;
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "确认弹窗期间进入认主核验/倒计时/警戒待验，已阻止清空入侵留证");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 确认期间已进入认主核验/警戒待验，已阻止清空留证。";
            TxtTestResult.Foreground = TextErrorFg;
            return;
        }

        IntruderEvidenceService.ClearAll();
        TrayIconService.UpdateMenuStates();
        RefreshIntruderListAndBadge(forceReload: true);
        ResetPreviewToDefault("已清空全部入侵抓拍留证。");
    }

    private void BtnOpenIntruderDir_Click(object sender, RoutedEventArgs e)
    {
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止打开入侵抓拍留证目录");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间打开留证目录。";
            TxtTestResult.Foreground = TextErrorFg;
            return;
        }
        string dir = IntruderEvidenceService.StorageDirectoryPath;
        if (!Directory.Exists(dir))
        {
            ModernMessageBox.ShowInfo(
                "当前尚未产生任何入侵抓拍记录，因此还未在磁盘创建 intruder_captures 文件夹。",
                "尚无留证目录",
                this);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ModernMessageBox.ShowWarning($"无法打开目录：{ex.Message}", "提示", this);
        }
    }

    private async void BtnTakePhoto_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusyCameraAction) return;
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，请先完成原主人身份验证后再拍照。";
            TxtTestResult.Foreground = BadgeWarnFg;
            TxtTestResult.ToolTip = null;
            return;
        }

        _isBusyCameraAction = true;
        _currentlyPreviewedIntruderId = null;
        _isUpdatingIntruderSelection = true;
        try
        {
            IntruderListBox.SelectedItem = null;
        }
        finally
        {
            _isUpdatingIntruderSelection = false;
        }

        TxtPreviewHeader.Text = "📸 摄像头检测与主人特征录入预览";
        SmartLockService.BeginInteractiveCameraOperation();
        RefreshOwnerProfileStatusUI();

        BtnTakePhoto.Content = "⏳ 正在拍照...";
        TxtTestResult.Text = "正在唤醒摄像头拍摄无框原图，请保持画面稳定...";
        TxtTestResult.Foreground = TextInfoFg;
        TxtTestResult.ToolTip = null;

        try
        {
            var result = await CameraFaceDetectionService.CapturePhotoAsync(
                preferredDeviceId: SmartLockService.CameraDeviceId,
                outputDirectory: CameraFaceDetectionService.DefaultPhotoDirectory,
                includePreviewImage: true,
                cancellationToken: _windowCts.Token);

            if (_isClosed || result.IsCanceled) return;

            if (result.PreviewImage != null)
            {
                ImgTestPreview.Source = result.PreviewImage;
                ImgTestPreview.Visibility = Visibility.Visible;
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
                BtnClearPreview.Content = "清除画面";
                BtnClearPreview.Visibility = Visibility.Visible;
            }

            if (result.IsSuccess)
            {
                _lastCapturedPhotoPath = result.FilePath;
                string obstructedNote = result.IsCameraObstructed ? " [画面极暗/镜头可能被遮挡]" : string.Empty;
                TxtTestResult.Text = $"✅ 拍照已保存：{result.FileName} ({result.ImageWidth}x{result.ImageHeight} · {result.DeviceName} · 耗时 {result.ElapsedMilliseconds}ms){obstructedNote}";
                TxtTestResult.Foreground = result.IsCameraObstructed ? BadgeWarnFg : BadgeOkFg;
                TxtTestResult.ToolTip = $"保存路径：{result.FilePath}";

                SmartLockService.AddHistoryLog(
                    "手动拍照",
                    "#DCFCE7",
                    "#15803D",
                    $"手动拍照已保存无框原图：{result.FileName} ({result.ImageWidth}x{result.ImageHeight}，{result.DeviceName}，耗时 {result.ElapsedMilliseconds}ms){obstructedNote}");
            }
            else
            {
                TxtTestResult.Text = $"❌ 拍照失败：{result.Message}";
                TxtTestResult.Foreground = TextErrorFg;
                TxtTestResult.ToolTip = null;

                SmartLockService.AddHistoryLog(
                    "拍照失败",
                    "#FEE2E2",
                    "#B91C1C",
                    $"手动拍照失败：{result.Message}");
            }

            RefreshLiveStatusAndLogs();
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                TxtTestResult.Text = $"❌ 拍照异常：{ex.Message}";
                TxtTestResult.Foreground = TextErrorFg;
                TxtTestResult.ToolTip = null;
            }
        }
        finally
        {
            SmartLockService.EndInteractiveCameraOperation();
            _isBusyCameraAction = false;
            if (!_isClosed)
            {
                BtnTakePhoto.Content = "📷 拍照";
                RefreshOwnerProfileStatusUI();
            }
        }
    }

    private void BtnOpenPhotoDir_Click(object sender, RoutedEventArgs e)
    {
        if (SmartLockService.IsOwnerVerificationPending)
        {
            SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止打开拍照目录");
            SmartLockService.TriggerImmediateVerificationIfAlertArmed();
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间打开拍照目录。";
            TxtTestResult.Foreground = TextErrorFg;
            TxtTestResult.ToolTip = null;
            return;
        }

        string dir = CameraFaceDetectionService.DefaultPhotoDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            string explorerArgs = !string.IsNullOrWhiteSpace(_lastCapturedPhotoPath) && File.Exists(_lastCapturedPhotoPath)
                ? $"/select,\"{_lastCapturedPhotoPath}\""
                : $"\"{dir}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", explorerArgs)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ModernMessageBox.ShowWarning($"无法打开拍照目录：{ex.Message}", "提示", this);
        }
    }

    private void ResetPreviewToDefault(string statusMessage)
    {
        _currentlyPreviewedIntruderId = null;
        TxtPreviewHeader.Text = "📸 摄像头检测与主人特征录入预览";
        ImgTestPreview.Source = null;
        ImgTestPreview.Visibility = Visibility.Collapsed;
        PreviewPlaceholder.Visibility = Visibility.Visible;
        BtnClearPreview.Visibility = Visibility.Collapsed;
        TxtTestResult.Text = statusMessage;
        TxtTestResult.Foreground = BadgeGrayFg;
        TxtTestResult.ToolTip = null;
    }

    private void BtnClearPreview_Click(object sender, RoutedEventArgs e)
    {
        IntruderListBox.SelectedItem = null;
        ResetPreviewToDefault("预览画面已清除（开启入侵留证前后台自动守护绝不保存任何照片）");
    }

    private void BtnTestLock_Click(object sender, RoutedEventArgs e)
    {
        SmartLockService.LockWorkStationNow("用户在智能锁屏界面手动点击【立即测试锁屏】");
    }

    private void BtnClearLogs_Click(object sender, RoutedEventArgs e)
    {
        if (!SmartLockService.ClearHistoryLogs())
        {
            TxtTestResult.Text = "🛡️ 正在执行认主核验/警戒待验，禁止在此期间清空巡检记录。";
            TxtTestResult.Foreground = TextErrorFg;
        }
    }
}
