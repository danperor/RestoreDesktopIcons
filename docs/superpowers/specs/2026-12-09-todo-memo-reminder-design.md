# 随手备忘守护与多浮窗递进堆叠设计方案

日期：2026-12-09  
状态：已实施并验证通过

## 背景

系统当前已包含「桌面布局快照」、「桌面图标自动隐藏」、「智能离席锁屏」与「信用满分守护」四个核心能力。其中「信用满分守护」面向按月固定账期的信用卡与银行小贷，采用后台静默守护 + 到期不抢焦点桌面轻浮窗的交互范式。

用户在日常使用中存在高频的“暂搁待办”诉求：部分事项当前没有时间或条件完成，担心遗忘，希望能够自由添加、随时编辑、支持静默收纳不打扰，也支持随时设定或修改下一次提醒时间；到期时以独立且视觉统一的桌面浮窗提醒，并与现有「信用满分守护」浮窗协同避免重叠。

## 目标

1. **新增独立模块「随手备忘守护」**：与「信用满分守护」数据与调度解耦，复用统一的现代圆角卡片视觉语言与本地 JSON 原子持久化范式（`todo_memos.json`）。
2. **覆盖静默收纳与定时再提醒闭环**：
   - 支持「静默收纳」（不主动弹窗，随时手动一键唤出查看）；
   - 支持「定时提醒」（快捷时间预设与自定义日期/时间，到点主动弹出）；
   - 支持在任意待办（含浮窗弹出态、静默收纳态、已设定时间态）上执行「搁置 / 设下次提醒」，自由选择下一次提醒时间或转为静默收纳，到新时间后再次弹出。
3. **低摩擦多入口体验**：
   - 系统托盘右键菜单新增「⚡ 快速记一笔...」、「📝 随手备忘守护 (N)...」及动态唤起项；
   - 主界面左侧「后台守护中心」新增同风格模块卡片（含右上角 `＋ 速记` 按钮与实时状态摘要）；
   - 提供 3 秒极速录入微浮窗（`TodoQuickAddWindow`），并支持可选、默认关闭、可自定义的全局快捷键（`RegisterHotKey`）。
4. **多浮窗递进向上堆叠协调器（纯逻辑可测）**：
   - 「信用满分守护」与「随手备忘守护」保持各自独立的桌面浮窗；
   - 同时弹出产生位置冲突时，严格按触发先后顺序自下而上递进堆叠（先触发者在基准位，后触发者排在其正上方并保持固定间距），绝不挤压重叠；
   - 当下方先触发的浮窗关闭/隐去后，上方浮窗自动平滑动画下沉补位到底部基准位；
   - 尊重用户手动拖拽至无冲突区域的自定义坐标；上方触顶时自动向左换列并夹紧在 `WorkArea` 内。
5. **隐私保护联动**：智能离席锁屏隐私毛玻璃遮罩（`PrivacyCurtainService`）激活期间，两套提醒浮窗自动临时隐身，遮罩撤除后自动恢复显示。
6. **自动化单元测试**：为浮窗递进堆叠算法与备忘调度/搁置状态机编写零 UI 依赖的纯逻辑单元测试，集成至 `#if DEBUG` CLI 测试入口。

## 非目标

- 不引入云账号、网络同步、SQLite 或第三方 UI 组件库，保持纯本地轻量单进程形态。
- 不修改「信用满分守护」的账期计算规则与既有 JSON 数据格式（`repayment_reminders.json` 100% 向后兼容）。
- 不强制常驻壁纸便利贴，不破坏系统“纯净桌面 / 自动隐藏图标”的视觉体验。

## 架构与详细设计

### 1. 数据模型与持久化（`Models/TodoMemoModels.cs`、`Services/TodoMemoStorageService.cs`）

