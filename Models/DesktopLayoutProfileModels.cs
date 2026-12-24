namespace RestoreDesktopIcons.Models;

/// <summary>单个「显示器组合 + 分辨率 + 缩放」环境的自动记忆档案</summary>
public sealed class DesktopEnvironmentProfile
{
    public string ProfileKey { get; set; } = string.Empty;
    public string GeometryFingerprint { get; set; } = string.Empty;
    public string LegacyGeometryFingerprint { get; set; } = string.Empty;
    public string DisplayTitle { get; set; } = string.Empty;

    /// <summary>用户右键手动绑定到该环境的快照 Id（若非空，自动切换时优先恢复该指定快照）</summary>
    public Guid? PinnedSnapshotId { get; set; }

    /// <summary>该环境最新的干净布局状态</summary>
    public LayoutSnapshotModel CurrentLayout { get; set; } = new();

    /// <summary>该环境上一次被更新前的布局（1 步防误改回退）</summary>
    public LayoutSnapshotModel? PreviousLayout { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>环境记忆与“撤销上次恢复”的持久化根对象</summary>
public sealed class DesktopLayoutProfileStore
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<string, DesktopEnvironmentProfile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>最近最多 3 次恢复前的现场备份（供“↩ 撤销上次恢复”，不再刷屏手动快照列表）</summary>
    public List<LayoutSnapshotModel> PreRestoreUndoStack { get; set; } = [];
}