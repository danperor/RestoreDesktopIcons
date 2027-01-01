using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace RestoreDesktopIcons.Services;

[SupportedOSPlatform("windows6.0.6000")]
public static class DesktopLayoutProfileManager
{
    private const int WmDisplayChange = 0x007E;
    private const int WmDpiChanged = 0x02E0;
    private static readonly TimeSpan DisplayDebounce = TimeSpan.FromMilliseconds(2000);
    private static readonly TimeSpan MemoryWriteLockoutAfterChange = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SteadyAutoSaveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PostRestoreVerifyDelay = TimeSpan.FromMilliseconds(1200);

    private static readonly string ProfileStorePath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "layout_profiles.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private static readonly object StoreLock = new();
    private static DesktopLayoutProfileStore _store = new();
    private static bool _storeLoaded;

    private static HwndSource? _messageWindow;
    private static DispatcherTimer? _debounceTimer;
    private static DispatcherTimer? _steadySaveTimer;
    private static DispatcherTimer? _postRestoreVerifyTimer;

    private static bool _isInitialized;
    private static string _lastActiveProfileKey = string.Empty;
    private static DateTime _memoryWriteLockedUntilUtc = DateTime.MinValue;
    private static bool _pendingRestoreAfterUnlock;
    private static volatile bool _isRestoring;
    private static LayoutSnapshotModel? _lastAutoRestoredSnapshot;
    private static DisplayTopologyModel? _lastAutoRestoredTopology;
    private static uint _inputTickAfterLastRestore;

    public static event Action? ProfilesChanged;

    public static bool AutoMemoryEnabled { get; set; } = true;
    public static bool AutoSwitchEnabled { get; set; } = true;

    public static bool HasUndoBackup
    {
        get
        {
            lock (StoreLock)
            {
                EnsureStoreLoadedLocked();
                return _store.PreRestoreUndoStack.Count > 0;
            }
        }
    }

    public static void Initialize(AppSettingsModel settings)
    {
        if (_isInitialized) return;
        _isInitialized = true;

        AutoMemoryEnabled = settings.AutoMemoryDesktopLayoutEnabled;
        AutoSwitchEnabled = settings.AutoSwitchLayoutOnDisplayChange;

        int profileCount;
        lock (StoreLock)
        {
            EnsureStoreLoadedLocked();
            profileCount = _store.Profiles.Count;
        }

        var curTopo = TopologyService.GetCurrentTopology();
        _lastActiveProfileKey = curTopo.ProfileKey;
        _memoryWriteLockedUntilUtc = DateTime.UtcNow.Add(MemoryWriteLockoutAfterChange);

        CreateHiddenMessageWindow();
        SystemEvents.DisplaySettingsChanged += OnDisplayEvent;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _debounceTimer = new DispatcherTimer { Interval = DisplayDebounce };
        _debounceTimer.Tick += async (_, _) =>
        {
            _debounceTimer.Stop();
            await HandleDisplayTopologySettledAsync();
        };

        _steadySaveTimer = new DispatcherTimer { Interval = SteadyAutoSaveInterval };
        _steadySaveTimer.Tick += (_, _) => TryAutoRememberCurrentLayoutInBackground();
        _steadySaveTimer.Start();

        _postRestoreVerifyTimer = new DispatcherTimer { Interval = PostRestoreVerifyDelay };
        _postRestoreVerifyTimer.Tick += (_, _) =>
        {
            _postRestoreVerifyTimer.Stop();
            RunPostRestoreDriftGuardInBackground();
        };

        AppLogger.Info($"[ProfileMemory] 桌面环境自动记忆与切换协调器已就绪 (当前环境={curTopo.Summary}, 已记忆环境数={profileCount})");
    }

    public static void Shutdown()
    {
        if (!_isInitialized) return;
        _isInitialized = false;

        SystemEvents.DisplaySettingsChanged -= OnDisplayEvent;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        _debounceTimer?.Stop();
        _steadySaveTimer?.Stop();
        _postRestoreVerifyTimer?.Stop();

        if (_messageWindow != null)
        {
            try
            {
                _messageWindow.RemoveHook(WndProc);
                _messageWindow.Dispose();
            }
            catch { }
            _messageWindow = null;
        }
    }

