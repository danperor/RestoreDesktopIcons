namespace RestoreDesktopIcons.Services;

/// <summary>
/// 资源管理器异常弹窗（PopupWindowSiteBridge）纯逻辑状态机追踪器：
/// - 零 Win32 API 依赖，全部时间通过单调毫秒时间戳注入，确保确定性可测；
/// - 实现 4 项严格防误触判定条件（尺寸与命中过滤、连续可见时长、区域内连点与间隔、点后滞留宽限与冷却）；
/// - 独立维护冷却期字典，确保弹窗隐藏超过宽限期被移出活跃表后，60 秒冷却期依然生效。
/// </summary>
public sealed class ExplorerPopupGuardTracker
{
    public const int MinPopupWidth = 150;
    public const int MinPopupHeight = 100;
    public const long MinContinuousVisibleMs = 1500;
    public const long MissingResetMs = 1000;
    public const int MinClicksInRect = 2;
    public const long MaxAdjacentClickIntervalMs = 6000;
    public const long PostLastClickHoldMs = 800;
    public const long CooldownMs = 60000;

    public readonly record struct PopupSnapshot(
        nint Hwnd,
        int Left,
        int Top,
        int Right,
        int Bottom,
        bool CenterHitSelf,
        nint OwnerHwnd,
        string OwnerTitle)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public int CenterX => Left + Width / 2;
        public int CenterY => Top + Height / 2;
    }

    public readonly record struct TriggerDecision(
        PopupSnapshot Popup,
        double VisibleSeconds,
        int ClickCount);

    private sealed class TrackedPopupState
    {
        public long FirstSeenMs { get; set; }
        public long LastSeenMs { get; set; }
        public bool IsCurrentlyVisible { get; set; }
        public int ClickCount { get; set; }
        public long? LastClickMs { get; set; }
        public PopupSnapshot LatestSnapshot { get; set; }
    }

    private readonly Dictionary<nint, TrackedPopupState> _activeStates = new();
    private readonly Dictionary<nint, long> _cooldownUntilByHwnd = new();

    internal int ActiveStateCount => _activeStates.Count;

    internal int GetClickCount(nint hwnd) =>
        _activeStates.TryGetValue(hwnd, out var state) ? state.ClickCount : 0;

    /// <summary>
    /// 记录一次鼠标左键物理按下边沿事件。
    /// 仅对当前处于可见态且未处于冷却期的追踪弹窗计次，避开消失宽限期误记。
    /// </summary>
    public void RecordLeftClick(int cursorX, int cursorY, long nowMs)
    {
        foreach (var (hwnd, state) in _activeStates)
        {
            if (!state.IsCurrentlyVisible)
                continue;

            if (_cooldownUntilByHwnd.TryGetValue(hwnd, out long cooldownUntil) && nowMs < cooldownUntil)
                continue;

            var rect = state.LatestSnapshot;
            bool isInRect = cursorX >= rect.Left && cursorX < rect.Right &&
                            cursorY >= rect.Top && cursorY < rect.Bottom;
            if (!isInRect)
                continue;

            if (!state.LastClickMs.HasValue || (nowMs - state.LastClickMs.Value) > MaxAdjacentClickIntervalMs)
            {
                state.ClickCount = 1;
            }
            else
            {
                state.ClickCount++;
            }

            state.LastClickMs = nowMs;
        }
    }

    /// <summary>
    /// 使用本轮枚举到的可见弹窗快照更新活跃状态，并返回满足全部触发条件的自动恢复决策列表。
    /// </summary>
    public List<TriggerDecision> UpdateAndEvaluate(IReadOnlyList<PopupSnapshot> currentVisiblePopups, long nowMs)
    {
        // 1. 清理已过期的独立冷却期条目
        if (_cooldownUntilByHwnd.Count > 0)
        {
            List<nint>? expiredCooldowns = null;
            foreach (var (hwnd, untilMs) in _cooldownUntilByHwnd)
            {
                if (nowMs >= untilMs)
                {
                    expiredCooldowns ??= [];
                    expiredCooldowns.Add(hwnd);
                }
            }

            if (expiredCooldowns != null)
            {
                foreach (var hwnd in expiredCooldowns)
                {
                    _cooldownUntilByHwnd.Remove(hwnd);
                }
            }
        }

        // 2. 过滤出满足尺寸门槛与中心命中自身的合格弹窗（按句柄去重）
        var qualifiedByHwnd = new Dictionary<nint, PopupSnapshot>();
        if (currentVisiblePopups != null)
        {
            for (int i = 0; i < currentVisiblePopups.Count; i++)
            {
                var p = currentVisiblePopups[i];
                if (p.Hwnd == 0)
                    continue;
                if (p.Width < MinPopupWidth || p.Height < MinPopupHeight)
                    continue;
                if (!p.CenterHitSelf)
                    continue;

                qualifiedByHwnd[p.Hwnd] = p;
            }
        }

        // 3. 更新本轮可见的合格弹窗状态
        foreach (var (hwnd, popup) in qualifiedByHwnd)
        {
            if (_activeStates.TryGetValue(hwnd, out var state))
            {
                if (!state.IsCurrentlyVisible && (nowMs - state.LastSeenMs) > MissingResetMs)
                {
                    // 此前已消失超过宽限期，本轮重新出现视为全新生命周期
                    state.FirstSeenMs = nowMs;
                    state.LastSeenMs = nowMs;
                    state.IsCurrentlyVisible = true;
                    state.ClickCount = 0;
                    state.LastClickMs = null;
                    state.LatestSnapshot = popup;
                }
                else
                {
                    state.IsCurrentlyVisible = true;
                    state.LastSeenMs = nowMs;
                    state.LatestSnapshot = popup;
                }
            }
            else
            {
                _activeStates[hwnd] = new TrackedPopupState
                {
                    FirstSeenMs = nowMs,
                    LastSeenMs = nowMs,
                    IsCurrentlyVisible = true,
                    ClickCount = 0,
                    LastClickMs = null,
                    LatestSnapshot = popup
                };
            }
        }

        // 4. 标记本轮未出现的已有句柄为不可见，并在超过消失宽限期后移除
        List<nint>? toRemove = null;
        foreach (var (hwnd, state) in _activeStates)
        {
            if (qualifiedByHwnd.ContainsKey(hwnd))
                continue;

            state.IsCurrentlyVisible = false;
            if ((nowMs - state.LastSeenMs) > MissingResetMs)
            {
                toRemove ??= [];
                toRemove.Add(hwnd);
            }
        }

        if (toRemove != null)
        {
            foreach (var hwnd in toRemove)
            {
                _activeStates.Remove(hwnd);
            }
        }

        // 5. 仅对本轮可见且处于活跃可见态的合格弹窗评估触发条件
        var decisions = new List<TriggerDecision>();
        foreach (var hwnd in qualifiedByHwnd.Keys)
        {
            if (!_activeStates.TryGetValue(hwnd, out var state) || !state.IsCurrentlyVisible)
                continue;

            long visibleMs = nowMs - state.FirstSeenMs;
            if (visibleMs < MinContinuousVisibleMs)
                continue;

            if (state.ClickCount < MinClicksInRect)
                continue;

            if (!state.LastClickMs.HasValue || (nowMs - state.LastClickMs.Value) < PostLastClickHoldMs)
                continue;

            if (_cooldownUntilByHwnd.TryGetValue(hwnd, out long cooldownUntil) && nowMs < cooldownUntil)
                continue;

            double visibleSeconds = visibleMs / 1000.0;
            int clickCount = state.ClickCount;
            decisions.Add(new TriggerDecision(state.LatestSnapshot, visibleSeconds, clickCount));

            state.ClickCount = 0;
            state.LastClickMs = null;
            _cooldownUntilByHwnd[hwnd] = nowMs + CooldownMs;
        }

        return decisions;
    }

    /// <summary>
    /// 清空全部活跃追踪与冷却期状态（在关闭监控或手动全量清理后调用）。
    /// </summary>
    public void Reset()
    {
        _activeStates.Clear();
        _cooldownUntilByHwnd.Clear();
    }
}