- 持久化路径：`AppDomain.CurrentDomain.BaseDirectory/todo_memos.json`（临时文件 `.tmp` + `File.Move(..., overwrite: true)` 原子落盘，与 `RepaymentStorageService` 一致）。
- 核心枚举与结构：
  - `TodoMemoReminderMode`：`SilentInbox`（静默收纳）、`Scheduled`（定时提醒）
  - `TodoMemoStatus`：`Active`（待处理）、`Completed`（已完成）
  - `TodoMemoPriority`：`Normal`（普通）、`High`（重要标星）
  - `TodoMemoItemModel`：`Id`、`Title`、`Note`、`Priority`、`Status`、`Mode`、`RemindAt`（`DateTime?`）、`DeferCount`、`CreatedAt`、`UpdatedAt`、`CompletedAt`
  - `TodoMemoStoreModel`：`Items`、`WidgetLeft`、`WidgetTop`、`GlobalHotkeyEnabled`（默认 `false`）、`GlobalHotkeyModifiers`（默认 `Alt | Shift`）、`GlobalHotkeyKey`（默认 `M`）

### 2. 备忘调度纯逻辑引擎（`Services/TodoMemoScheduleEngine.cs`）

纯无状态逻辑，零 UI 与系统时间硬编码依赖（接收 `DateTime now` 参数，便于完整单测）：

- **到期判定**：`Status == Active && Mode == Scheduled && RemindAt.HasValue && now >= RemindAt.Value`。
- **卡片排序**：到期浮窗中优先按 `Priority == High` 置顶，其次按 `RemindAt` 升序（最先到期/逾期越久越靠前），再按 `CreatedAt` 升序。
- **搁置 / 再提醒状态转移**：
  - `DeferTo(item, DateTime nextRemindAt, DateTime now)`：设为 `Status = Active`、`Mode = Scheduled`、`RemindAt = nextRemindAt`、`DeferCount++`、`UpdatedAt = now`。
  - `MoveToSilentInbox(item, DateTime now)`：设为 `Status = Active`、`Mode = SilentInbox`、`RemindAt = null`、`UpdatedAt = now`。
  - `MarkCompleted(item, DateTime now)` / `RestoreToActive(item, DateTime? nextRemindAt, DateTime now)`。
- **快捷时间生成器**：根据 `now` 确定性生成快捷选项（15分钟后、30分钟后、1小时后、3小时后、今天 18:00 [仅当前早于17:45时]、明天 09:00、明天此时），避免边界时间产生过去时刻。

### 3. 多浮窗递进向上堆叠协调器（`Services/FloatingWidgetStackCoordinator.cs` + `Services/FloatingWidgetHostCoordinator.cs`）

分为两层以保证核心算法 100% 脱离 WPF 窗口独立单测：

#### 3.1 纯算法内核 `FloatingWidgetStackCoordinator`（零 UI 依赖）

- 常量：`EdgeMargin = 16.0`、`StackGap = 12.0`。
- 每个可见浮窗以 `FloatingWidgetSlot` 描述：`WidgetKey`、`TriggerSequence`（单调递增序号）、`Width`、`Height`、`PreferredLeft`、`PreferredTop`（`null` 表示默认右下角停靠）。
- 核心布局函数 `ComputeLayout(IReadOnlyList<FloatingWidgetSlot> slots, StackWorkArea workArea)`：
  1. 按 `TriggerSequence` 升序排列（先触发先落位，序号相同时以 `WidgetKey` 字典序兜底确保确定性）。
  2. 为当前浮窗计算目标基准位：
     - 若有自定义保存坐标 `(PreferredLeft, PreferredTop)`，先夹紧到 `workArea` 内部；
     - 否则默认停靠右下角：`baseLeft = max(workArea.Left, workArea.Right - Width - EdgeMargin)`，`baseTop = max(workArea.Top, workArea.Bottom - Height - EdgeMargin)`。
  3. **碰撞检测与向上递进避让**：
     - 若当前候选矩形与任何已落位矩形相交（相交判定预留安全边距，防止边缘贴死）：
       - 找到所有冲突矩形中最小的 `Top` 值 `minCollidingTop`，将候选框递进上移至 `candidateTop = minCollidingTop - StackGap - Height`；
       - 若上移后触及桌面顶部（`candidateTop < workArea.Top + EdgeMargin` 且已无法在同列放下），则向左换一列：`candidateLeft = minCollidingLeft - StackGap - Width`，并将 `candidateTop` 重置为该列底部基准位，继续检验冲突；
       - 若极端小屏连左侧也无法容纳，则安全夹紧在 `workArea` 内并终止，确保绝不死循环且绝不裁切出屏。
  4. 返回每个 `WidgetKey` 的最终 `(TargetLeft, TargetTop, WasDisplacedByCollision)`。

