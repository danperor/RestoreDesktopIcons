# AGENTS.md — RestoreDesktopIcons 仓库级永久开发守则

本文件固化本项目的架构约束、构建/测试规范与不可触碰的禁改红线。任何 AI Agent 或开发者在本仓库执行改动前必须阅读并严格遵守。

---

## 1. 项目概览与构建 / 测试规范

- **项目定位**：`RestoreDesktopIcons`（`DesktopIconTool`）——Windows 桌面守护工具箱，包含桌面布局快照、智能离席自动锁屏、随手备忘守护、信用满分守护、自动隐藏图标、晃动放大鼠标等模块。
- **技术栈**：.NET 10（`net10.0-windows10.0.19041.0`）、WPF + WinForms 混合桌面应用，仅限 **`x64`**。
- **解决方案 / 项目文件**：`RestoreDesktopIcons.slnx`、`RestoreDesktopIcons.csproj`。

### 构建命令
```powershell
dotnet build RestoreDesktopIcons.csproj -c Debug -p:Platform=x64
```

### 内置回归测试（每次改动后必跑，要求全部退出码为 `0`）
```powershell
.\bin\x64\Debug\net10.0-windows\RestoreDesktopIcons.exe test-smartlock
.\bin\x64\Debug\net10.0-windows\RestoreDesktopIcons.exe test-reminders
.\bin\x64\Debug\net10.0-windows\RestoreDesktopIcons.exe test-cursor-shake
```

---

## 2. 最高优先级禁改红线（Hard Guardrails）

### 🔴 桌面「绿色盾牌 + 外圈圆环」守护指示器浮窗（绝对禁止修改）
桌面右下角常驻的绿色盾牌带外圈圆环独立悬浮状态指示器承载核心用户心智。**任何 UI 调整、样式优化、重构或逻辑变动任务均绝对禁止触碰以下 8 个文件**：
- `Views/GuardIndicatorWindow.xaml`
- `Views/GuardIndicatorWindow.xaml.cs`
- `Services/GuardIndicatorProcess.cs`
- `Services/GuardIndicatorSupervisor.cs`
- `Services/GuardIndicatorIpc.cs`
- `Services/GuardIndicatorHealthPolicy.cs`
- `Services/GuardIndicatorVisualPolicy.cs`
- `Models/SmartLockGuardContracts.cs`

### 🔴 桌面独立浮层契约
以下浮层保持独立无边框浮窗定位，未经用户明确指令不得修改：
- `Views/TodoFloatingWidget.xaml` / `.xaml.cs`
- `Views/RepaymentFloatingWidget.xaml` / `.xaml.cs`
- `Views/TodoQuickAddWindow.xaml` / `.xaml.cs`
- `Views/CursorMagnifierWindow.xaml` / `.xaml.cs`
- `Views/SmartLockPrivacyCurtainWindow.xaml` / `.xaml.cs`
- `Views/SmartLockCountdownBanner.xaml` / `.xaml.cs`

### 🔴 离席锁屏安全红线
- `SmartLockService` 仅允许 `Guarding` / `Paused` 两态（**禁止**永久停用、**禁止**持久化暂停状态）。
- 不得削弱 `MainWindow.OnClosing` 等处对 `SmartLockService.IsOwnerVerificationPending` 的防绕过拦截，也不得破坏 `IsExplicitExit` / `RequestExplicitExit()` / `MinimizeToTray` 契约。

### 🔴 桌面图标容灾红线
- 不得破坏 `EmergencyRecoveryService` 的异常/退出图标恢复（`RestoreDesktopIconsIfHidden`、`MarkCleanExit`）与 Watchdog 保护机制。

---

## 3. UI 与代码风格约束

- **全局样式复用**：复用 `App.xaml` 全局注入的 `Views/ModernContextMenuStyles.xaml` 与 `Views/ModernComboBoxStyles.xaml`（危险右键菜单项使用 `views:ModernContextMenu.IsDanger="True"`），禁止重复手写旧式菜单/下拉框模板。
- **避免命名空间歧义**：本项目同时启用 WPF 与 WinForms，WPF 视图 `.xaml.cs` 中避免直接 `using System.Windows.Forms;`，防止 `Button`、`Application`、`UserControl` 等类型产生歧义。
- **增量小步修改**：严格遵守任务指定的改动半径，只动明确授权的文件，禁止顺手大改无关模块或重命名/删除既有公开成员。
- **变更审计**：完成改动与测试后，执行 `git status` 和 `git diff --name-only` 核对变更文件清单，确认未越界触碰任何红线文件。
