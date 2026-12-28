using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Gio;
using GLib;
using Gtk;
using WebKit;
using Wails.Net.Application.Menus;
using Wails.Net.Application.Webview;
using Wails.Net.Application.Options;
using Wails.Net.Application.Windows;
using Wails.Net.Events;
using Menu = Wails.Net.Application.Menus.Menu;
using WailsApplication = Wails.Net.Application.Application;

namespace Wails.Net.Application.Platform;

/// <summary>
/// Linux 窗口的三态快照，对应 Go 版 webview_window_linux.go 中的 <c>linuxWindowState</c>。
/// 用于比较 GDK Toplevel 状态位变化并派发窗口事件。
/// </summary>
/// <param name="Minimised">是否最小化。</param>
/// <param name="Maximised">是否最大化。</param>
/// <param name="Fullscreen">是否全屏。</param>
internal readonly record struct LinuxWindowState(bool Minimised, bool Maximised, bool Fullscreen);

/// <summary>
/// Linux 平台的 Webview 窗口实现，对应 Go 版的 webview_window_linux.go。
/// 通过 Gtk.Window 创建原生窗口，使用 WebKitGTK 承载 Web 内容。
/// </summary>
public sealed partial class LinuxWebviewWindow : IWebviewWindowImpl, IDisposable
{
    /// <summary>
    /// 原生 gdk_file_list_get_files 函数，从 GdkFileList 取出 GFile* 链表。
    /// GirCore 0.8.0 未生成此方法的托管包装，需手动 P/Invoke。
    /// </summary>
    /// <param name="fileList">GdkFileList* 原生指针。</param>
    /// <returns>返回 GSList* 链表，包含 GFile* 指针。</returns>
    [DllImport("gtk-4", EntryPoint = "gdk_file_list_get_files")]
    private static extern IntPtr GdkFileListGetFiles(IntPtr fileList);

    /// <summary>
    /// 原生 g_file_get_path 函数，从 GFile* 取出本地路径字符串。
    /// </summary>
    /// <param name="file">GFile* 原生指针。</param>
    /// <returns>返回新分配的 UTF-8 路径字符串，调用者需用 g_free 释放。</returns>
    [DllImport("gio-2.0", EntryPoint = "g_file_get_path")]
    private static extern IntPtr GFileGetPath(IntPtr file);

    /// <summary>
    /// 原生 g_free 函数，释放 GLib 分配的内存。
    /// </summary>
    /// <param name="ptr">待释放的内存指针。</param>
    [DllImport("glib-2.0", EntryPoint = "g_free")]
    private static extern void GFree(IntPtr ptr);

    /// <summary>
    /// 原生 g_slist_free 函数，释放 GSList 链表结构。
    /// </summary>
    /// <param name="slist">GSList* 原生指针。</param>
    [DllImport("glib-2.0", EntryPoint = "g_slist_free")]
    private static extern void GSlistFree(IntPtr slist);

    /// <summary>
    /// 原生 g_bytes_get_data 函数，从 GBytes 取出数据指针与大小。
    /// 用于读取 IPC 请求体（GInputStream → GLib.Bytes → 原生字节）。
    /// </summary>
    /// <param name="bytes">GBytes* 原生指针。</param>
    /// <param name="size">输出：数据字节数。</param>
    /// <returns>指向数据的只读指针，无需释放（数据由 GBytes 拥有）。</returns>
    [DllImport("glib-2.0", EntryPoint = "g_bytes_get_data")]
    private static extern IntPtr GBytesGetData(IntPtr bytes, out nuint size);

    /// <summary>
    /// 应用内页面（含 <see cref="SetHTML"/> 生成的文档）的基线 URL。
    /// 对齐 Wails v3.1.0 <c>linux_purego.go</c> 的 <c>setHTML</c>：使用 <c>wails://</c> 作为基线 URL
    /// （<c>webkit_web_view_load_alternate_html</c>），而不是 <c>about:blank</c>。
    /// 这里采用带 host 的形式，使相对资源解析与 IPC 同源校验都能正常工作。
    /// </summary>
    private const string WailsBaseUrl = "wails://localhost/";

    /// <summary>
    /// 窗口 ID。
    /// </summary>
    private readonly uint _id;

    /// <summary>
    /// 窗口选项。
    /// </summary>
    private readonly WebviewWindowOptions _options;

    /// <summary>
    /// Linux 平台特定应用级选项，用于配置 WebKitGTK 运行时环境。
    /// 对应 Wails v3 Go 版本 <c>Options.Linux</c>，全局生效于所有窗口共享的浏览器环境。
    /// 为 null 时使用系统默认 WebKitGTK 配置。
    /// </summary>
    private readonly LinuxOptions? _linuxOptions;

    /// <summary>
    /// R2-4：当前窗口的 <see cref="WebviewRequestPipeline"/>，懒加载并缓存。
    /// </summary>
    private WebviewRequestPipeline? _pipeline;

    /// <summary>
    /// GTK 原生窗口实例。
    /// </summary>
    private Window? _window;

    /// <summary>
    /// WebKitGTK WebView 实例。
    /// </summary>
    private WebView? _webView;

    /// <summary>
    /// 窗口是否已关闭。
    /// </summary>
    private bool _closed;

    /// <summary>
    /// 窗口是否可见（GTK4 无直接查询方法，通过跟踪状态实现）。
    /// </summary>
    private bool _visible;

    /// <summary>
    /// 上次观测到的窗口最小化状态（由 GDK Toplevel state 派生）。
    /// </summary>
    private bool _minimised;

    /// <summary>
    /// 上次观测到的窗口最大化状态（由 GDK Toplevel state 派生）。
    /// </summary>
    private bool _maximised;

    /// <summary>
    /// 上次观测到的窗口全屏状态（由 GDK Toplevel state 派生）。
    /// </summary>
    private bool _fullscreen;

    /// <summary>
    /// 是否已建立 GDK Toplevel 状态基线。
    /// 首次观测只派发当前处于激活态（最大化/最小化/全屏）的事件，
    /// 对应 Go 版 <c>changedLinuxWindowStateEvents</c> 的 <c>observed</c> 参数。
    /// </summary>
    private bool _surfaceStateObserved;

    /// <summary>
    /// 窗口的 GDK Surface（Toplevel），用于订阅 surface 级信号（state 通知 / 尺寸布局）。
    /// 在窗口 realize 后通过 <c>Gtk.Window.GetSurface()</c> 获取并持有引用，
    /// 确保其原生句柄在整个窗口生命周期内有效。
    /// 对应 Go 版 webview_window_linux.go 中从窗口取出 GdkSurface 后监听其状态与尺寸变化（PR #5830）。
    /// </summary>
    private Gdk.Surface? _surface;