#### 3.2 WPF 运行时协调服务 `FloatingWidgetHostCoordinator`

- 统一登记所有可见提醒浮窗（当前接入 `CreditGuard` 与 `TodoMemo`，未来扩展任意数量新提醒浮窗均自动生效）。
- 浮窗从隐藏转为显示时分配全局递增 `TriggerSequence`；已显示浮窗仅刷新卡片高度时保留原 `TriggerSequence` 并触发重排。
- **自动平滑下沉补位**：
  - 当底部先触发浮窗关闭/隐去后，协调器立即重算剩余浮窗目标坐标；
  - 对原本已可见且目标 `Top` / `Left` 发生变化的浮窗，使用 WPF `DoubleAnimation`（`220ms`，`CubicEase` `EaseOut`）平滑滑动至新的底部基准位（并在动画完成后释放属性动画锁，避免阻塞用户后续拖拽 `DragMove()`）。
- **拖拽防误固化**：仅当用户实际拖动位移超过 `3px` 时才持久化自定义坐标；浮窗标题栏提供双击重置回右下角默认停靠位的能力。

### 4. 服务与隐私联动

- **`TodoReminderService`**：
  - 30 秒 `DispatcherTimer` 定时巡检 + 监听 `SystemEvents.PowerModeChanged (Resume)` 与 `SystemEvents.SessionSwitch (SessionUnlock / ConsoleConnect)`，确保休眠/锁屏期间到点的待办在回到电脑瞬间及时浮出。
  - 支持「到期自动弹出模式」与「手动一键唤出查看模式」（手动唤出时可查看全部待处理/静默收纳待办，点击关闭仅收起预览视图，不误改定时状态）。
- **`PrivacyCurtainService` 隐私联动**：
  - 新增 `public static event Action<bool>? ActiveStateChanged;`（遮罩打开时触发 `true`，完全撤除时触发 `false`）。
  - `RepaymentReminderService` 与 `TodoReminderService` 订阅该事件：遮罩激活时立即临时隐去浮窗（避免隐私泄露且避免 `Topmost` 穿模）；遮罩撤除后重新评估并按原规则恢复。
- **`GlobalHotkeyService`**：
  - 使用独立隐藏消息窗口（`HwndSource`）配合 CsWin32 `RegisterHotKey` / `UnregisterHotKey` 监听 `WM_HOTKEY (0x0312)`，不依赖主窗口是否已显示。
  - 默认关闭；开启或修改按键组合时即时校验系统注册结果，若与其他软件冲突则给出明确温和提示并回滚，绝不静默失败或崩程序。

### 5. UI 交互与入口规划

1. **桌面独立备忘浮窗（`Views/TodoFloatingWidget.xaml`）**：
   - 与 `RepaymentFloatingWidget.xaml` 保持高度一致的视觉体系（宽 `404px`、`CornerRadius="14"`、`#F8FAFC` 外壳、`#FFFFFF` 卡片、`Topmost="True"`、`ShowActivated="False"`、`ShowInTaskbar="False"`）。
   - 标题栏：`📝 随手备忘守护` + 数量徽标 + 快捷 `＋` 速记按钮 + `⚙` 管理入口 + 拖拽提示（双击复位）。
   - 单条卡片操作区：
     - 左侧：`☕ 暂搁 ▾`（下拉含快捷推迟选项、`📅 自定义下次提醒时间...`、`📥 转为静默收纳`）；
     - 右侧：`✏ 编辑`、`✅ 搞定了`。
