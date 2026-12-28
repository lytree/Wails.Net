# 平台抽象层

## 概述

Wails.Net 通过**接口驱动的平台抽象**策略支持 Windows、Linux、macOS、Android 与 Server（无 GUI）五种运行环境。核心程序集 `Wails.Net.Application` 仅包含平台无关的接口与默认实现（如 [ServerPlatformApp.cs](../../src/Wails.Net.Application/Platform/ServerMode/ServerPlatformApp.cs)），而具体原生调用位于 Windows、Linux、macOS、Android 独立平台项目，Windows 另有显式选择的 AwAUI 宿主。平台包通过 `[ModuleInitializer]` 在模块加载时向核心工厂登记创建委托，核心项目因此既不需要硬引用平台包，也不需要反射实例化平台类型。

平台抽象层的设计要点：

- **接口位于核心项目**：`IPlatformApp`、`IWebviewWindowImpl`、`IClipboardImpl`、`IMenuImpl`、`ISystemTrayImpl` 等接口都定义在 `Wails.Net.Application` 中。
- **实现位于平台项目**：Windows 平台使用 CsWin32 + WebView2；Linux 平台使用 GirCore 0.8.1 + GTK4 + WebKitGTK；Server 模式提供 no-op 桩实现。
- **托管封装（Managed Wrappers）策略**：不使用 C++/CLI 混合模式，所有原生调用均通过源生成器（CsWin32）或托管绑定（GirCore）完成。
- **工厂模式加载**：[PlatformFactory](../../src/Wails.Net.Application/Platform/PlatformFactory.cs) 维护「平台名 → 创建委托」字典，平台包用 `[ModuleInitializer]` 自动登记，核心项目不直接引用平台包。

## 核心接口

### IPlatformApp — 平台应用接口

[IPlatformApp.cs](../../src/Wails.Net.Application/Platform/IPlatformApp.cs) 定义平台应用顶层契约，对应 Wails v3 Go 版本中的 `platformApp` 接口。它涵盖主循环、单实例锁、窗口创建、对话框、屏幕信息、菜单、系统事件分发等能力：

```csharp
public interface IPlatformApp
{
    string Name { get; }
    int Run();                                                     // 主循环，阻塞直到退出
    bool AcquireSingleInstanceLock(string uniqueId) => true;       // 单实例锁（默认实现）
    void NotifySingleInstance(string[] args);                      // 通知已运行实例
    void Destroy();                                                // 销毁应用
    void SetApplicationMenu(Menu? menu);                           // 应用菜单
    uint GetCurrentWindowId();                                     // 当前活动窗口
    void ShowAboutDialog(string name, string description, byte[]? icon);
    void SetIcon(byte[]? icon);
    void On(uint id);                                              // 平台事件处理
    void DispatchOnMainThread(uint id);                            // 主线程事件分发
    void DispatchOnMainThread(Action action);                      // 主线程 Action 分发
    IWebviewWindowImpl? CreateWebviewWindow(uint id, WebviewWindowOptions options); // 创建窗口
    Task<int> ShowMessageDialog(...);                              // 四类异步对话框
    Task<string?> OpenFileDialog(OpenFileDialogOptions options);
    Task<string?> SaveFileDialog(SaveFileDialogOptions options);
    Task<string[]?> OpenMultipleFilesDialog(OpenFileDialogOptions options);

    // 系统信息
    Screen? GetPrimaryScreen();
    Screen[] GetScreens();
    Dictionary<string, object?> GetFlags(ApplicationOptions options);
    bool IsOnMainThread();
    bool IsDarkMode();
    string GetAccentColor();
    void Hide();
    void Show();
}
```

注意 `CreateWebviewWindow` 直接由 `IPlatformApp` 提供 —— 桌面平台的窗口创建是平台应用的职责，而非 `PlatformFactory` 的工作（见下文）。

### IWebviewWindowImpl — Webview 窗口实现接口

[IWebviewWindowImpl.cs](../../src/Wails.Net.Application/Windows/IWebviewWindowImpl.cs) 对应 Go 版的 `webviewWindowImpl`，是平台抽象层中最大的接口。它包含窗口尺寸/位置/状态、菜单、调试、JS 执行、URL/HTML 加载、打印、拖拽、特效（Mica/Acrylic）、任务栏进度等约 60 个方法。接口提供了大量**默认实现方法**（default interface methods），用于渐进式扩展：

```csharp
public interface IWebviewWindowImpl
{
    // 必须实现的核心方法
    void SetTitle(string title);
    void SetSize(int width, int height);
    void Show();
    void Hide();
    void Close();
    void ExecJS(string js);
    void LoadURL(string url);
    bool IsVisible();
    (int Width, int Height) GetSize();

    // 默认空实现的可选方法（平台按需重写）
    void SetOpacity(float opacity) { }                    // 平台兼容接口
    void SetTaskbarProgress(TaskbarProgressState state,
                            ulong completed, ulong total) { } // Windows ITaskbarList3
    void SetEffects(WindowEffects effects) { }            // Mica/Acrylic/BlurBehind
    void SetOverlayIcon(byte[]? iconBytes, string? description) { }
    void RegisterCustomScheme(string scheme) { }
    Task<byte[]?> CapturePreviewAsync() => Task.FromResult<byte[]?>(null);
    // ... 更多默认实现
}
```

此设计参考 Wails v3 的 `WebviewWindow` API 形状，使平台实现可以只关注自身支持的功能，未实现的能力退化为 no-op。

### 子接口列表

平台抽象不仅覆盖顶层应用与窗口，还细分为多个职责清晰的子接口。下表列出每个接口的职责与各平台实现：

| 接口 | 命名空间 | Windows 实现 | Linux 实现 | Android 实现 | macOS 实现 | Server 实现 |
|------|---------|-------------|-----------|-------------|-----------|------------|
| `IPlatformApp` | `Wails.Net.Application.Platform` | `WindowsPlatformApp` | `LinuxPlatformApp` | `AndroidPlatformApp` | `MacOSPlatformApp` | `ServerPlatformApp` |
| `IWebviewWindowImpl` | `Wails.Net.Application.Windows` | `Win32WebviewWindow` | `LinuxWebviewWindow` | `AndroidWebviewWindow` | `MacOSWebviewWindow` | `ServerWebviewWindow` |
| `IClipboardImpl` | `Wails.Net.Application.Clipboard` | `WindowsClipboard` | `LinuxClipboard` | `AndroidClipboard` | `MacOSClipboard` | `ServerClipboard` |
| `IMenuImpl` | `Wails.Net.Application.Menus` | `Win32Menu` | `LinuxMenu` | （未实现，MenuRole 不可用） | `MacOSMenu` | （未实现） |
| `ISystemTrayImpl` | `Wails.Net.Application.SystemTray` | `Win32SystemTray` | `LinuxSystemTray` | （未实现） | `MacOSSystemTray` | （未实现） |
| `IKeyBindingManager` | `Wails.Net.Application.Managers` | `Win32KeyBindingManager` | `LinuxKeyBindingManager` | （未实现） | `MacOSKeyBindingManager` | （未实现） |
| `IWebView` | `Wails.Net.Application.WebViews` | （由 `Win32WebviewWindow` 内嵌 `CoreWebView2` 实现） | （由 `LinuxWebviewWindow` 内嵌 WebKitGTK `WebView` 实现） | （由 `AndroidWebviewWindow` 内嵌 `Android.Webkit.WebView` 实现） | （由 `MacOSWebviewWindow` 内嵌 `WKWebView` 实现） | （无） |
| `IPlatformBiometric` | `Wails.Net.Application.Plugins.Mobile` | （未实现） | （未实现） | `AndroidBiometric` | （未实现） | （未实现） |
| `IPlatformNfc` | `Wails.Net.Application.Plugins.Mobile` | （未实现） | （未实现） | `AndroidNfc` | （未实现） | （未实现） |
| `IPlatformBarcodeScanner` | `Wails.Net.Application.Plugins.Mobile` | （未实现） | （未实现） | `AndroidBarcodeScanner` | （未实现） | （未实现） |
| `IPlatformHaptics` | `Wails.Net.Application.Plugins.Mobile` | （未实现） | （未实现） | `AndroidHaptics` | （未实现） | （未实现） |

