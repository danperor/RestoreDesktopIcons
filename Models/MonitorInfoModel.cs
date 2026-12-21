namespace RestoreDesktopIcons.Models;

public record MonitorInfoModel
{
    public string DeviceName { get; init; } = string.Empty;
    public bool IsPrimary { get; init; }

    /// <summary>物理显示器稳定硬件标识（EDID 厂商+型号或 MonitorDevicePath，不随 DISPLAY2/3 编号变化）</summary>
    public string HardwareId { get; init; } = string.Empty;

    /// <summary>物理显示器友好名称（如 Dell U2723QE / 笔记本内置屏）</summary>
    public string FriendlyName { get; init; } = string.Empty;

    /// <summary>有效 DPI（MDT_EFFECTIVE_DPI，96=100%, 120=125%, 144=150%）；0 表示旧快照未记录</summary>
    public uint DpiX { get; init; } = 0;
    public uint DpiY { get; init; } = 0;

    public int ScalePercent => DpiX > 0 ? (int)Math.Round(DpiX * 100.0 / 96.0) : 0;

    public RectModel Bounds { get; init; } = new(0, 0, 0, 0);
    public RectModel WorkArea { get; init; } = new(0, 0, 0, 0);
    public RectModel ClientBounds { get; init; } = new(0, 0, 0, 0);
    public RectModel ClientWorkArea { get; init; } = new(0, 0, 0, 0);

    public override string ToString()
    {
        string dpiPart = ScalePercent > 0 ? $" @{ScalePercent}%" : string.Empty;
        return $"{DeviceName} {(IsPrimary ? "[Primary] " : "")}{Bounds.Width}x{Bounds.Height}{dpiPart} ClientWorkArea:{ClientWorkArea}";
    }
}