    /// <summary>
    /// surface 级信号是否已连接。GTK4 窗口的 GdkSurface 在 realize 后才创建，
    /// 故在首次 realize 时连接一次，避免重复连接导致重复派发。
    /// </summary>
    private bool _surfaceSignalsConnected;

    /// <summary>
    /// 上次已知的 surface 宽度（-1 表示尚未建立基线），用于感知外部（WM/用户）触发的缩放。
    /// </summary>
    private int _surfaceWidth = -1;

    /// <summary>
    /// 上次已知的 surface 高度（-1 表示尚未建立基线）。
    /// </summary>
    private int _surfaceHeight = -1;

    /// <summary>
    /// 当前 URL。
    /// </summary>
    private string _currentUrl = string.Empty;

    /// <summary>
    /// wails 自定义 URI scheme 是否已注册（全局，所有窗口共享同一 WebContext）。
    /// </summary>
    private static bool _wailsSchemeRegistered;

    /// <summary>
    /// Wails 运行时 JS 是否已注入到 WebView。
    /// 通过 <see cref="UserContentManager.AddScript"/> 注入后，
    /// 脚本会在每个新文档创建时、页面脚本执行前运行（等价于 WebView2 的
    /// <c>AddScriptToExecuteOnDocumentCreatedAsync</c>）。仅注入一次。
    /// </summary>
    /// <summary>
    /// 运行时引导协调器（RH-IPC-02）：统一「document-start 注入」与
    /// 「WindowRuntimeReady 派发」的时序，替代原 <c>_runtimeInjected</c> 布尔标记。
    /// 派发语义为「导航完成 + 运行时注入完成」二者皆满足且仅一次；
    /// 改造前本平台在注入完成后立即派发（早于导航完成），与其他三平台语义不一致。
    /// </summary>
    private readonly WindowRuntimeBootstrap _runtimeBootstrap;

    /// <inheritdoc />
    public WindowRuntimeStatus? RuntimeStatus => _runtimeBootstrap.Status;

    /// <summary>
    /// JSON 序列化选项，用于 IPC 响应序列化。
    /// 对应 Win32 平台 Win32WebviewWindow._jsonOptions。
    /// </summary>
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// 最小宽度（GTK4 通过LayoutManager 约束，此处缓存以便查询）。
    /// </summary>
    private int _minWidth;

    /// <summary>
    /// 最小高度。
    /// </summary>
    private int _minHeight;

    /// <summary>
    /// 最大宽度。
    /// </summary>
    private int _maxWidth;

    /// <summary>
    /// 最大高度。
    /// </summary>
    private int _maxHeight;

    /// <summary>
    /// 窗口 X 坐标（DIP，GTK4 窗口位置由窗口管理器控制，此处缓存以便查询）。
    /// 依据 Wails v3 PR #6346，对外坐标统一为 DIP 逻辑像素。
    /// </summary>
    private int _x = -1;

    /// <summary>
    /// 窗口 Y 坐标（DIP）。
    /// </summary>
    private int _y = -1;

    /// <summary>
    /// 初始屏幕摆放是否尚未在窗口呈现后应用。
    /// 上游 Wails v3.1.0 在 run() 中于 show() 前后各应用一次 applyScreenPlacement
    /// （webview_window_linux.go:504-514），因为未映射的 GTK 窗口无法被 WM 定位。
    /// </summary>
    private bool _initialPlacementPending;

    /// <summary>
    /// 是否总置顶（GTK4 需 X11 窗口管理器支持，此处缓存状态）。
    /// </summary>
    private bool _alwaysOnTop;

    /// <summary>
    /// 是否启用缩放。
    /// </summary>
    private bool _zoomEnabled = true;

    /// <summary>
    /// 是否半透明。
    /// </summary>
    private bool _translucent;

    /// <summary>
    /// 是否有阴影。
    /// </summary>
    private bool _hasShadow = true;

    /// <summary>
    /// 全屏按钮是否可用。
    /// </summary>
    private bool _fullscreenButtonEnabled = true;

    /// <summary>
    /// 背景色红色分量。
    /// </summary>
    private byte _bgR = 255;

    /// <summary>
    /// 背景色绿色分量。
    /// </summary>
    private byte _bgG = 255;

    /// <summary>
    /// 背景色蓝色分量。
    /// </summary>
    private byte _bgB = 255;

    /// <summary>
    /// 背景色透明度分量。
    /// </summary>
    private byte _bgA = 255;

    /// <summary>
    /// 上下文菜单实例，由 SetMenu 设置。
    /// </summary>
    private LinuxContextMenu? _contextMenu;

    /// <summary>
    /// 主容器 Box，用于组合菜单栏与 WebView。
    /// </summary>
    private Box? _mainBox;

    /// <summary>
    /// 应用菜单栏实例，由 SetApplicationMenu 设置。
    /// </summary>
    private PopoverMenuBar? _appMenuBar;

    /// <summary>
    /// 自定义标题栏（Wails.Net 扩展）。
    /// 仅在开启原生标题栏主题按钮，或显式指定非默认标题栏样式时创建；
    /// 为 null 表示沿用 GTK 默认标题栏。
    /// </summary>
    private HeaderBar? _titleBar;

    /// <summary>
    /// 原生标题栏主题切换按钮（Wails.Net 扩展），随 <see cref="_titleBar"/> 一起创建。
    /// </summary>
    private LinuxTitleBarThemeButton? _themeButton;

    /// <summary>
    /// 当前标题栏样式，重建 HeaderBar 时用于保持样式语义。
    /// </summary>
    private TitleBarStyle _titleBarStyle = TitleBarStyle.Default;

