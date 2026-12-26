using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using RestoreDesktopIcons.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.WindowsAndMessaging;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// Windows 11 资源管理器点击失灵守护服务：
/// - 后台轮询监控 explorer.exe 滞留的 Microsoft.UI.Content.PopupWindowSiteBridge 异常浮层并完全静默隐藏恢复；
/// - 提供手动「一键修复点击失灵」与「延时 3 秒盲区诊断」应急工具；
/// - 负责全虚拟屏 PNG 取证截屏（自动按时间上限清理，默认最多保留 10 张）与历史记录 JSON 持久化；
/// - 绝不安装 WH_MOUSE_LL 全局钩子，绝不结束 explorer.exe 进程，绝不关闭 CabinetWClass 主窗口。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class ExplorerPopupGuardService
{
    private const string TargetPopupClassName = "Microsoft.UI.Content.PopupWindowSiteBridge";
    private const string CabinetClassName = "CabinetWClass";
    private const string ExplorerProcessName = "explorer";
    private const int VkLButton = 0x01;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExNoActivate = 0x08000000L;
    private const int MaxHistoryRecords = 100;
    private const int DefaultEvidenceMaxCount = 10;

    private static readonly string HistoryFilePath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "explorer_popup_history.json");

    public static string EvidenceDirectoryPath { get; } = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "explorer_popup_evidence");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private static readonly object _lifecycleLock = new();
    private static readonly object _trackerLock = new();
    private static readonly object _historyLock = new();
    private static readonly SemaphoreSlim _recoveryGate = new(1, 1);

    private static readonly ExplorerPopupGuardTracker _tracker = new();
    private static readonly List<ExplorerPopupGuardRecord> _historyRecords = [];
    private static bool _historyLoaded;

    private static bool _monitoringEnabled = true;
    private static bool _evidenceCaptureEnabled = true;
    private static int _evidenceMaxCount = DefaultEvidenceMaxCount;
    private static CancellationTokenSource? _cts;
    private static Task? _monitorTask;

    private static int _autoRecoveredCount;
    private static int _manualRecoveredCount;
    private static DateTime? _lastRecoveryTime;

    public static event Action? StatusChanged;
    public static event Action<ExplorerPopupGuardRecord>? RecordAdded;

    internal static int NormalizeEvidenceMaxCount(int value) =>
        value <= 0 ? DefaultEvidenceMaxCount : Math.Clamp(value, 1, 100);

    public static void Initialize(AppSettingsModel settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_historyLock)
        {
            EnsureHistoryLoadedLocked();
        }

        lock (_lifecycleLock)
        {
            _monitoringEnabled = settings.ExplorerPopupGuardEnabled;
            _evidenceCaptureEnabled = settings.ExplorerPopupEvidenceCaptureEnabled;
            _evidenceMaxCount = NormalizeEvidenceMaxCount(settings.ExplorerPopupEvidenceMaxCount);

            if (_monitoringEnabled)
            {
                StartMonitorLoopLocked();
            }
        }

        AppLogger.Info(
            $"[ExplorerPopupGuard] 服务初始化完成 (自动监控={_monitoringEnabled}, 截屏取证={_evidenceCaptureEnabled}, 最大保留={_evidenceMaxCount}张)");
        RaiseStatusChanged();
    }

    public static void ApplySettings(AppSettingsModel settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        CancellationTokenSource? ctsToStop = null;
        Task? taskToStop = null;
        bool shouldResetTracker = false;

        lock (_lifecycleLock)
        {
            _monitoringEnabled = settings.ExplorerPopupGuardEnabled;
            _evidenceCaptureEnabled = settings.ExplorerPopupEvidenceCaptureEnabled;
            _evidenceMaxCount = NormalizeEvidenceMaxCount(settings.ExplorerPopupEvidenceMaxCount);

            if (_monitoringEnabled)
            {
                StartMonitorLoopLocked();
            }
            else
            {
                if (_cts != null || _monitorTask != null)
                {
                    ctsToStop = _cts;
                    taskToStop = _monitorTask;
                    _cts = null;
                    _monitorTask = null;
                }
                shouldResetTracker = true;
            }
        }

        if (ctsToStop != null)
        {
            StopMonitorLoopOutsideLock(ctsToStop, taskToStop);
        }

        if (shouldResetTracker)
        {
            lock (_trackerLock)
            {
                _tracker.Reset();
            }
        }

        AppLogger.Info(
            $"[ExplorerPopupGuard] 配置已更新 (自动监控={_monitoringEnabled}, 截屏取证={_evidenceCaptureEnabled}, 最大保留={_evidenceMaxCount}张)");
        RaiseStatusChanged();
    }

    public static void Shutdown()
    {
        CancellationTokenSource? ctsToStop;
        Task? taskToStop;

        lock (_lifecycleLock)
        {
            ctsToStop = _cts;
            taskToStop = _monitorTask;
            _cts = null;
            _monitorTask = null;
        }

        if (ctsToStop != null)
        {
            StopMonitorLoopOutsideLock(ctsToStop, taskToStop);
            AppLogger.Info("[ExplorerPopupGuard] 后台监控服务已安全停止");
        }

        lock (_trackerLock)
        {
            _tracker.Reset();
        }
    }

    public static ExplorerPopupGuardRuntimeStatus GetRuntimeStatus()
    {
        lock (_lifecycleLock)
        {
            bool running = _cts != null &&
                           !_cts.IsCancellationRequested &&
                           _monitorTask != null &&
                           !_monitorTask.IsCompleted;
            return new ExplorerPopupGuardRuntimeStatus
            {
                IsMonitoringEnabled = _monitoringEnabled,
                IsRunning = running,
                EvidenceCaptureEnabled = _evidenceCaptureEnabled,
                EvidenceMaxCount = _evidenceMaxCount,
                AutoRecoveredCount = _autoRecoveredCount,
                ManualRecoveredCount = _manualRecoveredCount,
                LastRecoveryTime = _lastRecoveryTime
            };
        }
    }

    public static IReadOnlyList<ExplorerPopupGuardRecord> GetHistoryRecords()
    {
        lock (_historyLock)
        {
            EnsureHistoryLoadedLocked();
            return _historyRecords.ToList();
        }
    }

    public static void ClearHistoryRecords()
    {
        lock (_historyLock)
        {
            EnsureHistoryLoadedLocked();
            _historyRecords.Clear();
            SaveHistoryLocked();
        }

        AppLogger.Info("[ExplorerPopupGuard] 用户已清空资源管理器点击守护历史记录");
        RaiseStatusChanged();
    }

    public static string GetEvidenceFileFullPath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return string.Empty;

        string safeName = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(safeName))
            return string.Empty;

        return Path.Combine(EvidenceDirectoryPath, safeName);
    }

    /// <summary>
    /// 应急 Backup 1：手动一键修复点击失灵。
    /// 即使后台自动监控关闭也可正常执行；枚举全部可见、未 Cloak 的 explorer.exe PopupWindowSiteBridge 并直接隐藏。
    /// </summary>
    public static Task<ManualRecoveryResult> RunManualRecoveryAsync()
    {
        return Task.Run(async () =>
        {
            await _recoveryGate.WaitAsync().ConfigureAwait(false);
            try
            {
                bool leftDown = IsLeftMouseButtonDown();
                var popups = EnumerateVisibleExplorerPopups();

                if (popups.Count == 0)
                {
                    AppLogger.Info(
                        $"=== ExplorerPopupGuard MANUAL-RECOVER === 未发现可见的滞留 PopupWindowSiteBridge 弹窗 (VK_LBUTTON_Down={leftDown})");
                    return new ManualRecoveryResult
                    {
                        FoundPopupCount = 0,
                        HiddenPopupCount = 0,
                        Summary = "当前未发现可见的滞留资源管理器弹窗（PopupWindowSiteBridge）。若文件夹仍无法点击，请使用『延时 3 秒盲区诊断』抓取实际拦截点击的窗口。",
                        Records = []
                    };
                }

                string evidenceFileName = IsEvidenceCaptureEnabled()
                    ? TryCaptureEvidenceScreenshot("popup_evidence")
                    : string.Empty;

                int hiddenCount = 0;
                nint lastValidOwner = 0;
                var createdRecords = new List<ExplorerPopupGuardRecord>(popups.Count);

                foreach (var popup in popups)
                {
                    HWND hwnd = new((IntPtr)popup.Hwnd);
                    string rectText = FormatRect(popup.Left, popup.Top, popup.Right, popup.Bottom);
                    string beforeHit = DescribeWindowAtPoint(popup.CenterX, popup.CenterY);

                    PInvoke.ShowWindow(hwnd, SHOW_WINDOW_CMD.SW_HIDE);
                    await Task.Delay(120).ConfigureAwait(false);

                    string afterHit = DescribeWindowAtPoint(popup.CenterX, popup.CenterY);
                    bool hiddenOk = !PInvoke.IsWindow(hwnd) || !PInvoke.IsWindowVisible(hwnd);
                    if (hiddenOk)
                    {
                        hiddenCount++;
                    }

                    if (popup.OwnerHwnd != 0 && PInvoke.IsWindow(new HWND((IntPtr)popup.OwnerHwnd)))
                    {
                        lastValidOwner = popup.OwnerHwnd;
                    }

                    var record = new ExplorerPopupGuardRecord
                    {
                        Timestamp = DateTime.Now,
                        RecordType = ExplorerPopupRecordType.ManualRecovery,
                        Succeeded = hiddenOk,
                        Summary = hiddenOk
                            ? $"手动一键修复：已隐藏滞留弹窗（所属：{popup.OwnerTitle}）"
                            : $"手动一键修复：尝试隐藏弹窗但窗口仍可见（Hwnd={(long)popup.Hwnd}）",
                        ExplorerWindowTitle = popup.OwnerTitle,
                        PopupHwnd = (long)popup.Hwnd,
                        PopupRectText = rectText,
                        VisibleSeconds = 0,
                        ClickCount = 0,
                        BeforeHitSummary = beforeHit,
                        AfterHitSummary = afterHit,
                        EvidenceFileName = evidenceFileName
                    };

                    AppLogger.Info(
                        $"=== ExplorerPopupGuard MANUAL-RECOVER ===\n" +
                        $"  PopupHwnd      : {(long)popup.Hwnd}\n" +
                        $"  PopupRect      : {rectText}\n" +
                        $"  OwnerTitle     : {popup.OwnerTitle}\n" +
                        $"  VK_LBUTTON_Down: {leftDown}\n" +
                        $"  BeforeHideHit  : {beforeHit}\n" +
                        $"  AfterHideHit   : {afterHit}\n" +
                        $"  HiddenSuccess  : {hiddenOk}\n" +
                        $"  EvidenceFile   : {(string.IsNullOrEmpty(evidenceFileName) ? "<None>" : evidenceFileName)}");

                    AddHistoryRecord(record);
                    createdRecords.Add(record);
                }

                lock (_trackerLock)
                {
                    _tracker.Reset();
                }

                if (lastValidOwner != 0)
                {
                    try
                    {
                        PInvoke.SetForegroundWindow(new HWND((IntPtr)lastValidOwner));
                    }
                    catch
                    {
                    }
                }

                lock (_lifecycleLock)
                {
                    if (hiddenCount > 0)
                    {
                        _manualRecoveredCount += hiddenCount;
                        _lastRecoveryTime = DateTime.Now;
                    }
                }

                foreach (var rec in createdRecords)
                {
                    RaiseRecordAdded(rec);
                }
                RaiseStatusChanged();

                string summary;
                if (createdRecords.Count == 1)
                {
                    var only = createdRecords[0];
                    summary = hiddenCount > 0
                        ? $"已成功隐藏 1 个滞留弹窗（所属：{only.DisplayExplorerWindowTitle}）。隐藏前：{only.BeforeHitSummary} → 隐藏后：{only.AfterHitSummary}"
                        : $"发现 1 个滞留弹窗但隐藏未生效（Hwnd={only.PopupHwnd}）。隐藏前：{only.BeforeHitSummary} → 隐藏后：{only.AfterHitSummary}";
                }
                else
                {
                    summary = $"共发现 {popups.Count} 个可见滞留弹窗，成功隐藏 {hiddenCount} 个，详细命中对比已写入下方记录列表与运行日志。";
                }

                return new ManualRecoveryResult
                {
                    FoundPopupCount = popups.Count,
                    HiddenPopupCount = hiddenCount,
                    Summary = summary,
                    Records = createdRecords
                };
            }
            finally
            {
                _recoveryGate.Release();
            }
        });
    }

    /// <summary>
    /// 应急 Backup 2：延时 3 秒盲区诊断。
    /// 倒计时期间由用户将鼠标悬停到失灵点位，随后抓取该点位真实拦截窗口、扩展样式、顶层/归属窗口、左键状态及取证截图。
    /// </summary>
    public static async Task<ExplorerPopupGuardRecord> RunBlindSpotDiagnosticAsync(
        IProgress<int>? countdownProgress = null,
        CancellationToken ct = default)
    {
        for (int sec = 3; sec >= 1; sec--)
        {
            ct.ThrowIfCancellationRequested();
            countdownProgress?.Report(sec);
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        await _recoveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = await Task.Run(() => CaptureBlindSpotDiagnosticSnapshot(), ct).ConfigureAwait(false);
            AddHistoryRecord(record);
            RaiseRecordAdded(record);
            RaiseStatusChanged();
            return record;
        }
        finally
        {
            _recoveryGate.Release();
        }
    }

    /// <summary>
    /// 按最后修改时间（并列按文件名）保留最新的 maxCount 张 PNG 取证截图，删除其余旧文件。
    /// </summary>
    internal static void PruneEvidenceScreenshots(string directory, int maxCount)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;

        int keep = NormalizeEvidenceMaxCount(maxCount);

        try
        {
            var outdatedFiles = new DirectoryInfo(directory)
                .GetFiles("*.png")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .Skip(keep);

            foreach (var file in outdatedFiles)
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ExplorerPopupGuard] 清理过期取证截图失败: {directory}", ex);
        }
    }

    private static void StartMonitorLoopLocked()
    {
        if (_cts != null && !_cts.IsCancellationRequested && _monitorTask != null && !_monitorTask.IsCompleted)
            return;

        var cts = new CancellationTokenSource();
        _cts = cts;
        _monitorTask = Task.Run(() => MonitorLoopAsync(cts.Token));
    }

    private static void StopMonitorLoopOutsideLock(CancellationTokenSource cts, Task? monitorTask)
    {
        try
        {
            cts.Cancel();
        }
        catch
        {
        }

        bool completed = true;
        if (monitorTask != null)
        {
            try
            {
                completed = monitorTask.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch (AggregateException)
            {
                completed = true;
            }
            catch (OperationCanceledException)
            {
                completed = true;
            }
        }

        if (completed)
        {
            try { cts.Dispose(); } catch { }
        }
        else if (monitorTask != null)
        {
            _ = monitorTask.ContinueWith(_ =>
            {
                try { cts.Dispose(); } catch { }
            }, TaskScheduler.Default);
        }
    }

    private static async Task MonitorLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(30));
        var sw = Stopwatch.StartNew();
        bool wasLeftDown = IsLeftMouseButtonDown();
        long lastScanMs = -200;

        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    long nowMs = sw.ElapsedMilliseconds;
                    bool isLeftDown = IsLeftMouseButtonDown();

                    if (!wasLeftDown && isLeftDown)
                    {
                        if (PInvoke.GetCursorPos(out Point pt))
                        {
                            lock (_trackerLock)
                            {
                                _tracker.RecordLeftClick(pt.X, pt.Y, nowMs);
                            }
                        }
                    }
                    wasLeftDown = isLeftDown;

                    if (nowMs - lastScanMs >= 200)
                    {
                        lastScanMs = nowMs;
                        var visiblePopups = EnumerateVisibleExplorerPopups();
                        List<ExplorerPopupGuardTracker.TriggerDecision> triggers;

                        lock (_trackerLock)
                        {
                            triggers = _tracker.UpdateAndEvaluate(visiblePopups, nowMs);
                        }

                        if (triggers.Count > 0)
                        {
                            await _recoveryGate.WaitAsync(ct).ConfigureAwait(false);
                            try
                            {
                                foreach (var decision in triggers)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    await ExecuteAutoRecoveryLockedAsync(decision, ct).ConfigureAwait(false);
                                }
                            }
                            finally
                            {
                                _recoveryGate.Release();
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("[ExplorerPopupGuard] 后台监控单轮执行异常（将自动继续下轮）", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止退出，不记录错误日志
        }
    }

    private static async Task ExecuteAutoRecoveryLockedAsync(
        ExplorerPopupGuardTracker.TriggerDecision decision,
        CancellationToken ct)
    {
        var popup = decision.Popup;
        HWND hwnd = new((IntPtr)popup.Hwnd);

        // 等待恢复互斥锁期间二次复核窗口仍存在、可见、未 Cloak，且仍属于 explorer.exe 的目标类名
        if (!PInvoke.IsWindow(hwnd) || !PInvoke.IsWindowVisible(hwnd) || IsWindowCloaked(hwnd))
            return;

        if (!string.Equals(GetWindowClassName(hwnd), TargetPopupClassName, StringComparison.Ordinal))
            return;

        if (!string.Equals(TryGetProcessName(GetWindowProcessId(hwnd)), ExplorerProcessName, StringComparison.OrdinalIgnoreCase))
            return;

        string evidenceFileName = IsEvidenceCaptureEnabled()
            ? TryCaptureEvidenceScreenshot("popup_evidence")
            : string.Empty;

        string cursorHitBefore = PInvoke.GetCursorPos(out Point cursorPt)
            ? $"({cursorPt.X},{cursorPt.Y}) -> {DescribeWindowAtPoint(cursorPt.X, cursorPt.Y)}"
            : "<CursorUnavailable>";
        string centerHitBefore = DescribeWindowAtPoint(popup.CenterX, popup.CenterY);
        string rectText = FormatRect(popup.Left, popup.Top, popup.Right, popup.Bottom);

        PInvoke.ShowWindow(hwnd, SHOW_WINDOW_CMD.SW_HIDE);
        await Task.Delay(120, ct).ConfigureAwait(false);

        string centerHitAfter = DescribeWindowAtPoint(popup.CenterX, popup.CenterY);
        bool hiddenOk = !PInvoke.IsWindow(hwnd) || !PInvoke.IsWindowVisible(hwnd);

        if (popup.OwnerHwnd != 0)
        {
            HWND ownerHwnd = new((IntPtr)popup.OwnerHwnd);
            if (PInvoke.IsWindow(ownerHwnd))
            {
                try
                {
                    PInvoke.SetForegroundWindow(ownerHwnd);
                }
                catch
                {
                }
            }
        }

        var record = new ExplorerPopupGuardRecord
        {
            Timestamp = DateTime.Now,
            RecordType = ExplorerPopupRecordType.AutoRecovery,
            Succeeded = hiddenOk,
            Summary = hiddenOk
                ? $"已静默隐藏滞留弹窗（可见 {decision.VisibleSeconds:F1}s，区域内连点 {decision.ClickCount} 次）"
                : $"已尝试静默隐藏滞留弹窗但窗口仍可见（可见 {decision.VisibleSeconds:F1}s，连点 {decision.ClickCount} 次）",
            ExplorerWindowTitle = popup.OwnerTitle,
            PopupHwnd = (long)popup.Hwnd,
            PopupRectText = rectText,
            VisibleSeconds = Math.Round(decision.VisibleSeconds, 2),
            ClickCount = decision.ClickCount,
            BeforeHitSummary = centerHitBefore,
            AfterHitSummary = centerHitAfter,
            EvidenceFileName = evidenceFileName
        };

        AppLogger.Info(
            $"=== ExplorerPopupGuard AUTO-RECOVER ===\n" +
            $"  PopupHwnd      : {(long)popup.Hwnd}\n" +
            $"  PopupRect      : {rectText}\n" +
            $"  VisibleSeconds : {decision.VisibleSeconds:F2}s\n" +
            $"  ClickCount     : {decision.ClickCount}\n" +
            $"  OwnerTitle     : {popup.OwnerTitle}\n" +
            $"  CursorHitBefore: {cursorHitBefore}\n" +
            $"  CenterHitBefore: {centerHitBefore}\n" +
            $"  CenterHitAfter : {centerHitAfter}\n" +
            $"  HiddenSuccess  : {hiddenOk}\n" +
            $"  EvidenceFile   : {(string.IsNullOrEmpty(evidenceFileName) ? "<None>" : evidenceFileName)}");

        AddHistoryRecord(record);

        lock (_lifecycleLock)
        {
            if (hiddenOk)
            {
                _autoRecoveredCount++;
                _lastRecoveryTime = record.Timestamp;
            }
        }

        // 完全静默：仅触发事件供已打开的配置窗口或侧边栏刷新，绝不弹任何通知或气泡
        RaiseRecordAdded(record);
        RaiseStatusChanged();
    }

    private static ExplorerPopupGuardRecord CaptureBlindSpotDiagnosticSnapshot()
    {
        bool gotCursor = PInvoke.GetCursorPos(out Point cursorPt);
        int x = gotCursor ? cursorPt.X : 0;
        int y = gotCursor ? cursorPt.Y : 0;

        HWND hitHwnd = gotCursor ? PInvoke.WindowFromPoint(cursorPt) : HWND.Null;
        string hitClass = !hitHwnd.IsNull ? GetWindowClassName(hitHwnd) : "<None>";
        if (string.IsNullOrEmpty(hitClass)) hitClass = "<Unknown>";

        long hitHwndVal = !hitHwnd.IsNull ? (long)HwndToNint(hitHwnd) : 0;
        uint hitPid = !hitHwnd.IsNull ? GetWindowProcessId(hitHwnd) : 0;
        string hitProc = hitPid != 0 ? TryGetProcessName(hitPid) : "<None>";
        if (string.IsNullOrEmpty(hitProc)) hitProc = "<Unknown>";

        string hitRectText = string.Empty;
        if (!hitHwnd.IsNull && PInvoke.GetWindowRect(hitHwnd, out RECT hitRect))
        {
            hitRectText = FormatRect(hitRect.left, hitRect.top, hitRect.right, hitRect.bottom);
        }

        long exStyle = !hitHwnd.IsNull
            ? PInvoke.GetWindowLongPtr(hitHwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE)
            : 0;
        bool hasTransparent = (exStyle & WsExTransparent) != 0;
        bool hasNoActivate = (exStyle & WsExNoActivate) != 0;

        HWND rootHwnd = !hitHwnd.IsNull ? PInvoke.GetAncestor(hitHwnd, GET_ANCESTOR_FLAGS.GA_ROOT) : HWND.Null;
        string rootClass = !rootHwnd.IsNull ? GetWindowClassName(rootHwnd) : "<None>";
        if (string.IsNullOrEmpty(rootClass)) rootClass = "<Unknown>";
        long rootHwndVal = !rootHwnd.IsNull ? (long)HwndToNint(rootHwnd) : 0;
        string rootTitle = !rootHwnd.IsNull ? GetWindowTitleText(rootHwnd) : string.Empty;

        HWND ownerQueryTarget = !rootHwnd.IsNull ? rootHwnd : hitHwnd;
        HWND ownerHwnd = !ownerQueryTarget.IsNull
            ? PInvoke.GetWindow(ownerQueryTarget, GET_WINDOW_CMD.GW_OWNER)
            : HWND.Null;
        string ownerTitle = !ownerHwnd.IsNull ? GetWindowTitleText(ownerHwnd) : string.Empty;

        short lbtnRaw = PInvoke.GetAsyncKeyState(VkLButton);
        bool lbtnDown = (lbtnRaw & 0x8000) != 0;

        var (cabinetCount, popupCount) = CountVisibleExplorerWindows();

        string evidenceFileName = IsEvidenceCaptureEnabled()
            ? TryCaptureEvidenceScreenshot("diag_evidence")
            : string.Empty;

        string displayWindowTitle = !string.IsNullOrWhiteSpace(ownerTitle)
            ? ownerTitle
            : (!string.IsNullOrWhiteSpace(rootTitle) ? rootTitle : "(无归属窗口)");

        string beforeHitSummary =
            $"({x},{y}) Class={hitClass} Hwnd={hitHwndVal} PID={hitPid} Proc={hitProc} " +
            $"ExStyle=0x{(uint)exStyle:X8} (WS_EX_TRANSPARENT={hasTransparent}, WS_EX_NOACTIVATE={hasNoActivate}) | " +
            $"Root={rootClass}({rootHwndVal}) \"{(string.IsNullOrEmpty(rootTitle) ? "<无标题>" : rootTitle)}\"";

        string afterHitSummary =
            $"VK_LBUTTON=0x{(ushort)lbtnRaw:X4}(Down={lbtnDown}) | " +
            $"可见 CabinetWClass={cabinetCount}, 可见 PopupWindowSiteBridge={popupCount}";

        string summary =
            $"点位 ({x},{y}) 命中 {hitClass} ({hitProc}) · 穿透={hasTransparent} · 无激活={hasNoActivate} · 可见异常弹窗 {popupCount} 个";

        AppLogger.Info(
            $"=== ExplorerPopupGuard BLIND-SPOT DIAGNOSTIC ===\n" +
            $"  CursorPoint    : ({x},{y}) (GotCursor={gotCursor})\n" +
            $"  DirectHit      : Class={hitClass} Hwnd={hitHwndVal} PID={hitPid} Proc={hitProc}\n" +
            $"  DirectRect     : {(string.IsNullOrEmpty(hitRectText) ? "<Unavailable>" : hitRectText)}\n" +
            $"  DirectExStyle  : 0x{(uint)exStyle:X8} (WS_EX_TRANSPARENT={hasTransparent}, WS_EX_NOACTIVATE={hasNoActivate})\n" +
            $"  RootWindow     : Class={rootClass} Hwnd={rootHwndVal} Title=\"{rootTitle}\"\n" +
            $"  OwnerWindow    : Hwnd={(!ownerHwnd.IsNull ? (long)HwndToNint(ownerHwnd) : 0)} Title=\"{ownerTitle}\"\n" +
            $"  VK_LBUTTON     : 0x{(ushort)lbtnRaw:X4} (Down={lbtnDown})\n" +
            $"  ExplorerCounts : VisibleCabinetWClass={cabinetCount}, VisiblePopupWindowSiteBridge={popupCount}\n" +
            $"  EvidenceFile   : {(string.IsNullOrEmpty(evidenceFileName) ? "<None>" : evidenceFileName)}");

        return new ExplorerPopupGuardRecord
        {
            Timestamp = DateTime.Now,
            RecordType = ExplorerPopupRecordType.BlindSpotDiagnostic,
            Succeeded = true,
            Summary = summary,
            ExplorerWindowTitle = displayWindowTitle,
            PopupHwnd = hitHwndVal,
            PopupRectText = hitRectText,
            VisibleSeconds = 0,
            ClickCount = 0,
            BeforeHitSummary = beforeHitSummary,
            AfterHitSummary = afterHitSummary,
            EvidenceFileName = evidenceFileName
        };
    }

    private static string TryCaptureEvidenceScreenshot(string filePrefix)
    {
        try
        {
            int vx = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
            int vy = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
            int vw = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
            int vh = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN);

            if (vw <= 0 || vh <= 0)
            {
                AppLogger.Warn($"[ExplorerPopupGuard] 虚拟屏尺寸无效 ({vw}x{vh})，跳过本次取证截屏");
                return string.Empty;
            }

            Directory.CreateDirectory(EvidenceDirectoryPath);
            string fileName = $"{filePrefix}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png";
            string fullPath = Path.Combine(EvidenceDirectoryPath, fileName);
            if (File.Exists(fullPath))
            {
                fileName = $"{filePrefix}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid().ToString("N")[..4]}.png";
                fullPath = Path.Combine(EvidenceDirectoryPath, fileName);
            }

            using (var bmp = new Bitmap(vw, vh))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(vx, vy, 0, 0, new Size(vw, vh), CopyPixelOperation.SourceCopy);
                bmp.Save(fullPath, ImageFormat.Png);
            }

            PruneEvidenceScreenshots(EvidenceDirectoryPath, GetEvidenceMaxCount());
            return fileName;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ExplorerPopupGuard] 全虚拟屏取证截屏失败（不阻断恢复流程）: {ex.Message}");
            return string.Empty;
        }
    }

    private static List<ExplorerPopupGuardTracker.PopupSnapshot> EnumerateVisibleExplorerPopups()
    {
        var list = new List<ExplorerPopupGuardTracker.PopupSnapshot>();

        PInvoke.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!PInvoke.IsWindowVisible(hwnd))
                    return true;

                string cls = GetWindowClassName(hwnd);
                if (!string.Equals(cls, TargetPopupClassName, StringComparison.Ordinal))
                    return true;

                if (IsWindowCloaked(hwnd))
                    return true;

                uint pid = GetWindowProcessId(hwnd);
                string procName = TryGetProcessName(pid);
                if (!string.Equals(procName, ExplorerProcessName, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (!PInvoke.GetWindowRect(hwnd, out RECT rect))
                    return true;

                int cx = rect.left + (rect.right - rect.left) / 2;
                int cy = rect.top + (rect.bottom - rect.top) / 2;
                HWND hitHwnd = PInvoke.WindowFromPoint(new Point(cx, cy));
                bool centerHitSelf = hitHwnd == hwnd ||
                    (!hitHwnd.IsNull && PInvoke.GetAncestor(hitHwnd, GET_ANCESTOR_FLAGS.GA_ROOT) == hwnd);

                HWND ownerHwnd = PInvoke.GetWindow(hwnd, GET_WINDOW_CMD.GW_OWNER);
                string ownerTitle = !ownerHwnd.IsNull ? GetWindowTitleText(ownerHwnd) : string.Empty;
                if (string.IsNullOrWhiteSpace(ownerTitle))
                    ownerTitle = "(无归属窗口)";

                list.Add(new ExplorerPopupGuardTracker.PopupSnapshot(
                    HwndToNint(hwnd),
                    rect.left,
                    rect.top,
                    rect.right,
                    rect.bottom,
                    centerHitSelf,
                    HwndToNint(ownerHwnd),
                    ownerTitle));
            }
            catch
            {
            }

            return true;
        }, 0);

        return list;
    }

    private static (int CabinetCount, int PopupCount) CountVisibleExplorerWindows()
    {
        int cabinetCount = 0;
        int popupCount = 0;

        PInvoke.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!PInvoke.IsWindowVisible(hwnd))
                    return true;

                string cls = GetWindowClassName(hwnd);
                bool isCabinet = string.Equals(cls, CabinetClassName, StringComparison.Ordinal);
                bool isPopup = !isCabinet && string.Equals(cls, TargetPopupClassName, StringComparison.Ordinal);
                if (!isCabinet && !isPopup)
                    return true;

                if (IsWindowCloaked(hwnd))
                    return true;

                uint pid = GetWindowProcessId(hwnd);
                string procName = TryGetProcessName(pid);
                if (!string.Equals(procName, ExplorerProcessName, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (isCabinet)
                    cabinetCount++;
                else
                    popupCount++;
            }
            catch
            {
            }

            return true;
        }, 0);

        return (cabinetCount, popupCount);
    }

    private static string DescribeWindowAtPoint(int x, int y)
    {
        try
        {
            HWND hitHwnd = PInvoke.WindowFromPoint(new Point(x, y));
            if (hitHwnd.IsNull)
                return "<None>";

            string cls = GetWindowClassName(hitHwnd);
            if (string.IsNullOrEmpty(cls)) cls = "<Unknown>";

            uint pid = GetWindowProcessId(hitHwnd);
            string proc = TryGetProcessName(pid);
            if (string.IsNullOrEmpty(proc)) proc = "<Unknown>";

            return $"Class={cls} Hwnd={(long)HwndToNint(hitHwnd)} PID={pid} Proc={proc}";
        }
        catch
        {
            return "<Error>";
        }
    }

    private static unsafe nint HwndToNint(HWND hwnd) => (nint)hwnd.Value;

    private static bool IsLeftMouseButtonDown() =>
        (PInvoke.GetAsyncKeyState(VkLButton) & 0x8000) != 0;

    private static string GetWindowClassName(HWND hwnd)
    {
        if (hwnd.IsNull) return string.Empty;
        Span<char> buf = stackalloc char[256];
        int len = PInvoke.GetClassName(hwnd, buf);
        return len > 0 ? new string(buf[..len]) : string.Empty;
    }

    private static string GetWindowTitleText(HWND hwnd)
    {
        if (hwnd.IsNull) return string.Empty;
        int len = PInvoke.GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;

        char[] buf = new char[len + 1];
        int actual = PInvoke.GetWindowText(hwnd, buf);
        return actual > 0 ? new string(buf, 0, actual) : string.Empty;
    }

    private static bool IsWindowCloaked(HWND hwnd)
    {
        unsafe
        {
            int cloaked = 0;
            var hr = PInvoke.DwmGetWindowAttribute(
                hwnd,
                DWMWINDOWATTRIBUTE.DWMWA_CLOAKED,
                &cloaked,
                (uint)sizeof(int));
            return hr.Succeeded && cloaked != 0;
        }
    }

    private static uint GetWindowProcessId(HWND hwnd)
    {
        unsafe
        {
            uint pid = 0;
            PInvoke.GetWindowThreadProcessId(hwnd, &pid);
            return pid;
        }
    }

    private static string TryGetProcessName(uint pid)
    {
        if (pid == 0) return string.Empty;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string FormatRect(int left, int top, int right, int bottom) =>
        $"{left},{top} - {right},{bottom} ({right - left}x{bottom - top})";

    private static bool IsEvidenceCaptureEnabled()
    {
        lock (_lifecycleLock)
        {
            return _evidenceCaptureEnabled;
        }
    }

    private static int GetEvidenceMaxCount()
    {
        lock (_lifecycleLock)
        {
            return _evidenceMaxCount;
        }
    }

    private static void AddHistoryRecord(ExplorerPopupGuardRecord record)
    {
        lock (_historyLock)
        {
            EnsureHistoryLoadedLocked();
            _historyRecords.Insert(0, record);
            if (_historyRecords.Count > MaxHistoryRecords)
            {
                _historyRecords.RemoveRange(MaxHistoryRecords, _historyRecords.Count - MaxHistoryRecords);
            }
            SaveHistoryLocked();
        }
    }

    private static void EnsureHistoryLoadedLocked()
    {
        if (_historyLoaded) return;
        _historyLoaded = true;

        if (!File.Exists(HistoryFilePath))
            return;

        try
        {
            string json = File.ReadAllText(HistoryFilePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<List<ExplorerPopupGuardRecord>>(json, JsonOptions);
            if (loaded != null && loaded.Count > 0)
            {
                _historyRecords.Clear();
                _historyRecords.AddRange(loaded
                    .OrderByDescending(r => r.Timestamp)
                    .Take(MaxHistoryRecords));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ExplorerPopupGuard] 读取历史记录失败，将使用空列表 ({HistoryFilePath})", ex);
            _historyRecords.Clear();
        }
    }

    private static void SaveHistoryLocked()
    {
        try
        {
            string tempFile = HistoryFilePath + ".tmp";
            string json = JsonSerializer.Serialize(_historyRecords, JsonOptions);
            File.WriteAllText(tempFile, json, Encoding.UTF8);
            File.Move(tempFile, HistoryFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[ExplorerPopupGuard] 保存历史记录失败 ({HistoryFilePath})", ex);
        }
    }

    private static void RaiseStatusChanged()
    {
        try
        {
            StatusChanged?.Invoke();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[ExplorerPopupGuard] 通知 StatusChanged 订阅方异常", ex);
        }
    }

    private static void RaiseRecordAdded(ExplorerPopupGuardRecord record)
    {
        try
        {
            RecordAdded?.Invoke(record);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[ExplorerPopupGuard] 通知 RecordAdded 订阅方异常", ex);
        }
    }
}
