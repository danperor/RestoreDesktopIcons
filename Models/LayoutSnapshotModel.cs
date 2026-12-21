using System.ComponentModel;
using System.Text.Json.Serialization;

namespace RestoreDesktopIcons.Models;

public class LayoutSnapshotModel : INotifyPropertyChanged
{
    private bool _isCurrentDesktopLayout;
    private bool _isPinnedForCurrentTopology;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DisplayTopologyModel Topology { get; set; } = new();

    public uint ViewMode { get; set; } = 1;

    /// <summary>桌面图标像素尺寸（来自 IFolderView2::GetViewModeAndIconSize，0 表示旧快照未记录）</summary>
    public int IconSize { get; set; } = 0;

    /// <summary>桌面文件夹标志（用于记录 FWF_SNAPTOGRID 等，null 表示旧快照未记录）</summary>
    public uint? FolderFlags { get; set; }

    public int GridSpacingX { get; set; } = 0;

    public int GridSpacingY { get; set; } = 0;

    public List<IconItemModel> Icons { get; set; } = [];

    public string? ScreenshotPath { get; set; }

    public Dictionary<string, string> MonitorScreenshots { get; set; } = [];

    /// <summary>
    /// 是否与当前实时桌面完全一致（同拓扑 + 同图标数 + 同图标尺寸 + 全部图标位置吻合）
    /// </summary>
    [JsonIgnore]
    public bool IsCurrentDesktopLayout
    {
        get => _isCurrentDesktopLayout;
        set
        {
            if (_isCurrentDesktopLayout != value)
            {
                _isCurrentDesktopLayout = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrentDesktopLayout)));
            }
        }
    }

    /// <summary>
    /// 是否被用户右键固定为当前屏幕环境的默认自动恢复布局
    /// </summary>
    [JsonIgnore]
    public bool IsPinnedForCurrentTopology
    {
        get => _isPinnedForCurrentTopology;
        set
        {
            if (_isPinnedForCurrentTopology != value)
            {
                _isPinnedForCurrentTopology = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPinnedForCurrentTopology)));
            }
        }
    }

    [JsonIgnore]
    public int IconCount => Icons.Count;

    [JsonIgnore]
    public string FormattedTime => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    [JsonIgnore]
    public string TopologySummary => Topology.Summary;

    [JsonIgnore]
    public bool HasScreenshot => (!string.IsNullOrEmpty(ScreenshotPath) &&
        System.IO.File.Exists(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ScreenshotPath))) ||
        (MonitorScreenshots.Count > 0 && MonitorScreenshots.Values.Any(p => System.IO.File.Exists(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, p))));

    [JsonIgnore]
    public string? FullScreenshotPath => !string.IsNullOrEmpty(ScreenshotPath)
        ? System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ScreenshotPath)
        : null;

    public string? GetFullMonitorScreenshotPath(string deviceName)
    {
        if (MonitorScreenshots.TryGetValue(deviceName, out var relPath) && !string.IsNullOrEmpty(relPath))
        {
            var full = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, relPath);
            if (System.IO.File.Exists(full)) return full;
        }
        return null;
    }

    public List<string> GetAllExistingScreenshotFullPaths()
    {
        var list = new List<string>();
        if (!string.IsNullOrEmpty(FullScreenshotPath) && System.IO.File.Exists(FullScreenshotPath))
        {
            list.Add(FullScreenshotPath);
        }
        foreach (var rel in MonitorScreenshots.Values)
        {
            var full = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, rel);
            if (System.IO.File.Exists(full) && !list.Contains(full))
            {
                list.Add(full);
            }
        }
        return list;
    }
}