    /// <summary>
    /// 构造 LinuxWebviewWindow 实例并创建 GTK 窗口与 WebKit WebView。
    /// </summary>
    /// <param name="id">窗口 ID。</param>
    /// <param name="options">窗口选项。</param>
    /// <param name="linuxOptions">Linux 平台特定应用级选项，可为 null。用于配置 WebKitGTK 运行时环境。</param>
    public LinuxWebviewWindow(uint id, WebviewWindowOptions options, LinuxOptions? linuxOptions = null)
    {
        _id = id;
        _options = options;
        _linuxOptions = linuxOptions;

        // RH-IPC-02：必须在 CreateWebView()（内部会调用 InjectRuntimeJs）之前就绪。
        _runtimeBootstrap = new WindowRuntimeBootstrap(
            id,
            static wid => WailsApplication.Get()?.DispatchWindowEvent(wid, (uint)WindowEventType.WindowRuntimeReady),
            static () => WailsApplication.Get()?.GenerateRuntimeJs(false));
        _minWidth = options.MinWidth;
        _minHeight = options.MinHeight;
        _maxWidth = options.MaxWidth;
        _maxHeight = options.MaxHeight;

        // 确保 GTK 已初始化（在创建任何窗口或控件之前）。
        // OnAfterStart 回调在 _platformApp.Run() 之前触发，因此 GTK 可能尚未初始化。
        // 使用静态标志确保只初始化一次，且在当前线程（UI 线程）上初始化。
        LinuxPlatformApp.EnsureGtkInitialized();

        CreateNativeWindow();
        CreateWebView();

        // 连接 WebKit 信号，使 WebView 生命周期事件可观测。
        ConnectWebViewSignals();

        // 设置文件拖放目标，使窗口能够接收文件拖放操作。
        SetupFileDropTarget();

        // 加载初始 URL 或 HTML。
        if (!string.IsNullOrEmpty(options.URL))
        {
            _webView?.LoadUri(options.URL);
            _currentUrl = options.URL;
        }
        else if (!string.IsNullOrEmpty(options.HTML))
        {
            LoadHtmlWithWailsBase(options.HTML);
        }
        else
        {
            // 未设置 URL 或 HTML 时，若 Application 已配置 AssetServer，
            // 注册 wails 自定义 URI scheme 并导航到 wails://localhost/（仿 Wails v3）。
            // 避免使用 file:// 协议导致的权限问题。
            var app = WailsApplication.Get();
            if (app?.AssetServer is not null)
            {
                EnsureWailsSchemeRegistered();
                _webView?.LoadUri(WailsBaseUrl);
                _currentUrl = WailsBaseUrl;
            }
        }

        // 对齐 Wails v3.1.0 linuxWebviewWindow.run()（webview_window_linux.go:465,484,504-514）：
        // 显示前应用初始缩放、置顶状态、屏幕摆放与起始窗口状态。
        // 非法配置值由 ZoomValidator 丢弃（SetZoom 内部校验），这里补一条 Debug 日志便于排查。
        if (_options.Zoom != 1.0 && !ZoomValidator.TryNormalize(_options.Zoom, _options.Frameless, out _))
        {
            System.Diagnostics.Debug.WriteLine($"[Wails.Net] 忽略非法初始缩放值：{_options.Zoom}");
        }

        SetZoom(_options.Zoom);
        if (_options.AlwaysOnTop)
        {
            // 仅缓存；实际置顶在 Show() 中 present 后通过 wmctrl 应用
            // （对应上游 windowShow() 的 windowApplyPendingAlwaysOnTop）。
            _alwaysOnTop = true;
        }

        _initialPlacementPending = true;
        ApplyInitialPlacement();

        if (_options.Maximised)
        {
            Maximise();
        }
        else if (_options.Minimised)
        {
            Minimise();
        }
        else if (_options.Fullscreen)
        {
            Fullscreen();
        }

        // 若不隐藏，则显示窗口。
        if (!options.Hidden)
        {
            Show();
        }
    }

    /// <summary>
    /// 获取窗口 ID。
    /// </summary>
    public uint Id => _id;

    /// <summary>
    /// 获取窗口是否已关闭。
    /// </summary>
    public bool IsClosed => _closed;

    /// <summary>
    /// 创建 GTK 原生窗口并应用选项配置。
    /// </summary>
    private void CreateNativeWindow()
    {
        _window = Window.New();

        if (!string.IsNullOrEmpty(_options.Title))
        {
            _window.SetTitle(_options.Title);
        }

        var width = _options.Width > 0 ? _options.Width : 800;
        var height = _options.Height > 0 ? _options.Height : 600;
        _window.SetDefaultSize(width, height);

        _window.SetResizable(_options.Resizable);

        // 原生标题栏主题按钮（Wails.Net 扩展）：GTK 无法向默认标题栏插入控件，
        // 因此仅在开启该选项时才接管标题栏；未开启时行为与之前完全一致。
        if (_options.TitleBarThemeButton && !_options.Frameless)
        {
            RebuildTitleBar();
        }
    }

    /// <summary>
    /// 重建自定义标题栏（Wails.Net 扩展）。
    /// <para>
    /// 统一负责三件事：按 <see cref="_titleBarStyle"/> 决定是否显示标题文字；
    /// 在 <see cref="WebviewWindowOptions.TitleBarThemeButton"/> 开启时把主题按钮
    /// <c>PackEnd</c> 到窗口控制按钮左侧；把 HeaderBar 装回窗口。
    /// </para>
    /// </summary>
    private void RebuildTitleBar()
    {
        if (_window is null || !OperatingSystem.IsLinux() || _options.Frameless)
        {
            return;
        }

        var bar = HeaderBar.New();
        bar.SetShowTitleButtons(true);

        // hidden / hiddenInset：隐藏标题文字，仅保留窗口控制按钮（与 Wails v3 语义一致）。
        // GirCore 未暴露 gtk_header_bar_set_show_title，改用空标题控件达到同样效果。
        if (_titleBarStyle is TitleBarStyle.Hidden or TitleBarStyle.HiddenInset)
        {
            bar.SetTitleWidget(Label.New(string.Empty));
        }

        if (_options.TitleBarThemeButton)
        {
            _themeButton ??= new LinuxTitleBarThemeButton(
                _window.GetDisplay(),
                OnTitleBarThemeButtonClicked);

            // 重建 HeaderBar 时旧标题栏仍持有按钮，先摘下再装到新栏，避免 GTK 报「已有父容器」。
            if (_themeButton.Widget.GetParent() is not null)
            {
                _themeButton.Widget.Unparent();
            }

            bar.PackEnd(_themeButton.Widget);
        }

        _window.SetTitlebar(bar);
        _titleBar = bar;

        _themeButton?.Update(WailsApplication.Get()?.ThemeMode ?? ThemeMode.System);
    }

    /// <summary>
    /// 点击原生标题栏主题按钮：按「按系统 → 暗黑 → 明亮」循环切换应用级主题。
    /// </summary>
    /// <remarks>
    /// 只切换模式，不直接改界面：<see cref="WailsApplication.SetThemeMode"/> 会把模式下推给
    /// 平台（GTK 暗色偏好 + 各窗口图标）并广播 <c>wails:theme:changed</c>。
    /// </remarks>
    private static void OnTitleBarThemeButtonClicked()
    {
        var app = WailsApplication.Get();
        if (app is null)
        {
            return;
        }

        app.SetThemeMode(ThemeModeCycle.Next(app.ThemeMode));
    }