> **Android 移动端插件抽象**：7 个移动端接口（`IPlatformBiometric` / `IPlatformNfc` / `IPlatformBarcodeScanner` / `IPlatformHaptics` / `IPlatformCamera` / `IPlatformGeolocation` / `IPlatformPermissions`）+ `AndroidRuntimePlugin` 平台类的 Android 实现位于 [Wails.Net.Application.Android/Mobile](../../src/Wails.Net.Application.Android/Mobile)，通过 `AndroidPlatformApp` 注入委托解耦 Activity 生命周期。

[IManagers.cs](../../src/Wails.Net.Application/Managers/IManagers.cs) 还包含一组与平台无关的管理器接口（`IWindowManager`、`IDialogManager`、`IEventManager`、`IScreenManager`、`ISystemTrayManager`、`IBrowserManager`、`IAutostartManager`、`IEnvironmentManager` 等），它们位于核心层，委托到上述平台子接口完成实际工作。

## PlatformFactory — 委托注册与多级平台探测

[PlatformFactory.cs](../../src/Wails.Net.Application/Platform/PlatformFactory.cs) 是平台抽象层的入口。它让核心项目对平台包保持**零引用、零反射**：各平台包在自己的 `[ModuleInitializer]` 中把创建委托登记进工厂的字典，工厂只按平台名查表调用，不存在「加载程序集 → 找类型 → 反射实例化」这条链。

```csharp
public static class PlatformFactory
{
    private static readonly Dictionary<string, Func<ApplicationOptions, IPlatformApp>> _platformAppFactories
        = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Func<IClipboardImpl>> _clipboardFactories
        = new(StringComparer.Ordinal);

    /// <summary>由平台包在 [ModuleInitializer] 中调用，登记创建委托。</summary>
    public static void RegisterPlatformApp(string platformName, Func<ApplicationOptions, IPlatformApp> factory)
        => _platformAppFactories[platformName] = factory;

    public static IPlatformApp CreatePlatformApp(ApplicationOptions options)
    {
        if (IsServerMode())                                 // Level 1
            return new ServerPlatformApp(options);

        var platform = DetectPlatformOrNull();              // Level 2~5
        if (platform is null)                               // Level 6
            return new ServerPlatformApp(options);

        if (_platformAppFactories.TryGetValue(platform, out var factory))
            return factory(options);                        // 委托调用，零反射

        // 兜底：Assembly.Load 仅用于触发平台包的 [ModuleInitializer]（AGENTS.md §3.4.3 白名单例外）。
        // 模块初始化器是 lazy 的，必须显式 RuntimeHelpers.RunModuleConstructor 强制运行；
        // 加载后重新查表，全程不使用 GetType / Activator.CreateInstance
        TryLoadPlatformAssembly(platform);
        if (_platformAppFactories.TryGetValue(platform, out factory))
            return factory(options);

        throw new InvalidOperationException(
            $"平台 '{platform}' 未注册创建委托。请通过 PlatformFactory.RegisterPlatformApp(\"{platform}\", ...) 注册，" +
            $"通常在 {GetProviderPackageName(platform)} 项目中通过 [ModuleInitializer] 自动调用。");
    }
}
```

平台包侧的注册代码就是一个模块初始化器，构造逻辑用静态 Lambda 固定下来，编译期即确定类型：

```csharp
// src/Wails.Net.Application.Windows/WindowsPlatformRegistrar.cs
internal static class WindowsPlatformRegistrar
{
    [ModuleInitializer]
    public static void Register()
    {
        PlatformFactory.RegisterPlatformApp("windows", static options => new WindowsPlatformApp(options));
        PlatformFactory.RegisterClipboard("windows", static () => new WindowsClipboard());
    }
}
```

只要用户应用引用了 `Wails.Net.Application.Windows` 程序集，运行时加载该模块就会自动完成注册，无需任何手工调用。**因此「核心项目不引用平台包」与「不用反射实例化平台类型」可以同时成立**——这是与早期 `Assembly.Load` + `Activator.CreateInstance` 实现的核心差别。

`TryLoadPlatformAssembly` 中唯一的 `Assembly.Load` 属于白名单例外（仅触发模块初始化，不反射调用方法）。由于 .NET 的 `[ModuleInitializer]` 是 lazy 的，只 `Assembly.Load` 不保证立即执行，因此加载后要遍历模块并显式调用 `RuntimeHelpers.RunModuleConstructor(module.ModuleHandle)`；若初始化器已运行过该调用为 no-op。这条兜底路径让 `UseAutoPlatform()` 无需用户手写 `UseWindows()` / `UseLinux()` 条件块也能工作。

三个工厂方法的关键差异：

| 方法 | 行为 |
|------|------|
| `CreatePlatformApp` | Server 模式或探测失败 → `ServerPlatformApp`；否则查 `_platformAppFactories` 委托表创建平台应用 |
| `CreateClipboard` | 同一套探测流程，查 `_clipboardFactories` 委托表；探测无结果或显式 Server 模式降级；已识别但缺少注册委托时抛出错误 |
| `CreateWebviewWindowImpl` | **仅 Server 模式可用**，返回 `ServerWebviewWindow`；桌面平台调用时抛 `PlatformNotSupportedException`，提示通过 `Application.Get().NewWebviewWindow` 创建窗口 |

最后一个方法的设计值得注意：桌面平台的窗口创建由 `IPlatformApp.CreateWebviewWindow` 直接处理，因为窗口对象需要由平台应用统一持有（用于菜单/图标应用、Hide/Show 遍历等）。`PlatformFactory.CreateWebviewWindowImpl` 只保留 Server 模式入口，是为了让 Server 模式也能构造窗口占位实例。

Server 模式检测非常简单：

```csharp
public static bool IsServerMode()
{
    var value = Environment.GetEnvironmentVariable(ServerModeEnvVar);
    return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
}
```

只要环境变量 `WAILS_SERVER_MODE=true`（不区分大小写），即进入 Server 模式。

### 平台探测的六级策略

`DetectPlatformOrNull` 按优先级逐级尝试，前一级命中即返回：

| 级别 | 依据 | 说明 |
|------|------|------|
| Level 1 | `WAILS_SERVER_MODE` 环境变量 | 为 `true` 时直接走 `ServerPlatformApp`，不进入探测 |
| Level 2 | `WAILS_PLATFORM` 环境变量 | 强制指定 `windows`/`linux`/`android`/`macos`/`mock`，非法值继续下一级 |
| Level 3 | `RuntimeInformation.IsOSPlatform` / `OperatingSystem.IsAndroid` | 运行时自动识别 Windows / Linux / Android / macOS |
| Level 4 | `AppDomain.CurrentDomain.FriendlyName` 关键字 | 测试宿主等场景下进程名不可靠时的补充判据 |
| Level 5 | 进程名关键字映射 | 最后一道启发式探测 |
| Level 6 | 均未命中 | 返回 `null`，由调用方降级到 `ServerPlatformApp` |

`GetDetectionReport()` 会按这六级逐条打印实际取值，用于排查「为什么平台识别错了」。

## Windows 平台实现

### WindowsPlatformApp — WebView2 + Win32 API

