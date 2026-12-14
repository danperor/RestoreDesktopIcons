# 「随手备忘守护」首轮代码审计问题与设计改进清单

日期：2026-12-09  
状态：已全部修复并完成二次代码审计收口，通过 70 项单元测试与 Debug/Release 双编译零警告验证

## 一、待修复 BUG 清单

| 编号 | 级别 | 模块 / 位置 | 问题描述 | 拟修复方向 |
| :--- | :--- | :--- | :--- | :--- |
| **B01** | 高危 | `TodoReminderService.cs`、`TodoFloatingWidget.xaml.cs` | 定时轮询每次都无差别调用 `UpdateCards()` → `_cards.Clear()` 重建所有卡片，打断用户打开的「暂搁下拉菜单」与滚动位置；且定时项跨过到点时刻时未触发 `NotifyStateChanged()`，托盘菜单/侧边栏/管理窗口计数与状态不刷新。 | 下沉纯逻辑卡片快照指纹（Fingerprint）对比：仅当实际列表内容/展示文案变化时才更新 UI，且优先做差量/静默刷新；到点集合变化时自动广播 `StateChanged`。 |
| **B02** | 高危 | `TodoFloatingWidget.xaml.cs`、`TodoReminderService.cs` | 手动查看模式（`_isManualPeekOpen = true`）下用户按 `Alt+F4` 关闭浮窗时，未重置 `_isManualPeekOpen = false`，下次轮询会将窗口重新“诈尸”弹出。 | `TodoFloatingWidget.OnClosing` 统一走 `TodoReminderService.CloseManualOrPreviewView()` 或同步通知服务复位手动查看态。 |
| **B03** | 高危 | `FloatingWidgetHostCoordinator.cs`、`TodoReminderService.cs` | 浮窗 `Hide()` 复用后 `ActualHeight` 仍残留上一次不同卡片数时的旧高度，导致再次弹出首帧错位跳动或与下方浮窗短暂重叠；另 `_floatingWidget` 判空应挂 `Closed` 清理而非仅判 `IsLoaded`。 | 复用隐藏窗体前先按新卡片刷新布局测量（或 `Opacity=0` → `Show()` → 精准测量定位 → `Opacity=1`），消除首帧错位与重叠。 |
| **B04** | 中危 | `FloatingWidgetStackCoordinator.cs`、`FloatingWidgetHostCoordinator.cs`、`TodoReminderService.cs`、`RepaymentReminderService.cs` | 智能离席隐私毛玻璃遮罩展开时直接调用 `HideWidget` 清除了 `TriggerSequence`，导致遮罩撤除后两套浮窗的原触发顺序丢失并强行按初始化顺序翻转。 | 新增「隐私临时挂起/恢复（Suspend/Resume）」语义，挂起期间隐藏窗口但完整保留原 `TriggerSequence`，并在单测中锁定保序不变量。 |
| **B05** | 中危 | `FloatingWidgetHostCoordinator.cs` | `DoubleAnimation.Completed` 回调缺少代际 token 与 `IsDragging`/`IsVisible` 校验，动画中途开始拖拽或连续重排可能被旧回调篡改坐标或终止新动画。 | 为每个 `HostedWidgetEntry` 维护递增 `AnimationGeneration`，`Completed` 仅在代际一致、非拖拽、且可见时收口。 |
| **B06** | 中危 | `TodoReminderService.cs`、`GlobalHotkeyService.cs`、`TrayIconService.cs` | 全局热键在 `WM_HOTKEY` 中经 `Dispatcher.InvokeAsync` 异步唤起速记条可能丢失 Windows 前台键盘焦点；重复按热键会调用 `RefreshTimePresets()` 清空已选时间；热键开机注册失败时托盘菜单仍误显示快捷键。 | UI 线程已就绪时同步激活速记条并保活输入焦点；已打开时再按热键不清空用户已选项（或支持切换收起）；托盘展示判断 `hotkeyEnabled && GlobalHotkeyService.IsRegistered`。 |
| **B07** | 中危 | `TodoQuickAddWindow.xaml.cs`、`TodoItemEditDialog.xaml.cs` | 相对偏移预设（`30分钟后`/`2小时后`）在窗口打开时冻结了 `DateTime.Now`，窗口停留一段时间再点选/保存可能落为过去时间直接弹出；编辑弹窗新建定时项缺少“须晚于当前时间”校验。 | 区分「相对偏移型（`TimeSpan`）」与「绝对锚点型（如今天 18:00）」预设，相对型在点击/保存瞬间按实时 `DateTime.Now` 计算；新建定时项统一校验未来时间。 |

## 二、待优化设计问题清单

| 编号 | 模块 / 位置 | 问题描述 | 拟改进方向 |
| :--- | :--- | :--- | :--- |
| **D01** | `FloatingWidgetHostCoordinator.cs` | 未监听 `SystemEvents.DisplaySettingsChanged`（分辨率/DPI/插拔副屏切换），屏幕变化时已可见浮窗可能留在旧坐标或出界。 | 订阅 `DisplaySettingsChanged`，屏幕工作区变化时立即重算并安全夹紧全部可见浮窗。 |
| **D02** | `TodoFloatingWidget`、`RepaymentFloatingWidget`、`TodoMemoConfigWindow` | 手动拖一次就永久写入固定坐标脱离自动堆叠，且“双击标题栏复位”过于隐蔽。 | 拖回右下角默认位附近（如 `< 36px`）自动吸附并清除自定义坐标；同时在标题栏右键菜单与管理窗口增加显式「📍 复位默认停靠」入口。 |
| **D03** | `TodoFloatingWidget.xaml`、`FloatingWidgetStackCoordinator.cs` | 卡片标题/备注写死 `MaxWidth="195"/"205"` 浪费横向空间；150% DPI 笔记本上两浮窗较高时过早向左换列占屏宽过大。 | 用自适应布局替代硬编码 `MaxWidth`；评估多浮窗堆叠时的可用高度与 `ScrollViewer.MaxHeight` 动态约束策略。 |
| **D04** | `RepaymentFloatingWidget.xaml.cs`、`App.xaml.cs`、`TodoFloatingWidget.xaml` | 残留无用方法 `EnsurePositionInsideWorkArea()`；退出程序逐个注销会触发无谓下沉动画；手动查看态含到期项时点 `✕` 缩回行为缺少明确提示；后续可扩展调度机制讨论结果。 | 清理死代码；提供 `FloatingWidgetHostCoordinator.ShutdownAll()` 静默退出；优化 `✕` 按钮动态提示文案。 |