    /// <summary>
    /// 刷新原生标题栏主题按钮（Wails.Net 扩展），由平台在主题模式变化时调用。
    /// </summary>
    /// <param name="mode">当前主题模式。</param>
    internal void ApplyThemeMode(ThemeMode mode)
    {
        _themeButton?.Update(mode);
    }

    /// <summary>
    /// 创建 WebKitGTK WebView 并设置为窗口子控件。
    /// 使用垂直 Box 组合，使应用菜单栏可插入到 WebView 上方。
    /// </summary>
    private void CreateWebView()
    {
        _webView = WebView.New();
        if (_options.BackgroundType is { } backgroundType)
        {
            SetBackgroundType(backgroundType);
        }

        // 创建垂直 Box 作为主容器，菜单栏在顶部，WebView 填充剩余空间。
        _mainBox = Box.New(Orientation.Vertical, 0);
        _webView.SetHexpand(true);
        _webView.SetVexpand(true);
        _mainBox.Append(_webView);
        _window?.SetChild(_mainBox);

        // 配置 WebView 设置。
        var settings = _webView.GetSettings();
        if (settings is not null)
        {
            settings.SetEnableJavascript(true);
            settings.SetEnableDeveloperExtras(true);

            // 硬件加速（GPU）策略：对应上游 linux_cgo.go:1168-1181 的
            // webkit_settings_set_hardware_acceleration_policy（GTK3 见 linux_cgo_gtk3.go:1595-1607）。
            // 必须在首次导航前设置；GTK4（WebKitGTK 6.0）没有 ON_DEMAND，回落 ALWAYS。
            var gpuPolicy = _linuxOptions?.WebviewGpuPolicy ?? WebviewGpuPolicy.Always;
            if (gpuPolicy == WebviewGpuPolicy.OnDemand)
            {
                System.Diagnostics.Debug.WriteLine(
                    "[Wails.Net] WebviewGpuPolicy.OnDemand 在 WebKitGTK 6.0（GTK4）中不可用，已回落为 Always。");
            }

            settings.SetHardwareAccelerationPolicy(LinuxGpuPolicyMapper.ToWebKit(gpuPolicy));
        }

        // 注入 Wails 运行时 JS（必须在导航之前！）
        // 通过 UserContentManager.AddScript 注册的脚本会在每个新文档创建时、
        // 页面脚本执行前运行，确保 window.wails 在页面脚本中可用。
        // 对应 Win32 平台的 AddScriptToExecuteOnDocumentCreatedAsync。
        // 若放在导航之后，页面脚本已执行完，wails 会是 undefined。
        InjectRuntimeJs();
    }

    /// <summary>
    /// 注入 Wails 运行时 JavaScript 到 WebView。
    /// 对应 Wails v3 Go 版本中的 injectRuntimeJs 方法。
    /// 通过 <see cref="Application.GenerateRuntimeJs"/> 生成运行时代码，
    /// 使用 <see cref="UserContentManager.AddScript"/> 注册 <see cref="UserScript"/>，
    /// 确保运行时在页面任何脚本执行前就绪（否则页面脚本访问 wails 时会得到 undefined）。
    /// 仅注入一次，后续导航不重复注入。
    /// <para>
    /// §11.2 第 3 项（GHSA-2p5f-2gx8-mh8m 缓解）：先注册 <see cref="LinuxFrameGuard"/> 守卫脚本
    /// （所有帧），再注册被守卫包裹的运行时标志脚本，使跨源 / 不透明源子帧无法使用后端 IPC。
    /// </para>
    /// </summary>
    private void InjectRuntimeJs()
    {
        if (_webView is null)
        {
            return;
        }

        // RH-IPC-02：脚本生成与「只注册一次」由 WindowRuntimeBootstrap 统一处理。
        if (!_runtimeBootstrap.TryGetScript(out var js))
        {
            return;
        }

        try
        {
            // 通过 UserContentManager.AddScript 注册 UserScript，
            // 脚本会在每个新文档创建时、页面脚本执行前注入。
            // UserContentInjectedFrames.AllFrames 确保主框架与子框架均注入。
            // UserScriptInjectionTime.Start 对应 WEBKIT_USER_SCRIPT_INJECT_AT_DOCUMENT_START。
            var ucm = _webView.GetUserContentManager();

            // §11.2 第 3 项（GHSA-2p5f-2gx8-mh8m 缓解）：先注入帧守卫（所有帧），
            // 使跨源 / 不透明源子帧标记为不可信并阻断 wails: 端点访问；
            // WebKit 按注册顺序在同一注入时机执行脚本，因此守卫先于运行时标志生效。
            var guardScript = UserScript.New(
                LinuxFrameGuard.GetGuardScript(),
                UserContentInjectedFrames.AllFrames,
                UserScriptInjectionTime.Start,
                null,
                null);
            ucm.AddScript(guardScript);

            // 运行时标志仅在可信帧注入（守卫未执行时按可信处理，保持兼容）。
            var script = UserScript.New(
                LinuxFrameGuard.WrapRuntimeScript(js),
                UserContentInjectedFrames.AllFrames,
                UserScriptInjectionTime.Start,
                null,
                null);
            ucm.AddScript(script);

            // 注入成功；ready 事件待「导航完成」后由 WindowRuntimeBootstrap 统一派发。
            _runtimeBootstrap.MarkRuntimeInjected();
        }
        catch (Exception ex)
        {
            _runtimeBootstrap.RegistrationFailed(ex);
        }
    }

    /// <summary>
    /// 连接 WebKit WebView 的关键信号，使窗口生命周期事件可观测。
    /// 包括加载状态、新窗口创建、关闭、上下文菜单、策略决策和标题变更。
    /// 同时连接 GTK 窗口的 notify 信号以检测焦点变化。
    /// </summary>
    private void ConnectWebViewSignals()
    {
        if (_webView is null)
        {
            return;
        }

        _webView.OnLoadChanged += OnWebViewLoadChanged;
        _webView.OnLoadFailed += OnWebViewLoadFailed;
        _webView.OnCreate += OnWebViewCreate;
        _webView.OnClose += OnWebViewClose;
        _webView.OnContextMenu += OnWebViewContextMenu;
        _webView.OnDecidePolicy += OnWebViewDecidePolicy;
        _webView.OnNotify += OnWebViewNotify;
        _webView.OnReadyToShow += OnWebViewReadyToShow;

        // 连接 GTK 窗口的 notify 信号，用于检测 is-active 属性变化以分发焦点事件。
        if (_window is not null)
        {
            _window.OnNotify += OnWindowNotify;
            // 连接 close-request 信号，处理用户点击窗口关闭按钮的事件。
            // 对应 Win32 平台的 WM_CLOSE/WM_DESTROY 消息处理。
            _window.OnCloseRequest += OnWindowCloseRequest;
            // 连接 realize 信号：GTK4 窗口的 GdkSurface 在 realize 时才创建，
            // 在此之后才能取得 GdkSurface 并订阅其 state / layout 信号，
            // 以感知外部（WM/用户）触发的最小化与缩放。对应 Go 版 PR #5830。
            _window.OnRealize += OnWindowRealize;
        }
    }