[WindowsPlatformApp.cs](../../src/Wails.Net.Application.Windows/WindowsPlatformApp.cs) 是 Windows 平台的 `IPlatformApp` 实现，整合 Win32/COM（CsWin32）对话框、消息框、显示器枚举与系统注册表查询，不依赖 WinForms 或 Windows Desktop 运行时。关键实现：

- **主循环**：标准 Win32 消息循环 `GetMessage → TranslateMessage → DispatchMessage`，并在循环中处理线程级热键（`hwnd == NULL` 的 `WM_HOTKEY`）。
- **DPI 感知**：构造时优先调用 `SetProcessDpiAwarenessContext(Per-Monitor V2)`，失败时回退到 `SetProcessDPIAware`。
- **暗色模式**：通过 `HKCU\...\Themes\Personalize` 读取 `AppsUseLightTheme`，并通过 `DwmSetWindowAttribute(DwmwaUseImmersiveDarkMode = 20)` 应用到窗口标题栏。
- **强调色**：通过 `HKCU\Software\Microsoft\Windows\DWM` 读取 `AccentColor`（0xAARRGGBB）转换为 `#RRGGBB`。
- **对话框**：基于 CsWin32 直接调用 Win32 `MessageBoxW` 与 COM `IFileOpenDialog`/`IFileSaveDialog`/`IShellItem`（TaskDialogIndirect 优先用于自定义按钮询问框），将标准返回 ID 映射回按钮索引。
- **单实例锁**：通过 `CreateMutex` 命名互斥体实现；新实例通过 `PostMessage(WM_APP+1)` 通知已运行实例，命令行参数序列化为 JSON 写入临时文件由已运行实例读取。
- **主线程分发**：`ConcurrentQueue<Action>` + `PostMessage(WM_APP+2)`，WndProc 收到消息后排空队列。

```csharp
// WindowsPlatformApp.cs 中的消息循环片段
while ((int)PInvoke.GetMessage(out var msg, default, 0, 0) > 0)
{
    if (msg.hwnd.IsNull && msg.message == WmHotkey)
    {
        Application.Get()?.KeyBindingManager?.HandleHotKey((int)msg.wParam.Value);
        continue;
    }
    PInvoke.TranslateMessage(in msg);
    PInvoke.DispatchMessage(in msg);
}
```

### Win32WebviewWindow — CoreWebView2 封装

[Win32WebviewWindow.cs](../../src/Wails.Net.Application.Windows/Win32WebviewWindow.cs) 是 Windows 平台的 `IWebviewWindowImpl` 实现。关键设计：

- **窗口创建**：通过 `CreateWindowEx` 注册窗口类 `"WailsNetWebviewWindow"`，使用 `WNDPROC` 委托（保存在静态字段以防 GC 回收）。
- **WebView2 异步初始化**：使用 `TaskCompletionSource<bool>` 等待 `CoreWebView2Controller` 初始化完成。
- **静态实例表**：`Dictionary<IntPtr, Win32WebviewWindow>` 按 HWND 索引，WndProc 通过 HWND 反查实例分发消息。
- **消息处理**：覆盖 30+ Win32 消息，包括 `WM_SIZE`、`WM_GETMINMAXINFO`（最小/最大尺寸约束）、`WM_DPICHANGED`、`WM_DROPFILES`（拖放）、`WM_SETTINGCHANGE`（主题变化）、`WM_CLIPBOARDUPDATE`、`WM_KEYDOWN`（F12 打开 DevTools）等。
- **拖拽与缩放**：通过 `HTCAPTION` / `HTBOTTOMRIGHT` 命中测试值实现无标题栏拖动与右下角缩放。

### CsWin32 源生成器

按项目规范（AGENTS.md §1.1），Windows 平台**禁止使用 `PInvoke.*` 包**，必须通过 `Microsoft.Windows.CsWin32` 源生成器生成 Win32 绑定。所有 Win32 调用都通过 `Windows.Win32.PInvoke.*` 静态方法访问，例如：

```csharp
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.WindowsAndMessaging;

PInvoke.GetMessage(out var msg, default, 0, 0);
PInvoke.PostMessage(hwnd, WmAppPlatformEvent, (WPARAM)(nuint)id, default);
PInvoke.DwmSetWindowAttribute(hwnd, (DWMWINDOWATTRIBUTE)DwmwaUseImmersiveDarkMode, &value, ...);
```

CsWin32 在编译期根据 NativeMethods.txt 中的目标 API 名称生成强类型绑定，避免运行时反射与手写 `DllImport` 的维护成本。

## Linux 平台实现

### LinuxPlatformApp — GTK4 + WebKitGTK

[LinuxPlatformApp.cs](../../src/Wails.Net.Application.Linux/LinuxPlatformApp.cs) 使用 GirCore 0.8.1 提供的 GTK4 托管绑定。关键设计：

- **GTK 初始化**：`EnsureGtkInitialized()` 用 `GirCoreInitLock` + `Volatile` 双检保证 `gtk_init()` 仅执行一次，必须在 UI 线程上执行；初始化完成前 `_gtkInitialized` 保持 0，并发调用者会等待而不是带着未就绪的 GTK 继续执行。
- **GirCore 模块初始化分层**：GirCore 以内部库名（`GLib` / `GObject` / `Gio` / `Gtk`）发起 P/Invoke，必须在调用前执行对应 `Module.Initialize()` 注册 `DllImportResolver`，否则抛 `DllNotFoundException: Unable to load shared library 'Gio'`。因此初始化分为两层：`EnsureGioInitialized()` 只注册 GLib/GObject/Gio（不需要显示服务器，供 GMenu 模型构建等纯 Gio 路径使用），`EnsureGtkInitialized()` 在其之上再调用 `Gtk.Functions.Init()`（需要 DISPLAY/WAYLAND_DISPLAY）。纯菜单构建路径（如 `LinuxMenu`）不得依赖 GTK 层初始化，否则无头环境下会连带触发 `gtk_init` 失败。
- **主循环**：通过 `GLib.MainLoop` 驱动，`Run()` 阻塞直到 `Destroy()` 调用 `_mainLoop.Quit()`。
- **主题读取**：优先通过 `Gio.Settings`（gsettings C API）读取 `org.gnome.desktop.interface` schema 的 `color-scheme` 键，失败时回退到 `gsettings` 命令行子进程，再回退到 `GTK_THEME` / `COLOR_SCHEME` 环境变量。
- **强调色映射**：将 GNOME 的 `accent-color` 名称（如 `blue`、`teal`）映射为十六进制颜色字符串。
- **屏幕信息**：通过 `Gdk.Display.GetDefault().GetMonitors()` 枚举显示器，从 `Monitor.Geometry` 与 `Monitor.ScaleFactor` 构造 `Screen` 实例。
- **对话框**：使用 GTK4 `AlertDialog`（消息框）与 `FileDialog`（文件选择）。
- **主线程分发**：通过 `GLib.Functions.IdleAdd` 将回调投递到 GTK 主循环。
- **单实例锁**：`FileStream`（独占 + `DeleteOnClose`）+ UNIX domain socket 监听后续实例的 JSON 通知。

```csharp
// LinuxPlatformApp.cs 中的主题读取片段
var scheme = RunGsettingsGet(GnomeInterfaceSchema, "color-scheme");
if (scheme is not null && scheme.Contains("dark", StringComparison.OrdinalIgnoreCase))
    return true;
```

### LinuxWebviewWindow — WebKitGTK 封装

[LinuxWebviewWindow.cs](../../src/Wails.Net.Application.Linux/LinuxWebviewWindow.cs) 是 Linux 平台的 `IWebviewWindowImpl` 实现。关键设计：