2. **3 秒快速记一笔微浮窗（`Views/TodoQuickAddWindow.xaml`）**：
   - 屏幕居中偏上弹出，自动聚焦标题输入框，支持 `Enter` 立即保存、`Esc` 关闭。
   - 一排低摩擦时间胶囊：`📥 静默收纳`、`30分钟后`、`2小时后`、`今天 18:00`、`明天 09:00`、`📅 自定义时间` + 重要标星开关 + 可选备注框。
3. **备忘管理主窗口（`Views/TodoMemoConfigWindow.xaml`）**：
   - 顶部工具栏：`＋ 新建待办`、`⚡ 快速记一笔`、`👁 唤出待办浮窗`、全局快捷键配置入口（勾选开启 + 快捷键录制/选择）。
   - 顶部行内速记条 + 状态筛选标签（`全部待办` / `⏰ 定时提醒` / `📥 静默收纳` / `✅ 已完成`）+ 搜索框。
   - 列表行支持双击编辑、直接点击「暂搁/设时间」、标记完成/恢复、删除。
4. **自定义下次提醒时间弹窗（`Views/TodoDeferTimeDialog.xaml`）**：
   - 复用于浮窗「自定义下次提醒时间」及管理窗口快速改期，提供 `DatePicker` + 时/分选择 + 常用快捷按钮。
5. **系统入口集成**：
   - **系统托盘右键菜单（`Services/TrayIconService.cs`）**：在 `🪟 显示主界面` 紧下方新增：
     - `⚡ 快速记一笔...`（开启快捷键时附带快捷键提示，如 `(Alt+Shift+M)`）
     - `📝 随手备忘守护...`（存在活跃待办时显示计数，如 `📝 随手备忘守护 (3)...`）
     - `📌 唤出待办备忘浮窗 (N)`（存在静默收纳或未到期定时项时动态可见，一键查看）
     - 现有 `☕ 唤起延后中的备忘` 文案微调为 `☕ 唤起延后中的信用备忘` 避免混淆。
   - **主界面左侧「后台守护中心」（`Views/MainWindow.xaml`）**：在 `✨ 信用满分守护` 紧上方新增同风格模块卡片 `📝 随手备忘守护`，右上角提供 `＋ 速记` 小按钮，底部实时摘要显示待办数量与下次最近提醒时间。

### 6. 单元测试规划

遵循项目现有 `#if DEBUG` 无外部测试框架依赖的测试风格（对齐 `SmartLockTimingPolicyTests.cs`）：

1. **`Tests/FloatingWidgetStackTests.cs`**（核心覆盖堆叠冲突与下沉补位）：
   - `S01_单浮窗默认右下角基准位与WorkArea边距校验`
   - `S02_信用先弹_备忘后弹_备忘自动递进叠在信用正上方`
   - `S03_备忘先弹_信用后弹_严格按触发先后顺序反转堆叠`
   - `S04_并发同时触发确定性排序_绝不重叠`
   - `S05_下方先触发浮窗关闭后_上方浮窗自动下沉补位到底部基准位`
   - `S06_先关闭后再重新触发_成为后触发者并自动弹到上方`
   - `S07_下方浮窗动态增减卡片导致高度变化_上方浮窗自动重算保持固定间距`
   - `S08_上方空间不足触顶时_自动向左换列并安全夹紧不溢出屏幕`
   - `S09_用户手动拖拽至无冲突区_互不干扰且另一方关闭时不误移动`
   - `S10_用户手动拖拽后仍产生重叠_后触发者依然向上避让并在阻挡消除后回归原保存位`
2. **`Tests/TodoMemoScheduleTests.cs`**（核心覆盖备忘状态机与搁置再提醒）：
   - `T01_静默收纳模式永不主动触发弹窗`
   - `T02_定时模式边界判定_未到点静默_到点及逾期立即触发`
   - `T03_搁置重设下次提醒时间_立即收起并在新时间到达后再次触发`
   - `T04_定时项转为静默收纳与完成后归档撤回全链路`
   - `T05_到期卡片优先级与时间排序稳定性及快捷时间生成无过去时刻`
3. 在 `App.xaml.cs` `#if DEBUG` 中新增 `test-reminders`（并可在现有测试总入口或独立 CLI 参数一键执行全部测试并输出详细报告）。