    /// <summary>
    /// 处理 GTK 窗口的 close-request 信号（用户点击关闭按钮时触发）。
    /// 分发 WindowClosing 事件，并在最后一个窗口关闭时退出应用。
    /// 对应 Win32 平台 <see cref="Win32WebviewWindow"/> 中的 WM_CLOSE/WM_DESTROY 处理：
    /// WM_CLOSE 分发 WindowClosing 事件；WM_DESTROY 在所有窗口关闭时调用 PostQuitMessage(0)。
    /// <para>
    /// 退出确认流程（与 <see cref="ApplicationOptions.ShowExitConfirmationDialog"/> 配合）：
    /// 1. 若是最后一个窗口且 <see cref="ApplicationOptions.ShowExitConfirmationDialog"/> 为 true，
    ///    先弹出 GTK AlertDialog 询问用户是否退出
    /// 2. 用户选择"取消"则返回 true 阻止窗口关闭，应用继续运行
    /// 3. 用户选择"确定"则调用 <see cref="Application.Quit"/> 触发 Shutdown 退出应用
    /// </para>
    /// <para>
    /// <b>异步确认（2026-11-15）</b>：此前此处对 <c>AlertDialog.ChooseAsync</c> 使用
    /// <c>GetAwaiter().GetResult()</c> 在 GTK 主线程上同步等待——对话框的响应回调同样
    /// 需要主循环派发，阻塞主线程等于把响应永久挂起（未配置 <see cref="System.Threading.SynchronizationContext"/>
    /// 时也没有"跑嵌套循环"的兜底），属于死锁路径。现在改为：
    /// <list type="number">
    /// <item>本次关闭先返回 <c>true</c> 直接拦下（窗口不动）；</item>
    /// <item>异步等待用户响应，期间 GTK 主循环照常运转；</item>
    /// <item>用户确认后经 <see cref="Application.DispatchOnMainThread"/> 回主线程调用
    /// <see cref="Application.Quit"/>；取消则什么都不做，窗口保持打开。</item>
    /// </list>
    /// </para>
    /// </summary>
    /// <param name="sender">触发事件的 GTK 窗口。</param>
    /// <param name="args">事件参数。</param>
    /// <returns>返回 false 表示允许关闭窗口；返回 true 会阻止关闭。</returns>
    private bool OnWindowCloseRequest(Window sender, EventArgs args)
    {
        var app = WailsApplication.Get();
        if (app is null)
        {
            return false;
        }

        // 分发 WindowClosing 事件，通知应用层窗口即将关闭。
        app.DispatchWindowEvent(_id, (uint)WindowEventType.WindowClosing);

        // 当所有窗口都关闭时，退出应用。
        // 对应 Win32 平台 WmDestroy 中的 shouldQuit 检查与 PostQuitMessage(0) 调用。
        if (!app.Options.DisableQuitOnLastWindowClosed && app.Windows.Count <= 1)
        {
            // 最后一个窗口关闭时，检查是否需要弹出退出确认对话框。
            if (app.Options.ShowExitConfirmationDialog)
            {
                // 先拦下本次关闭，由异步确认流程决定后续：确认 → Quit，取消 → 什么都不做。
                // 不在此处同步等待对话框，避免阻塞 GTK 主循环导致响应永远无法派发。
                _ = ConfirmExitThenQuitAsync(app);
                return true;
            }

            // 最后一个窗口关闭时，通过 Application.Quit() 触发 Shutdown，
            // 最终调用 LinuxPlatformApp.Destroy() 中的 _mainLoop?.Quit() 退出 GTK 主循环。
            app.Quit();
        }

        return false;
    }

    /// <summary>
    /// 异步等待退出确认对话框，用户确认后回主线程退出应用。
    /// <para>
    /// 异常一律吞掉并记录日志：确认流程失败时保持窗口打开（用户可再次点击关闭），
    /// 好过把异常从 GTK 信号回调里抛进主循环。
    /// </para>
    /// </summary>
    /// <param name="app">当前应用实例。</param>
    private async System.Threading.Tasks.Task ConfirmExitThenQuitAsync(Application app)
    {
        bool confirmed;
        try
        {
            // GTK 对象只在主线程创建/调用；await 之后的延续可能在线程池，
            // 因此这里只在 await 之前碰 GTK 对象，之后只做布尔判断。
            var dialog = AlertDialog.NewWithProperties([]);
            dialog.SetMessage(app.Options.ExitDialogTitle);
            dialog.SetDetail(app.Options.ExitDialogMessage);
            dialog.SetButtons(["取消", "确定退出"]);

            // 返回被点击按钮的索引（0=取消，1=确定退出）。未配置 SynchronizationContext 时
            // 延续走线程池——正因如此，后续不得再触碰 GTK 对象，只能回主线程调度。
            var index = await dialog.ChooseAsync(null!).ConfigureAwait(false);
            confirmed = index != 0;
        }
        catch (Exception ex)
        {
            app.Logger?.LogWarning(ex, "退出确认对话框失败，保持窗口打开");
            return;
        }

        if (!confirmed)
        {
            return;
        }

        // 回 GTK 主线程执行 Quit（Shutdown 链路涉及平台对象与主循环退出）。
        app.DispatchOnMainThread(() => app.Quit());
    }