- **窗口组合**：`Gtk.Window` 作为顶层容器，`Gtk.Box` 内嵌 `PopoverMenuBar`（应用菜单）与 `WebKit.WebView`。
- **WebKitGTK**：通过 `WebKit.WebView` 加载网页内容，支持 HTML/URL 加载、JS 执行、CSS 注入、前进后退、DevTools。
- **GirCore 缺口填补**：GirCore 0.8.1 未生成 `gdk_file_list_get_files` 等少量 API，`LinuxWebviewWindow` 通过手写 `DllImport` 补齐（仅在原生绑定缺失时使用，非通用做法）。

### wails:// 自定义协议注册

为避免 `file://` 协议带来的安全与跨域问题，Linux 实现仿照 Wails v3 注册了 `wails://` 自定义 URI scheme。由于所有窗口共享同一 `WebContext`，注册只执行一次：

```csharp
private static bool _wailsSchemeRegistered;

private void EnsureWailsSchemeRegistered()
{
    if (_wailsSchemeRegistered) return;
    _wailsSchemeRegistered = true;

    var context = _webView.GetContext();
    context.RegisterUriScheme("wails", OnWailsSchemeRequest);
}

// 加载静态资源时导航到 wails://localhost/
const string wailsUrl = "wails://localhost/";
_webView?.LoadUri(wailsUrl);
```

请求由 `OnWailsSchemeRequest` 处理，从 `Application.AssetServer` 读取静态资源并通过 `URISchemeResponse` 返回。

## Android 平台实现

### AndroidPlatformApp — .NET Android + WebView

[AndroidPlatformApp](../../src/Wails.Net.Application.Android/AndroidPlatformApp.cs) 是 Android 平台的 `IPlatformApp` 实现，使用 .NET Android 工作负载（`net10.0-android36.0`，最低 API Level 24）直接调用 `Android.Webkit.WebView` 等原生 API。关键设计：

- **Activity 模型**：`MainActivity` 继承 `WailsActivity`，在 `OnCreate` 中初始化 `AndroidPlatformApp`，并通过 `AndroidApplicationExtensions` 提供扩展方法。
- **WebView**：通过 `Android.Webkit.WebView` 加载前端，使用 `WebViewClient.ShouldInterceptRequest` 拦截 `wails://` 资源请求并委托到 `AssetServer`；通过 `WebMessageListener` 实现 IPC 双向通信。
- **主线程分发**：通过 `Handler(Looper.MainLooper)` 将回调投递到 Android 主线程。
- **单实例锁**：Android 系统默认单 Activity 实例，无需额外锁。
- **平台事件**：[AndroidPlatformEvents](../../src/Wails.Net.Application.Android/AndroidPlatformEvents.cs) 定义 12 个 Android 平台事件 ID（1267–1273, 1281–1285），对应 Activity 生命周期、电池、网络、主题、屏幕锁定等系统广播。`MapToCommonEvent(uint)` 将其中 7 个事件映射到公共 `ApplicationEventType`，由 `HandlePlatformEvent(uint)` 调用 `Application.Get()?.HandlePlatformEvent` 分发到事件系统。

### AndroidWebviewWindow — Android.Webkit.WebView 封装

`AndroidWebviewWindow` 是 Android 平台的 `IWebviewWindowImpl` 实现，将 `Android.Webkit.WebView` 包装为 Wails.Net 窗口模型。关键能力：
- HTML/URL 加载、JS 执行（`EvaluateJavascript`）、CSS 注入、前进后退、DevTools（`setWebContentsDebuggingEnabled`）。
- 通过 `WebMessageListener` 接收前端 `postMessage`，转发到 `MessageProcessor`。

### 移动端插件平台后端

7 个移动端插件的 Android 实现位于 [Wails.Net.Application.Android/Mobile](../../src/Wails.Net.Application.Android/Mobile)：

| 平台类 | 底层 Android API | 关键设计 |
|------|------|------|
| `AndroidBiometric` | `BiometricManager`（API 29+）+ `BiometricPrompt`（API 28+） | 通过 `Func<CancellationToken, Task<bool>>` 委托注入解耦 `FragmentActivity` |
| `AndroidNfc` | `NfcAdapter` + `Activity.OnNewIntent` | 通过读写委托注入，非 Android 环境降级 no-op |
| `AndroidBarcodeScanner` | `Intent.ActionGetContent` + 第三方扫描应用 | 通过 `Func<CancellationToken, Task<string>>` 委托注入 |
| `AndroidHaptics` | `Vibrator` / `VibratorManager`（API 31+） + `VibrationEffect`（API 26+） | 平台守卫用 `OperatingSystem.IsAndroidVersionAtLeast(int)` |
| `AndroidRuntimePlugin` | `Android.OS.Build` + `Toast.MakeText` | 提供 `device.info` / `toast.show` 命令，对应 Wails v3 `androidDeviceInfo` / `androidShowToast` |

**委托注入模式**：Activity 生命周期相关 API（`BiometricPrompt`、`OnNewIntent`、`OnActivityResult`）无法在单元测试中直接触发，因此平台类通过构造函数接受 `Func<...>` / `Action` 委托参数。`AndroidPlatformApp` 在 Activity 可用时注入实际实现，单元测试环境使用默认 null 委托降级为 no-op。这使 `Wails.Net.Application.Android.Tests` 可在 Windows 上运行（无需模拟器），详见 AGENTS.md §4.4。

## macOS 平台实现

macOS 实现参照 Wails v3 官方源码（`v3/pkg/application/*_darwin.go` / `*.m`，参考版本 `v3.0.0`（GA）；最初移植时为 `v3.0.0-beta.4`）移植，位于 [Wails.Net.Application.MacOS](../../src/Wails.Net.Application.MacOS)。由于 AppKit / WebKit 绑定（`net10.0-macos`）只能在 macOS 宿主编译，采用**双 TFM + 条件编译**策略：

| 目标 | 编译内容 | 说明 |
|------|---------|------|
| `net10.0` | `#else` 骨架（Server 降级 / no-op） | 任意宿主（Windows/Linux）可编译，保证 CI 与打包链路不依赖 macOS |
| `net10.0-macos` | `#if MACOS` 完整 AppKit + WKWebView 实现 | macOS 主机自动启用；也可 `-p:WailsNetEnableMacOS=true` 强制启用（需 macos 工作负载 + Xcode） |

.NET SDK 对 `net10.0-macos` 自动定义 `MACOS` 条件编译符号，代码按 `#if MACOS / #else` 双分支组织，同一文件两个目标共享接口契约。

### MacOSPlatformApp — NSApplication 主循环

[MacOSPlatformApp.cs](../../src/Wails.Net.Application.MacOS/MacOSPlatformApp.cs) 对应 Go 版 `application_darwin.go`：

- **主循环**：`NSApplication.SharedApplication.Run()` 阻塞，`Destroy()` 调 `Terminate`。
- **应用菜单**：`SetApplicationMenu(null)` 构建 macOS 默认菜单（App/Edit/Window/Help 角色菜单），否则由 `MacOSMenu` 构建 `NSApp.MainMenu`。
- **激活策略**：`ActivationPolicy` 由 `ApplicationOptions.Mac.ActivationPolicy` 配置（0=Regular、1=Accessory、2=Prohibited）。
- **暗色模式 / 强调色**：`NSUserDefaults` 的 `AppleInterfaceStyle` / `NSColor.ControlAccentColor`，对应 `isDarkMode` / `getAccentColor`。
- **屏幕**：主线程枚举 `NSScreen.Screens`，将 bottom-left 原点坐标系翻转为 top-left（主屏左上为 (0,0)），`Physical*` = 点值 × `backingScaleFactor`，对应 `screen_darwin.go`。
- **对话框**：`NSAlert`（消息框，sheet 或模态）、`NSOpenPanel` / `NSSavePanel`（文件对话框，`Begin`/`BeginSheet` 异步回调 + `TaskCompletionSource`），对应 `dialogs_darwin.go`。
- **单实例**：`NSTemporaryDirectory` 文件锁（`FileShare.None`）+ `NSDistributedNotificationCenter` 通知（object 传参规避沙盒限制），对应 `single_instance_darwin.go`。
- **主线程调度**：`NSThread.IsMain` 判断 + `InvokeOnMainThread` 异步 + `DispatchOnMainThreadSync`（SemaphoreSlim 同步等待）静态辅助，供窗口与菜单调用。

