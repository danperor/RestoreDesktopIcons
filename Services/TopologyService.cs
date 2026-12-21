using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RestoreDesktopIcons.Models;
using Windows.Win32;
using Windows.Win32.Devices.Display;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace RestoreDesktopIcons.Services;

[SupportedOSPlatform("windows6.0.6000")]
public static class TopologyService
{
    private readonly record struct HardwareMonitorMeta(string HardwareId, string FriendlyName);

    public static unsafe DisplayTopologyModel GetCurrentTopology()
    {
        int vx = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
        int vy = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
        int vcx = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
        int vcy = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN);

        var virtualScreen = new RectModel(vx, vy, vx + vcx, vy + vcy);
        var monitors = new List<MonitorInfoModel>();
        var hwLookup = QueryActiveMonitorHardwareMetadata();

        try
        {
            PInvoke.EnumDisplayMonitors(default, null, (hMonitor, hdc, lprc, lParam) =>
            {
                var mi = new MONITORINFOEXW();
                mi.monitorInfo.cbSize = (uint)sizeof(MONITORINFOEXW);

                if (PInvoke.GetMonitorInfo(hMonitor, (MONITORINFO*)&mi))
                {
                    string devName = mi.szDevice.ToString();
                    bool isPrimary = (mi.monitorInfo.dwFlags & 1) != 0;

                    uint dpiX = 96;
                    uint dpiY = 96;
                    try
                    {
                        if (OperatingSystem.IsWindowsVersionAtLeast(8, 1))
                        {
                            // 必须使用 MDT_EFFECTIVE_DPI (=0)，不可用 MDT_ANGULAR_DPI
                            if (PInvoke.GetDpiForMonitor(hMonitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint dx, out uint dy).Succeeded &&
                                dx > 0 && dy > 0)
                            {
                                dpiX = dx;
                                dpiY = dy;
                            }
                        }

                    }
                    catch { }

                    hwLookup.TryGetValue(devName, out var hwMeta);

                    var bounds = new RectModel(
                        mi.monitorInfo.rcMonitor.left,
                        mi.monitorInfo.rcMonitor.top,
                        mi.monitorInfo.rcMonitor.right,
                        mi.monitorInfo.rcMonitor.bottom);

                    var workArea = new RectModel(
                        mi.monitorInfo.rcWork.left,
                        mi.monitorInfo.rcWork.top,
                        mi.monitorInfo.rcWork.right,
                        mi.monitorInfo.rcWork.bottom);

                    var clientBounds = new RectModel(
                        bounds.Left - vx,
                        bounds.Top - vy,
                        bounds.Right - vx,
                        bounds.Bottom - vy);

                    var clientWorkArea = new RectModel(
                        workArea.Left - vx,
                        workArea.Top - vy,
                        workArea.Right - vx,
                        workArea.Bottom - vy);

                    monitors.Add(new MonitorInfoModel
                    {
                        DeviceName = devName,
                        IsPrimary = isPrimary,
                        HardwareId = hwMeta.HardwareId ?? string.Empty,
                        FriendlyName = hwMeta.FriendlyName ?? string.Empty,
                        DpiX = dpiX,
                        DpiY = dpiY,
                        Bounds = bounds,
                        WorkArea = workArea,
                        ClientBounds = clientBounds,
                        ClientWorkArea = clientWorkArea
                    });
                }
                return true;
            }, 0);

            monitors.Sort((a, b) =>
            {
                int cmp = b.IsPrimary.CompareTo(a.IsPrimary);
                if (cmp != 0) return cmp;
                cmp = a.Bounds.Left.CompareTo(b.Bounds.Left);
                return cmp != 0 ? cmp : a.Bounds.Top.CompareTo(b.Bounds.Top);
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("获取显示器拓扑结构发生异常", ex);
        }

        return new DisplayTopologyModel
        {
            VirtualScreen = virtualScreen,
            Monitors = monitors
        };
    }

    /// <summary>
    /// 通过 QueryDisplayConfig 映射 GDI 设备名 (\\.\DISPLAY1) 到物理 EDID 标识与友好名称
    /// </summary>
    private static unsafe Dictionary<string, HardwareMonitorMeta> QueryActiveMonitorHardwareMetadata()
    {
        var map = new Dictionary<string, HardwareMonitorMeta>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) return map;

        try
        {
            const QUERY_DISPLAY_CONFIG_FLAGS flags = QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS;
            uint pathCount = 0;
            uint modeCount = 0;
            WIN32_ERROR err = PInvoke.GetDisplayConfigBufferSizes(flags, out pathCount, out modeCount);
            if (err != WIN32_ERROR.ERROR_SUCCESS || pathCount == 0) return map;

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            fixed (DISPLAYCONFIG_PATH_INFO* pPaths = paths)
            fixed (DISPLAYCONFIG_MODE_INFO* pModes = modes)
            {
                err = PInvoke.QueryDisplayConfig(
                    flags,
                    &pathCount,
                    pPaths,
                    &modeCount,
                    pModes,
                    (DISPLAYCONFIG_TOPOLOGY_ID*)null);
            }
            if (err != WIN32_ERROR.ERROR_SUCCESS) return map;

            for (int i = 0; i < pathCount; i++)
            {
                var path = paths[i];

                var srcName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                srcName.header.type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                srcName.header.size = (uint)sizeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME);
                srcName.header.adapterId = path.sourceInfo.adapterId;
                srcName.header.id = path.sourceInfo.id;

                if (PInvoke.DisplayConfigGetDeviceInfo(&srcName.header) != 0) continue;
                string gdiDevice = srcName.viewGdiDeviceName.ToString();
                if (string.IsNullOrWhiteSpace(gdiDevice)) continue;

                var tgtName = new DISPLAYCONFIG_TARGET_DEVICE_NAME();
                tgtName.header.type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                tgtName.header.size = (uint)sizeof(DISPLAYCONFIG_TARGET_DEVICE_NAME);
                tgtName.header.adapterId = path.targetInfo.adapterId;
                tgtName.header.id = path.targetInfo.id;

                if (PInvoke.DisplayConfigGetDeviceInfo(&tgtName.header) != 0) continue;

                string friendly = tgtName.monitorFriendlyDeviceName.ToString().Trim();
                string edidKey = (tgtName.edidManufactureId != 0 || tgtName.edidProductCodeId != 0)
                    ? $"EDID-{tgtName.edidManufactureId:X4}-{tgtName.edidProductCodeId:X4}"
                    : NormalizeMonitorPathKey(tgtName.monitorDevicePath.ToString());

                if (!string.IsNullOrWhiteSpace(edidKey))
                {
                    map[gdiDevice] = new HardwareMonitorMeta(edidKey, friendly);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[Topology] QueryDisplayConfig 采集硬件标识失败（降级为纯几何指纹）: {ex.Message}");
        }
        return map;
    }

    private static string NormalizeMonitorPathKey(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;
        // 形如 \\?\DISPLAY#LEN40A9#4&... -> 取硬件模型段 DISPLAY#LEN40A9
        var parts = rawPath.Split('#', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0].TrimStart('\\', '?')}-{parts[1]}" : rawPath;
    }
}