    /// <summary>
    /// 处理 WebView 加载状态变化，分发 URL 开始/完成加载事件。
    /// 页面加载完成时（LoadEvent.Finished），若窗口为无边框模式，
    /// 注入 CSS 拖拽区域脚本以支持 -webkit-app-region: drag。
    /// </summary>
    /// <param name="sender">触发事件的 WebView。</param>
    /// <param name="args">加载事件参数，包含 LoadEvent。</param>
    private void OnWebViewLoadChanged(WebView sender, WebView.LoadChangedSignalArgs args)
    {
        var app = WailsApplication.Get();
        if (app is null)
        {
            return;
        }

        switch (args.LoadEvent)
        {
            case LoadEvent.Started:
                app.BeginWindowNavigation(_id);
                goto case LoadEvent.Redirected;
            case LoadEvent.Redirected:
                // 页面开始加载或重定向，分发 URL 开始加载事件。
                app.HandlePlatformEvent((uint)ApplicationEventType.URLStartsLoading);
                break;
            case LoadEvent.Committed:
                // 页面已提交，可注入运行时 JS。
                break;
            case LoadEvent.Finished:
                // 页面加载完成，分发 URL 完成加载事件。
                app.HandlePlatformEvent((uint)ApplicationEventType.URLFinishedLoading);

                // 无边框窗口注入 CSS 拖拽区域脚本，支持 -webkit-app-region: drag。
                // 对应 Tauri v2 / Electron 的 frameless window drag region 实现。
                // 先注册全局拖拽回调，再注入拖拽区域监听脚本（顺序与 Win32 实现保持一致）。
                if (_options.Frameless && _webView is not null)
                {
                    _ = _webView.EvaluateJavascriptAsync(
                        DragRegionHelper.GetStartDragCallbackScript(_id));
                    _ = _webView.EvaluateJavascriptAsync(
                        DragRegionHelper.GetDragRegionScript());
                }

                // RH-IPC-02：上报「导航完成」这一事实，由 WindowRuntimeBootstrap 与注入状态共同裁决
                // 是否派发 WindowRuntimeReady（改造前在注入完成时就派发，早于页面真正就绪）。
                _runtimeBootstrap.MarkNavigationCompleted();
                break;
        }
    }

    /// <summary>
    /// 处理新窗口创建请求，返回 null 表示不创建新窗口。
    /// </summary>
    /// <param name="sender">触发事件的 WebView。</param>
    /// <param name="args">创建事件参数，包含 NavigationAction。</param>
    /// <returns>返回 null 表示不创建新窗口。</returns>
    private Gtk.Widget OnWebViewCreate(WebView sender, WebView.CreateSignalArgs args)
    {
        // 返回 null! 表示不创建新窗口，由 WebKit 使用默认行为。
        // GirCore 将 Widget 标记为 non-nullable，但 WebKitGTK 的 create 信号返回 NULL 是合法语义。
        return null!;
    }

    /// <summary>
    /// 处理 WebView 关闭事件，分发窗口即将关闭事件。
    /// </summary>
    /// <param name="sender">触发事件的 WebView。</param>
    /// <param name="args">事件参数。</param>
    private void OnWebViewClose(WebView sender, EventArgs args)
    {
        var app = WailsApplication.Get();
        app?.DispatchWindowEvent(_id, (uint)WindowEventType.WindowClosing);
    }

    /// <summary>
    /// 处理上下文菜单请求。
    /// 返回 false 表示允许 WebKit 显示默认上下文菜单。
    /// </summary>
    /// <param name="sender">触发事件的 WebView。</param>
    /// <param name="args">上下文菜单事件参数。</param>
    /// <returns>返回 false 表示允许默认上下文菜单。</returns>
    private bool OnWebViewContextMenu(WebView sender, WebView.ContextMenuSignalArgs args)
    {
        // 返回 false 允许 WebKit 显示默认上下文菜单。
        // 若有自定义上下文菜单，可在此处弹出并返回 true。
        return false;
    }

    /// <summary>
    /// 处理导航策略决策，允许默认导航并阻止新窗口。
    /// </summary>
    /// <param name="sender">触发事件的 WebView。</param>
    /// <param name="args">策略决策事件参数，包含 Decision 和 DecisionType。</param>
    /// <returns>返回 true 表示已处理决策。</returns>
    private bool OnWebViewDecidePolicy(WebView sender, WebView.DecidePolicySignalArgs args)
    {
        if (args.DecisionType is PolicyDecisionType.NavigationAction or PolicyDecisionType.NewWindowAction
            && args.Decision is NavigationPolicyDecision navigationDecision)
        {
            var requestUri = navigationDecision.NavigationAction.GetRequest()?.Uri;
            var policy = WailsApplication.Get()?.NavigationPolicy;
            if (policy is { HasWhitelist: true } && !policy.IsAllowed(requestUri))
            {
                args.Decision?.Ignore();
                return true;
            }
        }

        // 允许其余导航、响应及新窗口决策的默认处理。
        args.Decision?.Use();
        return true;
    }

    /// <summary>
    /// 处理 GObject 属性变更通知，检测 title 属性变化并分发标题变更事件。
    /// WebKit WebView 无独立的 OnNotifyTitle 信号，通过 OnNotify 检查 pspec 名实现。
    /// </summary>
    /// <param name="sender">触发事件的对象。</param>
    /// <param name="args">通知事件参数，包含 Pspec。</param>
    private void OnWebViewNotify(GObject.Object sender, GObject.Object.NotifySignalArgs args)
    {
        // 检查是否为 title 属性变化。
        if (args.Pspec is not null && args.Pspec.GetName() == "title")
        {
            var app = WailsApplication.Get();
            app?.DispatchWindowEvent(_id, (uint)WindowEventType.WindowTitleChanged);
        }
    }

    /// <summary>
    /// 处理 GTK 窗口的 notify 信号，分发窗口状态事件。
    /// 对齐 Wails v3 beta.2（PR #5830）：除焦点外，从窗口状态属性发出 maximise / fullscreen 事件，
    /// 使通过标题栏按钮或窗口管理器执行的状态切换也能被前端感知（而不只是方法调用时派发）。
    /// </summary>
    /// <param name="sender">触发事件的对象。</param>
    /// <param name="args">通知事件参数，包含 Pspec。</param>
    private void OnWindowNotify(GObject.Object sender, GObject.Object.NotifySignalArgs args)
    {
        if (args.Pspec is null)
        {
            return;
        }

        var app = WailsApplication.Get();
        if (app is null || _window is null)
        {
            return;
        }

        switch (args.Pspec.GetName())
        {
            case "is-active":
                // 读取窗口激活状态分发对应的焦点事件。
                if (_window.IsActive)
                {
                    app.DispatchWindowEvent(_id, (uint)WindowEventType.WindowFocus);
                }
                else
                {
                    app.DispatchWindowEvent(_id, (uint)WindowEventType.WindowFocusLost);
                }
                break;

            case "is-maximized":
                app.DispatchWindowEvent(
                    _id,
                    _window.IsMaximized()
                        ? (uint)WindowEventType.WindowMaximised
                        : (uint)WindowEventType.WindowUnmaximised);
                break;

            case "is-fullscreen":
                app.DispatchWindowEvent(
                    _id,
                    _window.IsFullscreen()
                        ? (uint)WindowEventType.WindowFullscreen
                        : (uint)WindowEventType.WindowUnfullscreen);
                break;
        }
    }