    public static void NotifyManualRestoreCompleted()
    {
        _memoryWriteLockedUntilUtc = DateTime.UtcNow.Add(MemoryWriteLockoutAfterChange);
        _lastActiveProfileKey = TopologyService.GetCurrentTopology().ProfileKey;
    }

    public static void PushPreRestoreUndoBackup(LayoutSnapshotModel backup)
    {
        lock (StoreLock)
        {
            EnsureStoreLoadedLocked();
            _store.PreRestoreUndoStack.Insert(0, backup);
            if (_store.PreRestoreUndoStack.Count > 3)
                _store.PreRestoreUndoStack.RemoveRange(3, _store.PreRestoreUndoStack.Count - 3);
            SaveStoreLocked();
        }
        ProfilesChanged?.Invoke();
    }

    public static LayoutSnapshotModel? PeekLastUndoBackup()
    {
        lock (StoreLock)
        {
            EnsureStoreLoadedLocked();
            return _store.PreRestoreUndoStack.FirstOrDefault();
        }
    }

    public static LayoutSnapshotModel? PopLastUndoBackup()
    {
        LayoutSnapshotModel? top;
        lock (StoreLock)
        {
            EnsureStoreLoadedLocked();
            top = _store.PreRestoreUndoStack.FirstOrDefault();
            if (top != null)
            {
                _store.PreRestoreUndoStack.RemoveAt(0);
                SaveStoreLocked();
            }
        }
        if (top != null) ProfilesChanged?.Invoke();
        return top;
    }

    public static Guid? GetPinnedSnapshotIdForTopology(DisplayTopologyModel currentTopology)
    {
        lock (StoreLock)
        {
            EnsureStoreLoadedLocked();
            return FindProfileLocked(currentTopology)?.PinnedSnapshotId;
        }
    }

    public static void PinSnapshotToCurrentTopology(Guid snapshotId, DisplayTopologyModel currentTopology)
    {
        lock (StoreLock)
        {
            EnsureStoreLoadedLocked();
            var profile = FindProfileLocked(currentTopology);
            if (profile == null)
            {
                profile = new DesktopEnvironmentProfile
                {
                    ProfileKey = currentTopology.ProfileKey,
                    GeometryFingerprint = currentTopology.GeometryFingerprint,
                    LegacyGeometryFingerprint = currentTopology.LegacyGeometryFingerprint,
                    DisplayTitle = currentTopology.Summary,
                    PinnedSnapshotId = snapshotId,
                    UpdatedAt = DateTimeOffset.Now
                };
                _store.Profiles[currentTopology.ProfileKey] = profile;
            }
            else
            {
                profile.PinnedSnapshotId = snapshotId;
                profile.UpdatedAt = DateTimeOffset.Now;
            }
            SaveStoreLocked();
        }
        ProfilesChanged?.Invoke();
    }

    public static LayoutSnapshotModel? ResolveBestLayoutForTopology(
        DisplayTopologyModel currentTopology,
        IReadOnlyList<LayoutSnapshotModel> manualSnapshots)
    {
        lock (StoreLock)
        {
            EnsureStoreLoadedLocked();
            var profile = FindProfileLocked(currentTopology);
            if (profile != null)
            {
                if (profile.PinnedSnapshotId.HasValue)
                {
                    var pinned = manualSnapshots.FirstOrDefault(s => s.Id == profile.PinnedSnapshotId.Value);
                    if (pinned != null) return pinned;
                }
                if (profile.CurrentLayout.Icons.Count > 0)
                    return profile.CurrentLayout;
            }
        }

        return manualSnapshots
            .Where(s => !s.Name.StartsWith("[自动现场备份]") && s.Topology.MatchesSameLayoutGeometry(currentTopology))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();
    }

