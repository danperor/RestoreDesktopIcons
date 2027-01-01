# RestoreDesktopIcons Codebase Document

> 📁 This document is a project overview. Modules with complex directory structures have been split into independent sub-documents — see section notes for details.

## 1. Tech Stack

- **Language / Runtime**: C# on **.NET 10**, target `net10.0-windows10.0.19041.0` (from RestoreDesktopIcons.csproj `TargetFramework`)
- **Application framework**: WPF + Windows Forms, Windows x64 GUI executable (from RestoreDesktopIcons.csproj `UseWPF`, `UseWindowsForms`, `OutputType`, `PlatformTarget`)
- **Build system**: .NET SDK / MSBuild (from RestoreDesktopIcons.csproj `Microsoft.NET.Sdk`)
- **Windows SDK package**: 10.0.19041.57 (from RestoreDesktopIcons.csproj `WindowsSdkPackageVersion`)
- **Core dependencies**: Cronos 0.13.0, Microsoft.ML.OnnxRuntime 1.24.1, Microsoft.Windows.CsWin32 0.3.335 (from RestoreDesktopIcons.csproj `PackageReference`)
- **Testing**: test source files exist under `Tests/`; test framework and runner are not specified in project documentation or the project file

## 2. Project Directory Structure

> 💡 Modules that have been split into sub-documents are marked with `📄 See: [path]` in the directory tree and are not expanded here.

```
RestoreDesktopIcons/
├── Models/          # 桌面布局、显示器拓扑、智能锁、还贷与随手备忘的数据契约和状态模型
├── Services/        # 桌面 Shell/Win32 操作、布局持久化、容灾守护、指示器 IPC、托盘、定时提醒及智能锁业务服务
├── ViewModels/      # 主窗口 MVVM 状态、命令绑定与通知基础结构
├── Views/           # 主窗口、守护指示器、智能锁、还贷和备忘等 WPF 界面及交互窗口
├── Tests/           # 守护指示器、健康策略、重启限制、智能锁状态机与提醒调度的测试代码
├── Assets/          # 人脸检测与识别模型等运行资源；按规则不展开子目录
├── docs/            # 项目补充文档与开发方法资料
├── artifacts/       # 运行及分析产物，不参与主项目 C# 编译
└── RestoreDesktopIcons.csproj
```

## 3. Dev Commands (Core)

> ⚠️ All commands are sourced from project documentation. Each command is annotated with its source.

### Build Commands
```bash
# 还原并编译 Release 版本 (Source: README.md > 快速开始 > 编译构建)
dotnet build -c Release
```

### Test Commands
```bash
# Not provided in documentation, please refer to RestoreDesktopIcons.csproj and Tests/ to confirm
```

### Run / Start Commands
```bash
# 静默启动并最小化至托盘后台运行 (Source: README.md > CLI 命令行使用指南)
RestoreDesktopIcons.exe --minimized
```

## 4. Dev Environment (Brief)

### Prerequisites

- Windows 10 (1809+) or Windows 11, 64-bit (Source: README.md > 环境依赖)
- .NET 10.0 SDK / Windows Desktop Runtime (Source: README.md > 环境依赖)
- x64 build/platform tooling (Source: RestoreDesktopIcons.csproj `PlatformTarget` and `Platforms`)

### Configuration Notes (Optional)

- `RestoreDesktopIcons.csproj` defines a Windows x64 WinExe targeting .NET 10 and WPF/Windows Forms integration.
- `app.manifest` is configured as the application manifest; `NativeMethods.txt` configures CsWin32 native-call generation.