    /// <summary>
    /// 处理 GTK 窗口的 realize 信号。GTK4 窗口的 <c>GdkSurface</c> 在 realize 时才创建，
    /// 故在此取得 surface 并订阅其 <c>state</c> 与 <c>layout</c> 信号。
    /// 仅连接一次，避免重复触发导致重复派发。
    /// </summary>
    /// <param name="sender">触发信号的 GTK 控件（窗口本身）。</param>
    /// <param name="args">事件参数。</param>
    private void OnWindowRealize(Gtk.Widget sender, EventArgs args)
    {
        if (_closed || _surfaceSignalsConnected || _window is null)
        {
            return;
        }

        var surface = _window.GetSurface();
        if (surface is null)
        {
            return;
        }

        // 持有 surface 引用，确保其原生句柄在窗口生命周期内始终有效（不被 GC 回收包装）。
        _surface = surface;
        // GdkToplevel:state 属性变化（WM/用户触发的最大化/最小化/全屏等状态切换）。
        surface.OnNotify += OnSurfaceNotify;
        // Gdk.Surface::layout 信号，携带重算后的宽高（外部缩放）。
        surface.OnLayout += OnSurfaceLayout;
        _surfaceSignalsConnected = true;
    }

    /// <summary>
    /// 处理 GDK Surface 的属性通知信号。仅关注 <c>state</c> 属性：
    /// <c>GdkToplevel:state</c> 为可读属性（<c>G_PARAM_READABLE</c>，非 EXPLICIT_NOTIFY），
    /// 窗口管理器或用户触发的最小化/恢复会更新该属性并发出 <c>notify::state</c>。
    /// 对应 Go 版 webview_window_linux.go 中从 surface 状态发出 minimise 事件的逻辑（PR #5830）。
    /// </summary>
    /// <param name="sender">触发信号的 surface。</param>
    /// <param name="args">通知事件参数，包含 Pspec。</param>
    private void OnSurfaceNotify(GObject.Object sender, GObject.Object.NotifySignalArgs args)
    {
        if (_closed || args.Pspec is null)
        {
            return;
        }

        if (args.Pspec.GetName() == "state")
        {
            EvaluateToplevelState();
        }
    }

    /// <summary>
    /// 读取 GDK Toplevel 的状态位，检测最小化 / 最大化 / 全屏三态变化并派发窗口事件。
    /// 与 Go 版 <c>handleSurfaceStateChangedPtr</c>（linux_purego_callbacks.go）一致：
    /// 首次观测（<c>observed = false</c>）只派发当前处于激活态的事件，
    /// 之后按前后状态差分派发；窗口的管理器/标题栏按钮触发的状态变化因此可被应用层感知。
    /// 使用 <c>Gdk.Internal.Toplevel.GetState</c>（对应 C API <c>gdk_toplevel_get_state</c>），
    /// 与本文件 StartDrag/StartResize 使用 <c>Gdk.Internal.Toplevel</c> 的方式一致。
    /// </summary>
    private void EvaluateToplevelState()
    {
        if (_closed || _surface is null)
        {
            return;
        }

        var state = Gdk.Internal.Toplevel.GetState(_surface.Handle.DangerousGetHandle());
        var current = new LinuxWindowState(
            Minimised: state.HasFlag(Gdk.ToplevelState.Minimized),
            Maximised: state.HasFlag(Gdk.ToplevelState.Maximized),
            Fullscreen: state.HasFlag(Gdk.ToplevelState.Fullscreen));

        var previous = new LinuxWindowState(_minimised, _maximised, _fullscreen);
        var events = ChangedWindowStateEvents(previous, current, _surfaceStateObserved);

        _minimised = current.Minimised;
        _maximised = current.Maximised;
        _fullscreen = current.Fullscreen;
        _surfaceStateObserved = true;

        var app = WailsApplication.Get();
        if (app is null)
        {
            return;
        }

        foreach (var eventType in events)
        {
            app.DispatchWindowEvent(_id, (uint)eventType);
        }
    }

    /// <summary>
    /// 计算窗口状态变化对应的事件列表，对应 Go 版 <c>changedLinuxWindowStateEvents</c>
    /// （webview_window_linux.go）。
    /// </summary>
    /// <param name="previous">上一次观测到的状态。</param>
    /// <param name="current">当前观测到的状态。</param>
    /// <param name="observed">是否已建立基线；为 false 时只报告当前处于激活态的事件。</param>
    /// <returns>需要派发的窗口事件，顺序为最大化、最小化、全屏。</returns>
    internal static IReadOnlyList<WindowEventType> ChangedWindowStateEvents(
        LinuxWindowState previous, LinuxWindowState current, bool observed)
    {
        var events = new List<WindowEventType>(3);

        if (!observed)
        {
            if (current.Maximised)
            {
                events.Add(WindowEventType.WindowMaximised);
            }
            if (current.Minimised)
            {
                events.Add(WindowEventType.WindowMinimised);
            }
            if (current.Fullscreen)
            {
                events.Add(WindowEventType.WindowFullscreen);
            }
            return events;
        }

        if (previous.Maximised != current.Maximised)
        {
            events.Add(current.Maximised
                ? WindowEventType.WindowMaximised
                : WindowEventType.WindowUnmaximised);
        }
        if (previous.Minimised != current.Minimised)
        {
            events.Add(current.Minimised
                ? WindowEventType.WindowMinimised
                : WindowEventType.WindowUnminimised);
        }
        if (previous.Fullscreen != current.Fullscreen)
        {
            events.Add(current.Fullscreen
                ? WindowEventType.WindowFullscreen
                : WindowEventType.WindowUnfullscreen);
        }

        return events;
    }