### MacOSWebviewWindow — WKWebView + NSWindow

[MacOSWebviewWindow.cs](../../src/Wails.Net.Application.MacOS/MacOSWebviewWindow.cs) 对应 Go 版 `webview_window_darwin.go` + `.m`，并参照 DevToys（`DevToys.MacOS/Controls/BlazorWebView/BlazorWKWebView.cs`）验证 `.NET for macOS` 绑定 API：

- **窗口创建**：按 `Frameless` / `CornerType` / `CornerRadius` 组合 `NSWindowStyleMask`（Borderless 或 Titled|Closable|Miniaturizable|Resizable|FullSizeContentView）。
- **运行时注入**：`WKUserScript`（document start）注入 `Application.GenerateRuntimeJs(false)` 生成的 `window._wails` 标志，与 Linux `InjectRuntimeJs` 时机一致。
- **上行消息**：`WKScriptMessageHandler("external")` → `HandleMessageFromFrontend`（对应 transport 的 `window.webkit.messageHandlers.external.postMessage`）；响应经 `EvaluateJavaScript`（带 completionHandler 重载，对齐 DevToys）调 `window.__wailsNative.onMessage` 下行。
- **wails:// 自定义协议**：`WKUrlSchemeHandler` 处理 `wails://localhost/`：POST `/wails/message` 走 IPC（`HandleMessageFromFrontend` + JSON 响应），GET 走 `AssetServer.ServeAsync`（含 SPA 回退与 MIME 推断），响应带 `Cache-Control: no-cache`（对齐 DevToys 防缓存）。
- **外部链接策略**：`DecidePolicy` 拦截顶层导航——`wails://` 与 `http(s)://localhost` 留在 WebView，其余链接交由 `NSWorkspace` 默认浏览器打开并取消导航（对齐 DevToys `WebViewNavigationDelegate.DecidePolicy`）。
- **窗口事件**：NSWindow 强类型事件（`DidResize`/`DidMove`/`DidBecomeKey`/`DidMiniaturize`/`DidEnterFullScreen` 等）→ `DispatchWindowEvent(WindowEventType)`，映射到 1000+ 的公共事件枚举。
- **位置坐标**：`SetPosition`/`GetPosition` 使用主屏 top-left 原点（Y-down）约定，与屏幕枚举、Windows/GTK 对齐。
- **JS 对话框**：`WKUIDelegate` 将 JS `alert`/`confirm`/`prompt` 转发到 `NSAlert`（sheet 呈现，参照 DevToys `WebViewUiDelegate`）。
- **DevTools**：`Preferences.SetValueForKey(developerExtrasEnabled)` 启用 Web Inspector（参照 DevToys），调试走 Safari「开发」菜单。
- **透明背景**：`SetValueForKey(drawsBackground)` KVC 键（参照 DevToys）。

### 主题监听与入口（参照 DevToys）

- **入口**：`Run()` 执行 `NSApplication.Init()`（对齐 DevToys `Program.cs` 的 Init → SharedApplication → Main 流程）。
- **系统主题变更**：KVO 监听 `NSApplication.EffectiveAppearance`（`MacSystemThemeObserver`，参照 DevToys `ThemeListener.SystemThemeObserver`），切换时经 `HandlePlatformEvent(ApplicationEventType.ThemeChanged)` 分发 `wails:theme:changed` 事件。
- **明暗判定**：`EffectiveAppearance.FindBestMatch(NameAqua, NameDarkAqua)`（`MacOSPlatformApp.IsDarkMode` 与 `MacOSEnvironmentManager.IsDarkMode` 统一使用），替代 NSUserDefaults 的 AppleInterfaceStyle。
- **剪贴板**：所有 NSPasteboard 操作调度到主线程（对齐 DevToys `Clipboard.cs`），文件/图片用 `ReadObjectsForClasses` / `WriteObjects` + `NSImage.AsTiff` 标准做法。

### 系统集成组件

| 组件 | 底层 API | 对应 Go 文件 |
|------|---------|-------------|
| `MacOSMenu`（IMenuImpl） | `NSMenu` / `NSMenuItem`（整树重建；Activated 事件分发回调；keyEquivalent 转换） | `menu_darwin.go` / `menuitem_darwin.go` |
| `MacOSSystemTray`（ISystemTrayImpl） | `NSStatusItem` + `NSStatusBarButton`（左右键/双击区分） | `systemtray_darwin.go` |
| `MacOSClipboard`（IClipboardImpl） | `NSPasteboard`（文本/HTML/图片 TIFF/文件） | `clipboard_darwin.go` |
| `MacOSKeyBindingManager`（IKeyBindingManager） | Carbon `RegisterEventHotKey` + `UnmanagedCallersOnly` 回调（kVK 键码表 + Carbon 修饰掩码，无需辅助功能权限） | `global_shortcut_darwin.go` |
| `MacOSKeychain`（IPlatformKeychain） | `Security.framework`（`SecRecord`/`SecKeyChain`，GenericPassword） | `internal/keychain/keychain_darwin.go` |
| `MacOSBrowserManager`（IBrowserManager） | `NSWorkspace.SharedWorkspace.OpenUrl` | `internal/browser` |
| `MacOSAutostartManager`（IAutostartManager） | LaunchAgent plist + `launchctl bootstrap/bootout`（开发期未打包二进制同样可用） | `autostart_darwin.go` |
| `MacOSEnvironmentManager`（IEnvironmentManager） | `NSUserDefaults` / `NSColor` / `RuntimeInformation` | `environment_manager_darwin.go` |

### 选项模型

`ApplicationOptions.Mac`（[MacOptions.cs](../../src/Wails.Net.Application/Options/MacOptions.cs)）与 `WebviewWindowOptions.Mac`（`WebviewWindowMacOptions`）承载平台配置：激活策略、标题栏（AppearsTransparent/Hide/HideTitle/FullSizeContent/Toolbar）、背景类型（Normal/Transparent/Translucent）、圆角、窗口层级、WKWebView 偏好（TabFocusesLinks、AllowsMagnification、EnableAutoplayWithoutUserAction 等），对齐 Wails v3 `Options.Mac` 结构。

### 分发与验证

- **打包**：`Wails.Net.Bundle.MacOS` 聚合包（与 `Sdk` 的 `net10.0-macos` TFM 映射），随 `WailsNetEnableMacOS`/主机判断条件启用。
- **验证**：Windows/Linux 上仅能编译 `net10.0` 骨架目标；完整 AppKit 分支需在 macOS 上以 `net10.0-macos` 目标编译运行验证。骨架目标的纯逻辑（DIP 换算、accelerator 键码表、LaunchAgent plist、环境目录布局、管理器注册）由 `tests/Wails.Net.Application.MacOS.Tests` 覆盖，并在 CI 的 `test-macos` 作业中运行。

## Server 模式

Server 模式提供无 GUI 的 no-op 实现，用于容器化部署、CI/CD 测试与无头环境。三个核心桩实现均位于 `Wails.Net.Application.Platform.ServerMode` 命名空间：

### ServerPlatformApp

[ServerPlatformApp.cs](../../src/Wails.Net.Application/Platform/ServerMode/ServerPlatformApp.cs) 的核心是使用 `ManualResetEventSlim` 模拟阻塞主循环：

