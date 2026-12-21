using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;

namespace RestoreDesktopIcons.Services;

[SupportedOSPlatform("windows6.0.6000")]
internal static class DesktopShellCsWin32Service
{
    private static readonly Guid CLSID_ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    private const uint FWF_AUTOARRANGE = 0x00000001u;
    private const uint FWF_SNAPTOGRID = 0x00000004u;

    private const uint SVSI_POSITIONITEM = 0x00000080u;
    private const uint SVSI_NOTAKEFOCUS = 0x40000000u;
    private const uint SVSI_NOSTATECHANGE = 0x80000000u;
    private const uint POSITION_FLAGS = SVSI_POSITIONITEM | SVSI_NOSTATECHANGE | SVSI_NOTAKEFOCUS;

    private const uint WM_COMMAND = 0x0111u;
    private const int CMD_DESKTOP_VIEW_SMALL = 28752;
    private const int CMD_DESKTOP_VIEW_MEDIUM = 28750;
    private const int CMD_DESKTOP_VIEW_LARGE = 28751;

    public static T ExecuteOnSta<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return action();

        T result = default!;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true,
            Name = "DesktopShellCom_STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured != null)
            ExceptionDispatchInfo.Capture(captured).Throw();

        return result;
    }

    public static unsafe bool TryGetDesktopFolderView(out IFolderView? folderView, out IFolderView2? folderView2, out int desktopHwnd)
    {
        return TryGetDesktopViews(out _, out _, out folderView, out folderView2, out desktopHwnd);
    }

    private static unsafe bool TryGetDesktopViews(
        out IShellView? shellView,
        out IShellView2? shellView2,
        out IFolderView? folderView,
        out IFolderView2? folderView2,
        out int desktopHwnd)
    {
        shellView = null;
        shellView2 = null;
        folderView = null;
        folderView2 = null;
        desktopHwnd = 0;

        try
        {
            Type? shellWindowsType = Type.GetTypeFromCLSID(CLSID_ShellWindows);
            if (shellWindowsType == null) return false;

            var shellWindows = (IShellWindows)Activator.CreateInstance(shellWindowsType)!;
            object loc = 0;
            object locRoot = Type.Missing;

            object dispObj = shellWindows.FindWindowSW(
                in loc,
                in locRoot,
                ShellWindowTypeConstants.SWC_DESKTOP,
                out desktopHwnd,
                ShellWindowFindWindowOptions.SWFO_NEEDDISPATCH);

            if (dispObj is not Windows.Win32.System.Com.IServiceProvider sp) return false;

            sp.QueryService<IShellBrowser>(in SID_STopLevelBrowser, out var browser);
            if (browser == null) return false;

            browser.QueryActiveShellView(out var viewObj);
            if (viewObj == null) return false;

            shellView = viewObj;
            shellView2 = viewObj as IShellView2;
            folderView = viewObj as IFolderView;
            folderView2 = viewObj as IFolderView2;

            return folderView != null;
        }
        catch (Exception ex)
        {
            AppLogger.Error("TryGetDesktopViews 连接 Windows 桌面 Shell COM 视图失败", ex);
            return false;
        }
    }

    public static unsafe IntPtr GetDesktopViewHwnd()
    {
        return ExecuteOnSta(() =>
        {
            try
            {
                if (TryGetDesktopViews(out var viewObj, out _, out _, out _, out int dtHwnd))
                {
                    if (viewObj != null)
                    {
                        HWND hwnd = default;
                        viewObj.GetWindow(&hwnd);
                        if (hwnd != HWND.Null)
                        {
                            AppLogger.Info($"[COM] 成功通过 IShellView::GetWindow 获取桌面句柄: 0x{(IntPtr)hwnd.Value:X}");
                            return (IntPtr)hwnd.Value;
                        }
                    }

                    if (dtHwnd != 0)
                    {
                        AppLogger.Info($"[COM] 成功通过 FindWindowSW 获取桌面句柄: 0x{dtHwnd:X}");
                        return (IntPtr)dtHwnd;
                    }
                }
            }
            catch (COMException comEx) when ((uint)comEx.HResult == 0x8001010D)
            {
            }
            catch (Exception ex)
            {
                AppLogger.Warn("通过 COM 获取桌面 ShellView HWND 异常", ex);
            }
            return IntPtr.Zero;
        });
    }

    public static unsafe bool IsAutoArrangeEnabled()
    {
        return ExecuteOnSta(() =>
        {
            if (TryGetDesktopViews(out var sv, out _, out _, out var fv2, out _))
            {
                uint? liveFlags = TryReadFolderFlags(fv2, sv);
                if (liveFlags.HasValue)
                {
                    return (liveFlags.Value & FWF_AUTOARRANGE) != 0;
                }
            }

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Bags\1\Desktop");
                if (key?.GetValue("FFlags") is int fflags)
                {
                    return (fflags & (int)FWF_AUTOARRANGE) != 0;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"通过注册表检查自动排列失败: {ex.Message}");
            }

            return false;
        });
    }

    /// <summary>
    /// 轻量级实时桌面图标快照（仅读 ParsingName + 坐标 + IconSize，不解析 .lnk 文件、零磁盘 I/O，用于判断快照是否等于当前桌面）
    /// </summary>
    public static unsafe (List<(string ParsingName, string DisplayName, int X, int Y)> Icons, int IconSize) CaptureLivePositionsLightweight()
    {
        return ExecuteOnSta(() =>
        {
            var list = new List<(string ParsingName, string DisplayName, int X, int Y)>();
            int iconSize = 0;

            if (!TryGetDesktopViews(out _, out _, out var folderView, out var fv2, out _) || folderView == null)
                return (list, iconSize);

            try
            {
                folderView.GetCurrentViewMode(out uint viewMode);
                (_, iconSize) = TryReadViewModeAndIconSize(fv2, viewMode);

                folderView.ItemCount(_SVGIO.SVGIO_ALLVIEW, out int count);
                if (count == 0) folderView.ItemCount(_SVGIO.SVGIO_BACKGROUND, out count);

                Guid shellItemGuid = typeof(IShellItem).GUID;
                for (int i = 0; i < count; i++)
                {
                    ITEMIDLIST* pidl = null;
                    folderView.Item(i, &pidl);
                    if (pidl == null) continue;

                    try
                    {
                        Point pt = default;
                        folderView.GetItemPosition(pidl, &pt);

                        string parsing = string.Empty;
                        string display = string.Empty;
                        if (PInvoke.SHCreateItemFromIDList(pidl, &shellItemGuid, out object shellItemObj) == 0 &&
                            shellItemObj is IShellItem shellItem)
                        {
                            shellItem.GetDisplayName(SIGDN.SIGDN_DESKTOPABSOLUTEPARSING, out PWSTR pszParsing);
                            if (pszParsing.Value != null)
                            {
                                parsing = pszParsing.ToString();
                                PInvoke.CoTaskMemFree(pszParsing.Value);
                            }

                            if (string.IsNullOrEmpty(parsing))
                            {
                                shellItem.GetDisplayName(SIGDN.SIGDN_NORMALDISPLAY, out PWSTR pszDisplay);
                                if (pszDisplay.Value != null)
                                {
                                    display = pszDisplay.ToString();
                                    PInvoke.CoTaskMemFree(pszDisplay.Value);
                                }
                            }
                        }

                        list.Add((parsing, display, pt.X, pt.Y));
                    }
                    finally
                    {
                        PInvoke.CoTaskMemFree(pidl);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"CaptureLivePositionsLightweight 异常: {ex.Message}");
            }

            return (list, iconSize);
        });
    }

    public static unsafe int MoveIconsFromSecondaryToPrimary(int offsetY = 0)
    {
        return ExecuteOnSta(() =>
        {
            if (!TryGetDesktopViews(out var shellView, out var shellView2, out var fv, out var fv2, out _) || fv == null)
            {
                AppLogger.Error("MoveIconsFromSecondaryToPrimary: 无法获取 Desktop FolderView");
                return 0;
            }

            fv.ItemCount(_SVGIO.SVGIO_ALLVIEW, out int count);
            if (count == 0) fv.ItemCount(_SVGIO.SVGIO_BACKGROUND, out count);
            AppLogger.Info($"MoveIconsFromSecondaryToPrimary: 找到 {count} 个桌面项目，开始执行副屏图标归巢...");
            if (count == 0) return 0;

            var topology = TopologyService.GetCurrentTopology();
            var primaryMon = topology.Monitors.FirstOrDefault(m => m.IsPrimary) ?? topology.Monitors.FirstOrDefault();
            if (primaryMon == null) return 0;

            var primaryWa = primaryMon.ClientWorkArea.Width > 0 ? primaryMon.ClientWorkArea : primaryMon.WorkArea;

            Point spacingPt = default;
            fv.GetSpacing(&spacingPt);
            int stepX = spacingPt.X > 20 ? spacingPt.X : 80;
            int stepY = spacingPt.Y > 20 ? spacingPt.Y : 80;

            var allAllocatedPidls = new List<IntPtr>(count);
            try
            {
                var primaryPts = new List<Point>();
                var candidateSecondaryItems = new List<(IntPtr Pidl, Point Pt)>();

                for (int i = 0; i < count; i++)
                {
                    ITEMIDLIST* pidl = null;
                    fv.Item(i, &pidl);
                    if (pidl == null) continue;

                    allAllocatedPidls.Add((IntPtr)pidl);

                    Point pt = default;
                    fv.GetItemPosition(pidl, &pt);

                    bool isOnPrimary = pt.X >= primaryWa.Left && pt.X < primaryWa.Right - Math.Min(48, stepX / 2) &&
                                       pt.Y >= primaryWa.Top && pt.Y < primaryWa.Bottom - Math.Min(48, stepY / 2);

                    if (isOnPrimary)
                        primaryPts.Add(pt);
                    else
                        candidateSecondaryItems.Add(((IntPtr)pidl, pt));
                }

                if (candidateSecondaryItems.Count == 0)
                {
                    AppLogger.Info("MoveIconsFromSecondaryToPrimary: 所有图标均已落于主屏幕内，无需归巢移动。");
                    return 0;
                }

                int offX = primaryPts.Count > 0
                    ? primaryPts.Select(p => Math.Max(0, (p.X - primaryWa.Left) % stepX)).GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key
                    : 22;
                int offY = primaryPts.Count > 0
                    ? primaryPts.Select(p => Math.Max(0, (p.Y - primaryWa.Top) % stepY)).GroupBy(y => y).OrderByDescending(g => g.Count()).First().Key
                    : 2;

                int maxCols = Math.Max(1, (Math.Max(stepX, primaryWa.Width - offX) + stepX / 5) / stepX);
                int maxRows = Math.Max(1, (Math.Max(stepY, primaryWa.Height - offY) + stepY / 5) / stepY);

                var occupiedCells = new HashSet<(int Col, int Row)>();
                foreach (var pt in primaryPts)
                {
                    int c = Math.Clamp((int)Math.Round((pt.X - primaryWa.Left - offX) / (double)stepX), 0, maxCols - 1);
                    int r = Math.Clamp((int)Math.Round((pt.Y - primaryWa.Top - offY) / (double)stepY), 0, maxRows - 1);
                    occupiedCells.Add((c, r));
                }

                var moves = new List<PlannedIconMove>(candidateSecondaryItems.Count);
                foreach (var (pidl, pt) in candidateSecondaryItems)
                {
                    int col = Math.Clamp((int)Math.Round((pt.X - primaryWa.Left - offX) / (double)stepX), 0, maxCols - 1);
                    int row = Math.Clamp((int)Math.Round((pt.Y - primaryWa.Top - offY) / (double)stepY), 0, maxRows - 1);

                    int totalSlots = maxCols * maxRows;
                    for (int tried = 0; tried < totalSlots; tried++)
                    {
                        if (!occupiedCells.Contains((col, row))) break;
                        row++;
                        if (row >= maxRows)
                        {
                            row = 0;
                            col = (col + 1) % maxCols;
                        }
                    }

                    occupiedCells.Add((col, row));
                    int targetX = primaryWa.Left + offX + col * stepX;
                    int targetY = primaryWa.Top + offY + row * stepY;

                    moves.Add(new PlannedIconMove(pidl, string.Empty, pt.X, pt.Y, targetX, targetY, true, true, 0));
                    AppLogger.Info($"  Icon: 原始 (X={pt.X}, Y={pt.Y}) -> 主屏安全归巢 (X={targetX}, Y={targetY})");
                }

                if (moves.Count > 0)
                {
                    ApplyMovesWithGuard(fv, fv2, shellView, shellView2, moves, currentTopology: topology, liveStepX: stepX, liveStepY: stepY);
                }

                AppLogger.Info($"MoveIconsFromSecondaryToPrimary: 完成归巢移动，共处理 {moves.Count} 个图标");
                return moves.Count;
            }
            finally
            {
                foreach (var p in allAllocatedPidls)
                    PInvoke.CoTaskMemFree((void*)p);
            }
        });
    }

    public static (List<IconItemModel> Icons, uint ViewMode, int SpacingX, int SpacingY) CaptureDesktopIcons()
    {
        var full = CaptureDesktopIconsFull();
        return (full.Icons, full.ViewMode, full.SpacingX, full.SpacingY);
    }

    public static unsafe (List<IconItemModel> Icons, uint ViewMode, int IconSize, int SpacingX, int SpacingY, uint? FolderFlags) CaptureDesktopIconsFull()
    {
        return ExecuteOnSta(() =>
        {
            var result = new List<IconItemModel>();
            uint viewMode = 1;
            int iconSize = 0;
            int spacingX = 0;
            int spacingY = 0;
            uint? folderFlags = null;

            if (!TryGetDesktopViews(out var shellView, out _, out var folderView, out var fv2, out _) || folderView == null)
                return (result, viewMode, iconSize, spacingX, spacingY, folderFlags);

            try
            {
                folderView.GetCurrentViewMode(out viewMode);
                (uint vmWithSize, int detectedIconSize) = TryReadViewModeAndIconSize(fv2, viewMode);
                if (vmWithSize > 0) viewMode = vmWithSize;
                iconSize = detectedIconSize;
                folderFlags = TryReadFolderFlags(fv2, shellView);

                Point spacingPt = default;
                folderView.GetSpacing(&spacingPt);
                spacingX = spacingPt.X;
                spacingY = spacingPt.Y;

                folderView.ItemCount(_SVGIO.SVGIO_ALLVIEW, out int count);
                if (count == 0) folderView.ItemCount(_SVGIO.SVGIO_BACKGROUND, out count);

                for (int i = 0; i < count; i++)
                {
                    ITEMIDLIST* pidl = null;
                    folderView.Item(i, &pidl);
                    if (pidl == null) continue;

                    try
                    {
                        var desc = ReadLiveDescriptor(folderView, pidl);
                        result.Add(new IconItemModel
                        {
                            DisplayName = desc.DisplayName,
                            ParsingName = desc.ParsingName,
                            PidlBase64 = desc.PidlBase64,
                            ShortcutTarget = desc.ShortcutTarget,
                            X = desc.CurrentX,
                            Y = desc.CurrentY
                        });
                    }
                    finally
                    {
                        PInvoke.CoTaskMemFree(pidl);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("CaptureDesktopIconsFull 抓取桌面图标发生异常", ex);
            }

            return (result, viewMode, iconSize, spacingX, spacingY, folderFlags);
        });
    }

    public static unsafe (int RestoredCount, int ClampedCount, string Message) RestoreDesktopIcons(
        LayoutSnapshotModel snapshot,
        DisplayTopologyModel currentTopology)
    {
        return ExecuteOnSta(() =>
        {
            if (!TryGetDesktopViews(out var shellView, out var shellView2, out var folderView, out var fv2, out int desktopHwnd) || folderView == null)
            {
                AppLogger.Error("[Restore] 无法连接到 Windows 桌面 Shell 视图。");
                return (0, 0, "无法连接到 Windows 桌面 Shell 视图。");
            }

            uint? liveFlags = TryReadFolderFlags(fv2, shellView);
            if (liveFlags.HasValue && (liveFlags.Value & FWF_AUTOARRANGE) != 0)
            {
                AppLogger.Warn("[Restore] 桌面已开启自动排列图标，已中止恢复。");
                return (0, 0, "桌面已开启【自动排列图标】！请先右键桌面 -> 查看 -> 取消勾选【自动排列图标】再执行恢复。");
            }

            bool iconSizeRestored = false;
            if (snapshot.IconSize > 0)
            {
                iconSizeRestored = TryRestoreIconSizeAndViewMode(fv2, folderView, snapshot.ViewMode, snapshot.IconSize, desktopHwnd);
                if (iconSizeRestored)
                {
                    WaitForSpacingSettled(folderView, snapshot.GridSpacingX, snapshot.GridSpacingY, maxWaitMs: 350);
                }
            }
            else if (snapshot.ViewMode > 0)
            {
                try
                {
                    folderView.GetCurrentViewMode(out uint currentMode);
                    if (currentMode != snapshot.ViewMode)
                    {
                        folderView.SetCurrentViewMode(snapshot.ViewMode);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"[Restore] 同步桌面图标视图模式失败 (ViewMode: {snapshot.ViewMode})", ex);
                }
            }

            Point liveSpacing = default;
            folderView.GetSpacing(&liveSpacing);

            folderView.ItemCount(_SVGIO.SVGIO_ALLVIEW, out int currentCount);
            if (currentCount == 0) folderView.ItemCount(_SVGIO.SVGIO_BACKGROUND, out currentCount);

            var liveItems = new List<LiveDesktopIconDescriptor>(currentCount);
            for (int i = 0; i < currentCount; i++)
            {
                ITEMIDLIST* pidl = null;
                folderView.Item(i, &pidl);
                if (pidl == null) continue;
                liveItems.Add(ReadLiveDescriptor(folderView, pidl));
            }

            try
            {
                var plan = DesktopLayoutCoordinateMapper.BuildRestorePlan(
                    snapshot,
                    currentTopology,
                    liveItems,
                    liveSpacing.X,
                    liveSpacing.Y);

                if (plan.MatchedCount == 0)
                {
                    AppLogger.Warn($"[Restore] 快照「{snapshot.Name}」未匹配到当前桌面的任何图标（实时图标={liveItems.Count}）。");
                    return (0, 0, "未在当前桌面上找到快照中记录的任何图标。");
                }

                int liveStepX = liveSpacing.X > 20 ? liveSpacing.X : (snapshot.GridSpacingX > 20 ? snapshot.GridSpacingX : 80);
                int liveStepY = liveSpacing.Y > 20 ? liveSpacing.Y : (snapshot.GridSpacingY > 20 ? snapshot.GridSpacingY : 80);

                var (exactMatched, driftedItems) = ApplyMovesWithGuard(
                    folderView,
                    fv2,
                    shellView,
                    shellView2,
                    plan.Moves,
                    currentTopology,
                    liveStepX,
                    liveStepY);

                AppLogger.Info(
                    $"[Restore] 快照「{snapshot.Name}」恢复完成 | {plan.TopologyMappingSummary} | " +
                    $"IconSize={snapshot.IconSize}(已还原={iconSizeRestored}) | LiveGrid={liveSpacing.X}x{liveSpacing.Y} | " +
                    $"匹配={plan.MatchedCount}/{snapshot.Icons.Count} | 精确落位={exactMatched}/{plan.MatchedCount} | " +
                    $"跨屏/吸附={plan.RemappedOrClampedCount} | 挡路新图标让位={plan.RelocatedNewIconCount} | 残余偏移={driftedItems.Count}");

                if (driftedItems.Count > 0)
                {
                    foreach (var d in driftedItems.Take(8))
                    {
                        AppLogger.Warn($"[Restore] 回读仍有偏移: '{d.Move.DisplayName}' 目标=({d.Move.TargetX},{d.Move.TargetY}) 实际=({d.ActualX},{d.ActualY})");
                    }
                }

                string msg = $"成功恢复 {plan.MatchedCount} 个桌面图标（回读校验 {exactMatched}/{plan.MatchedCount} 精确落位）！";
                if (iconSizeRestored)
                {
                    msg += $" [图标尺寸已同步为 {snapshot.IconSize}px]";
                }
                if (plan.RemappedOrClampedCount > 0)
                {
                    msg += $" [跨分辨率/防越界自适应 {plan.RemappedOrClampedCount} 个]";
                }
                if (plan.RelocatedNewIconCount > 0)
                {
                    msg += $" [已自动挪开挡路新图标 {plan.RelocatedNewIconCount} 个]";
                }

                return (plan.MatchedCount, plan.RemappedOrClampedCount, msg);
            }
            catch (Exception ex)
            {
                AppLogger.Error("RestoreDesktopIcons 恢复桌面图标坐标时发生异常", ex);
                return (0, 0, $"恢复桌面图标发生异常: {ex.Message}");
            }
            finally
            {
                foreach (var item in liveItems)
                {
                    PInvoke.CoTaskMemFree((void*)item.Pidl);
                }
            }
        });
    }

    private static unsafe LiveDesktopIconDescriptor ReadLiveDescriptor(IFolderView folderView, ITEMIDLIST* pidl)
    {
        Point pt = default;
        folderView.GetItemPosition(pidl, &pt);

        string displayName = string.Empty;
        string parsingName = string.Empty;
        string? pidlBase64 = null;
        string? shortcutTarget = null;

        Guid shellItemGuid = typeof(IShellItem).GUID;
        if (PInvoke.SHCreateItemFromIDList(pidl, &shellItemGuid, out object shellItemObj) == 0 &&
            shellItemObj is IShellItem shellItem)
        {
            shellItem.GetDisplayName(SIGDN.SIGDN_NORMALDISPLAY, out PWSTR pszDisplay);
            if (pszDisplay.Value != null)
            {
                displayName = pszDisplay.ToString();
                PInvoke.CoTaskMemFree(pszDisplay.Value);
            }

            shellItem.GetDisplayName(SIGDN.SIGDN_DESKTOPABSOLUTEPARSING, out PWSTR pszParsing);
            if (pszParsing.Value != null)
            {
                parsingName = pszParsing.ToString();
                PInvoke.CoTaskMemFree(pszParsing.Value);
            }
        }

        uint pidlSize = PInvoke.ILGetSize(pidl);
        if (pidlSize > 0)
        {
            byte[] bytes = new byte[pidlSize];
            Marshal.Copy((IntPtr)pidl, bytes, 0, (int)pidlSize);
            pidlBase64 = Convert.ToBase64String(bytes);
        }

        if (!string.IsNullOrEmpty(parsingName) && parsingName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            shortcutTarget = ShortcutResolver.ResolveShortcutTarget(parsingName);
        }

        return new LiveDesktopIconDescriptor((IntPtr)pidl, displayName, parsingName, pidlBase64, shortcutTarget, pt.X, pt.Y);
    }

    private static unsafe uint? TryReadFolderFlags(IFolderView2? fv2, IShellView? shellView)
    {
        if (fv2 != null)
        {
            try
            {
                fv2.GetCurrentFolderFlags(out uint flags);
                return flags;
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"[Shell] IFolderView2.GetCurrentFolderFlags 失败: {ex.Message}");
            }
        }

        if (shellView != null)
        {
            try
            {
                FOLDERSETTINGS fs = default;
                shellView.GetCurrentInfo(&fs);
                return fs.fFlags;
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"[Shell] IShellView.GetCurrentInfo 失败: {ex.Message}");
            }
        }

        return null;
    }

    private static unsafe (uint ViewMode, int IconSize) TryReadViewModeAndIconSize(IFolderView2? fv2, uint fallbackViewMode)
    {
        if (fv2 != null)
        {
            try
            {
                FOLDERVIEWMODE fvm = default;
                fv2.GetViewModeAndIconSize(&fvm, out int size);
                if (size > 0)
                {
                    return ((uint)fvm, size);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"[Shell] IFolderView2.GetViewModeAndIconSize 失败: {ex.Message}");
            }
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Bags\1\Desktop");
            if (key?.GetValue("IconSize") is int regSize && regSize > 0)
            {
                return (fallbackViewMode, regSize);
            }
        }
        catch { }

        return (fallbackViewMode, 0);
    }

    private static unsafe bool TryRestoreIconSizeAndViewMode(
        IFolderView2? fv2,
        IFolderView folderView,
        uint targetViewMode,
        int targetIconSize,
        int desktopHwnd)
    {
        if (targetIconSize <= 0) return false;
        uint effectiveMode = targetViewMode > 0 ? targetViewMode : 1u;

        if (fv2 != null)
        {
            try
            {
                FOLDERVIEWMODE curMode = default;
                fv2.GetViewModeAndIconSize(&curMode, out int curSize);
                if ((uint)curMode == effectiveMode && curSize == targetIconSize)
                {
                    return false;
                }

                fv2.SetViewModeAndIconSize((FOLDERVIEWMODE)effectiveMode, targetIconSize);
                AppLogger.Info($"[Restore] 已通过 IFolderView2 还原桌面图标尺寸: ViewMode={effectiveMode}, IconSize {curSize}px -> {targetIconSize}px");
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[Restore] IFolderView2.SetViewModeAndIconSize({effectiveMode}, {targetIconSize}) 失败，尝试降级", ex);
            }
        }

        try
        {
            if (desktopHwnd != 0)
            {
                int cmdId = targetIconSize <= 36 ? CMD_DESKTOP_VIEW_SMALL
                          : targetIconSize <= 72 ? CMD_DESKTOP_VIEW_MEDIUM
                          : CMD_DESKTOP_VIEW_LARGE;
                PInvoke.SendMessage(new HWND((nint)desktopHwnd), WM_COMMAND, (WPARAM)(nuint)cmdId, (LPARAM)0);
                AppLogger.Info($"[Restore] 已通过 WM_COMMAND({cmdId}) 降级同步桌面图标尺寸档位 (目标={targetIconSize}px)");
                return true;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[Restore] 降级同步桌面图标尺寸失败", ex);
        }

        return false;
    }

    private static unsafe void WaitForSpacingSettled(IFolderView folderView, int expectedX, int expectedY, int maxWaitMs)
    {
        int waited = 0;
        while (waited < maxWaitMs)
        {
            Thread.Sleep(50);
            waited += 50;
            Point sp = default;
            folderView.GetSpacing(&sp);
            if (expectedX > 20 && expectedY > 20 &&
                Math.Abs(sp.X - expectedX) <= 2 && Math.Abs(sp.Y - expectedY) <= 2)
            {
                break;
            }
        }
    }

    private static unsafe (int ExactMatchedCount, List<(PlannedIconMove Move, int ActualX, int ActualY)> Drifted) ApplyMovesWithGuard(
        IFolderView folderView,
        IFolderView2? fv2,
        IShellView? shellView,
        IShellView2? shellView2,
        List<PlannedIconMove> moves,
        DisplayTopologyModel currentTopology,
        int liveStepX,
        int liveStepY)
    {
        if (moves.Count == 0) return (0, []);

        uint? flagsBefore = TryReadFolderFlags(fv2, shellView);
        bool hadSnapToGrid = flagsBefore.HasValue && (flagsBefore.Value & FWF_SNAPTOGRID) != 0;
        bool temporarilyDisabledSnap = false;
        bool disabledRedraw = false;

        try
        {
            if (fv2 != null)
            {
                try
                {
                    fv2.SetRedraw((BOOL)false);
                    disabledRedraw = true;
                }
                catch { }

                if (hadSnapToGrid)
                {
                    try
                    {
                        fv2.SetCurrentFolderFlags(FWF_SNAPTOGRID, 0);
                        temporarilyDisabledSnap = true;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Debug($"[Restore] 临时关闭 FWF_SNAPTOGRID 失败，将启用两阶段空位暂存: {ex.Message}");
                    }
                }
            }

            if (hadSnapToGrid && !temporarilyDisabledSnap)
            {
                RunTwoPhaseStaging(folderView, shellView2, moves, currentTopology, liveStepX, liveStepY);
            }

            ExecuteBatchPosition(folderView, moves, POSITION_FLAGS);

            var drifted = VerifyPositions(folderView, moves, tolerancePx: 4);

            if (drifted.Count > 0)
            {
                AppLogger.Warn($"[Restore] Pass 1 后检测到 {drifted.Count} 个图标偏移，启动逐项补救...");
                ExecuteSingleItemRetry(folderView, shellView2, drifted.Select(d => d.Move).ToList(), POSITION_FLAGS);
                drifted = VerifyPositions(folderView, moves, tolerancePx: 4);
            }

            if (drifted.Count > 0)
            {
                AppLogger.Warn($"[Restore] Pass 2 后仍有 {drifted.Count} 个图标偏移，执行空位中转二次补救...");
                var driftedMoves = drifted.Select(d => d.Move).ToList();
                RunTwoPhaseStaging(folderView, shellView2, driftedMoves, currentTopology, liveStepX, liveStepY);
                ExecuteSingleItemRetry(folderView, shellView2, driftedMoves, SVSI_POSITIONITEM | SVSI_NOTAKEFOCUS);
                drifted = VerifyPositions(folderView, moves, tolerancePx: 4);
            }

            int matchedTotal = moves.Count(m => m.IsMatchedFromSnapshot);
            int matchedDrifted = drifted.Count(d => d.Move.IsMatchedFromSnapshot);
            return (Math.Max(0, matchedTotal - matchedDrifted), drifted);
        }
        finally
        {
            if (fv2 != null)
            {
                if (temporarilyDisabledSnap)
                {
                    try { fv2.SetCurrentFolderFlags(FWF_SNAPTOGRID, FWF_SNAPTOGRID); } catch { }
                }
                if (disabledRedraw)
                {
                    try { fv2.SetRedraw((BOOL)true); } catch { }
                }
            }

            bool savedViewState = false;
            if (shellView != null)
            {
                try
                {
                    shellView.SaveViewState();
                    savedViewState = true;
                }
                catch (Exception ex)
                {
                    AppLogger.Debug($"[Restore] IShellView.SaveViewState 失败: {ex.Message}");
                }
            }

            if (!savedViewState)
            {
                PInvoke.SHChangeNotify(SHCNE_ID.SHCNE_ASSOCCHANGED, SHCNF_FLAGS.SHCNF_FLUSHNOWAIT, null, null);
            }
        }
    }

    private static unsafe void ExecuteBatchPosition(IFolderView folderView, IReadOnlyList<PlannedIconMove> moves, uint flags)
    {
        int total = moves.Count;
        if (total == 0) return;

        var apidlList = new ITEMIDLIST*[total];
        var aptList = new Point[total];
        for (int i = 0; i < total; i++)
        {
            apidlList[i] = (ITEMIDLIST*)moves[i].Pidl;
            aptList[i] = new Point(moves[i].TargetX, moves[i].TargetY);
        }

        fixed (ITEMIDLIST** pApidl = apidlList)
        fixed (Point* pApt = aptList)
        {
            folderView.SelectAndPositionItems((uint)total, pApidl, pApt, flags);
        }
    }

    private static unsafe void ExecuteSingleItemRetry(
        IFolderView folderView,
        IShellView2? shellView2,
        IReadOnlyList<PlannedIconMove> moves,
        uint flags)
    {
        foreach (var move in moves)
        {
            var pidl = (ITEMIDLIST*)move.Pidl;
            var pt = new Point(move.TargetX, move.TargetY);

            bool applied = false;
            if (shellView2 != null)
            {
                try
                {
                    shellView2.SelectAndPositionItem(pidl, flags, &pt);
                    applied = true;
                }
                catch { }
            }

            if (!applied)
            {
                ITEMIDLIST* singlePidl = pidl;
                folderView.SelectAndPositionItems(1, &singlePidl, &pt, flags);
            }
        }
    }

    private static unsafe void RunTwoPhaseStaging(
        IFolderView folderView,
        IShellView2? shellView2,
        IReadOnlyList<PlannedIconMove> moves,
        DisplayTopologyModel currentTopology,
        int stepX,
        int stepY)
    {
        var primary = currentTopology.Monitors.FirstOrDefault(m => m.IsPrimary) ?? currentTopology.Monitors.FirstOrDefault();
        if (primary == null) return;
        var wa = primary.ClientWorkArea.Width > 0 ? primary.ClientWorkArea : primary.WorkArea;

        int cols = Math.Max(1, wa.Width / Math.Max(40, stepX));
        int rows = Math.Max(1, wa.Height / Math.Max(40, stepY));

        var forbidden = new HashSet<(int Col, int Row)>();
        foreach (var m in moves)
        {
            forbidden.Add(((m.TargetX - wa.Left) / Math.Max(40, stepX), (m.TargetY - wa.Top) / Math.Max(40, stepY)));
            forbidden.Add(((m.CurrentX - wa.Left) / Math.Max(40, stepX), (m.CurrentY - wa.Top) / Math.Max(40, stepY)));
        }

        var freeStagingPts = new Queue<Point>();
        for (int c = cols - 1; c >= 0 && freeStagingPts.Count < moves.Count; c--)
        {
            for (int r = rows - 1; r >= 0 && freeStagingPts.Count < moves.Count; r--)
            {
                if (!forbidden.Contains((c, r)))
                {
                    freeStagingPts.Enqueue(new Point(wa.Left + 22 + c * stepX, wa.Top + 2 + r * stepY));
                }
            }
        }

        var stagingMoves = new List<PlannedIconMove>();
        foreach (var m in moves)
        {
            if (Math.Abs(m.CurrentX - m.TargetX) <= 4 && Math.Abs(m.CurrentY - m.TargetY) <= 4)
                continue;
            if (freeStagingPts.Count == 0) break;
            var pt = freeStagingPts.Dequeue();
            stagingMoves.Add(m with { TargetX = pt.X, TargetY = pt.Y });
        }

        if (stagingMoves.Count > 0)
        {
            ExecuteSingleItemRetry(folderView, shellView2, stagingMoves, POSITION_FLAGS);
        }
    }

    private static unsafe List<(PlannedIconMove Move, int ActualX, int ActualY)> VerifyPositions(
        IFolderView folderView,
        IReadOnlyList<PlannedIconMove> moves,
        int tolerancePx)
    {
        var drifted = new List<(PlannedIconMove, int, int)>();
        foreach (var m in moves)
        {
            Point actual = default;
            try
            {
                folderView.GetItemPosition((ITEMIDLIST*)m.Pidl, &actual);
                if (Math.Abs(actual.X - m.TargetX) > tolerancePx || Math.Abs(actual.Y - m.TargetY) > tolerancePx)
                {
                    drifted.Add((m, actual.X, actual.Y));
                }
            }
            catch
            {
                drifted.Add((m, int.MinValue, int.MinValue));
            }
        }
        return drifted;
    }
}