    /// <summary>
    /// 处理 GDK Surface 的 layout 信号，感知外部（窗口管理器/用户拖拽）触发的尺寸变化，
    /// 并按需派发 <see cref="WindowEventType.WindowResized"/> 事件（与 Windows 的 WM_SIZE、
    /// macOS 的 DidResize 对齐，复用既有事件常量）。
    /// </summary>
    /// <param name="sender">触发信号的 surface。</param>
    /// <param name="args">layout 事件参数，包含重算后的 Width / Height。</param>
    private void OnSurfaceLayout(Gdk.Surface sender, Gdk.Surface.LayoutSignalArgs args)
    {
        if (_closed || _minimised)
        {
            return;
        }

        var width = args.Width;
        var height = args.Height;

        // 首次 layout 仅建立基线，不派发事件，避免窗口创建时产生冗余事件。
        if (_surfaceWidth < 0 || _surfaceHeight < 0)
        {
            _surfaceWidth = width;
            _surfaceHeight = height;
            return;
        }

        if (width == _surfaceWidth && height == _surfaceHeight)
        {
            return;
        }

        _surfaceWidth = width;
        _surfaceHeight = height;
        WailsApplication.Get()?.DispatchWindowEvent(
            _id, (uint)WindowEventType.WindowResized);
    }

    /// <summary>
    /// 处理 WebView 加载失败事件，分发加载失败事件供应用层处理。
    /// 对应 Wails v3 Go 版 webview_window_linux.go 中的 load-failed 信号处理。
    /// </summary>
    /// <param name="sender">触发事件的 WebView。</param>
    /// <param name="args">加载失败事件参数，包含 FailingUri 和 Error。</param>
    private bool OnWebViewLoadFailed(WebView sender, WebView.LoadFailedSignalArgs args)
    {
        var app = WailsApplication.Get();
        if (app is null)
        {
            return false;
        }

        // 分发 URL 加载失败事件，使应用层能感知加载错误。
        app.HandlePlatformEvent((uint)ApplicationEventType.URLLoadFailed);
        return false;
    }

    /// <summary>
    /// 处理 WebView 就绪显示事件，分发窗口就绪事件。
    /// 对应 Wails v3 Go 版 webview_window_linux.go 中的 ready-to-show 信号处理。
    /// </summary>
    /// <param name="sender">触发事件的 WebView。</param>
    /// <param name="args">事件参数。</param>
    private void OnWebViewReadyToShow(WebView sender, EventArgs args)
    {
        var app = WailsApplication.Get();
        if (app is null)
        {
            return;
        }

        // WebView 就绪后确保窗口可见。
        _window?.SetVisible(true);
    }

    /// <inheritdoc />
    public void Show()
    {
        if (_window is null)
        {
            return;
        }

        _window.Present();
        _visible = true;

        // 对齐上游 windowShow()：present 后重新应用待生效的置顶状态
        // （linux_purego.go 的 windowApplyPendingAlwaysOnTop），
        // 以及首次显示时的初始屏幕摆放（未映射窗口此前无法被 WM 定位）。
        if (_alwaysOnTop)
        {
            ApplyAlwaysOnTop(true);
        }

        if (_initialPlacementPending)
        {
            _initialPlacementPending = false;
            ApplyInitialPlacement();
        }

        // 分发 WindowShow 事件，通知应用层窗口已显示。
        WailsApplication.Get()?.DispatchWindowEvent(
            _id, (uint)WindowEventType.WindowShow);
    }

    /// <inheritdoc />
    public void Hide()
    {
        if (_window is null)
        {
            return;
        }

        _window.SetVisible(false);
        _visible = false;

        // 分发 WindowHide 事件，通知应用层窗口已隐藏。
        WailsApplication.Get()?.DispatchWindowEvent(
            _id, (uint)WindowEventType.WindowHide);
    }

    /// <inheritdoc />
    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _visible = false;

        // 断开 surface 级信号（state / layout），避免窗口销毁后仍收到回调导致泄漏。
        // 与既有信号处理一致：窗口/WebView 的托管信号随原生对象销毁由 GirCore 自动清理，
        // 而 surface 包装需在此显式解绑并释放引用。
        if (_surface is not null)
        {
            _surface.OnNotify -= OnSurfaceNotify;
            _surface.OnLayout -= OnSurfaceLayout;
            _surface = null;
        }
        _surfaceSignalsConnected = false;

        _window?.Close();
        _window?.Destroy();
        _window = null;
        _webView = null;

        // 分发 WindowClosed 事件，通知应用层窗口已销毁。
        // 对应 Win32 平台 WmDestroy 中的 DispatchWindowEvent(WindowClosed) 调用，
        // 以及 Wails v3 Go 版本中的 emit(WindowClosed)。
        // WindowManager 通过此事件从 _windows 字典中移除窗口。
        WailsApplication.Get()?.DispatchWindowEvent(_id, (uint)WindowEventType.WindowClosed);
    }

    /// <inheritdoc />
    public void SetFrameless(bool frameless)
    {
        // GTK4 无边框通过 SetDecorated(false) 实现。
        if (_window is null)
        {
            return;
        }

        _window.SetDecorated(!frameless);

        // 无边框时没有标题栏可承载主题按钮：移除自定义 HeaderBar；
        // 取消无边框后按选项重建（含主题按钮）。
        if (frameless)
        {
            if (_titleBar is not null)
            {
                _window.SetTitlebar(null);
                _titleBar = null;
            }
        }
        else if (_options.TitleBarThemeButton)
        {
            RebuildTitleBar();
        }
    }

    /// <inheritdoc />
    public void SetTitleBarStyle(TitleBarStyle style)
    {
        if (_window is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        // GTK4 标题栏样式通过自定义 HeaderBar 实现。
        // 对应 Go 版 webview_window_linux.go 中的 SetTitleBarStyle 实现。
        _titleBarStyle = style;

        switch (style)
        {
            case TitleBarStyle.Hidden:
            case TitleBarStyle.HiddenInset:
            case TitleBarStyle.Unified:
                // 需要自定义 HeaderBar：主题按钮（若开启）随之一并重建。
                RebuildTitleBar();
                break;
            case TitleBarStyle.Default:
            default:
                // 默认样式：未开启主题按钮时移除自定义 HeaderBar，恢复系统默认标题栏；
                // 开启时仍需 HeaderBar 承载按钮，按默认样式（显示标题）重建。
                if (_options.TitleBarThemeButton)
                {
                    RebuildTitleBar();
                }
                else if (_titleBar is not null)
                {
                    _window.SetTitlebar(null);
                    _titleBar = null;
                }

                break;
        }
    }

    /// <inheritdoc />
    public void SetTitleBarStyle(string style)
    {
        // 将字符串样式映射为 TitleBarStyle 枚举并委托。
        var barStyle = style?.ToLowerInvariant() switch
        {
            "hidden" => TitleBarStyle.Hidden,
            "hiddeninset" => TitleBarStyle.HiddenInset,
            "unified" => TitleBarStyle.Unified,
            _ => TitleBarStyle.Default,
        };
        SetTitleBarStyle(barStyle);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _contextMenu?.Dispose();
        Close();
    }
}