```csharp
private readonly ManualResetEventSlim _shutdownEvent = new(initialState: false);

public int Run()
{
    _shutdownEvent.Wait();   // 阻塞直到 SignalShutdown 被调用
    return 0;
}

public void SignalShutdown() => _shutdownEvent.Set();
```

所有 GUI 操作为空，`IsDarkMode()` 返回 `false`，`GetAccentColor()` 返回 `"#000000"`，对话框返回默认值（0 / null / 空数组）。

### ServerWebviewWindow

[ServerWebviewWindow.cs](../../src/Wails.Net.Application/Platform/ServerMode/ServerWebviewWindow.cs) 是最大的桩类 —— 为 `IWebviewWindowImpl` 的所有方法提供空实现，状态查询返回 `false` / `(0, 0)` / 空字符串。

### ServerClipboard

[ServerClipboard.cs](../../src/Wails.Net.Application/Platform/ServerMode/ServerClipboard.cs) 的 `GetText()` 返回 `""`，`GetImage()` 返回 `null`，`GetFiles()` 返回空数组。

**用途**：

- **容器化部署**：在 Docker 容器中运行无 GUI 后端服务，仍能复用绑定、事件、IPC 等核心能力。
- **CI/CD 测试**：单元测试和集成测试可在无头 CI 环境运行（参见 AGENTS.md §4.4 中跨平台测试策略）。
- **降级运行**：仅在显式 Server 模式或探测完全未命中时降级；已识别的平台缺少实现/原生依赖时应显式报告错误，不能假装 GUI 可用。

## WebView 抽象 — IWebView

[IWebView.cs](../../src/Wails.Net.Application/WebView/IWebView.cs) 是平台无关的 WebView 抽象接口，统一 Windows WebView2 与 Linux WebKitGTK 的事件模型。它定义了所有 WebView 共有的能力：

```csharp
public interface IWebView : IDisposable
{
    uint WindowId { get; }
    string Url { get; }
    string Title { get; }
    bool CanGoBack { get; }
    bool CanGoForward { get; }
    WebViewLoadStatus LoadStatus { get; }

    Task NavigateAsync(string url);
    Task LoadHtmlAsync(string html);
    Task<string> ExecuteScriptAsync(string javascript);
    Task InjectCssAsync(string css);
    Task PostMessageAsync(string json);
    void SetZoom(double zoom);
    void GoBack();
    void GoForward();
    void Reload();
    void Stop();
    void OpenDevTools();
    void CloseDevTools();

    event EventHandler<WebViewMessageEventArgs>? MessageReceived;
    event EventHandler<WebViewNavigationEventArgs>? NavigationStarted;
    event EventHandler<WebViewNavigationEventArgs>? NavigationCompleted;
    event EventHandler<string>? TitleChanged;
}
```

`IWebView` 与 `IWebviewWindowImpl` 的关系：`IWebviewWindowImpl` 是面向窗口的完整契约（包含窗口管理、菜单、特效等），而 `IWebView` 仅抽象 WebView 本身的能力，便于在非窗口场景下复用（如未来嵌入到其他容器）。当前 Windows 与 Linux 的 `IWebviewWindowImpl` 实现分别内嵌 `CoreWebView2` 与 WebKitGTK `WebView`，并未直接实现 `IWebView`，但通过相同的语义模型（加载、执行、消息、导航事件）保持一致性。

## 跨平台设计决策 — Managed Wrappers 而非 C++/CLI

AGENTS.md §1.2 明确规定 Wails.Net 采用 **Managed Wrappers（托管封装）** 策略：

| 维度 | 选择 | 原因 |
|------|------|------|
| Windows 互操作 | CsWin32 源生成器 | 编译期生成强类型绑定，避免运行时反射；与 .NET 10 SDK 深度集成；社区活跃 |
| Linux 互操作 | GirCore 0.8.1 | 基于 GObject Introspection 自动生成 GTK4/WebKitGTK/GIO 绑定；维护成本低 |
| 混合模式 | **禁止 C++/CLI** | C++/CLI 仅 Windows 可用，破坏跨平台一致性；构建工具链复杂；与 .NET 10 兼容性差 |

### 为何不使用 C++/CLI？

1. **跨平台限制**：C++/CLI 仅在 Windows 上可用，与项目同时支持 Windows + Linux 的目标冲突。
2. **构建复杂度**：C++/CLI 需要混合原生 C++ 编译器与 .NET 编译器，引入 MSBuild 复杂性与调试困难。
3. **AOT 兼容性**：.NET 10 推进 Native AOT 时，C++/CLI 是已知的不兼容点；Managed Wrappers 与源生成器策略天然 AOT 友好。
4. **维护成本**：CsWin32 与 GirCore 都通过源生成器/绑定生成器在编译期产出强类型代码，原生 API 升级时只需更新生成器配置，无需手写 `DllImport`。

### 为何禁止 PInvoke.* 包？

AGENTS.md §7.4 明确禁止 `PInvoke.*` 包。CsWin32 是其官方继任者，由 Windows 团队维护，优势包括：

- **按需生成**：通过 `NativeMethods.txt` 声明所需 API，源生成器自动生成所有依赖类型。
- **签名正确性**：自动处理 `SAFEARRAY`、`COM` 接口、`SafeHandle` 等复杂场景。
- **AOT 与 trimming 友好**：生成静态代码，无运行时反射，符合 .NET 10 的 AOT 路线。

> 例外：`LinuxWebviewWindow` 中存在少量手写 `DllImport`（如 `gdk_file_list_get_files`），这是 GirCore 0.8.1 绑定缺口的临时补救，仅用于弥补生成器未覆盖的 API，并非通用策略。

## Windows 可选自绘宿主（AwAUI）

### 方案与边界

采用方案 B，由 AwAUI 管理顶层窗口、UI 消息循环、布局和 WebView 宿主。Wails.Net 继续负责 Generic Host、DI、绑定、IPC、资源和权限。AwAUI 依赖仅由显式引用 `Wails.Net.Application.AwAUI` 的项目引入。默认 `UseWailsPlatform()` 路径保持原有平台实现。

| 模块 | 职责 |
|------|------|
| [AwPlatform](../../src/Wails.Net.Application.AwAUI/AwPlatform.cs) | `UseAwAUI` 注册、STA 调度、启动与关闭 |
| [AwWindowManager](../../src/Wails.Net.Application.AwAUI/AwWindowManager.cs) | `OpenNative`、`OpenHybrid`、`OpenMultiHybrid`、物理窗口与端点查找和释放 |
| [AwPlatform.Menu](../../src/Wails.Net.Application.AwAUI/AwPlatform.Menu.cs) | AwAUI 原生菜单与 Wails 菜单模型适配 |
| [AwPlatform.Dialogs](../../src/Wails.Net.Application.AwAUI/AwPlatform.Dialogs.cs) | STA 调度、系统对话框与文件选择 |
| [AwEndpoint](../../src/Wails.Net.Application.AwAUI/AwEndpoint.cs) | WebView 消息桥、来源限制、资源请求与 AssetServer 对接 |
| [IHostedWindowPlatform](../../src/Wails.Net.Application/Platform/IHostedWindowPlatform.cs) | 可选宿主的 UI 就绪通知 |
| [INativeIpcEndpoint](../../src/Wails.Net.Application/Transport/INativeIpcEndpoint.cs) | 与窗口实现独立的原生消息收发契约 |

P2 新增 `OpenMultiHybrid(name, options, views, content)`，同一物理窗口可承载多个独立 WebView。首个网页名必须等于物理窗口名，所有网页名称为全局唯一小写 DNS 主机名；每个网页拥有独立 Wails ID、`app://网页名/入口` 源、控制器及 IPC 端点。原 `OpenHybrid`、`AwWindow.Id/Controller/Source` 保持单网页兼容，`AwWindow.Views` 提供只读端点列表。纯自绘窗口不注册网页端点。任一注册失败回滚已分配的其他端点；物理窗口关闭，或通过核心关闭其任一逻辑 ID 时，回收全部端点及窗口。定向事件必须使用具体网页 ID，活动物理窗口返回首个 ID；不是以一个 ID 混发到多个网页。入口必须为本地相对路径，页面导航限制在入口地址、宿主校验来源。所有窗口及菜单操作在 UI STA 调度执行。

