# Wails.Net

> 基于 .NET 10 的 [Wails v3](https://github.com/wailsapp/wails/tree/v3.1.0) 移植实现，覆盖 Windows、Linux、Android 与 macOS 平台。

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux%20%7C%20Android%20%7C%20macOS-lightgrey.svg)](#平台支持)
[![Version](https://img.shields.io/badge/version-1.0.0--alpha.1-orange.svg)](#版本状态)
[![Status](https://img.shields.io/badge/status-alpha%20%28%E4%B8%8D%E5%86%BB%E7%BB%93%29-yellow.svg)](#版本状态)
[![License](https://img.shields.io/badge/License-MIT-green.svg)](https://opensource.org/licenses/MIT)

## 版本状态

> ⚠️ **当前版本 `1.0.1-alpha.10`（R3-E 后）尚未冻结**。API 可能在 1.0.0 GA 之前继续调整；锁定版本请使用精确版本号（如 `1.0.1-alpha.10`）而非通配符。

| 阶段 | 版本范围 | 状态 | 关键变化 |
|------|---------|------|---------|
| 历史 | `0.1.0-alpha.x` | ❌ Deprecated | 库默认 `Mode=Compatibility`（未授权放行） |
| **当前** | `1.0.0-alpha.x` | 🔄 **活跃迭代中** | **库默认 `Mode=Strict`（最小权限，破坏性变更）** |
| 下一阶段 | `1.0.0-rc.x` | ⏳ 待启动 | API 冻结、迁移工具完善、80+ 插件文档齐全 |
| 正式版 | `1.0.0` | ⏳ 待启动 | GA 稳定版（视 RC 反馈周期） |

**升级路径**：

- 0.1.x → 1.0.0-alpha.x：**破坏性变更**。详见 [权限迁移指南](docs/architecture/permission-migration-guide.md)。
- 1.0.0-alpha.x → 1.0.0-rc.x：预计 2026 Q4 完成 RC；RC 阶段 API 冻结。
- 1.0.0-rc.x → 1.0.0：视 RC 反馈周期，2027 Q1 GA 目标。

**R3-E 关键变更**（2026-08-20）：

- 库默认 `PermissionMode = Strict`（取代 0.1.x 的 `Compatibility` 默认），默认采用最小权限模型。
- SemVer `0.1.0-alpha.x` → `1.0.0-alpha.x`（破坏性变更标记 `feat!`）。
- 引入 `capability` 子命令（`wails.net capability generate|validate|init`）辅助生成 capability JSON。

## 项目简介

Wails.Net 是一个使用 .NET 10 和 Web 前端技术构建跨平台桌面应用的框架。本项目是 Wails v3（Go 语言实现）的 .NET 移植版本，目标是在保留 Wails v3 架构精髓的同时，充分利用 .NET 生态系统的优势。

### 核心特性

- **跨平台**：Windows（WebView2）、Linux（WebKitGTK-6.0 via GirCore 0.8.1）、Android（.NET Android + WebView）、macOS（AppKit + WKWebView，.NET for macOS 托管绑定）
- **现代 .NET**：基于 .NET 10，支持 AOT、 trimming
- **托管封装策略**：使用原生互操作，避免重量级依赖
- **源生成器绑定**：编译期注册绑定（`IIncrementalGenerator`），AOT 友好，禁止反射（AGENTS.md §3.4）
- **类型安全事件系统**：泛型事件 + pre-emit 钩子 + `senderWindowId` 跨窗口传播
- **Server 模式**：支持无 GUI 的容器化部署（`ServerPlatformApp` + `ServerBrowserManager` + 事件 API）
- **完整 CLI 工具**：项目脚手架、构建、TS 绑定生成、打包分发
- **TypeScript 绑定生成器**：自动生成前端类型定义
- **插件系统**：内置 47 个插件（39 桌面 + 7 移动端 + 1 Android 专属 `AndroidRuntimePlugin`），自研权限模型与 Capability 自动加载
- **移动端扩展插件**：haptics（震动）、barcode-scanner（条码扫描）、nfc（NFC 读写）、biometric（生物识别）、camera（相机）、geolocation（定位）、permissions（权限）、android-runtime（设备信息/Toast）
- **Channel API**：前后端双向流式通信（`IChannel` + `ChannelManager`）
- **CancellablePromise + 原生 IPC**：前端可取消后端长任务，三平台原生 IPC 通道（Windows WebView2 `PostWebMessage`/Linux WebKit `WebView:userMessageReceived`/Android `WebMessageListener`），`EventIPCTransport` 作为 HTTP 失败回退
- **多 Provider Updater**：`UpdaterService` 支持注册多个 `IUpdateProvider`（Http/GitHub/GitLab/自定义），首个成功胜出，自动 `ProviderName` 注入、错误事件 payload、`AutoDownload` 触发
- **Logger 双向桥接**：`UseBrowserConsoleLogReceiver`（前端 console → 后端 `ILogger`）与 `UseBrowserConsoleLogForwarder`（后端 `ILogger` → 前端 DevTools console）双向打通
- **Service Route 挂载**：`app.RegisterService(handler, new ServiceOptions { Route = "/api/..." })` 将 `IHttpServiceHandler` 挂载到 AssetServer，无需独立 ASP.NET Core 管道
- **三平台 BrowserManager**：`IBrowserManager` 统一抽象，Windows `ShellExecute`/Linux `gtk_show_uri`/Android `Intent.ACTION_VIEW`，Server 模式降级
- **Event Hooks 补齐**：`ApplicationOptions.PostShutdown`（关闭后回调）+ `ShouldQuit`（系统退出信号拦截）
- **Frameless 拖拽 CSS 变量**：`--wails-draggable` 统一三平台无标题栏窗口拖拽
- **Helper Process 模式**：`HelperProcess.HandleHelperMode`/`RelaunchAsHelper` 支持提权子进程（UAC/elevate）
- **CSP 安全**：`NonceInjector` 注入 CSP nonce、`IsolationInjector` 隔离模式
- **DPI 缩放**：`DpiScalePlugin` 提供屏幕缩放因子查询与控制
- **平台检测**：`PlatformFactory` 6 级回退检测链，保证任何环境可降级运行
- **cake.cs 构建**：仓库根 `cake.cs`（Cake SDK 文件式脚本）统一构建，支持四平台自包含打包（Windows/Linux/macOS/Android）+ Linux .deb/.rpm + macOS .app/.dmg + Windows Authenticode 自动签名
- **MenuRole 角色菜单项**：21 个角色枚举 + 13 个工厂方法 + 3 个标准菜单组合（Edit/Window/Help），对齐 Wails v3 Role 常量，macOS 专属角色在其他平台静默 no-op
- **原生应用菜单**：Windows `Win32Menu`（Win32 菜单栏 + `WM_COMMAND` 分发）、Linux `Gtk.PopoverMenuBar`、macOS `NSMenu`；无边框窗口可结合 `--wails-draggable` 与前端按钮（`window.minimize/maximize/close` 命令）实现自定义标题栏
- **Android 平台事件系统**：12 个 Android 平台事件 ID（1267–1285）映射到 7 个公共 `ApplicationEventType`（LowMemory/ScreenLocked/ScreenUnlocked 等），前端可使用统一事件名跨平台订阅

## 快速开始

### 环境要求

- .NET 10 SDK
- Windows：WebView2 Runtime（Windows 10/11 已预装）
- Linux：GTK4、WebKitGTK 6.0、libadwaita
- Android（可选）：`dotnet workload install android`（TFM `net10.0-android36.0`，最低 API Level 24）
- macOS（可选）：`dotnet workload install macos` + Xcode（TFM `net10.0-macos`，最低 macOS 12.0；仅 macOS 主机自动启用，或 `-p:WailsNetEnableMacOS=true` 强制启用）

### 安装

```bash
# 克隆仓库
git clone https://github.com/lytree/Wails.Net.git
cd Wails.Net

# 构建解决方案
dotnet build

# 运行测试
dotnet run --project tests/Wails.Net.Application.Tests/Wails.Net.Application.Tests.csproj
```

## 通过 NuGet 使用 SDK

发布到 nuget.org 后，无需克隆源码即可在自有项目中使用。

### 方式一：平台聚合包（推荐）

> 更简洁的方式是使用统一 SDK 包 `Wails.Net.Sdk`（multi-target，自动按运行平台选择对应 Bundle）。若需精确控制平台依赖，再使用下列聚合包。

在你的项目 `.csproj` 中添加一行 `PackageReference`：

```xml
<!-- Windows 平台 -->
<PackageReference Include="Wails.Net.Bundle.Windows" />

<!-- Linux 平台 -->
<PackageReference Include="Wails.Net.Bundle.Linux" />

<!-- Android 平台 -->
<PackageReference Include="Wails.Net.Bundle.Android" />

<!-- macOS 平台（需 net10.0-macos 目标） -->
<PackageReference Include="Wails.Net.Bundle.MacOS" />
```

聚合包是 meta-package，本身不输出程序集，会通过传递依赖引入对应平台所需的全部 Wails.Net 包（Application、平台实现、AssetServer、Runtime.Js、Errors、Events、SourceGenerators）。

### 方式二：项目模板快速创建

```bash
# 安装模板包
dotnet new install Wails.Net.Templates

# 创建新项目
dotnet new wails-net-app -n MyCompany.MyApp -o MyCompany.MyApp

cd MyCompany.MyApp
dotnet run
```

模板包含：`Program.cs`（含 `DesktopApplicationBuilder` 配置）、`Services/GreetingService.cs`（`[Binding]` 示例）、`frontend/` 前端三件套、`appsettings.json`、`app.manifest`（DPI 感知 PerMonitorV2）。

### 方式三：CLI 全局工具

```bash
# 全局安装 CLI 工具
dotnet tool install -g Wails.Net.Cli

# 环境诊断
wails-net doctor

# 生成 TypeScript 绑定
wails-net generate --assembly path/to/MyApp.dll --output bindings

# 脚手架新项目
wails-net new MyApp --template vue-ts

# 构建项目
wails-net build --project path/to/MyApp.csproj

# 为 R3-E Strict 默认配置生成 capability JSON
wails-net capability generate

# 校验 capability 文件（CI 友好，--strict 警告视为错误）
wails-net capability validate --strict

# 查看全部可用命令
wails-net --help
```

详细的 NuGet 包清单与 SDK 使用方式见 [发布指南](docs/development/release-guide.md)。

### CLI 工具

```bash
# 构建 CLI 工具
dotnet build src/Wails.Net.Cli/Wails.Net.Cli.csproj

# 环境诊断
dotnet run --project src/Wails.Net.Cli -- doctor

# 生成 TypeScript 绑定
dotnet run --project src/Wails.Net.Cli -- generate --assembly path/to/MyApp.dll --output bindings

# 脚手架新项目
dotnet run --project src/Wails.Net.Cli -- new MyApp --template vue-ts

# 构建项目
dotnet run --project src/Wails.Net.Cli -- build --project path/to/MyApp.csproj
```


### 最小示例

```csharp
using Wails.Net.Application;
using Wails.Net.Application.Hosting;
using Wails.Net.Application.Options;

var builder = DesktopApplicationBuilder.CreateBuilder(args);

builder.Configure(options =>
{
    options.ApplicationName = "MyApp";
    options.Assets.RootPath = "frontend";
});

builder.Services.AddSingleton<GreetingService>();
builder.UseAutoPlatform();

var desktopApp = builder.Build();
var app = desktopApp.Application;

// 注册绑定（源生成器在编译期生成调用代码，运行时仅注册实例）
app.RegisterBindings<GreetingService>();

app.Options.OnAfterStart = () =>
{
    app.CreateWebviewWindow(new WebviewWindowOptions { Title = "MyApp", Width = 800, Height = 600 });
};

await desktopApp.RunAsync();

public class GreetingService
{
    public string Greet(string name) => $"Hello, {name}!";
}
```

## 平台支持

| 平台 | Webview | 状态 |
|------|---------|------|
| Windows | WebView2 | 已实现（窗口/对话框/剪贴板/系统托盘/快捷键/自启动） |
| Linux | WebKitGTK 6.0 (GirCore) | 已实现（窗口/对话框/剪贴板/系统托盘/快捷键） |
| macOS | WKWebView (AppKit) | 已实现（窗口/菜单/剪贴板/系统托盘/快捷键/自启动/Keychain/浏览器）；`net10.0-macos` 目标，非 macOS 宿主编译时降级到 ServerMode，原生分支需 macOS 实机验证 |
| Android | Android.Webkit.WebView | 已实现（窗口/剪贴板/AssetServer/MainActivity） |
| iOS | — | 暂不支持 |

## 解决方案结构

```
Wails.Net/
├── src/
│   ├── Wails.Net.Application/          # 核心框架（平台无关）
│   ├── Wails.Net.Application.Windows/  # Windows 平台实现（WebView2 + CsWin32）
│   ├── Wails.Net.Application.Linux/    # Linux 平台实现（GirCore 0.8.1）
│   ├── Wails.Net.Application.Android/  # Android 平台实现（.NET Android + WebView）
│   ├── Wails.Net.Application.MacOS/    # macOS 平台实现（AppKit + WKWebView / 非 macOS 降级 ServerMode）
│   ├── Wails.Net.AssetServer/          # 资源服务器（含 Security/Nonce/Isolation）
│   ├── @wailsnet/runtime/           # JS 运行时生成器
│   ├── Wails.Net.SourceGenerators/     # 源代码生成器（AOT 友好）
│   ├── Wails.Net.Generator/            # 代码生成器核心库（TS 绑定）
│   ├── Wails.Net.Errors/               # 错误类型
│   ├── Wails.Net.Events/               # 事件类型定义
│   ├── Wails.Net.Bundle.Windows/       # Windows 平台聚合包（meta-package）
│   ├── Wails.Net.Bundle.Linux/         # Linux 平台聚合包
│   ├── Wails.Net.Bundle.Android/       # Android 平台聚合包
│   ├── Wails.Net.Bundle.MacOS/         # macOS 平台聚合包
│   ├── Wails.Net.Sdk/                  # 统一 SDK（multi-target 自动选择平台 Bundle）
│   ├── Wails.Net.Cli/                  # CLI 工具（dotnet tool）
│   └── Wails.Net.Templates/            # dotnet new 项目模板包
├── cake.cs                             # Cake SDK 文件式构建脚本（四平台自包含打包）
├── tests/                              # 测试（6 个可执行测试项目 + 1 个共享契约库 + 1 个 Android E2E 脚本）
├── examples/                           # 示例项目
└── docs/                               # 文档
```

## 技术栈

### 核心依赖

| 库 | 用途 |
|---|---|
| .NET 10 | 运行时与基类库 |
| System.Text.Json | JSON 序列化 |
| System.CommandLine 2.0.15 | CLI 参数解析 |
| TUnit 1.83.8 | 单元测试框架 |

### Windows 平台

| 库 | 用途 |
|---|---|
| Microsoft.Web.WebView2 1.0.4314.35 | WebView2 托管 |
| Microsoft.Windows.CsWin32 0.3.371 | Win32 P/Invoke 源生成器（替代 PInvoke.*） |

### Linux 平台

| 库 | 用途 |
|---|---|
| GirCore.Gtk-4.0 (0.8.1) | GTK4 UI 工具包 |
| GirCore.WebKit-6.0 (0.8.1) | WebKitGTK 浏览器引擎 |
| GirCore.Gio-2.0 (0.8.1) | GIO（D-Bus、GSettings） |

### macOS 平台

无第三方 GUI 框架或 NuGet 依赖，直接使用 .NET for macOS（`net10.0-macos`）提供的系统框架托管绑定：

| 框架 | 用途 |
|---|---|
| AppKit | `NSApplication`/`NSWindow`/`NSMenu`/`NSStatusItem`/`NSWorkspace`/`NSPasteboard` |
| Foundation | `NSString`/`NSUrl`/`NSData`/通知中心、KVC/KVO |
| WebKit | `WKWebView` + `WKUserContentController`（IPC 上行）/ `EvaluateJavaScriptAsync`（下行） |
| CoreGraphics | `CGRect` 等几何类型 |
| Security | `SecRecord`/`SecKeyChain`（Keychain 凭据存储） |
| ObjCRuntime | `ObjCRuntime.Class`、Selector 与回调桥 |

## 开发指南

### 构建与测试

```bash
# 构建整个解决方案
dotnet build

# 运行核心测试（.NET 10 SDK 不再支持 dotnet test，使用 dotnet run）
dotnet run --project tests/Wails.Net.Application.Tests/Wails.Net.Application.Tests.csproj

# 运行 Windows 平台测试（仅 Windows）
dotnet run --project tests/Wails.Net.Application.Windows.Tests/Wails.Net.Application.Windows.Tests.csproj

# 运行 Linux 平台测试（在 WSL 或 Linux 上运行）
dotnet run --project tests/Wails.Net.Application.Linux.Tests/Wails.Net.Application.Linux.Tests.csproj

# 运行 CLI 工具测试
dotnet run --project tests/Wails.Net.Cli.Tests/Wails.Net.Cli.Tests.csproj

# 运行 AssetServer 测试
dotnet run --project tests/Wails.Net.AssetServer.Tests/Wails.Net.AssetServer.Tests.csproj

# 运行 Android 平台测试（需 android 工作负载）
dotnet run --project tests/Wails.Net.Application.Android.Tests/Wails.Net.Application.Android.Tests.csproj
```

> **提示**：Linux 测试需在 Linux 或 WSL 环境中运行。在 Windows 上可通过 `wsl -d kali-linux -- bash -c "cd /mnt/f/Code/github/Wails.Net && dotnet run --project tests/Wails.Net.Application.Linux.Tests"` 运行。

#### NuGet 包打包与冒烟测试

发布前验证 NuGet 包可被外部项目依赖、CLI 可安装运行：

```bash
# 一键打包并验证（打包全部 src → SDK 依赖验证 → CLI 安装验证）
bash scripts/pack-and-test.sh

# 跳过打包，仅用已有包验证
bash scripts/pack-and-test.sh --skip-pack
```

脚本会在仓库外临时目录创建测试项目，用 `PackageReference` 引用 `Wails.Net.Sdk` 验证可构建，并 `dotnet tool install Wails.Net.Cli` 验证 `wails-net` 可执行。详见 [发布指南](docs/development/release-guide.md#一键打包与冒烟测试推荐)。

### 四平台自包含打包（cake.cs）

仓库使用仓库根目录的 **`cake.cs`**（Cake SDK 文件式脚本，`#:sdk Cake.Sdk`）作为唯一构建入口：

```bash
# 使用 cake.cs 构建四平台自包含包
dotnet run cake.cs -- --target=Dist --platform=windows --rid=all
dotnet run cake.cs -- --target=Dist --platform=linux --rid=all
dotnet run cake.cs -- --target=Dist --platform=macos --rid=all   # 需在 macOS 主机执行
dotnet run cake.cs -- --target=Dist --platform=android --rid=all

# Dry-run 预览（不实际构建）
dotnet run cake.cs -- --target=Dist --dry-run --skip-frontend

# 局部构建（本机未安装 Android 工作负载时，可指定单个工程）
dotnet run cake.cs -- --target=Build --solution=src/Wails.Net.Application/Wails.Net.Application.csproj
```

macOS 目标产出 `.app` bundle（`Contents/MacOS` + `Info.plist`），并按 `--macos-formats`（默认 `zip,dmg`）生成 `.zip` 与 `.dmg`；`net10.0-macos` 需要 macOS SDK，无法在其他宿主上交叉编译，非 macOS 主机上该目标会跳过并给出提示。

可用参数：`--target`（默认 `Default` = `Test`）、`--configuration`、`--platform`、`--rid`、`--build-version`、`--output`、`--linux-formats`、`--macos-formats`、`--skip-frontend`、`--dry-run`、`--rebuild`、`--solution`。

### 编码规范

- 启用 `Nullable` 和 `ImplicitUsings`
- `TreatWarningsAsErrors=true`（警告视为错误）
- 使用 Central Package Management (CPM) 管理 NuGet 版本
- 所有公共 API 需有 XML 文档注释（中文）
- 单元测试使用 TUnit，断言必须 `await`

### 实施阶段

本项目按 8 个阶段递进实现，详见 [架构概览](docs/architecture.md) 与 [ADR](docs/README.md)：

1. ✅ **基础架构与项目骨架** — 接口定义、错误类型、事件类型
2. ✅ **绑定系统与事件系统** — 源生成器绑定、FNV-1a 哈希、事件订阅/发布
3. ✅ **传输层与消息处理器** — HTTP 传输、WebSocket 广播、消息协议
4. ✅ **窗口管理器与对话框** — 窗口生命周期、对话框系统
5. ✅ **Windows 平台实现** — WebView2 骨架、注册表主题检测、剪贴板、自启动、环境信息
6. ✅ **Linux 平台实现** — GirCore 0.8.1/GTK4 骨架、环境变量主题检测、剪贴板存根、XDG 自启动、环境信息
7. ✅ **CLI 工具与生成器** — 脚手架、TS 绑定生成、环境诊断、项目构建
8. ✅ **Android 平台实现与四平台自包含构建** — `android` 工作负载、`net10.0-android36.0` TFM（最低运行 API Level 24）、Single-Activity + Fragment、WebMessageListener IPC、`cake.cs` 构建（Windows/Linux/macOS/Android）

### 功能对齐阶段（P0/P1/P2）

在 8 阶段基础之上，与 Wails v3 进行功能对齐：

- ✅ **P0 阶段（40 项）** — CancellablePromise + CancelCall、原生 IPC（三平台）、`EventIPCTransport` 回退、Server 模式事件 API、`senderWindowId` 跨窗口传播、`ChunkStore` 分块上传、`MessageProcessor` 路由表对齐等。详见 [能力矩阵文档](docs/comparison-with-wails-v3.md)。
- ✅ **P1 阶段（8 项）** — 三平台 `BrowserManager` 统一 API、Logger 双向桥接（`UseBrowserConsoleLogReceiver`/`UseBrowserConsoleLogForwarder`）、`PostShutdown`/`ShouldQuit` Event Hooks 补齐、ContextMenu 行为对齐、Frameless 拖拽 CSS 变量统一、Service Route 挂载（`IHttpServiceHandler`）、多 Provider Updater（Http/GitHub/GitLab/自定义）。
- ✅ **P2 阶段（3 项）** — MenuRole 角色菜单项系统（21 角色 + 13 工厂方法 + 3 标准菜单组合，对齐 Wails v3 Role）、Android 平台事件系统（12 个事件 ID 映射到 7 个公共事件类型）、4 个 Android 移动端插件平台实现补齐（`AndroidBiometric`/`AndroidNfc`/`AndroidBarcodeScanner`/`AndroidHaptics`）+ `AndroidRuntimePlugin` 新增（`device.info` / `toast.show`）。
- ✅ **P3 阶段** — 新增 20 个聚焦单一主题的 Demo 项目（Binding/CancelAsync/Clipboard/ContextMenus/Dialogs/DragAndDrop/Environment/Events/Frameless/Keybindings/Menu/MultiWindow/Notifications/Screen/Server/Services/SingleInstance/Store/SystemTray/Updater），Demo 总数达 24 个。

参考 [Demo 项目](examples/Wails.Net.Demo/) 可查看 P1/P2 全部能力的端到端示例，[构建打包指南](docs/development/build-and-pack.md) 涵盖从开发到分发的完整流程。

## 贡献

欢迎贡献！请阅读 [AGENTS.md](AGENTS.md) 了解协作规范。

## 许可证

MIT License — 详见 [LICENSE](LICENSE) 文件。

## 致谢

- [Wails](https://wails.io) — 原始 Go 版本项目
- [GirCore](https://github.com/gircore/gir.core) — GObject Introspection C# 绑定
- [TUnit](https://github.com/thomhurst/TUnit) — 现代 .NET 测试框架