    private static void CreateHiddenMessageWindow()
    {
        try
        {
            var parameters = new HwndSourceParameters("RestoreDesktopIcons_DisplayWatcher")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };
            _messageWindow = new HwndSource(parameters);
            _messageWindow.AddHook(WndProc);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[ProfileMemory] 创建隐藏显示事件监听窗口失败，退回 SystemEvents 监听", ex);
        }
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDisplayChange || msg == WmDpiChanged)
        {
            ScheduleDebouncedTopologyCheck();
        }
        return IntPtr.Zero;
    }

    private static void OnDisplayEvent(object? sender, EventArgs e) => ScheduleDebouncedTopologyCheck();

    private static void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock && _pendingRestoreAfterUnlock)
        {
            _pendingRestoreAfterUnlock = false;
            ScheduleDebouncedTopologyCheck();
        }
    }

    private static void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            ScheduleDebouncedTopologyCheck();
        }
    }

    private static void ScheduleDebouncedTopologyCheck()
    {
        _memoryWriteLockedUntilUtc = DateTime.UtcNow.Add(MemoryWriteLockoutAfterChange);

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;

        dispatcher.InvokeAsync(() =>
        {
            _postRestoreVerifyTimer?.Stop();
            _debounceTimer?.Stop();
            _debounceTimer?.Start();
        });
    }

    private static void TryAutoRememberCurrentLayoutInBackground()
    {
        if (!AutoMemoryEnabled || _isRestoring) return;
        if (DateTime.UtcNow < _memoryWriteLockedUntilUtc) return;
        if (IdleDetectionService.TryQueryIsSessionLocked() == true) return;
        if (IdleDetectionService.GetIdleTimeMilliseconds() < 3000) return;
        if (!DesktopIconVisibilityService.CachedVisibility) return;
        if (IsForegroundFullscreenApp()) return;

        Task.Run(() =>
        {
            try
            {
                if (DesktopShellCsWin32Service.IsAutoArrangeEnabled()) return;

                var topo = TopologyService.GetCurrentTopology();
                if (!IsDesktopWindowSyncedWithTopology(topo)) return;

                var (icons, viewMode, iconSize, spX, spY, folderFlags) = DesktopShellCsWin32Service.CaptureDesktopIconsFull();
                if (icons.Count == 0) return;

                lock (StoreLock)
                {
                    EnsureStoreLoadedLocked();
                    var existing = FindProfileLocked(topo);
                    if (existing != null)
                    {
                        if (AreLayoutsEquivalent(existing.CurrentLayout, icons, iconSize, spX, spY))
                            return;

                        if (LooksLikeExplorerResetScramble(existing.CurrentLayout, icons, topo, spX, spY))
                        {
                            AppLogger.Warn($"[ProfileMemory] 检测到疑似系统重置桌面布局，已拦截自动覆盖「{topo.Summary}」的历史好档案！");
                            return;
                        }

                        existing.PreviousLayout = existing.CurrentLayout;
                    }

                    var snapshot = new LayoutSnapshotModel
                    {
                        Id = Guid.NewGuid(),
                        Name = $"[自动记忆] {topo.Summary}",
                        CreatedAt = DateTimeOffset.Now,
                        Topology = topo,
                        ViewMode = viewMode,
                        IconSize = iconSize,
                        FolderFlags = folderFlags,
                        GridSpacingX = spX,
                        GridSpacingY = spY,
                        Icons = icons
                    };

                    if (existing == null)
                    {
                        existing = new DesktopEnvironmentProfile
                        {
                            ProfileKey = topo.ProfileKey,
                            GeometryFingerprint = topo.GeometryFingerprint,
                            LegacyGeometryFingerprint = topo.LegacyGeometryFingerprint,
                            DisplayTitle = topo.Summary,
                            CurrentLayout = snapshot,
                            UpdatedAt = DateTimeOffset.Now
                        };
                        _store.Profiles[topo.ProfileKey] = existing;
                    }
                    else
                    {
                        existing.CurrentLayout = snapshot;
                        existing.DisplayTitle = topo.Summary;
                        existing.UpdatedAt = DateTimeOffset.Now;
                    }

                    SaveStoreLocked();
                    AppLogger.Info($"[ProfileMemory] 已静默记忆环境「{topo.Summary}」(图标={icons.Count}, IconSize={iconSize}, Grid={spX}x{spY})");
                }
                ProfilesChanged?.Invoke();
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"[ProfileMemory] 稳态记忆巡检异常: {ex.Message}");
            }
        });
    }

    private static async Task HandleDisplayTopologySettledAsync()
    {
        if (!AutoSwitchEnabled || _isRestoring) return;
        if (IdleDetectionService.TryQueryIsSessionLocked() == true)
        {
            _pendingRestoreAfterUnlock = true;
            return;
        }
        if (IsForegroundFullscreenApp()) return;

        var newTopo = TopologyService.GetCurrentTopology();
        string newKey = newTopo.ProfileKey;
        if (string.Equals(newKey, _lastActiveProfileKey, StringComparison.OrdinalIgnoreCase))
            return;

        _lastActiveProfileKey = newKey;
        _memoryWriteLockedUntilUtc = DateTime.UtcNow.Add(MemoryWriteLockoutAfterChange);

        var manualSnapshots = LayoutStorageService.LoadSnapshots();
        var target = ResolveBestLayoutForTopology(newTopo, manualSnapshots);
        if (target == null)
        {
            AppLogger.Info($"[AutoSwitch] 切换到新显示环境「{newTopo.Summary}」，暂无历史记忆，保持现状待稳态后自动建档");
            return;
        }

        for (int wait = 0; wait < 5 && !IsDesktopWindowSyncedWithTopology(newTopo); wait++)
            await Task.Delay(500);

        _isRestoring = true;
        AutoHideCoordinator.Pause("自动切换桌面布局");
        try
        {
            bool wasHidden = DesktopIconVisibilityService.EnsureIconsVisibleForCapture();
            try
            {
                var res = await Task.Run(() => DesktopShellCsWin32Service.RestoreDesktopIcons(target, newTopo));
                AppLogger.Info($"[AutoSwitch] 环境切换至「{newTopo.Summary}」，已自动恢复「{target.Name}」: {res.Message}");
                _lastAutoRestoredSnapshot = target;
                _lastAutoRestoredTopology = newTopo;
                _inputTickAfterLastRestore = IdleDetectionService.GetLastInputTick();
                _postRestoreVerifyTimer?.Stop();
                _postRestoreVerifyTimer?.Start();
            }
            finally
            {
                DesktopIconVisibilityService.RestoreHiddenStateAfterCapture(wasHidden);
            }
        }
        finally
        {
            _isRestoring = false;
            _memoryWriteLockedUntilUtc = DateTime.UtcNow.Add(MemoryWriteLockoutAfterChange);
            AutoHideCoordinator.Resume();
        }
    }

    private static void RunPostRestoreDriftGuardInBackground()
    {
        var target = _lastAutoRestoredSnapshot;
        var topo = _lastAutoRestoredTopology;
        if (target == null || topo == null || _isRestoring) return;

        if (IdleDetectionService.GetLastInputTick() != _inputTickAfterLastRestore) return;

        Task.Run(() =>
        {
            try
            {
                var curTopo = TopologyService.GetCurrentTopology();
                if (!string.Equals(curTopo.ProfileKey, topo.ProfileKey, StringComparison.OrdinalIgnoreCase)) return;

                var (curIcons, _, curIconSize, spX, spY, _) = DesktopShellCsWin32Service.CaptureDesktopIconsFull();
                if (curIcons.Count == 0) return;

                if (AreLayoutsEquivalent(target, curIcons, curIconSize, spX, spY))
                    return;

                AppLogger.Warn($"[AutoSwitch] 1.2s 二次防反扑校验检测到桌面被系统延迟刷偏，正在静默补正「{target.Name}」...");
                DesktopShellCsWin32Service.RestoreDesktopIcons(target, curTopo);
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"[AutoSwitch] 二次防反扑校验异常: {ex.Message}");
            }
        });
    }

    private static bool IsDesktopWindowSyncedWithTopology(DisplayTopologyModel topo)
    {
        try
        {
            IntPtr hDef = DesktopShellCsWin32Service.GetDesktopViewHwnd();
            if (hDef == IntPtr.Zero) return false;
            if (!PInvoke.GetWindowRect(new HWND(hDef), out RECT r)) return false;
            return Math.Abs(r.Width - topo.VirtualScreen.Width) <= 8 &&
                   Math.Abs(r.Height - topo.VirtualScreen.Height) <= 8;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 识别桌面或 Windows 11 系统壳层宿主窗口（纯函数，零 Win32 依赖，供全屏避让与单元测试共用）：
    /// 对 CoreWindow / ApplicationFrameWindow 仅按白名单壳层进程名放行，保护真正的 UWP 全屏游戏与全屏播放器。
    /// </summary>
    internal static bool IsShellHostWindow(string? className, string? processName)
    {
        if (string.IsNullOrEmpty(className))
            return false;

        if (className is
            "Progman" or
            "WorkerW" or
            "Shell_TrayWnd" or
            "Shell_SecondaryTrayWnd" or
            "#32769" or
            "XamlExplorerHostIslandWindow" or
            "PopupWindowSiteBridge" or
            "Shell_InputSwitchTopLevelWindow" or
            "ForegroundStaging" or
            "MultitaskingViewFrame" or
            "TaskListThumbnailWnd" or
            "NotifyIconOverflowWindow")
        {
            return true;
        }

        if (className is "Windows.UI.Core.CoreWindow" or "ApplicationFrameWindow")
        {
            return !string.IsNullOrEmpty(processName) &&
                   (processName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                    processName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                    processName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                    processName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                    processName.Equals("Widgets", StringComparison.OrdinalIgnoreCase) ||
                    processName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                    processName.Equals("SearchApp", StringComparison.OrdinalIgnoreCase) ||
                    processName.Equals("LockApp", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static unsafe bool IsDesktopOrShellWindow(HWND hwnd)
    {
        if (hwnd.IsNull) return true;
        HWND shellWnd = PInvoke.GetShellWindow();
        if (!shellWnd.IsNull && hwnd == shellWnd)
            return true;

        Span<char> clsBuf = stackalloc char[128];
        int len = PInvoke.GetClassName(hwnd, clsBuf);
        if (len > 0)
        {
            string cls = new(clsBuf[..len]);
            if (IsShellHostWindow(cls, null))
                return true;

            if (cls is "Windows.UI.Core.CoreWindow" or "ApplicationFrameWindow")
            {
                try
                {
                    uint pid = 0;
                    PInvoke.GetWindowThreadProcessId(hwnd, &pid);
                    if (pid != 0)
                    {
                        using var proc = Process.GetProcessById((int)pid);
                        return IsShellHostWindow(cls, proc.ProcessName);
                    }
                }
                catch
                {
                    return false;
                }
            }
        }

        return false;
    }

    private static unsafe bool IsWindowVisibleAndUncloaked(HWND hwnd)
    {
        if (!PInvoke.IsWindowVisible(hwnd))
            return false;

        uint cloaked = 0;
        if (PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, (uint)sizeof(uint)).Succeeded &&
            cloaked != 0)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 检测当前前台窗口是否为全屏应用（排除桌面、Win11 壳层浮窗、不可见/DWM Cloaked 窗口，
    /// 并排除带标准标题栏或处于最大化可调边框状态的普通办公窗口）。
    /// </summary>
    public static unsafe bool IsForegroundFullscreenApp()
    {
        try
        {
            HWND fg = PInvoke.GetForegroundWindow();
            if (IsDesktopOrShellWindow(fg) || !IsWindowVisibleAndUncloaked(fg)) return false;

            if (!PInvoke.GetWindowRect(fg, out RECT winRect)) return false;
            HMONITOR hMon = PInvoke.MonitorFromWindow(fg, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
            if (hMon.IsNull) return false;

            MONITORINFO mi = new() { cbSize = (uint)sizeof(MONITORINFO) };
            if (!PInvoke.GetMonitorInfo(hMon, &mi)) return false;

            long style = PInvoke.GetWindowLongPtr(fg, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
            return IsFullscreenWindowMetrics(
                style,
                winRect.left,
                winRect.top,
                winRect.right,
                winRect.bottom,
                mi.rcMonitor.left,
                mi.rcMonitor.top,
                mi.rcMonitor.right,
                mi.rcMonitor.bottom);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 检测当前前台全屏应用是否覆盖了指定物理坐标所在显示器：
    /// 多屏场景下，若副屏全屏看视频而鼠标在主屏办公，绝不误杀主屏的光标晃动定位。
    /// </summary>
    public static unsafe bool IsForegroundFullscreenAppAtPoint(int cursorPhysX, int cursorPhysY)
    {
        try
        {
            HWND fg = PInvoke.GetForegroundWindow();
            if (IsDesktopOrShellWindow(fg) || !IsWindowVisibleAndUncloaked(fg)) return false;

            HMONITOR hFgMon = PInvoke.MonitorFromWindow(fg, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
            if (hFgMon.IsNull) return false;

            HMONITOR hCursorMon = PInvoke.MonitorFromPoint(
                new System.Drawing.Point(cursorPhysX, cursorPhysY),
                MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);

            if (!PInvoke.GetWindowRect(fg, out RECT winRect)) return false;

            MONITORINFO mi = new() { cbSize = (uint)sizeof(MONITORINFO) };
            if (!PInvoke.GetMonitorInfo(hFgMon, &mi)) return false;

            long style = PInvoke.GetWindowLongPtr(fg, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
            bool isFgFullscreen = IsFullscreenWindowMetrics(
                style,
                winRect.left,
                winRect.top,
                winRect.right,
                winRect.bottom,
                mi.rcMonitor.left,
                mi.rcMonitor.top,
                mi.rcMonitor.right,
                mi.rcMonitor.bottom);

            return ShouldBlockCursorOnMonitor(isFgFullscreen, (IntPtr)hFgMon.Value, (IntPtr)hCursorMon.Value);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 纯多屏同屏全屏拦截判定（零 Win32 依赖，供多屏避让与单元测试共用）。
    /// </summary>
    internal static bool ShouldBlockCursorOnMonitor(
        bool isForegroundWindowFullscreen,
        IntPtr foregroundMonitorHandle,
        IntPtr cursorMonitorHandle)
    {
        if (!isForegroundWindowFullscreen)
            return false;

        if (foregroundMonitorHandle != IntPtr.Zero &&
            cursorMonitorHandle != IntPtr.Zero &&
            foregroundMonitorHandle != cursorMonitorHandle)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 纯窗口样式与矩形全屏判定（零 Win32 依赖，供全屏避让与单元测试共用）：
    /// 带标题栏（WS_CAPTION）或可调边框（WS_THICKFRAME）的最大化窗口属于普通办公窗口而非全屏游戏/全屏视频。
    /// </summary>
    internal static bool IsFullscreenWindowMetrics(
        long windowStyle,
        int winLeft,
        int winTop,
        int winRight,
        int winBottom,
        int monLeft,
        int monTop,
        int monRight,
        int monBottom)
    {
        const long WsMaximize = 0x01000000L;
        const long WsCaption = 0x00C00000L;    // WS_BORDER | WS_DLGFRAME（必须按位全匹配，避免误伤仅带 WS_BORDER 的全屏程序）
        const long WsThickFrame = 0x00040000L; // WS_SIZEBOX

        if (monRight <= monLeft || monBottom <= monTop)
            return false;

        bool hasCaption = (windowStyle & WsCaption) == WsCaption;
        bool isStandardChromeWindow =
            hasCaption ||
            ((windowStyle & WsMaximize) != 0 && (windowStyle & WsThickFrame) != 0);

        if (isStandardChromeWindow)
            return false;

        return winLeft <= monLeft &&
               winTop <= monTop &&
               winRight >= monRight &&
               winBottom >= monBottom;
    }

    private static bool AreLayoutsEquivalent(
        LayoutSnapshotModel baseline,
        IReadOnlyList<IconItemModel> currentIcons,
        int currentIconSize,
        int currentSpX,
        int currentSpY)
    {
        if (baseline.IconSize > 0 && currentIconSize > 0 && baseline.IconSize != currentIconSize)
            return false;
        if (baseline.Icons.Count != currentIcons.Count)
            return false;

        var map = baseline.Icons
            .Where(i => !string.IsNullOrEmpty(i.ParsingName))
            .GroupBy(i => i.ParsingName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var cur in currentIcons)
        {
            if (string.IsNullOrEmpty(cur.ParsingName) || !map.TryGetValue(cur.ParsingName, out var old))
                return false;
            if (Math.Abs(cur.X - old.X) > 4 || Math.Abs(cur.Y - old.Y) > 4)
                return false;
        }
        return true;
    }

    public static bool LooksLikeExplorerResetScramble(
        LayoutSnapshotModel previous,
        IReadOnlyList<IconItemModel> currentIcons,
        DisplayTopologyModel topo,
        int stepX,
        int stepY)
    {
        if (previous.Icons.Count < 8 || currentIcons.Count < 8) return false;
        var prevByParsing = previous.Icons
            .Where(i => !string.IsNullOrEmpty(i.ParsingName))
            .GroupBy(i => i.ParsingName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        int compared = 0, moved = 0;
        foreach (var cur in currentIcons)
        {
            if (string.IsNullOrEmpty(cur.ParsingName) || !prevByParsing.TryGetValue(cur.ParsingName, out var old))
                continue;
            compared++;
            if (Math.Abs(cur.X - old.X) > Math.Max(12, stepX / 3) || Math.Abs(cur.Y - old.Y) > Math.Max(12, stepY / 3))
                moved++;
        }

        if (compared < 8 || (double)moved / compared < 0.60) return false;

        var primary = topo.Monitors.FirstOrDefault(m => m.IsPrimary) ?? topo.Monitors.FirstOrDefault();
        if (primary == null) return false;
        var wa = primary.ClientWorkArea.Width > 0 ? primary.ClientWorkArea : primary.ClientBounds;
        int sx = Math.Max(40, stepX);
        int sy = Math.Max(40, stepY);
        int maxRows = Math.Max(1, wa.Height / sy);
        int expectedTightCols = (int)Math.Ceiling(currentIcons.Count / (double)maxRows) + 1;

        int inTightLeftBlock = currentIcons.Count(i =>
            i.X >= wa.Left && i.X < wa.Left + expectedTightCols * sx &&
            i.Y >= wa.Top && i.Y < wa.Bottom);

        return (double)inTightLeftBlock / currentIcons.Count >= 0.90;
    }

    private static DesktopEnvironmentProfile? FindProfileLocked(DisplayTopologyModel topo)
    {
        if (_store.Profiles.TryGetValue(topo.ProfileKey, out var exact))
            return exact;

        return _store.Profiles.Values.FirstOrDefault(p =>
                   string.Equals(p.GeometryFingerprint, topo.GeometryFingerprint, StringComparison.OrdinalIgnoreCase))
               ?? _store.Profiles.Values.FirstOrDefault(p =>
                   string.Equals(p.LegacyGeometryFingerprint, topo.LegacyGeometryFingerprint, StringComparison.OrdinalIgnoreCase));
    }

    private static void EnsureStoreLoadedLocked()
    {
        if (_storeLoaded) return;
        _storeLoaded = true;

        if (!File.Exists(ProfileStorePath))
        {
            _store = new DesktopLayoutProfileStore();
            return;
        }
        try
        {
            string json = File.ReadAllText(ProfileStorePath);
            _store = JsonSerializer.Deserialize<DesktopLayoutProfileStore>(json, JsonOptions)
                     ?? new DesktopLayoutProfileStore();
            _store.Profiles ??= new Dictionary<string, DesktopEnvironmentProfile>(StringComparer.OrdinalIgnoreCase);
            _store.PreRestoreUndoStack ??= [];
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ProfileMemory] 读取环境记忆档案失败，使用空档案 ({ProfileStorePath})", ex);
            _store = new DesktopLayoutProfileStore();
        }
    }

    private static void SaveStoreLocked()
    {
        try
        {
            string tempFile = ProfileStorePath + ".tmp";
            string json = JsonSerializer.Serialize(_store, JsonOptions);
            File.WriteAllText(tempFile, json);
            File.Move(tempFile, ProfileStorePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[ProfileMemory] 保存环境记忆档案失败 ({ProfileStorePath})", ex);
        }
    }
}