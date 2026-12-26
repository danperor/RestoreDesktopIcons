namespace RestoreDesktopIcons.Models;

/// <summary>
/// 应用程序全局用户设置
/// </summary>
public class AppSettingsModel
{
    /// <summary>
    /// 是否使用真实物理硬件 DWM 快照 (默认 true: 推荐，100% 物理真实画面；false: 后台静默全息重构)
    /// </summary>
    public bool UseRealDesktopCapture { get; set; } = true;

    /// <summary>
    /// 是否开启桌面图标自动隐藏功能 (默认 false)
    /// </summary>
    public bool AutoHideEnabled { get; set; } = false;

    /// <summary>
    /// 自动隐藏空闲等待时间（秒，默认 10 秒）
    /// </summary>
    public int AutoHideDelaySeconds { get; set; } = 10;

    /// <summary>
    /// 是否在点击桌面时恢复显示图标 (默认 true)
    /// </summary>
    public bool ShowIconsOnDesktopClick { get; set; } = true;

    /// <summary>
    /// 恢复桌面图标显示的鼠标触发手势 (默认 LeftDoubleClick: 鼠标左键双击防误触)
    /// </summary>
    public DesktopTriggerMode TriggerMode { get; set; } = DesktopTriggerMode.LeftDoubleClick;

    /// <summary>
    /// 关闭或最小化窗口时是否缩小到系统托盘 (默认 true)
    /// </summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>
    /// 开机是否自启动 (默认 false)
    /// </summary>
    public bool StartWithWindows { get; set; } = false;

    /// <summary>
    /// 是否开启智能离席自动锁屏功能 (默认 false)
    /// </summary>
    public bool SmartLockEnabled { get; set; } = false;

    public int SmartLockSafetySchemaVersion { get; set; }

    /// <summary>
    /// 触发摄像头在岗检测的键鼠无操作空闲时间（秒，默认 60 秒）
    /// </summary>
    public int SmartLockIdleSeconds { get; set; } = 60;

    /// <summary>
    /// 当空闲但屏幕前检测到有人脸时，再次复检的默认间隔时间（秒，默认 60 秒，范围 10~3600 秒）
    /// </summary>
    public int SmartLockRecheckSeconds { get; set; } = 60;

    /// <summary>
    /// 认主模式下在岗保持复检平滑退避的最大上限（秒，默认 240 秒 = 4 分钟；0 表示关闭退避，非 0 范围 15~3600 秒）
    /// </summary>
    public int SmartLockMaxRecheckBackoffSeconds { get; set; } = 240;

    /// <summary>
    /// 触发在岗复检平滑退避所需的连续独处认主确认次数（默认 2 次，范围 1~10 次）
    /// </summary>
    public int SmartLockBackoffTriggerConfirmations { get; set; } = 2;

    /// <summary>
    /// 是否已保存过用户的“自定义”场景时间方案（便于在预设与自定义之间一键往返切换）
    /// </summary>
    public bool SmartLockHasCustomTiming { get; set; } = false;
    public int SmartLockCustomIdleSeconds { get; set; } = 60;
    public int SmartLockCustomRecheckSeconds { get; set; } = 60;
    public int SmartLockCustomMaxRecheckBackoffSeconds { get; set; } = 240;
    public int SmartLockCustomInputAlertIdleSeconds { get; set; } = 20;

    /// <summary>
    /// 检测到屏幕前无人后，锁屏前的防误触倒计时缓冲（秒，0 表示立即锁屏，默认 5 秒）
    /// </summary>
    public int SmartLockCountdownSeconds { get; set; } = 5;

    /// <summary>
    /// 指定用于离席检测的摄像头 DeviceId（为空则自动选择系统默认摄像头）
    /// </summary>
    public string SmartLockCameraDeviceId { get; set; } = string.Empty;

    /// <summary>
    /// 是否启用本地 ONNX 主人人脸 1:1 认主模式（防他人坐下操作或偷看）
    /// </summary>
    public bool SmartLockOwnerVerifyEnabled { get; set; } = false;

    /// <summary>
    /// 空闲达警戒阈值后突然检测到键鼠操作时，是否立即触发静默认主核验 (默认 true)
    /// </summary>
    public bool SmartLockVerifyOnInputAfterIdle { get; set; } = true;

    /// <summary>
    /// 触发“动键鼠即时验主”的空闲警戒阈值（秒，默认 20 秒，范围 5~300 秒）
    /// </summary>
    public int SmartLockInputAlertIdleSeconds { get; set; } = 20;

    /// <summary>
    /// 主人人脸余弦相似度判定阈值（默认 0.45；宽松 0.38 / 标准 0.45 / 严格 0.55）
    /// </summary>
    public double SmartLockOwnerSimilarityThreshold { get; set; } = 0.45;

    /// <summary>
    /// 动键鼠即时验主时若镜头前未拍到人脸：false=弹 3 秒核验缓冲提醒(防误锁)，true=直接锁屏(严格模式)
    /// </summary>
    public bool SmartLockStrictNoFaceOnInput { get; set; } = false;

    /// <summary>
    /// 是否在动键鼠验主与离席/认主倒计时期间启用多屏全屏毛玻璃隐私遮罩（默认 true）
    /// </summary>
    public bool SmartLockPrivacyCurtainEnabled { get; set; } = true;

    /// <summary>
    /// 是否在检测到非主人人脸拦截锁屏时自动抓拍留证（默认 false，显式开启）
    /// </summary>
    public bool SmartLockIntruderCaptureEnabled { get; set; } = false;

    /// <summary>是否按「显示器组合 + 分辨率 + 缩放」在稳态下自动记忆桌面布局与图标尺寸（默认 true）</summary>
    public bool AutoMemoryDesktopLayoutEnabled { get; set; } = true;

    /// <summary>插拔显示器或修改分辨率后，是否自动原样恢复对应环境已记忆的桌面布局（默认 true）</summary>
    public bool AutoSwitchLayoutOnDisplayChange { get; set; } = true;

    /// <summary>是否开启晃动鼠标放大定位光标功能（默认 true）</summary>
    public bool CursorShakeLocateEnabled { get; set; } = true;

    /// <summary>晃动鼠标放大定位光标灵敏度档位（默认 Normal）</summary>
    public CursorShakeSensitivity CursorShakeSensitivity { get; set; } = CursorShakeSensitivity.Normal;

    /// <summary>晃动鼠标放大定位光标最大放大倍数（支持 3x / 4x / 5x，默认 4.0）</summary>
    public double CursorShakeMaxScale { get; set; } = 4.0;

    /// <summary>是否开启 Windows 11 资源管理器异常弹窗（PopupWindowSiteBridge）后台自动监控与静默恢复（默认 true）</summary>
    public bool ExplorerPopupGuardEnabled { get; set; } = true;

    /// <summary>触发自动/手动恢复或盲区诊断时，是否保存全虚拟屏取证截图（默认 true）</summary>
    public bool ExplorerPopupEvidenceCaptureEnabled { get; set; } = true;

    /// <summary>取证截图最大保留张数，超出后自动按时间清理最旧截图（默认 10 张）</summary>
    public int ExplorerPopupEvidenceMaxCount { get; set; } = 10;
}
