using System.Text.Json.Serialization;

namespace RestoreDesktopIcons.Models;

public record DisplayTopologyModel
{
    public RectModel VirtualScreen { get; init; } = new(0, 0, 0, 0);
    public List<MonitorInfoModel> Monitors { get; init; } = [];

    [JsonIgnore]
    public string Summary
    {
        get
        {
            if (Monitors.Count == 0) return $"{VirtualScreen.Width}x{VirtualScreen.Height}";
            if (Monitors.Count == 1)
            {
                var m = Monitors[0];
                string scale = m.ScalePercent > 0 ? $"@{m.ScalePercent}%" : string.Empty;
                return $"{m.Bounds.Width}x{m.Bounds.Height}{scale} (单屏)";
            }
            return string.Join(" + ", Monitors.Select(m =>
            {
                string scale = m.ScalePercent > 0 ? $"@{m.ScalePercent}%" : string.Empty;
                return $"{m.Bounds.Width}x{m.Bounds.Height}{scale}{(m.IsPrimary ? "*" : "")}";
            })) + $" (共{Monitors.Count}屏)";
        }
    }

    /// <summary>
    /// 纯几何+缩放拓扑指纹（用于兼容旧快照及同分辨率同排列识别）
    /// 格式按 主屏优先 -> Left -> Top 排序，不受 DISPLAY2/3 编号变化影响
    /// </summary>
    [JsonIgnore]
    public string GeometryFingerprint => BuildFingerprint(includeHardwareId: false, includeDpi: true);

    /// <summary>
    /// 不含 DPI 的基础几何指纹（用于匹配尚未记录 DPI 字段的旧版 layouts.json 快照）
    /// </summary>
    [JsonIgnore]
    public string LegacyGeometryFingerprint => BuildFingerprint(includeHardwareId: false, includeDpi: false);

    /// <summary>
    /// 硬件级精确环境指纹（含 EDID/HardwareId + 分辨率 + 排列 + DPI），作为自动记忆主 Key
    /// </summary>
    [JsonIgnore]
    public string ProfileKey => BuildFingerprint(includeHardwareId: true, includeDpi: true);

    private string BuildFingerprint(bool includeHardwareId, bool includeDpi)
    {
        if (Monitors.Count == 0)
            return $"VS:{VirtualScreen.Left},{VirtualScreen.Top},{VirtualScreen.Width}x{VirtualScreen.Height}";

        var ordered = Monitors
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.Bounds.Left)
            .ThenBy(m => m.Bounds.Top)
            .ThenBy(m => m.Bounds.Width)
            .ThenBy(m => m.Bounds.Height);

        return string.Join("|", ordered.Select(m =>
        {
            string hw = includeHardwareId && !string.IsNullOrWhiteSpace(m.HardwareId) ? $"#{m.HardwareId}" : string.Empty;
            string dpi = includeDpi && m.ScalePercent > 0 ? $"@{m.ScalePercent}" : string.Empty;
            return $"{(m.IsPrimary ? "P" : "S")}:{m.Bounds.Left},{m.Bounds.Top},{m.Bounds.Width}x{m.Bounds.Height}{dpi}{hw}";
        }));
    }

    public bool MatchesSameLayoutGeometry(DisplayTopologyModel? other)
    {
        if (other == null || Monitors.Count != other.Monitors.Count) return false;
        bool bothHaveDpi = Monitors.All(m => m.DpiX > 0) && other.Monitors.All(m => m.DpiX > 0);
        return bothHaveDpi
            ? string.Equals(GeometryFingerprint, other.GeometryFingerprint, StringComparison.OrdinalIgnoreCase)
            : string.Equals(LegacyGeometryFingerprint, other.LegacyGeometryFingerprint, StringComparison.OrdinalIgnoreCase);
    }
}