AwAUI 0.3.28 负责消息循环、菜单与消息框。可选 AwAUI 模块多目标为 `net10.0`（Linux/macOS 自绘宿主）与 `net10.0-windows10.0.19041.0`（Windows 自绘宿主）：Windows 腿复用 Win32 原生文件选择（`IFileOpenDialog`/`IFileSaveDialog`）与纯 Win32 剪贴板、托盘及单实例实现，并提供 DComp 实时合成后端；非 Windows 腿仅依赖 `Wails.Net.Application` 与跨平台 AwAUI 后端包（不引用 `Wails.Net.Application.Windows` 或 WebView2），文件选择/剪贴板/托盘/主题/屏幕/强调色走 AwAUI 平台服务，单实例复用纯 BCL 命名管道与 Mutex 实现。默认 SDK 不引入 AwAUI。应用显式注入的管理器优先于平台默认值。

每个网页控制器在导航前绑定独立的资源处理器。普通消息经 `NativeIpcTransport` 收发，超过原生通道限制的消息经同源 `POST /wails/message` 进入共享请求管线。等待网页就绪时使用 `await app.WaitForIpcReadyAsync(view.Id, token)`，建议为旧前端配置超时。导航、端点替换或关闭会使旧等待失效。纯自绘窗口没有 IPC 端点。

启用 `TrayPlugin` 后为允许管理托盘的窗口授予 `tray:allow-set`。`@wailsnet/plugin-tray` 的 `tray.create({ iconData })` 接受 Base64 图标，Windows 支持 PNG 和 ICO。应用只持有一个活动插件托盘，重复创建前调用 `tray.destroy()`。用 `tray.on("click", callback)` 订阅创建网页的点击事件，返回值可取消订阅。由 C# 创建时，使用 `desktopApp.Services.GetRequiredService<TrayHolder>().ActiveTray` 关联插件，并直接订阅原生事件。

| 服务 | 当前支持 | 边界 |
|---|---|---|
| 原生应用菜单 | 嵌套、分隔、选中、回调、清空、窗口管理与编辑角色 | 编辑命令仅发给有焦点的网页，受浏览器编辑权限限制。纯自绘窗口禁用网页编辑角色 |
| 原生消息框 | 系统本地化确定/取消、是/否、是/否/取消，明确取消回调、无宿主或退出返回未选择 | 任意自定义按钮标签、非首位默认按钮等不可表达的组合显式拒绝，不冒充确认 |
| 原生文件框 | Windows 文件与目录单选、多选或混选，保存路径、初始目录、隐藏文件、过滤器与默认文件名；Linux/macOS 通过 AwAUI `StorageProvider` 提供文件/目录选择与保存，取消返回 null | 非 Windows 不支持文件与目录原生混选（默认按文件多选处理）；混选汇总策略与 `CreateDirectories` 由平台侧决定 |
| WebView 叠层 | Windows 实时模式（默认）由 `DCompLiveWebViewBackend` 经 WebView2 CompositionController 与 DComp 视觉树实时呈现；多 WebView 在窗口 DComp 根视觉下叠放。浮层遮挡按 `AutoFreezeOnOverlay` 处理：默认 `true` 时遮挡期间由 AwAUI 快照承接画面并隐藏 DComp 视觉，关闭浮层恢复实时视觉；非 Windows 使用原生叠加 | 外部 DComp 目标层叠在 AwAUI 自绘窗口主画布之上，因此当自绘模态遮罩必须与遮挡区实时画面同时混合显示时仍需启用快照承接（`AutoFreezeOnOverlay=true`）；不支持将网页画面作为 AwAUI 内部纹理任意穿插在自绘元素层级之间 |

`GetFlags` 中 `WindowHost=awaui`、`MultipleWebViews=true` 固定返回。Windows 实时模式默认返回 `Platform="windows"`、`WebViewOverlayMode="live"`、`LiveWebViewComposition=true`；设置环境变量 `AWAUI_LIVE_COMPOSITION=0` 可回退原生叠加路径（`WebViewOverlayMode="snapshot"`、`LiveWebViewComposition=false`）。Linux/macOS 返回 `Platform="linux"|"macos"`、`WebViewOverlayMode="native-overlay"`、`LiveWebViewComposition=false`，调用方不得把原生叠加或快照当作实时 DComp 合成。

### 实施进度

| 阶段 | 状态 | 验证内容 |
|------|------|----------|
| P0 | 已完成 | Windows 独立示例验证自绘窗口、WebView2、AssetServer、生成绑定、双向事件、缩放及快照恢复 |
| P1 | 已完成 | 提取可选 NuGet 模块、统一窗口 ID、独立 IPC 端点、窗口级取消隔离、关闭回收及回归测试 |
| P2-A | 已完成并实测 | 同窗双网页定向 ACK、全局名称冲突和非法入口回滚、关闭全回收 |
| P2-B | 已完成基础原生集成并实测 | 真实 HMENU 及 WM_COMMAND、选中回调、清空移除，消息确认、合成文件选择、多选和保存取消 |
| P3 | 系统服务安全片完成；依赖能力缺口仍在 | Windows物理/DIP屏幕、应用级主题及关闭待处理对话框；真正实时合成、完整菜单/文件框及其他平台仍未完成 |

P1 同时修复启动就绪信号竞态、事件回调中退订导致的集合修改、多行字符串生成转义及 WebView2 初始化期间关闭的异常。实现及测试以 [混合示例](../../examples/Wails.Net.Demo.AwAUI/Program.cs) 和上述源码为准。

### 使用与验证

Windows 项目显式引用模块，使用 `builder.UseAwAUI(windows => ...)` 在 UI 就绪后创建窗口。窗口内容工厂可通过 `windows.Services` 获取 DI 服务。混合页面需要配置 `Assets.RootPath`。完整调用见示例。

在 Windows 桌面会话中运行以下命令。

```powershell
dotnet run --project examples/Wails.Net.Demo.AwAUI -- --smoke
dotnet run --project examples/Wails.Net.Demo.AwAUI -- --native --smoke
```

2026-12-27 P1 历史基线：Windows x64 Release 验证通过。混合冒烟覆盖三个窗口、两个 IPC 端点、定向回执、缩放和快照恢复，退出后端点数为零。纯自绘冒烟确认无网页端点。Application 测试通过 1791 项，SourceGenerators 通过 25 项，Windows 窗口 GUI 测试通过 17 项。原有 Binding 示例 Release 构建成功，依赖清单无 AwAUI。可选模块已通过本地 NuGet 包消费验证。

2026-12-27 P2 验收：Windows x64 Release 编译零警告/错误；混合示例三物理窗口、三个网页端点（其中两个在同一原生窗口），验证两个独立定向 ACK、重复名称回滚和关闭后端点数零；原纯自绘路径端点仍为零。新增 `--platform-smoke`（交互式合成验收）：原生 HMENU 与 WM_COMMAND 回调、复选项与模型同步、菜单清空/移除；实际系统消息框确认、选择临时合成 TXT、多选和保存取消（未创建保存文件）均通过，退出码 0。仅测试合成数据。本轮全量 Application TUnit 1791/1791、SourceGenerators 25/25、传统 Win32WebviewWindow GUI 定向 17/17 通过。普通 Windows、Linux TFM Binding Release 构建均零警告/错误，依赖图没有 AwAUI。另一次 Windows 默认全套 112 通过、133 个 GUI 显式跳过、1 个现有剪贴板 RoundTrip 报系统 ExternalException；未改剪贴板实现，不把默认全套称为全绿。

