namespace RestoreDesktopIcons.Models;

/// <summary>
/// 晃动鼠标放大定位光标的触发灵敏度档位
/// </summary>
public enum CursorShakeSensitivity
{
    /// <summary>
    /// 低灵敏度（防误触，适合高频大幅甩动鼠标场景）
    /// </summary>
    Low = 0,

    /// <summary>
    /// 标准灵敏度（推荐默认）
    /// </summary>
    Normal = 1,

    /// <summary>
    /// 高灵敏度（轻晃即可快速唤起定位）
    /// </summary>
    High = 2
}