```powershell
dotnet run --project examples/Wails.Net.Demo.AwAUI -- --platform-smoke
```

验收入口等待 Wails-QA-Menu 中的 Wails-QA-Check（勾选）；确认 Wails-QA-Message，打开名为 Wails-QA-pick.txt 的临时合成文件，然后取消多选和保存。该入口仅测试，不能用于生产业务数据。

**实时合成与跨平台自绘实现（2026-12-28）：** 上游 AwAUI 0.3.28 仍未提供公共 `CompositionController`/共享纹理入口，因此本模块实现了独立 Windows 后端 `DCompLiveWebViewBackend`（通过 `UseWebView` 的 `CustomBackend` 注入 `WebViewRegistry`），并在 Windows 默认启用：
- **合成面**：每个网页调用 `CoreWebView2Environment.CreateCoreWebView2CompositionControllerAsync`，将其 `RootVisualTarget` 绑定到本模块在窗口 `IDCompositionTarget`/`RootVisual` 下创建的独立 `IDCompositionVisual`；不使用上游子窗口 WebView 渲染区域，也不以连续截图冒充实时画面。网页背景支持 alpha（`SetBackgroundColor`），可由 DWM 直接进行半透明混合。
- **布局、DPI 与裁剪**：实例提供一个 0×0 STATIC 辅助 HWND 作为 `NativeViewHandle`，AwAUI 的 `NativeViewHostElement`/`Win32NativeViewSlot` 照常按布局计算 `NativeViewLayout` 并同步裁剪容器与辅助 HWND 几何、可见性；`DCompLiveSession` 在窗口绘制/移动/尺寸/显隐/DPI 变更时读取这些几何，按物理像素设置 DComp 视觉 `OffsetX/Y`、`IDCompositionRectangleClip`（祖先溢出裁剪交集）和控制器 `Bounds`（`UseRawPixels`）与 `RasterizationScale`。
- **子窗口空气域与输入**：裁剪容器与辅助 HWND 通过 WndProc 子类化拦截 `WM_ERASEBKGND`/`WM_PAINT` 做到零绘制透明；鼠标移动、按键、滚轮/横向滚轮经会话统一命中测试（可见 DComp 矩形，多网页按叠放顺序）转发给 `SendMouseInput`，并处理捕获、悬停离开、`CursorChanged` 光标与 `SetFocus`→`MoveFocus` 焦点交接。
- **叠层边界与验收状态**：由于 AwAUI 主窗口自绘像素位于外部 DComp 目标之下，模态 `OverlayRoot` 若要显示在遮挡区网页之上，默认仍由 `AutoFreezeOnOverlay` 走既有快照承接（此时 DComp 视觉脱离根树，不做连续截图）；纯自绘弹窗在不与网页矩形重叠、或显式关闭 `AutoFreezeOnOverlay` 时，网页保持实时渲染。代码已通过双 TFM 构建与 Linux/macOS 交叉构建、NuGet 打包检查；**测试与运行时冒烟按要求未运行**，半透明叠层观感、输入命中、混合 DPI、多网页、设备丢失恢复和资源释放仍需实机验收。非 Windows 自绘宿主（Linux Wayland/X11/Framebuffer 与 macOS AppKit）及 AwAUI 平台系统服务已接入 `net10.0` 腿，同样待对应系统实机验收。

## 小结

Wails.Net 平台抽象层通过**接口分层 + 委托工厂 + 托管封装**三层设计，实现了核心代码与平台代码的彻底解耦：

- **接口层**（`IPlatformApp`、`IWebviewWindowImpl`、子接口）位于核心项目，定义平台无关契约。
- **工厂层**（`PlatformFactory`）按平台名查委托表创建实例，委托由平台包的 `[ModuleInitializer]` 登记，避免核心项目对平台包的硬依赖。
- **实现层**：Windows（CsWin32 + WebView2）、Linux（GirCore + GTK4 + WebKitGTK）、macOS（AppKit + WKWebView）、Android（原生 WebView）、Server（no-op 桩）五套实现各自独立，互不引用。

Server 模式作为降级路径，保证应用在无 GUI 环境下仍能运行核心能力，是 CI/CD 与容器化部署的关键支撑。`IWebView` 接口进一步抽象 WebView 本身，为未来扩展场景（如嵌入式 WebView、无窗口 WebView）预留了空间。


### 2026-12-27 P3 Windows 原生系统服务安全片

- AwAUI 可选宿主不再对屏幕、暗色和强调色返回固定空值。AwAUI 的 Screen.Bounds 是逻辑像素，不能用它推断真实物理原点；通过仓库已有的 CsWin32（PrivateAssets=all，无新增运行时依赖）在临时 per-monitor V2 线程 DPI 上下文读取原生 Win32 显示器边界、工作区和每屏有效 DPI，结束恢复原上下文。Wails ScreenManager 负责原有 Chromium 风格布局和舍入策略；断开布局边的屏幕保留原生原点并自身缩放。每次读取刷新，不修改系统 DPI、不缓存可变 Screen 给调用方。主屏唯一，枚举异常返空而非伪造。旋转暂仍为0。
- 系统暗色只读 Windows AppsUseLightTheme；强调色使用 DwmGetColorizationColor 的 ARGB 转 #RRGGBB（参照 [Win32 原生接口](https://learn.microsoft.com/windows/win32/api/dwmapi/nf-dwmapi-dwmgetcolorizationcolor)），保留普通 Windows 原实现。SetThemeMode 通过 STA 应用所有自绘/混合窗口，新窗口继承明确的应用模式；未发生明确应用覆盖时保留 WindowOptions 的原生选择。不修改用户 Windows 主题。系统主题事件桥接/非Windows仍待。
- Destroy 在请求 dispatcher 关闭前取消对话框等待。仅新增明确的待处理请求取消保证：--shutdown-smoke 在真实 UI dispatcher 被测试短暂占用时，工作线程待打开的合成消息框获得取消 -1，主循环结束、IPC=0，退出0。尚未证明已经显示的原生模态会被自动关闭或完整异步平台关闭语义。
- 实机 Windows 两屏：主屏物理 (0,0) 2560×1600、逻辑1707×1067；副屏物理(-3840,0) 3840×2160、逻辑(-2560,0) 2560×1440；两屏真实有效 DPI144/1.5，工作区物理顶部48对应逻辑32，实际主 HWND 的 GetDpiForWindow=144、主屏及工作线程结果一致。两真实窗口 Light→Dark→System、后创建窗口状态继承通过；OS暗色 true、实际强调色 #006FC4，0警告/错误。真实默认可见 --smoke 通过 952→752 viewport、快照恢复、3窗口3端点、同窗两定向ACK及回滚/关闭；隐藏启动第一次 Resize 超时，改按真实可见窗口入口重跑通过，不冒称隐藏运行通过。--native --smoke 与 --shutdown-smoke 均退出0。
- 实时合成已通过自研 `DCompLiveWebViewBackend`（WebView2 CompositionController + DirectComposition 视觉树）在代码层接入，Windows 实时模式下 `LiveWebViewComposition=true`；非 Windows 仍为原生叠加并如实声明 `LiveWebViewComposition=false`。因本轮跳过测试与实机冒烟，混合不同 DPI 比例、旋转/热插拔、半透明叠层、多网页命中与设备丢失、Linux/macOS 实机系统服务和每窗口资产授权仍未验证。

全量回归：Application TUnit 1793/1793、SourceGenerators 25/25，Windows/Linux TFM 默认 Binding Release 均零警告/错误，默认依赖图没有 AwAUI。独立 Demo 作为现有可选模块验收入口。
