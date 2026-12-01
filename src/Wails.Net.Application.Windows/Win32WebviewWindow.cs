using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Wails.Net.Application.Webview;
using Wails.Net.Application.Options;
using Wails.Net.Application.Screens;
using Wails.Net.Application.Windows;
using Wails.Net.Events;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;
using Menu = Wails.Net.Application.Menus.Menu;
using Screen = Wails.Net.Application.Screens.Screen;

namespace Wails.Net.Application.Platform;

/// <summary>
/// Win32 平台的 Webview 窗口实现，对应 Go 版的 webview_window_windows.go。
/// 通过 Win32 CreateWindowEx 创建原生窗口，使用 WebView2 承载 Web 内容。
/// WebView2 初始化为异步操作，在消息循环中完成后即可正常使用。
/// </summary>
public sealed class Win32WebviewWindow : IWebviewWindowImpl, IDisposable
{
    /// <summary>
    /// 窗口类名称，用于 RegisterClassEx 注册。
    /// </summary>
    internal const string WindowClassName = "WailsNetWebviewWindow";

    /// <summary>
    /// WM_DESTROY 消息常量（0x0002），窗口销毁时收到。
    /// </summary>
    private const uint WmDestroy = 0x0002;

    /// <summary>
    /// WM_CLOSE 消息常量（0x0010），窗口关闭时收到。
    /// </summary>
    private const uint WmClose = 0x0010;

    /// <summary>
    /// WM_SIZE 消息常量（0x0005），窗口大小改变时收到。
    /// </summary>
    private const uint WmSize = 0x0005;

    /// <summary>
    /// WM_COMMAND 消息常量（0x0111），菜单命令或加速键触发时收到。
    /// </summary>
    private const uint WmCommand = 0x0111;

    /// <summary>
    /// WM_SYSCOMMAND 消息常量（0x0112），系统菜单命令触发时收到。
    /// </summary>
    private const uint WmSysCommand = 0x0112;

    /// <summary>
    /// WM_GETMINMAXINFO 消息常量（0x0024），窗口大小约束查询时收到。
    /// </summary>
    private const uint WmGetMinMaxInfo = 0x0024;

    /// <summary>
    /// WM_DPICHANGED 消息常量（0x02E0），DPI 变化时收到。
    /// </summary>
    private const uint WmDpiChanged = 0x02E0;

    /// <summary>
    /// WM_HOTKEY 消息常量（0x0312），全局热键触发时收到。
    /// </summary>
    private const uint WmHotkey = 0x0312;

    /// <summary>
    /// WM_DROPFILES 消息常量（0x0233），文件拖放时收到。
    /// </summary>
    private const uint WmDropFiles = 0x0233;

    /// <summary>
    /// WM_SETTINGCHANGE 消息常量（0x001A），系统设置（如主题）变化时收到。
    /// </summary>
    private const uint WmSettingChange = 0x001A;

    /// <summary>
    /// WM_MOVE 消息常量（0x0003），窗口移动时收到。
    /// </summary>
    private const uint WmMove = 0x0003;

    /// <summary>
    /// WM_NCLBUTTONDOWN 消息常量（0x00A1），非客户区左键按下。
    /// </summary>
    private const uint WmNclButtonDown = 0x00A1;

    /// <summary>
    /// WM_NCLBUTTONUP 消息常量（0x00A2），非客户区左键抬起。
    /// </summary>
    private const uint WmNclButtonUp = 0x00A2;

    /// <summary>
    /// WM_NCLBUTTONDBLCLK 消息常量（0x00A3），非客户区左键双击（默认会最大化窗口）。
    /// </summary>
    private const uint WmNclButtonDblClk = 0x00A3;

    /// <summary>
    /// WM_NCMOUSEMOVE 消息常量（0x00A0），非客户区鼠标移动。
    /// </summary>
    private const uint WmNcMouseMove = 0x00A0;

    /// <summary>
    /// WM_NCPAINT 消息常量（0x0085），非客户区绘制。
    /// </summary>
    private const uint WmNcPaint = 0x0085;

    /// <summary>
    /// WM_NCACTIVATE 消息常量（0x0086），窗口激活状态变化（标题栏整体重绘）。
    /// </summary>
    private const uint WmNcActivate = 0x0086;

    /// <summary>
    /// WM_SETICON 消息常量（0x0080），设置窗口图标。
    /// </summary>
    private const uint WmSetIcon = 0x0080;

    /// <summary>
    /// WM_ACTIVATE 消息常量（0x0006），窗口激活或失活时收到。
    /// </summary>
    private const uint WmActivate = 0x0006;

    /// <summary>
    /// WM_DISPLAYCHANGE 消息常量（0x007E），显示器配置变化时收到。
    /// wParam 为每像素位数，lParam 低字为新水平分辨率，高字为新垂直分辨率。
    /// </summary>
    private const uint WmDisplayChange = 0x007E;

    /// <summary>
    /// WM_CLIPBOARDUPDATE 消息常量（0x031D），剪贴板内容变化时收到。
    /// 需通过 AddClipboardFormatListener 注册窗口后才能接收。
    /// </summary>
    private const uint WmClipboardUpdate = 0x031D;

    /// <summary>
    /// WM_KEYDOWN 消息常量（0x0100），键盘按键按下时收到。
    /// </summary>
    private const uint WmKeyDown = 0x0100;

    /// <summary>
    /// WM_CONTEXTMENU 消息常量（0x007B），窗口收到右键菜单请求时触发。
    /// </summary>
    private const uint WmContextMenu = 0x007B;

    /// <summary>
    /// VK_F12 虚拟键码（0x7B），用于打开 DevTools。
    /// </summary>
    private const uint VkF12 = 0x7B;

    /// <summary>
    /// SC_CLOSE 系统命令 ID（0xF060）。
    /// </summary>
    private const uint ScClose = 0xF060;

    /// <summary>
    /// HTCAPTION 命中测试值（2），表示标题栏区域，用于拖动。
    /// </summary>
    private const nint Htcaption = 2;

    /// <summary>
    /// HTBOTTOMRIGHT 命中测试值（17），表示右下角，用于调整大小。
    /// </summary>
    private const nint HtBottomRight = 17;

    /// <summary>
    /// GWL_STYLE 索引（-16），用于 GetWindowLongPtrW/SetWindowLongPtrW 获取/设置窗口样式。
    /// </summary>
    private const int GwlStyle = -16;

    /// <summary>
    /// GWL_EXSTYLE 索引（-20），用于 GetWindowLongPtrW/SetWindowLongPtrW 获取/设置扩展窗口样式。
    /// </summary>
    private const int GwlExStyle = -20;

    /// <summary>
    /// LWA_ALPHA 标志（0x00000002），用于 SetLayeredWindowAttributes 按透明度设置。
    /// </summary>
    private const uint LwaAlpha = 0x00000002;

    /// <summary>
    /// HWND_MESSAGE 常量（-3），用于创建消息-only 窗口。
    /// </summary>
    private static readonly IntPtr HwndMessage = new(-3);

    /// <summary>
    /// Win32 CW_USEDEFAULT 常量，用于 CreateWindowEx 使用默认位置/尺寸。
    /// CsWin32 未生成此常量，此处手动定义为 ((int)0x80000000)。
    /// </summary>
    private const int CW_USEDEFAULT = unchecked((int)0x80000000);

    /// <summary>
    /// 全局窗口类注册锁，确保只注册一次。
    /// </summary>
    private static readonly object _classLock = new();

    /// <summary>
    /// 全局窗口过程委托引用，防止 GC 回收导致回调失效。
    /// </summary>
    private static WNDPROC? _wndProc;

    /// <summary>
    /// 全局窗口实例表，按 HWND 句柄索引，用于窗口过程分发。
    /// </summary>
    private static readonly Dictionary<IntPtr, Win32WebviewWindow> _instancesByHwnd = new();

    /// <summary>
    /// JSON 序列化选项，用于 IPC 响应序列化。
    /// </summary>
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// 全局实例表锁，保护 _instancesByHwnd 字典。
    /// </summary>
    private static readonly object _instancesLock = new();

    /// <summary>
    /// 窗口 ID。
    /// </summary>
    private readonly uint _id;

    /// <summary>
    /// 窗口选项。
    /// </summary>
    private readonly WebviewWindowOptions _options;

    /// <summary>
    /// R2-4：当前窗口的 <see cref="WebviewRequestPipeline"/>，懒加载并缓存。
    /// </summary>
    private WebviewRequestPipeline? _pipeline;

    /// <summary>
    /// P1-9：窗口级请求取消源。每个请求在 <see cref="OnWebResourceRequested"/> 中
    /// 链接出一个独立取消源并传入请求管线；窗口关闭（<see cref="Close"/>/<see cref="Dispose"/>，
    /// 应用关闭时经 Dispose 触发）时取消本源，从而一并取消所有在途请求管线
    /// （如 <c>/wails/stream/poll</c> 长轮询）。
    /// <para>
    /// 仅在窗口关闭时取消，正常请求不受影响（不会多一次取消/失败）。
    /// 浏览器侧中止（页面导航/取消 fetch）的逐请求取消由
    /// <see cref="_requestCancellationCdp"/> 经 CDP <c>Fetch</c>/<c>Network</c> 提供，
    /// 对应 Wails v3 Go 版本 <c>request_cancellation_windows.go</c>。
    /// </para>
    /// </summary>
    private readonly CancellationTokenSource _requestCancellation = new();

    /// <summary>
    /// P1-9：Windows 逐请求取消会话（CDP <c>Fetch</c>/<c>Network</c>）。
    /// 对应 Wails v3 Go 版本 <c>request_cancellation_windows.go</c> 的 <c>windowsRequestCancellation</c>。
    /// 窗口未初始化、无资源服务或已关闭时为 null，此时不调用 CDP，退回既有 204 语义。
    /// </summary>
    private WindowsRequestCancellation? _requestCancellationCdp;

    /// <summary>
    /// Windows 平台特定应用级选项，用于配置 WebView2 运行时环境。
    /// 对应 Wails v3 Go 版本 <c>Options.Windows</c>，全局生效于所有窗口共享的浏览器环境。
    /// 为 null 时使用系统默认 WebView2 Runtime 和用户数据目录。
    /// </summary>
    private readonly WindowsOptions? _windowsOptions;

    /// <summary>
    /// Win32 窗口句柄。
    /// </summary>
    private HWND _hwnd;

    /// <summary>
    /// WebView2 控制器，初始化完成后可用。
    /// </summary>
    private CoreWebView2Controller? _controller;

    /// <summary>
    /// WebView2 核心 Webview 实例，初始化完成后可用。
    /// </summary>
    private CoreWebView2? _webview;

    /// <summary>
    /// WebView2 异步初始化任务源，用于等待初始化完成。
    /// </summary>
    private readonly TaskCompletionSource<bool> _initTcs = new();

    /// <summary>
    /// WebView2 运行时环境实例，初始化成功后缓存，供浏览器进程故障后重建控制器使用。
    /// 对应 Wails v3 PR #6002 中在 <c>Chromium</c> 上保留 environment 引用的做法。
    /// </summary>
    private CoreWebView2Environment? _environment;

    /// <summary>
    /// WebView2 控制器初始化/重建的等待超时。
    /// 对应 Wails v3 PR #6002 / beta.15 #6043 的 <c>embedTimeout</c>（60 秒）：
    /// <c>CreateCoreWebView2ControllerAsync</c> 在无交互窗口站等环境下可能永不回调，
    /// 无超时会让窗口永久挂起且不产生任何日志。
    /// <para>
    /// P2-19（2026-10-18）：由 30 秒对齐为 Go 的 60 秒
    /// （v3 <c>internal/webview2/pkg/edge/chromium.go:283</c> <c>embedTimeout = 60*time.Second</c>）。
    /// </para>
    /// </summary>
    private static readonly TimeSpan EmbedTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 标记浏览器进程故障后的控制器重建是否正在进行，防止 <c>ProcessFailed</c> 重入。
    /// </summary>
    private int _recovering;

    /// <summary>
    /// 窗口是否已关闭。
    /// </summary>
    private bool _closed;

    /// <summary>
    /// 当前 URL。
    /// </summary>
    private string _currentUrl = string.Empty;

    /// <summary>
    /// 最小宽度，用于 WM_GETMINMAXINFO 约束。
    /// </summary>
    private int _minWidth;

    /// <summary>
    /// 最小高度，用于 WM_GETMINMAXINFO 约束。
    /// </summary>
    private int _minHeight;

    /// <summary>
    /// 最大宽度，用于 WM_GETMINMAXINFO 约束（0 表示不限制）。
    /// </summary>
    private int _maxWidth;

    /// <summary>
    /// 最大高度，用于 WM_GETMINMAXINFO 约束（0 表示不限制）。
    /// </summary>
    private int _maxHeight;

    /// <summary>
    /// 是否处于全屏模式。
    /// </summary>
    private bool _isFullscreen;

    /// <summary>
    /// 全屏前保存的窗口样式，用于退出全屏时恢复。
    /// </summary>
    private WINDOW_STYLE _savedStyle;

    /// <summary>
    /// 全屏前保存的窗口矩形，用于退出全屏时恢复。
    /// </summary>
    private RECT _savedRect;

    /// <summary>
    /// 窗口级菜单句柄（区别于应用级菜单），由 SetMenu 设置。
    /// </summary>
    private HMENU _windowMenu = default;

    /// <summary>
    /// 上下文菜单句柄，由 SetMenu 设置用于弹出式显示。
    /// </summary>
    private HMENU _contextMenu;

    /// <summary>
    /// 运行时引导协调器（RH-IPC-02）：统一「document-start 注入」与
    /// 「WindowRuntimeReady 派发」的时序，替代原 <c>_runtimeInjected</c> 布尔标记。
    /// 派发语义为「导航完成 + 运行时注入完成」二者皆满足且仅一次。
    /// </summary>
    private readonly WindowRuntimeBootstrap _runtimeBootstrap;

    /// <summary>
    /// 原生 IPC 消息处理器（P0-C2）。
    /// 当通过 <see cref="SetNativeMessageHandler"/> 注册后，前端 <c>postMessage</c> 发送的消息
    /// 会路由到此处理器，而非默认的 <see cref="Application.HandleMessageFromFrontend"/> 路径。
    /// 为 null 时保持原有行为。
    /// </summary>
    private Func<string, Task>? _nativeMessageHandler;

    /// <summary>
    /// 浏览器控制台消息处理器（P1-3-4）。
    /// 当通过 <see cref="SetConsoleMessageHandler"/> 注册后，前端 JavaScript 调用
    /// <c>console.log/info/warn/error/debug</c> 时会转发到此处理器，由
    /// <see cref="Wails.Net.Application.Logging.BrowserConsoleLogReceiver"/> 写入后端 LogService。
    /// 为 null 时不转发。
    /// </summary>
    private Action<Wails.Net.Application.Logging.BrowserConsoleMessageLevel, string>? _consoleMessageHandler;

    /// <summary>
    /// 窗口是否曾处于最小化状态，用于 SIZE_RESTORED 时判断是否应触发 WindowUnminimised 事件。
    /// </summary>
    private bool _wasMinimised;

    /// <summary>
    /// 窗口是否曾处于最大化状态，用于 SIZE_RESTORED 时判断是否应触发 WindowUnmaximised 事件。
    /// </summary>
    private bool _wasMaximised;

    /// <summary>
    /// 原生标题栏主题切换按钮（Wails.Net 扩展）。仅在
    /// <see cref="WebviewWindowOptions.TitleBarThemeButton"/> 开启且窗口带原生标题栏时非 null。
    /// </summary>
    private Win32TitleBarThemeButton? _themeButton;

    /// <summary>
    /// 当前窗口实际采用的明暗（由 <see cref="ApplyThemeMode"/> 维护），
    /// 供主题按钮自绘时选取前景 / 悬停颜色。
    /// </summary>
    private bool _isDarkTheme;

    /// <summary>
    /// 是否正在应用主题（<see cref="ApplyThemeMode"/> 执行中）。
    /// 用于阻断 <c>SetWindowTheme</c> 同步回送 <c>WM_THEMECHANGED</c> 造成的递归。
    /// </summary>
    private bool _applyingTheme;

    /// <summary>
    /// 构造 Win32WebviewWindow 实例并创建原生窗口。
    /// </summary>
    /// <param name="id">窗口 ID。</param>
    /// <param name="options">窗口选项。</param>
    /// <param name="windowsOptions">Windows 平台特定应用级选项，可为 null。用于配置 WebView2 运行时环境。</param>
    public Win32WebviewWindow(uint id, WebviewWindowOptions options, WindowsOptions? windowsOptions = null)
    {
        _id = id;
        _options = options;
        _windowsOptions = windowsOptions;

        // RH-IPC-02：Windows 走 WebView2 的 document-start 注入，
        // ready 事件由「注入完成 + NavigationCompleted」共同决定（与原行为一致）。
        _runtimeBootstrap = new WindowRuntimeBootstrap(
            id,
            static wid => Application.Get()?.DispatchWindowEvent(wid, (uint)WindowEventType.WindowRuntimeReady),
            static () => Application.Get()?.GenerateRuntimeJs(false));

        EnsureWindowClassRegistered();
        CreateNativeWindow();

        // 注册实例到全局表，供窗口过程查找。
        lock (_instancesLock)
        {
            _instancesByHwnd[(IntPtr)_hwnd] = this;
        }

        // 应用初始窗口选项。
        ApplyInitialOptions();

        // 启动 WebView2 异步初始化，不阻塞构造函数。
        _ = InitializeWebViewAsync();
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
    /// 获取 Win32 窗口句柄。
    /// </summary>
    internal HWND Hwnd => _hwnd;

    /// <summary>
    /// 等待 WebView2 初始化完成。
    /// </summary>
    /// <returns>表示初始化完成的任务。</returns>
    public Task WaitForInitializationAsync() => _initTcs.Task;

    /// <summary>
    /// 注册窗口类（全局只注册一次）。
    /// </summary>
    internal static void EnsureWindowClassRegistered()
    {
        if (_wndProc is not null)
        {
            return;
        }

        lock (_classLock)
        {
            if (_wndProc is not null)
            {
                return;
            }

            _wndProc = StaticWindowProc;
            unsafe
            {
                fixed (char* className = WindowClassName)
                {
                    var wcx = new WNDCLASSEXW
                    {
                        cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                        lpfnWndProc = _wndProc,
                        hInstance = default,
                        hCursor = default,
                        hbrBackground = default,
                        lpszClassName = className,
                    };
                    PInvoke.RegisterClassEx(in wcx);
                }
            }
        }
    }

    /// <summary>
    /// 创建 Win32 原生窗口。
    /// </summary>
    private void CreateNativeWindow()
    {
        var style = WINDOW_STYLE.WS_OVERLAPPEDWINDOW;

        var x = _options.X < 0 ? CW_USEDEFAULT : _options.X;
        var y = _options.Y < 0 ? CW_USEDEFAULT : _options.Y;
        var width = _options.Width <= 0 ? CW_USEDEFAULT : _options.Width;
        var height = _options.Height <= 0 ? CW_USEDEFAULT : _options.Height;

        unsafe
        {
            _hwnd = PInvoke.CreateWindowEx(
                dwExStyle: 0,
                lpClassName: WindowClassName,
                lpWindowName: _options.Title,
                dwStyle: style,
                X: x,
                Y: y,
                nWidth: width,
                nHeight: height,
                hWndParent: default,
                hMenu: null,
                hInstance: null,
                lpParam: null);
        }

        if (_hwnd.IsNull)
        {
            throw new InvalidOperationException($"创建 Win32 窗口失败，窗口 ID: {_id}，错误码: {Marshal.GetLastWin32Error()}");
        }

        // 启用文件拖放接收，使窗口能够收到 WM_DROPFILES 消息。
        // 对应 Wails v3 Go 版本中的 DragAcceptFiles 调用。
        PInvoke.DragAcceptFiles(_hwnd, true);

        // 注册剪贴板格式监听器，使窗口能够收到 WM_CLIPBOARDUPDATE 消息。
        // 对应 Wails v3 的 ClipboardChanged 事件监听。
        PInvoke.AddClipboardFormatListener(_hwnd);
    }

    /// <summary>
    /// 应用初始窗口选项（从 WebviewWindowOptions 读取）。
    /// </summary>
    private void ApplyInitialOptions()
    {
        if (_options.MinWidth > 0 || _options.MinHeight > 0)
        {
            SetMinSize(_options.MinWidth, _options.MinHeight);
        }

        if (_options.MaxWidth > 0 || _options.MaxHeight > 0)
        {
            SetMaxSize(_options.MaxWidth, _options.MaxHeight);
        }

        if (_options.Frameless)
        {
            SetFrameless(true);
        }

        // 原生标题栏主题按钮（Wails.Net 扩展）：依赖原生标题栏，无边框窗口不创建。
        if (_options.TitleBarThemeButton && !_options.Frameless)
        {
            _themeButton = new Win32TitleBarThemeButton(_hwnd, enabled: true);
        }

        if (_options.AlwaysOnTop)
        {
            SetAlwaysOnTop(true);
        }

        if (_options.Minimised)
        {
            SetMinimised();
        }
        else if (_options.Maximised)
        {
            SetMaximised();
        }

        if (_options.Fullscreen)
        {
            Fullscreen();
        }

        if (!_options.Resizable)
        {
            SetResizable(false);
        }

        if (!_options.Maximisable)
        {
            SetMaximisable(false);
        }

        if (!_options.Minimisable)
        {
            SetMinimisable(false);
        }

        if (!_options.Closable)
        {
            SetClosable(false);
        }

        if (_options.Centered)
        {
            Centre();
        }

        if (_options.Zoom != 1.0)
        {
            SetZoom(_options.Zoom);
        }

        if (!_options.ZoomEnabled)
        {
            SetZoomEnabled(false);
        }
    }

    /// <summary>
    /// 异步初始化 WebView2 控制器和 Webview 实例。
    /// 使用 <see cref="_windowsOptions"/> 配置 WebView2 运行时环境：
    /// <list type="bullet">
    /// <item><c>WebviewBrowserPath</c> → browserExecutableFolder（固定版本 WebView2 Runtime）</item>
    /// <item><c>WebviewUserDataPath</c> → userDataFolder（Cookie、缓存、LocalStorage）</item>
    /// <item><c>AdditionalBrowserArgs</c> → AdditionalBrowserArguments（附加 Chromium 启动参数）</item>
    /// <item><c>EnabledFeatures</c> → 拼装为 <c>--enable-features=</c> 参数</item>
    /// <item><c>DisabledFeatures</c> → 拼装为 <c>--disable-features=</c> 参数</item>
    /// </list>
    /// 为 null 或所有字段为空时退化为 <see cref="CoreWebView2Environment.CreateAsync"/> 默认调用。
    /// </summary>
    private async Task InitializeWebViewAsync()
    {
        try
        {
            var hwndPtr = (IntPtr)_hwnd;

            // P0-2：在启动异步环境创建之前先确认 WebView2 Runtime 可用。
            // 对应 Wails v3 PR #6002 中在 Embed 开头调用
            // webviewloader.GetAvailableCoreWebView2BrowserVersionString 的预检，
            // 让「未安装 Runtime」这类问题尽早以明确异常暴露，而不是异步挂起。
            EnsureRuntimeAvailable();

            var environment = await CreateEnvironmentAsync().ConfigureAwait(true);
            _environment = environment;

            var controller = await CreateControllerWithTimeoutAsync(environment, hwndPtr).ConfigureAwait(true);
            AttachController(controller, recovering: false);

            _initTcs.TrySetResult(true);
        }
        catch (Exception ex)
        {
            _initTcs.TrySetException(ex);
        }
    }

    /// <summary>
    /// 预检 WebView2 Runtime 是否可用。
    /// 对应 Wails v3 上游 <c>embedTimeout</c> 同一 PR（#6002）中的运行时版本探测：
    /// 探测失败时抛出 <see cref="InvalidOperationException"/>，由调用方转入
    /// <see cref="_initTcs"/> 的错误路径，避免窗口在无 Runtime 时静默挂起。
    /// </summary>
    /// <exception cref="InvalidOperationException">WebView2 Runtime 不可用时抛出。</exception>
    private void EnsureRuntimeAvailable()
    {
        var browserExecutableFolder =
            _windowsOptions is { WebviewBrowserPath.Length: > 0 } options
                ? options.WebviewBrowserPath
                : null;

        string version;
        try
        {
            version = CoreWebView2Environment.GetAvailableBrowserVersionString(browserExecutableFolder);
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            throw new InvalidOperationException(
                "未检测到可用的 WebView2 Runtime，请先安装 WebView2 Runtime 再启动应用。", ex);
        }

        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidOperationException("WebView2 Runtime 版本信息为空，运行时不可用。");
        }
    }

    /// <summary>
    /// 创建 WebView2 控制器，并施加等待超时。
    /// 对应 Wails v3 PR #6002 的 <c>embedTimeout</c> —— 上游观察到
    /// <c>CreateCoreWebView2Controller</c> 在某些会话（如无交互窗口站）下会返回成功、
    /// 不上报错误、也永不回调；仅以「是否已初始化」为条件的等待会永久阻塞。
    /// </summary>
    /// <param name="environment">已创建的 WebView2 运行时环境。</param>
    /// <param name="hwnd">宿主窗口句柄。</param>
    /// <returns>已就绪的 WebView2 控制器。</returns>
    /// <exception cref="TimeoutException">超过 <see cref="EmbedTimeout"/> 仍未完成初始化时抛出。</exception>
    private static async Task<CoreWebView2Controller> CreateControllerWithTimeoutAsync(
        CoreWebView2Environment environment, IntPtr hwnd)
    {
        var createTask = environment.CreateCoreWebView2ControllerAsync(hwnd);
        var completed = await Task.WhenAny(createTask, Task.Delay(EmbedTimeout)).ConfigureAwait(true);
        if (completed != createTask)
        {
            throw new TimeoutException(
                $"等待 WebView2 控制器初始化超时（{EmbedTimeout.TotalSeconds:0} 秒）：" +
                "WebView2 运行时未能完成初始化。");
        }

        return await createTask.ConfigureAwait(true);
    }

    /// <summary>
    /// 将 WebView2 控制器接入窗口：设置边界、订阅事件、注入脚本并执行初始导航。
    /// 初始化与浏览器进程故障后的重建共用此路径，保证两条路径行为一致。
    /// </summary>
    /// <param name="controller">已就绪的 WebView2 控制器。</param>
    /// <param name="recovering">
    /// 是否为故障重建路径。为 true 时优先恢复最近一次导航的 URL，
    /// 以免重建后回到窗口初始内容、丢失用户当前位置。
    /// </param>
    private void AttachController(CoreWebView2Controller controller, bool recovering)
    {
        _controller = controller;
        _webview = controller.CoreWebView2;

        // 重建时新 WebView 需要重新注入运行时脚本，并重新派发一次 ready。
        _runtimeBootstrap.ResetInjection();

        // 设置 WebView2 边界为窗口客户区大小。
        UpdateBounds();

        // 设置初始缩放（走统一校验：非法配置值丢弃并记 Debug 日志，见 zoom.go 的 zoomFactor）。
        if (_options.Zoom != 1.0)
        {
            if (ZoomValidator.TryNormalize(_options.Zoom, _options.Frameless, out var initialZoom))
            {
                _controller.ZoomFactor = initialZoom;
            }
            else
            {
                Debug.WriteLine($"[Wails.Net] 忽略非法初始缩放值：{_options.Zoom}");
            }
        }

        // 设置调试模式。
        _webview.Settings.AreDevToolsEnabled = _options.ShowDevmodeEnabled;

        // 注册 WebResourceRequested 过滤器，拦截 wails.localhost 的所有请求。
        // 对应 Wails v3 Go 版本 webview_window_windows.go 中的 AddWebResourceRequestedFilter 调用。
        _webview.AddWebResourceRequestedFilter(
            "http://wails.localhost/*", CoreWebView2WebResourceContext.All);
        _webview.AddWebResourceRequestedFilter(
            "https://wails.localhost/*", CoreWebView2WebResourceContext.All);
        _webview.WebResourceRequested += OnWebResourceRequested;

        // P0-2：订阅 ProcessFailed，浏览器进程崩溃后可尝试重建控制器。
        // 对应 Wails v3 PR #6222 中 webview 崩溃后的恢复处理。
        _webview.ProcessFailed += OnProcessFailed;

        // 注册 WebMessageReceived 事件，接收前端 postMessage 消息。
        // 对应 Wails v3 Go 版本中的 WebMessageReceived 事件处理。
        _webview.WebMessageReceived += OnWebMessageReceived;

        // 注册 NavigationCompleted 事件，导航完成后注入拖拽区域等辅助脚本。
        // 对应 Wails v3 Go 版本中的 NavigationCompleted 事件处理。
        _webview.NavigationCompleted += OnNavigationCompleted;

        // P1-3-4：注入 console 拦截脚本，将前端 console 调用通过 postMessage 转发到后端。
        // WebView2 1.0.3240.44 未提供 CoreWebView2.ConsoleMessage 事件，
        // 这里通过 AddScriptToExecuteOnDocumentCreatedAsync 注入一段 JS 拦截脚本，
        // 重写 console.log/info/warn/error/debug 方法，将消息通过 WebMessage 通道回传。
        // OnWebMessageReceived 中识别 __wails_console 消息类型并转发到 _consoleMessageHandler。
        InjectConsoleHookScript();

        // 注入 Wails 运行时 JS（必须在导航之前！）
        // 使用 AddScriptToExecuteOnDocumentCreatedAsync 注册的脚本会在页面脚本执行前运行，
        // 确保 window.wails 在页面脚本中可用。
        // 若放在导航之后，页面脚本已执行完，wails 会是 undefined。
        InjectRuntimeJs();

        // P1-9：启用 CDP 逐请求取消（Fetch/Network），必须在执行初始导航之前完成，
        // 才能覆盖首次页面加载产生的自定义 scheme 请求。
        // 对应 Wails v3 Go 版本 startRequestCancellation（在导航前启用 DevTools 会话）。
        StartRequestCancellationCdp();

        // 执行初始导航。
        NavigateInitialContent(recovering);

        // 注入 JS（若有）。
        if (!string.IsNullOrEmpty(_options.JS))
        {
            _ = _webview.ExecuteScriptAsync(_options.JS);
        }

        // 注入 CSS（若有）。
        if (!string.IsNullOrEmpty(_options.CSS))
        {
            InjectCSS(_options.CSS);
        }

        // 设置背景色（若有）。
        if (_options.BackgroundColour is { } bg)
        {
            _controller.DefaultBackgroundColor = Color.FromArgb(bg.A, bg.R, bg.G, bg.B);
        }
    }

    /// <summary>
    /// P1-9：启动本窗口的 CDP 逐请求取消会话。
    /// 对应 Wails v3 Go 版本 <c>request_cancellation_windows.go</c> 的
    /// <c>startRequestCancellation</c>：
    /// 无资源服务（<c>globalApplication.assets == nil</c>）时不启用；
    /// 否则在根会话启用 <c>Fetch</c>/<c>Network</c>，把「浏览器中止请求」映射为
    /// 取消在途请求管线的令牌。
    /// <para>
    /// 该路径为 WebView2/COM 互操作，本机无 GUI 无法端到端验证，**以构建 + 代码审查验收**。
    /// 任一 CDP 能力不可用时（含运行时未支持 <c>Fetch</c> 域）内部静默降级，
    /// 退回既有「窗口级取消 + 204」语义。
    /// </para>
    /// </summary>
    private void StartRequestCancellationCdp()
    {
        // 守卫：窗口未初始化或无资源服务时不调用 CDP。
        var app = Application.Get();
        if (_webview is null || app?.AssetServer is null)
        {
            return;
        }

        // 故障重建会换用新的 CoreWebView2 实例，旧 CDP 会话（事件接收器/登记）
        // 属于上一个 WebView，必须先关闭再启用。
        _requestCancellationCdp?.Close();

        var cancellation = new WindowsRequestCancellation(
            _webview, _requestCancellation.Token, app.Logger, app.DispatchOnMainThread);
        cancellation.Start();
        _requestCancellationCdp = cancellation;
    }

    /// <summary>
    /// 执行控制器接入后的首次导航。
    /// 重建（<paramref name="recovering"/> 为 true）时优先回到最近一次导航的 URL。
    /// </summary>
    /// <param name="recovering">是否为浏览器进程故障后的重建路径。</param>
    private void NavigateInitialContent(bool recovering)
    {
        if (_webview is null)
        {
            return;
        }

        if (recovering && !string.IsNullOrEmpty(_currentUrl))
        {
            _webview.Navigate(_currentUrl);
            return;
        }

        // 设置 URL（若有）。
        if (!string.IsNullOrEmpty(_options.URL))
        {
            _webview.Navigate(_options.URL);
            _currentUrl = _options.URL;
        }
        else if (!string.IsNullOrEmpty(_options.HTML))
        {
            _webview.NavigateToString(_options.HTML);
        }
        else
        {
            // 未设置 URL 或 HTML 时，若 Application 已配置 AssetServer，
            // 自动导航到 http://wails.localhost/ 加载静态资源（仿 Wails v3）。
            // 避免使用 file:// 协议导致的权限问题。
            var app = Application.Get();
            if (app?.AssetServer is not null)
            {
                const string wailsUrl = "http://wails.localhost/";
                _webview.Navigate(wailsUrl);
                _currentUrl = wailsUrl;
            }
        }
    }

    /// <summary>
    /// 处理 WebView2 进程故障事件。
    /// 对应 Wails v3 PR #6002/#6222 的进程故障处理语义：
    /// 浏览器进程退出时整个 WebView2 已不可用，需要重建控制器；
    /// 渲染进程退出/无响应由 WebView2 自行恢复，仅记录日志。
    /// </summary>
    /// <param name="sender">事件发送者。</param>
    /// <param name="args">进程故障事件参数。</param>
    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (_closed)
        {
            return;
        }

        var kind = args.ProcessFailedKind;
        Application.Get()?.Logger?.LogWarning(
            "WebView2 进程故障：窗口 {WindowId} 的 {Kind}（退出码 {ExitCode}），进程描述：{Description}",
            _id, kind, args.ExitCode, args.ProcessDescription);

        if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
        {
            // 浏览器进程已退出，整个 WebView2 实例失效，尝试重建控制器。
            TryRecoverWebView();
        }
    }

    /// <summary>
    /// 尝试在浏览器进程故障后重建 WebView2 控制器。
    /// <para>
    /// 重建流程被投递到主线程执行（<see cref="Application.DispatchOnMainThread"/>），
    /// 因为创建控制器要求线程持有消息循环；同时用 <see cref="_recovering"/> 防止重入。
    /// </para>
    /// </summary>
    private void TryRecoverWebView()
    {
        if (Interlocked.CompareExchange(ref _recovering, 1, 0) != 0)
        {
            return;
        }

        var app = Application.Get();
        if (app is null)
        {
            Interlocked.Exchange(ref _recovering, 0);
            return;
        }

        app.DispatchOnMainThread(async () =>
        {
            try
            {
                await RecoverWebViewAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                app.Logger?.LogError(ex, "WebView2 控制器重建失败：窗口 {WindowId}", _id);
            }
            finally
            {
                Interlocked.Exchange(ref _recovering, 0);
            }
        });
    }

    /// <summary>
    /// 重建 WebView2 控制器并向应用层报告恢复结果。
    /// </summary>
    private async Task RecoverWebViewAsync()
    {
        var environment = _environment;
        if (_closed || environment is null || _hwnd.IsNull)
        {
            return;
        }

        // 释放已失效的旧控制器/WebView 引用。旧实例随浏览器进程退出而失效，
        // 关闭失败属预期情况（对应 PR #6222 中 Chromium.Close 的可安全重复调用语义）。
        try
        {
            _controller?.Close();
        }
        catch (Exception ex)
        {
            Application.Get()?.Logger?.LogDebug(ex, "关闭失效的 WebView2 控制器时出错：窗口 {WindowId}", _id);
        }

        _controller = null;
        _webview = null;

        var controller = await CreateControllerWithTimeoutAsync(environment, (IntPtr)_hwnd).ConfigureAwait(true);
        AttachController(controller, recovering: true);

        Application.Get()?.Logger?.LogInformation("WebView2 控制器已重建：窗口 {WindowId}", _id);
    }

    /// <summary>
    /// 创建 WebView2 运行时环境。
    /// 根据 <see cref="_windowsOptions"/> 配置 browserExecutableFolder、userDataFolder 和环境选项。
    /// 所有字段均为空时退化为无参 <see cref="CoreWebView2Environment.CreateAsync"/> 调用。
    /// </summary>
    /// <returns>已配置的 WebView2 环境。</returns>
    private Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        // 无平台选项时使用默认环境。
        if (_windowsOptions is null)
        {
            return CoreWebView2Environment.CreateAsync();
        }

        var (browserExecutableFolder, userDataFolder, additionalArgs) = BuildEnvironmentParameters(_windowsOptions);

        // 所有字段均为空时退化为默认调用，避免传入空 CoreWebView2EnvironmentOptions 触发不必要的运行时配置。
        if (browserExecutableFolder is null
            && userDataFolder is null
            && additionalArgs.Count == 0)
        {
            return CoreWebView2Environment.CreateAsync();
        }

        var environmentOptions = additionalArgs.Count > 0
            ? new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = string.Join(" ", additionalArgs),
            }
            : null;

        return CoreWebView2Environment.CreateAsync(browserExecutableFolder, userDataFolder, environmentOptions);
    }

    /// <summary>
    /// 根据 <see cref="WindowsOptions"/> 构建 WebView2 环境参数三元组。
    /// 将平台选项转换为 <see cref="CoreWebView2Environment.CreateAsync"/> 所需的 browserExecutableFolder、
    /// userDataFolder 和附加命令行参数列表。
    /// 纯函数，无副作用，便于单元测试覆盖参数拼装逻辑。
    /// </summary>
    /// <param name="options">Windows 平台特定选项，不可为 null。</param>
    /// <returns>
    /// 三元组：
    /// <list type="bullet">
    /// <item><c>browserExecutableFolder</c>：WebView2 可执行文件目录，为 null 表示使用系统安装版本。</item>
    /// <item><c>userDataFolder</c>：用户数据目录，为 null 表示使用默认路径。</item>
    /// <item><c>additionalArgs</c>：附加 Chromium 启动参数列表（已规范化为带 -- 前缀），空列表表示无附加参数。</item>
    /// </list>
    /// </returns>
    internal static (string? browserExecutableFolder, string? userDataFolder, List<string> additionalArgs)
        BuildEnvironmentParameters(WindowsOptions options)
    {
        var browserExecutableFolder = string.IsNullOrEmpty(options.WebviewBrowserPath)
            ? null
            : options.WebviewBrowserPath;
        var userDataFolder = string.IsNullOrEmpty(options.WebviewUserDataPath)
            ? null
            : options.WebviewUserDataPath;

        // 拼装环境选项：AdditionalBrowserArgs 直接拼接（应已含 -- 前缀），
        // EnabledFeatures/DisabledFeatures 转换为 --enable-features=/--disable-features= 参数。
        var additionalArgs = new List<string>();
        if (options.AdditionalBrowserArgs is { Count: > 0 } rawArgs)
        {
            // 兼容用户是否带 -- 前缀：统一规范化为带 -- 前缀。
            foreach (var arg in rawArgs)
            {
                additionalArgs.Add(arg.StartsWith("--", StringComparison.Ordinal) ? arg : "--" + arg);
            }
        }

        if (options.EnabledFeatures is { Count: > 0 } enabledFeatures)
        {
            additionalArgs.Add("--enable-features=" + string.Join(",", enabledFeatures));
        }

        if (options.DisabledFeatures is { Count: > 0 } disabledFeatures)
        {
            additionalArgs.Add("--disable-features=" + string.Join(",", disabledFeatures));
        }

        return (browserExecutableFolder, userDataFolder, additionalArgs);
    }

    /// <summary>
    /// 更新 WebView2 控制器边界以匹配窗口客户区。
    /// </summary>
    private void UpdateBounds()
    {
        if (_controller is null || _hwnd.IsNull)
        {
            return;
        }

        PInvoke.GetClientRect(_hwnd, out var rect);
        _controller.Bounds = new Rectangle(0, 0, rect.Width, rect.Height);
    }

    /// <summary>
    /// 处理 WebView2 WebResourceRequested 事件。
    /// 对应 Wails v3 Go 版本 webview_window_windows.go 中的 onWebResourceRequested。
    /// 拦截 http(s)://wails.localhost/* 的请求：
    /// - /wails/call、/wails/event、/wails/drag：转发到 MessageProcessor 进行 IPC 消息处理。
    /// - /wails/stream/*：Streams 双向字节流（长轮询 poll / 发送 send）。
    /// - 其他路径：由 AssetServer 提供静态资源服务。
    /// <para>
    /// 使用 <see cref="CoreWebView2WebResourceRequestedEventArgs.GetDeferral"/> 延迟完成响应：
    /// IPC / 静态资源等请求的管线任务通常在同一调用内同步完成，走快路径立即写响应；
    /// <c>/wails/stream/poll</c> 长轮询会挂起等待，管线任务不会立即完成，此时保持 deferral 存活，
    /// 待任务完成后在线程池延续里写入响应并完成 deferral，**不阻塞 Win32 消息循环**。
    /// 非流式请求的响应行为与改造前完全一致（仍同步完成）。
    /// </para>
    /// </summary>
    /// <param name="sender">事件发送者。</param>
    /// <param name="args">WebResourceRequested 事件参数。</param>
    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        // P1-9：每请求取消源在 try 外声明，确保异常路径也能释放，
        // 避免在窗口级取消源上遗留悬挂的注册。
        CancellationTokenSource? requestCancellation = null;
        try
        {
            var uri = new Uri(args.Request.Uri);
            var path = uri.AbsolutePath;
            var method = args.Request.Method;
            var app = Application.Get();
            if (app is null || _webview is null)
            {
                args.Response = _webview?.Environment.CreateWebResourceResponse(
                    null, 500, "Internal Server Error", string.Empty);
                deferral.Complete();
                return;
            }

            // R2-4：构建平台无关请求并委托给 WebviewRequestPipeline。
            // Streams 控制数据通过 HTTP header（x-wails-stream-*）传递，需一并透传；
            // 二进制帧负载经 RequestBodyBytes 传递（batch / chunk 重组体无法用字符串承载）。
            var requestBody = ReadRequestBodySync(args.Request);
            // P1-9：取出 CDP 注入的私有标识（若存在），映射为「浏览器已中止」的取消信号；
            // 该标识在进入请求管线前被移除，不暴露给处理器（对应 Go tracker.Wrap 的 header.Del）。
            var headers = ReadRequestHeaders(args.Request);
            CancellationToken? trackedToken = null;
            if (headers.TryGetValue(WindowsRequestCancellation.RequestIdHeader, out var requestMarker))
            {
                headers.Remove(WindowsRequestCancellation.RequestIdHeader);
                trackedToken = _requestCancellationCdp?.Consume(requestMarker);
            }

            var request = new WebviewRequest
            {
                Method = method,
                Path = path,
                // P2-12：携带查询串，供 dev 资产反向代理向 vite 透传 HMR 查询（如 ?import / ?t=）。
                Query = uri.Query,
                RequestBody = requestBody.Length == 0 ? string.Empty : Encoding.UTF8.GetString(requestBody),
                RequestBodyBytes = requestBody,
                WindowId = _id,
                WindowName = _options.Name,
                Origin = null /* TODO: extract from Referer header */,
                Headers = headers
            };

            var pipeline = GetOrCreatePipeline(app);
            var environment = _webview.Environment;
            // P1-9：为每个请求建立独立取消源，链接到窗口级取消源；窗口关闭时一并取消，
            // 使在途管线尽快结束。若该请求带有 CDP 私有标识，则同时链接其跟踪令牌，
            // 使浏览器中止（页面导航/取消 fetch）时也能提前结束管线。
            // 正常请求期间令牌不会被取消（行为与改造前一致）。
            requestCancellation = trackedToken is { } tracked
                ? CancellationTokenSource.CreateLinkedTokenSource(_requestCancellation.Token, tracked)
                : CancellationTokenSource.CreateLinkedTokenSource(_requestCancellation.Token);

            var task = pipeline.HandleAsync(request, requestCancellation.Token);

            // 快路径：任务已同步完成（IPC / 静态资源等非流式请求），保持既有同步行为不变。
            if (task.IsCompleted)
            {
                WebviewResponse response;
                try
                {
                    response = task.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    // P1-9：请求在完成前被取消（典型为窗口关闭）。页面即将消失，
                    // 以 204 收尾，不把它当作 500 错误。
                    response = WebviewResponse.NoContent();
                }
                finally
                {
                    requestCancellation.Dispose();
                }

                args.Response = CreateWebResourceResponse(environment, response);
                deferral.Complete();
                return;
            }

            // 慢路径：/wails/stream/poll 长轮询等挂起请求。保持 deferral 存活，
            // 在管线任务完成后的线程池延续里写入响应，再完成 deferral。
            _ = task.ContinueWith(
                completed =>
                {
                    try
                    {
                        WebviewResponse response;
                        if (completed.Status == TaskStatus.RanToCompletion)
                        {
                            response = completed.Result;
                        }
                        else if (completed.IsCanceled)
                        {
                            // P1-9：请求被取消（窗口关闭等）——以 204 收尾，不作为错误。
                            response = WebviewResponse.NoContent();
                        }
                        else
                        {
                            response = WebviewResponse.InternalError(
                                completed.Exception?.GetBaseException().Message ?? "流式请求处理失败");
                        }

                        args.Response = CreateWebResourceResponse(environment, response);
                    }
                    catch
                    {
                        // 忽略：无论如何都必须完成 deferral，避免 WebView2 请求永久挂起。
                    }
                    finally
                    {
                        requestCancellation.Dispose();
                        deferral.Complete();
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (OperationCanceledException)
        {
            // P1-9：请求被取消（窗口关闭等）——以 204 收尾，不返回 500。
            requestCancellation?.Dispose();
            args.Response = _webview?.Environment.CreateWebResourceResponse(
                null, 204, "No Content", string.Empty);
            deferral.Complete();
        }
        catch
        {
            // 异常时返回 500 错误响应
            requestCancellation?.Dispose();
            args.Response = _webview?.Environment.CreateWebResourceResponse(
                null, 500, "Internal Server Error", string.Empty);
            deferral.Complete();
        }
    }

    /// <summary>
    /// 读取 WebView2 请求头（<see cref="CoreWebView2HttpRequestHeaders"/>）为大小写不敏感字典。
    /// 供 Streams 双向字节流通过 HTTP header（<c>x-wails-stream-*</c>）传递控制数据。
    /// P1-9：返回具体字典类型，便于在进入请求管线前剔除 CDP 注入的私有标识头。
    /// </summary>
    /// <param name="request">WebView2 请求。</param>
    /// <returns>大小写不敏感的请求头字典。</returns>
    private static Dictionary<string, string> ReadRequestHeaders(CoreWebView2WebResourceRequest request)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> header in request.Headers)
        {
            headers[header.Key] = header.Value;
        }
        return headers;
    }

    /// <summary>
    /// 同步读取 WebView2 请求体（POST）为原始字节。
    /// 返回原始字节而非字符串，以便 Streams 的二进制帧负载（batch / chunk）完整承载；
    /// 字符串形态由调用方按 UTF-8 还原（与改造前 <see cref="StreamReader"/> 行为一致）。
    /// </summary>
    private static byte[] ReadRequestBodySync(CoreWebView2WebResourceRequest request)
    {
        if (request.Content is not { } contentStream)
        {
            return [];
        }
        using var buffer = new MemoryStream();
        contentStream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>
    /// 创建或获取当前窗口的 <see cref="WebviewRequestPipeline"/>（R2-4）。
    /// </summary>
    private WebviewRequestPipeline GetOrCreatePipeline(Application app)
    {
        if (_pipeline is not null)
        {
            return _pipeline;
        }
        var assetServer = app.AssetServer;
        _pipeline = new WebviewRequestPipeline(
            ipcHandler: async (body, windowId, _, _) =>
            {
                var msg = await app.HandleMessageFromFrontend(body, windowId).ConfigureAwait(false);
                return (object?)msg;
            },
            assetHandler: async (path, windowName, _) =>
            {
                if (assetServer is null) return null;
                return await assetServer.ServeAsync(path, windowName).ConfigureAwait(false);
            },
            mimeTypeResolver: path => assetServer?.GetMimeType(path) ?? "application/octet-stream");
        return _pipeline;
    }

    /// <summary>
    /// 将 <see cref="WebviewResponse"/> 转换为 <see cref="CoreWebView2WebResourceResponse"/>。
    /// </summary>
    private static CoreWebView2WebResourceResponse CreateWebResourceResponse(
        CoreWebView2Environment environment,
        WebviewResponse response)
    {
        var stream = response.Body is { Length: > 0 } ? new MemoryStream(response.Body) : null;
        var headers = $"Content-Type: {response.ContentType}\r\n";
        return environment.CreateWebResourceResponse(stream, response.StatusCode, response.StatusText, headers);
    }

    /// <summary>
    /// 处理 WebView2 WebMessageReceived 事件。
    /// 对应 Wails v3 Go 版本中的 onWebMessageReceived。
    /// 接收前端通过 window.chrome.webview.postMessage() 发送的消息，
    /// 优先识别 <see cref="DragMessageType"/> 拖拽请求并直接调用 <see cref="StartDrag"/>，
    /// 然后按以下优先级路由：
    /// <list type="number">
    /// <item>若已注册 <see cref="_nativeMessageHandler"/>（P0-C2），路由到原生 IPC 通道。</item>
    /// <item>否则回退到 <see cref="Application.HandleMessageFromFrontend"/> 标准 HTTP 路径。</item>
    /// </list>
    /// </summary>
    /// <param name="sender">事件发送者。</param>
    /// <param name="args">WebMessageReceived 事件参数。</param>
    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            string? message = args.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            // 优先识别 CSS 拖拽区域触发的拖拽请求，直接调用 StartDrag 启动窗口拖动。
            // 拖拽消息不进入标准 IPC 处理流程，避免消息队列阻塞导致拖动延迟。
            if (TryHandleDragMessage(message))
            {
                return;
            }

            // P1-3-4：识别前端 console 拦截脚本回传的 console 消息，转发到 _consoleMessageHandler。
            // 消息格式：{"__wails_console":true,"level":"info","message":"..."}
            // 若未注册 _consoleMessageHandler 或消息不匹配，则继续走标准 IPC 路由。
            if (_consoleMessageHandler is not null && TryHandleConsoleMessage(message))
            {
                return;
            }

            // P0-C2：若已注册原生 IPC 处理器，优先路由到原生通道。
            // NativeIpcTransport.HandleIncomingAsync 会解析消息、调用 MessageProcessor、
            // 并通过 PostNativeMessageAsync 将响应回推到前端。
            if (_nativeMessageHandler is not null)
            {
                await _nativeMessageHandler(message);
                return;
            }

            // 回退路径：未启用原生 IPC 时，使用标准 Application.HandleMessageFromFrontend。
            var app = Application.Get();
            if (app is not null)
            {
                await app.HandleMessageFromFrontend(message, _id);
            }
        }
        catch
        {
            // 消息处理异常时忽略，避免中断 WebView2 消息循环
        }
    }

    /// <summary>
    /// 注册原生 postMessage 消息处理器（P0-C2）。
    /// 重写 <see cref="IWebviewWindowImpl.SetNativeMessageHandler"/> 默认实现。
    /// 注册后，<see cref="OnWebMessageReceived"/> 会将非拖拽消息路由到此处理器。
    /// </summary>
    /// <param name="callback">消息回调，参数为前端发送的原始字符串内容。传 null 取消注册。</param>
    public void SetNativeMessageHandler(Func<string, Task>? callback)
    {
        _nativeMessageHandler = callback;
    }

    /// <summary>
    /// 注册浏览器控制台消息处理器（P1-3-4）。
    /// 重写 <see cref="IWebviewWindowImpl.SetConsoleMessageHandler"/> 默认实现。
    /// 注册后，前端 JavaScript 调用 <c>console.log/info/warn/error/debug</c> 时，
    /// <see cref="OnConsoleMessage"/> 会将消息转发到此处理器。
    /// </summary>
    /// <param name="handler">控制台消息回调：参数依次为消息级别、消息文本。传 null 取消注册。</param>
    public void SetConsoleMessageHandler(Action<Wails.Net.Application.Logging.BrowserConsoleMessageLevel, string>? handler)
    {
        _consoleMessageHandler = handler;
    }

    /// <summary>
    /// 注入前端 console 拦截脚本（P1-3-4）。
    /// 重写 <c>console.log/info/warn/error/debug</c> 方法：先调用原始方法保留前端行为，
    /// 再通过 <c>window.chrome.webview.postMessage</c> 将消息回传到后端。
    /// 消息格式：<c>{"__wails_console":true,"level":"info","message":"..."}</c>。
    /// </summary>
    private void InjectConsoleHookScript()
    {
        if (_webview is null)
        {
            return;
        }

        // 脚本通过 try/catch 保护，避免影响页面正常加载。
        // message 字段使用宽松的字符串化（String(arg)）处理多参数情况，与 console 行为保持一致。
        // 注意：此脚本在 AddScriptToExecuteOnDocumentCreatedAsync 注册后，会在每次页面加载时自动执行。
        const string consoleHookJs = """
            (function() {
                if (window.__wailsConsoleHooked) return;
                window.__wailsConsoleHooked = true;
                var originalConsole = window.console;
                var methods = ['log', 'info', 'warn', 'error', 'debug'];
                methods.forEach(function(method) {
                    var original = originalConsole[method];
                    if (typeof original !== 'function') return;
                    originalConsole[method] = function() {
                        try {
                            original.apply(originalConsole, arguments);
                        } catch (e) {}
                        try {
                            var parts = [];
                            for (var i = 0; i < arguments.length; i++) {
                                var arg = arguments[i];
                                if (arg === null) parts.push('null');
                                else if (arg === undefined) parts.push('undefined');
                                else if (typeof arg === 'string') parts.push(arg);
                                else if (typeof arg === 'number' || typeof arg === 'boolean') parts.push(String(arg));
                                else {
                                    try { parts.push(JSON.stringify(arg)); }
                                    catch (e) { parts.push(String(arg)); }
                                }
                            }
                            var message = parts.join(' ');
                            var payload = { __wails_console: true, level: method, message: message };
                            window.chrome.webview.postMessage(JSON.stringify(payload));
                        } catch (e) {}
                    };
                });
            })();
            """;

        _ = _webview.AddScriptToExecuteOnDocumentCreatedAsync(consoleHookJs);
    }

    /// <summary>
    /// 尝试将消息识别为前端 console 拦截脚本回传的 console 消息（P1-3-4）。
    /// </summary>
    /// <param name="message">前端发送的原始 JSON 字符串。</param>
    /// <returns>若消息被识别并转发到 <see cref="_consoleMessageHandler"/> 则返回 true，否则 false。</returns>
    private bool TryHandleConsoleMessage(string message)
    {
        // 快速路径：console 消息包含特征字段 __wails_console，避免无谓的 JSON 解析开销。
        // 普通 IPC 消息不会包含此字段。
        if (message.Length == 0 || message[0] != '{'
            || message.IndexOf("__wails_console", StringComparison.Ordinal) < 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (!root.TryGetProperty("__wails_console", out var markerProp)
                || !markerProp.GetBoolean())
            {
                return false;
            }

            if (!root.TryGetProperty("level", out var levelProp)
                || !root.TryGetProperty("message", out var messageProp))
            {
                return false;
            }

            var level = MapConsoleLevelString(levelProp.GetString() ?? "log");
            var msg = messageProp.GetString() ?? string.Empty;
            _consoleMessageHandler?.Invoke(level, msg);
            return true;
        }
        catch
        {
            // 解析失败时按非 console 消息处理，继续标准 IPC 路由
            return false;
        }
    }

    /// <summary>
    /// 将前端 console 方法名映射到 <see cref="Wails.Net.Application.Logging.BrowserConsoleMessageLevel"/>。
    /// </summary>
    /// <param name="level">console 方法名（log/info/warn/error/debug）。</param>
    /// <returns>Wails.Net 浏览器控制台消息级别。</returns>
    private static Wails.Net.Application.Logging.BrowserConsoleMessageLevel MapConsoleLevelString(string level)
    {
        return level switch
        {
            "debug" => Wails.Net.Application.Logging.BrowserConsoleMessageLevel.Debug,
            "info" or "log" => Wails.Net.Application.Logging.BrowserConsoleMessageLevel.Info,
            "warn" => Wails.Net.Application.Logging.BrowserConsoleMessageLevel.Warning,
            "error" => Wails.Net.Application.Logging.BrowserConsoleMessageLevel.Error,
            _ => Wails.Net.Application.Logging.BrowserConsoleMessageLevel.Info,
        };
    }

    /// <summary>
    /// 通过 WebView2 原生 postMessage 通道向前端推送消息（P0-C2）。
    /// 重写 <see cref="IWebviewWindowImpl.PostNativeMessageAsync"/> 默认实现。
    /// 直接调用 <c>CoreWebView2.PostWebMessageAsString</c>，绕过 ExecJS 注入路径。
    /// 前端通过 <c>window.chrome.webview.addEventListener('message', e =&gt; ...)</c> 接收。
    /// <para>
    /// <b>线程约束（2026-11-24 修复）</b>：<c>PostWebMessageAsString</c> 只能在 WebView2 所属
    /// UI 线程调用。后端事件广播由 <see cref="Wails.Net.Application.Transport.NativeIpcTransport"/>
    /// 的每窗口事件队列在线程池线程上投递，直接调用会抛 <c>RPC_E_WRONG_THREAD</c>，
    /// 异常被队列消费者按 Debug 级别吞掉，表现为「后端 Emit 完全静默、前端收不到任何事件」。
    /// 因此统一经 <see cref="Application.DispatchOnMainThread(Action)"/> 回到主线程执行
    /// （已在主线程时该方法内联执行，不引入额外延迟）。
    /// </para>
    /// </summary>
    /// <param name="message">要推送的 JSON 字符串。</param>
    /// <returns>表示推送操作的异步任务。</returns>
    public Task PostNativeMessageAsync(string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var webview = _webview;
        if (webview is null)
        {
            return Task.CompletedTask;
        }

        var app = Application.Get();
        if (app is null)
        {
            // 无 Application 上下文（极端场景）：保持旧行为，不做线程调度。
            webview.PostWebMessageAsString(message);
            return Task.CompletedTask;
        }

        app.DispatchOnMainThread(() =>
        {
            try
            {
                webview.PostWebMessageAsString(message);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Wails.Net] 原生消息推送失败：{ex.Message}");
            }
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// 尝试将消息识别为拖拽请求并触发窗口拖动。
    /// 消息格式为 JSON 字符串：{ "type": "wails:drag", "windowId": &lt;id&gt; }。
    /// 若消息类型匹配且 windowId 与本窗口匹配，则调用 <see cref="StartDrag"/> 并返回 true。
    /// </summary>
    /// <param name="message">前端发送的消息字符串。</param>
    /// <returns>若消息已被识别为拖拽请求并处理则返回 true，否则返回 false。</returns>
    private bool TryHandleDragMessage(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (!doc.RootElement.TryGetProperty("type", out var typeProp))
            {
                return false;
            }

            var typeValue = typeProp.GetString();
            var isDrag = string.Equals(typeValue, DragMessageType, StringComparison.Ordinal);
            var isDoubleClick = string.Equals(typeValue, TitlebarDoubleClickMessageType, StringComparison.Ordinal);
            if (!isDrag && !isDoubleClick)
            {
                return false;
            }

            // 校验 windowId（若存在）是否与本窗口匹配，避免跨窗口误触发。
            if (doc.RootElement.TryGetProperty("windowId", out var windowIdProp) &&
                windowIdProp.TryGetUInt32(out var msgWindowId) &&
                msgWindowId != _id)
            {
                return false;
            }

            if (isDoubleClick)
            {
                // 无边框窗口自定义标题栏的双击：Windows 恒为切换最大化（无系统偏好概念）。
                TitlebarDoubleClickHandler.Apply(this, TitlebarDoubleClickAction.ToggleMaximise);
                return true;
            }

            StartDrag();
            return true;
        }
        catch (JsonException)
        {
            // 非 JSON 消息，按标准 IPC 流程处理。
            return false;
        }
    }

    /// <summary>
    /// 拖拽请求消息类型常量，与 <see cref="DragRegionHelper.GetStartDragCallbackScript"/> 中
    /// 注入的前端代码约定一致。前端通过 chrome.webview.postMessage 发送此类型消息
    /// 触发后端 StartDrag 调用。
    /// </summary>
    private const string DragMessageType = "wails:drag";

    /// <summary>
    /// 标题栏双击消息类型常量，与 <see cref="DragRegionHelper.GetStartDragCallbackScript"/> 中
    /// 注入的 <c>__wails_titlebarDoubleClick__</c> 约定一致。
    /// 对应 Wails v3 Go 版本 <c>webview_window.go:862-865</c> 的 <c>wails:drag:doubleclick</c> 分派。
    /// </summary>
    private const string TitlebarDoubleClickMessageType = "wails:drag:doubleclick";

    /// <summary>
    /// 处理 WebView2 NavigationCompleted 事件。
    /// 对应 Wails v3 Go 版本中的 onNavigationCompleted。
    /// 导航完成后注入运行时 JS 并触发 WindowRuntimeReady 事件。
    /// 若窗口为无边框模式，同时注入 CSS 拖拽区域脚本以支持 <c>--wails-draggable: drag</c>（Wails v3 标准）
    /// 与 <c>-webkit-app-region: drag</c>（Tauri v2/Electron 兼容）。
    /// </summary>
    /// <param name="sender">事件发送者。</param>
    /// <param name="args">NavigationCompleted 事件参数。</param>
    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess || _webview is null)
        {
            return;
        }

        // 运行时 JS 已在 InitializeWebViewAsync 中通过 AddScriptToExecuteOnDocumentCreatedAsync
        // 注入，无需在此重复注入。

        // 无边框窗口注入 CSS 拖拽区域脚本，支持 --wails-draggable: drag（Wails v3 标准）。
        // 同时兼容 -webkit-app-region: drag（Tauri v2 / Electron）。
        if (_options.Frameless)
        {
            // 先注册全局拖拽回调，再注入拖拽区域监听脚本。
            // 顺序很重要：监听脚本会在 mousedown 时调用 window.__wails_start_drag__，
            // 因此回调必须先于监听脚本注入。
            _ = _webview.ExecuteScriptAsync(DragRegionHelper.GetStartDragCallbackScript(_id));
            _ = _webview.ExecuteScriptAsync(DragRegionHelper.GetDragRegionScript());
        }

        // 触发 WindowRuntimeReady 事件，通知应用层运行时已就绪。
        // RH-IPC-02：派发条件（注入完成 + 导航完成）与去重由 WindowRuntimeBootstrap 统一裁决，
        // 此处只上报「导航完成」这一事实。
        _runtimeBootstrap.MarkNavigationCompleted();
    }

    /// <summary>
    /// 注入 Wails 运行时 JavaScript 代码到 WebView2。
    /// 对应 Wails v3 Go 版本中的 injectRuntimeJs 方法。
    /// 通过 Application.GenerateRuntimeJs 生成运行时代码并执行。
    /// 使用 AddScriptToExecuteOnDocumentCreatedAsync 注入，
    /// 确保运行时在页面任何脚本执行前就绪（否则页面脚本访问 wails 时会得到 undefined）。
    /// 仅注入一次，后续导航不重复注入。
    /// </summary>
    private void InjectRuntimeJs()
    {
        if (_webview is null)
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
            // AddScriptToExecuteOnDocumentCreatedAsync 会在每个新文档创建时、
            // 页面脚本执行前注入 JS，确保 window.wails 在页面脚本中可用。
            // ExecuteScriptAsync 只在调用时执行一次，页面已加载完，时机太晚。
            _ = _webview.AddScriptToExecuteOnDocumentCreatedAsync(js)
                .ContinueWith(
                    static (task, state) =>
                    {
                        // 注册成功才算注入完成；失败时保持未注入，后续导航可重试。
                        if (task.Status == TaskStatus.RanToCompletion)
                        {
                            ((WindowRuntimeBootstrap)state!).MarkRuntimeInjected();
                        }
                    },
                    _runtimeBootstrap,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }
        catch
        {
            // 运行时注入失败时忽略，不影响窗口正常使用
        }
    }

    /// <summary>
    /// 向 WebView 前端发送消息。
    /// 对应 Wails v3 Go 版本中的 postMessage 方法。
    /// 后端通过此方法将消息推送到前端 JavaScript。
    /// </summary>
    /// <param name="message">要发送的消息字符串。</param>
    public void PostMessageToWebView(string message)
    {
        _webview?.PostWebMessageAsString(message);
    }

    /// <summary>
    /// DragQueryFileW 的手动 P/Invoke 声明。
    /// CsWin32 源生成器无法生成此函数，因此使用手动 DllImport 作为回退。
    /// 对应 Win32 shell32.dll 中的 DragQueryFileW 函数。
    /// </summary>
    /// <param name="hDrop">HDROP 句柄。</param>
    /// <param name="iFile">文件索引；0xFFFFFFFF 时返回文件数量。</param>
    /// <param name="lpszFile">接收文件路径的缓冲区；null 时返回路径长度。</param>
    /// <param name="cch">缓冲区大小（字符数）。</param>
    /// <returns>iFile 为 0xFFFFFFFF 时返回文件数量；否则返回路径长度或复制字符数。</returns>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern unsafe uint DragQueryFileW(IntPtr hDrop, uint iFile, char* lpszFile, uint cch);

    /// <summary>
    /// DragFinish 的手动 P/Invoke 声明。
    /// CsWin32 源生成器无法生成此函数，因此使用手动 DllImport 作为回退。
    /// 对应 Win32 shell32.dll 中的 DragFinish 函数。
    /// </summary>
    /// <param name="hDrop">要释放的 HDROP 句柄。</param>
    [DllImport("shell32.dll", SetLastError = true)]
    private static extern void DragFinish(IntPtr hDrop);

    /// <summary>
    /// DragQueryPoint 的手动 P/Invoke 声明。
    /// 对应 Win32 shell32.dll 中的 DragQueryPoint 函数，获取 WM_DROPFILES 拖放位置（客户端区坐标）。
    /// </summary>
    /// <param name="hDrop">HDROP 句柄。</param>
    /// <param name="lppt">接收坐标的 POINT 结构指针。</param>
    /// <returns>若拖放发生在窗口客户端区返回非零，否则返回零。</returns>
    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DragQueryPoint(IntPtr hDrop, ref Point lppt);

    /// <summary>
    /// 解析 WM_DROPFILES 消息中的拖放文件列表。
    /// 对应 Wails v3 Go 版本中的 parseDropFiles 方法。
    /// 使用 Win32 DragQueryFileW 和 DragFinish API 获取文件路径数组。
    /// </summary>
    /// <param name="hDropPtr">HDROP 句柄值（来自 WM_DROPFILES 的 wParam）。</param>
    /// <returns>拖放的文件路径数组。</returns>
    private unsafe string[] ParseDropFiles(nint hDropPtr)
    {
        // iFile = 0xFFFFFFFF 时返回拖放文件数量
        var count = DragQueryFileW(hDropPtr, 0xFFFFFFFF, null, 0);

        var files = new string[count];
        for (uint i = 0; i < count; i++)
        {
            // 获取文件路径长度（不含 null 终止符）
            var length = DragQueryFileW(hDropPtr, i, null, 0);
            if (length == 0)
            {
                continue;
            }

            // 获取文件路径
            var buffer = new char[length + 1];
            fixed (char* ptr = buffer)
            {
                DragQueryFileW(hDropPtr, i, ptr, (uint)buffer.Length);
            }

            files[i] = new string(buffer, 0, (int)length);
        }

        // 释放拖放数据句柄
        DragFinish(hDropPtr);

        return files;
    }

    /// <summary>
    /// 异步查询拖放目标 HTML 元素详情并触发 <see cref="KnownEvents.WindowFileDropTarget"/> 事件。
    /// 对应 Wails v3 Go 版本中通过 ExecJS 调用 <c>elementFromPoint</c> 提取 DropTargetDetails 的逻辑。
    /// </summary>
    /// <param name="x">拖放位置 X 坐标（客户端区坐标，DPI 物理像素）。</param>
    /// <param name="y">拖放位置 Y 坐标（客户端区坐标，DPI 物理像素）。</param>
    private async void QueryDropTargetAndEmit(int x, int y)
    {
        try
        {
            if (_webview is null)
            {
                return;
            }

            // 注入脚本通过 document.elementFromPoint 查询目标元素信息。
            var js = DragRegionHelper.GetDropTargetDetailsScript(x, y);
            var result = await _webview.ExecuteScriptAsync(js);
            if (string.IsNullOrEmpty(result))
            {
                return;
            }

            // ExecuteScriptAsync 返回值是 JSON 字符串字面量（带引号），需先解码外层引号。
            // 注入脚本返回的是 JSON.stringify 的结果，WebView2 会再包裹一层 JSON 字符串。
            string json;
            try
            {
                json = System.Text.Json.JsonSerializer.Deserialize<string>(result) ?? string.Empty;
            }
            catch
            {
                json = result;
            }

            if (string.IsNullOrEmpty(json))
            {
                return;
            }

            var details = System.Text.Json.JsonSerializer.Deserialize<DropTargetDetails>(json);
            if (details is not null)
            {
                Application.Get()?.Events.Emit(
                    KnownEvents.WindowFileDropTarget, details, _id);
            }
        }
        catch
        {
            // 查询目标元素失败不应中断文件拖放主流程
        }
    }

    /// <summary>
    /// 获取当前窗口样式。
    /// </summary>
    /// <returns>窗口样式枚举。</returns>
    private WINDOW_STYLE GetWindowStyle()
    {
        var value = PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlStyle);
        return (WINDOW_STYLE)(uint)value;
    }

    /// <summary>
    /// 设置当前窗口样式。
    /// </summary>
    /// <param name="style">要设置的窗口样式。</param>
    private void SetWindowStyle(WINDOW_STYLE style)
    {
        PInvoke.SetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlStyle, (int)(uint)style);
    }

    /// <summary>
    /// 获取当前扩展窗口样式。
    /// </summary>
    /// <returns>扩展窗口样式枚举。</returns>
    private WINDOW_EX_STYLE GetWindowExStyle()
    {
        var value = PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);
        return (WINDOW_EX_STYLE)(uint)value;
    }

    /// <summary>
    /// 设置当前扩展窗口样式。
    /// </summary>
    /// <param name="style">要设置的扩展窗口样式。</param>
    private void SetWindowExStyle(WINDOW_EX_STYLE style)
    {
        PInvoke.SetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle, (int)(uint)style);
    }

    /// <summary>
    /// 应用样式变更并刷新窗口框架。
    /// </summary>
    private void ApplyFrameChange()
    {
        PInvoke.SetWindowPos(_hwnd, default, 0, 0, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
    }

    /// <summary>
    /// 处理 WM_GETMINMAXINFO 消息，约束窗口最小/最大跟踪尺寸。
    /// </summary>
    /// <param name="lParam">指向 MINMAXINFO 结构的 LPARAM。</param>
    private void HandleGetMinMaxInfo(LPARAM lParam)
    {
        unsafe
        {
            var mmi = (MINMAXINFO*)lParam.Value;
            if (_minWidth > 0 || _minHeight > 0)
            {
                mmi->ptMinTrackSize = new POINT { x = _minWidth, y = _minHeight };
            }

            if (_maxWidth > 0 || _maxHeight > 0)
            {
                mmi->ptMaxTrackSize = new POINT { x = _maxWidth, y = _maxHeight };
            }
        }
    }

    /// <summary>
    /// 处理 WM_DPICHANGED 消息，按建议矩形调整窗口大小。
    /// </summary>
    /// <param name="lParam">指向建议 RECT 的 LPARAM。</param>
    private void HandleDpiChanged(LPARAM lParam)
    {
        unsafe
        {
            var rect = (RECT*)lParam.Value;
            PInvoke.SetWindowPos(_hwnd, default, rect->left, rect->top,
                rect->right - rect->left, rect->bottom - rect->top,
                SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
        }

        UpdateBounds();

        // 分发 WindowDPIChanged 事件，通知应用层窗口 DPI 已变化。
        Application.Get()?.DispatchWindowEvent(
            _id, (uint)WindowEventType.WindowDPIChanged);
    }

    /// <summary>
    /// 静态窗口过程，通过 HWND 查找实例并转发消息。
    /// 对应 Go 版 webview_window_windows.go 中的 WndProc。
    /// </summary>
    private static LRESULT StaticWindowProc(HWND hWnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        // 检查系统托盘消息（系统托盘窗口也使用此类）
        if (SystemTray.Win32SystemTray.TryHandleTrayMessage(hWnd, msg, wParam, lParam, out var trayResult))
        {
            return trayResult;
        }

        // 查找窗口实例
        Win32WebviewWindow? instance = null;
        lock (_instancesLock)
        {
            _instancesByHwnd.TryGetValue((IntPtr)hWnd, out instance);
        }

        switch (msg)
        {
            case WmActivate:
                // 窗口激活状态变化，wParam 低字指示激活状态。
                // WA_INACTIVE (0) = 失活，WA_ACTIVE (1) = 通过非鼠标点击激活，WA_CLICKACTIVE (2) = 通过鼠标点击激活。
                if (instance is not null)
                {
                    var activateState = (uint)wParam.Value & 0xFFFF;
                    if (activateState == 0)
                    {
                        Application.Get()?.DispatchWindowEvent(
                            instance._id, (uint)WindowEventType.WindowFocusLost);
                    }
                    else
                    {
                        Application.Get()?.DispatchWindowEvent(
                            instance._id, (uint)WindowEventType.WindowFocus);
                    }
                }

                break;

            case WmDestroy:
                // 从实例表移除，并在锁内判断是否应退出消息循环（消除竞态条件）。
                bool shouldQuit;
                lock (_instancesLock)
                {
                    _instancesByHwnd.Remove((IntPtr)hWnd);
                    shouldQuit = _instancesByHwnd.Count == 0;
                }

                // 触发 WindowClosed 事件，通知应用层窗口已销毁。
                // 对应 Wails v3 Go 版本中的 emit(WindowClosed) 调用。
                if (instance is not null)
                {
                    Application.Get()?.DispatchWindowEvent(
                        instance._id, (uint)WindowEventType.WindowClosed);
                }

                // 当所有窗口都关闭时，退出消息循环使应用退出。
                // 对应 Wails v3 Go 版本中最后一个窗口关闭时调用 application.Quit() 的行为。
                if (shouldQuit)
                {
                    PInvoke.PostQuitMessage(0);
                }

                break;

            case WmClose:
                // 触发 WindowClosing 事件，通知应用层窗口即将关闭。
                // 不拦截关闭操作，交由 DefWindowProc 完成默认销毁流程。
                // 对应 Wails v3 Go 版本中的 emit(WindowClosing) 调用。
                if (instance is not null)
                {
                    Application.Get()?.DispatchWindowEvent(
                        instance._id, (uint)WindowEventType.WindowClosing);
                }

                break;

            case WmCommand:
                // 分发菜单命令：wParam 低字为命令 ID
                Win32Menu.TryDispatchCommand((uint)(wParam.Value & 0xFFFF));
                return default;

            case WindowsPlatformApp.WmAppDispatchAction:
                // 排空主线程 Action 队列
                WindowsPlatformApp.DrainActionQueue();
                return default;

            case WindowsPlatformApp.WmAppPlatformEvent:
                // 平台事件分发
                Application.Get()?.HandlePlatformEvent((uint)wParam.Value);
                return default;

            case WindowsPlatformApp.WmAppSingleInstance:
                // 单实例通知：读取新实例传入的命令行参数并分发事件。
                WindowsPlatformApp.HandleSingleInstanceNotification();
                return default;

            case WmSize:
                // 窗口大小变化，同步 WebView2 边界并触发 WindowResized 事件。
                // 对应 Wails v3 Go 版本中的 emit(WindowResized) 调用。
                instance?.UpdateBounds();
                if (instance is not null)
                {
                    Application.Get()?.DispatchWindowEvent(
                        instance._id, (uint)WindowEventType.WindowResized);

                    // 检查窗口状态变化：wParam 低字指示 SIZE_MINIMIZED(1)/SIZE_MAXIMIZED(2)/SIZE_RESTORED(0)。
                    var sizeType = (uint)wParam.Value & 0xFFFF;
                    if (sizeType == 1) // SIZE_MINIMIZED
                    {
                        instance._wasMinimised = true;
                        Application.Get()?.DispatchWindowEvent(
                            instance._id, (uint)WindowEventType.WindowMinimised);
                    }
                    else if (sizeType == 2) // SIZE_MAXIMIZED
                    {
                        instance._wasMaximised = true;
                        Application.Get()?.DispatchWindowEvent(
                            instance._id, (uint)WindowEventType.WindowMaximised);
                    }
                    else if (sizeType == 0) // SIZE_RESTORED
                    {
                        // 根据之前的状态触发对应的恢复事件。
                        if (instance._wasMinimised)
                        {
                            instance._wasMinimised = false;
                            Application.Get()?.DispatchWindowEvent(
                                instance._id, (uint)WindowEventType.WindowUnminimised);
                        }

                        if (instance._wasMaximised)
                        {
                            instance._wasMaximised = false;
                            Application.Get()?.DispatchWindowEvent(
                                instance._id, (uint)WindowEventType.WindowUnmaximised);
                        }
                    }
                }

                break;

            case WmMove:
                // 窗口移动，触发 WindowMoved 事件。
                // 对应 Wails v3 Go 版本中的 emit(WindowMoved) 调用。
                if (instance is not null)
                {
                    Application.Get()?.DispatchWindowEvent(
                        instance._id, (uint)WindowEventType.WindowMoved);
                }

                break;

            case WmDpiChanged:
                // DPI 变化，按建议矩形调整并更新布局
                instance?.HandleDpiChanged(lParam);
                return default;

            case WmGetMinMaxInfo:
                // 约束窗口最小/最大尺寸
                if (instance is not null)
                {
                    instance.HandleGetMinMaxInfo(lParam);
                    return default;
                }

                break;

            case WmHotkey:
                // 全局热键：wParam 为热键 ID，转发到快捷键绑定管理器处理。
                // 对应 Wails v3 Go 版本中的 keybindings.HandleHotKey 调用。
                Application.Get()?.KeyBindingManager?.HandleHotKey((int)wParam.Value);
                break;

            case WmDropFiles:
                // 文件拖放：解析文件列表并触发 WindowFileDropped 事件。
                // wParam 为 HDROP 句柄，通过 DragQueryFileW 解析为文件路径数组。
                // 对应 Wails v3 Go 版本中的 emit(WindowFileDropped, files) 调用。
                if (instance is not null)
                {
                    var hDrop = (IntPtr)wParam.Value;
                    var files = instance.ParseDropFiles(hDrop);

                    // P1-4：通过 DragQueryPoint 获取拖放坐标，异步查询目标 HTML 元素，
                    // 同时触发 WindowFileDropTarget 事件携带 DropTargetDetails。
                    // 对应 Wails v3 Go 版本 DropTargetDetails 结构与
                    // emit(WindowFileDropTarget, dropTargetDetails) 调用。
                    var pt = new Point();
                    if (DragQueryPoint(hDrop, ref pt))
                    {
                        instance.QueryDropTargetAndEmit(pt.X, pt.Y);
                    }

                    Application.Get()?.Events.Emit(
                        KnownEvents.WindowFileDropped, files, instance._id);
                }

                break;

            case WmSettingChange:
                // 系统设置变化：检测暗/亮模式切换。
                // lParam 指向变化类别的字符串，"ImmersiveColorSet" 表示主题变化。
                // 对应 Wails v3 和 Tauri v2 的系统主题变化监听。
                if (instance is not null && lParam.Value != 0)
                {
                    try
                    {
                        var category = Marshal.PtrToStringUni(lParam.Value);
                        if (category == "ImmersiveColorSet")
                        {
                            // 跟随系统模式下，系统明暗变化需要同步刷新原生标题栏 / 菜单 / 主题按钮。
                            var app = Application.Get();
                            if (app?.ThemeMode == ThemeMode.System)
                            {
                                instance.ApplyThemeMode(app.IsDarkTheme);
                            }

                            app?.EmitThemeChanged();
                        }
                    }
                    catch
                    {
                        // 忽略指针读取异常
                    }
                }

                break;

            case WmDisplayChange:
                // 显示器配置变化（分辨率改变、显示器热插拔）。
                // 对应 Wails v3 的 DisplayChanged 事件。
                Application.Get()?.HandlePlatformEvent(
                    (uint)ApplicationEventType.DisplayChanged);
                break;

            case WmClipboardUpdate:
                // 剪贴板内容变化（需要窗口已通过 AddClipboardFormatListener 注册）。
                // 对应 Wails v3 的 ClipboardChanged 事件。
                Application.Get()?.HandlePlatformEvent(
                    (uint)ApplicationEventType.ClipboardChanged);
                break;

            case WmKeyDown:
                // 监听 F12 键打开 DevTools，对应 Wails v3 / Tauri v2 / 浏览器的开发者工具快捷键。
                // wParam 为虚拟键码。
                if (instance is not null && (uint)wParam.Value == VkF12)
                {
                    instance.OpenDevTools();
                    return default; // 已处理，不传递给 DefWindowProc
                }

                break;

            case WmContextMenu:
                // 右键上下文菜单请求。
                // 若应用启用了默认上下文菜单（EnableDefaultContextMenu），则弹出内置菜单，
                // 包含"检查元素"（Inspect Element）和"重新加载"（Reload）选项。
                // 对应 Wails v3 / Tauri v2 的右键菜单功能。
                if (instance is not null)
                {
                    var app = Application.Get();
                    if (app?.Options.EnableDefaultContextMenu == true)
                    {
                        // lParam 低字为 X 坐标，高字为 Y 坐标（屏幕坐标）
                        var x = unchecked((short)(lParam.Value & 0xFFFF));
                        var y = unchecked((short)((lParam.Value >> 16) & 0xFFFF));
                        instance.ShowDefaultContextMenu(x, y);
                        return default;
                    }
                }

                break;

            // ── 原生标题栏主题按钮（Wails.Net 扩展）──
            // 按钮绘制在非客户区，只能在 NC 消息链里处理：
            // 绘制必须在 DefWindowProc(WM_NCPAINT) 之后叠加，点击必须在 WM_NCLBUTTON* 中拦截，
            // 否则会被系统解释为「拖动标题栏 / 双击最大化」。
            case WmNcPaint:
            {
                // 先让系统绘制标题栏与按钮，再叠加自绘主题按钮。
                var paintResult = PInvoke.DefWindowProc(hWnd, msg, wParam, lParam);
                instance?.PaintThemeButton();
                return paintResult;
            }

            case WmNcActivate:
            {
                // 激活状态变化会整体重绘标题栏（前景色也不同），需清除悬停态后重绘按钮。
                instance?.ApplyThemeActivationState();
                var activateResult = PInvoke.DefWindowProc(hWnd, msg, wParam, lParam);
                instance?.PaintThemeButton();
                return activateResult;
            }

            case WmNcMouseMove:
            {
                if (instance is not null)
                {
                    var ncX = unchecked((short)(lParam.Value & 0xFFFF));
                    var ncY = unchecked((short)((lParam.Value >> 16) & 0xFFFF));
                    instance.UpdateThemeButtonHover(ncX, ncY);
                }

                break;
            }

            case WmNclButtonDown:
            {
                if (instance is not null)
                {
                    var ncX = unchecked((short)(lParam.Value & 0xFFFF));
                    var ncY = unchecked((short)((lParam.Value >> 16) & 0xFFFF));
                    if (instance.HandleThemeButtonDown(ncX, ncY))
                    {
                        return default;
                    }
                }

                break;
            }

            case WmNclButtonUp:
            {
                if (instance is not null)
                {
                    var ncX = unchecked((short)(lParam.Value & 0xFFFF));
                    var ncY = unchecked((short)((lParam.Value >> 16) & 0xFFFF));
                    if (instance.HandleThemeButtonUp(ncX, ncY))
                    {
                        return default;
                    }
                }

                break;
            }

            case WmNclButtonDblClk:
            {
                // 双击主题按钮不应触发「标题栏双击最大化」。
                if (instance is not null)
                {
                    var ncX = unchecked((short)(lParam.Value & 0xFFFF));
                    var ncY = unchecked((short)((lParam.Value >> 16) & 0xFFFF));
                    if (instance.IsOverThemeButton(ncX, ncY))
                    {
                        return default;
                    }
                }

                break;
            }
        }

        return PInvoke.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>
    /// 显示默认的右键上下文菜单，包含 DevTools 和重新加载选项。
    /// 对应 Tauri v2 的默认右键菜单和 Wails v3 的上下文菜单功能。
    /// 使用 CreatePopupMenu + AppendMenuW + TrackPopupMenu 构建 Win32 弹出菜单。
    /// </summary>
    /// <param name="screenX">屏幕 X 坐标。</param>
    /// <param name="screenY">屏幕 Y 坐标。</param>
    private unsafe void ShowDefaultContextMenu(int screenX, int screenY)
    {
        // 创建弹出式菜单
        var hMenu = PInvoke.CreatePopupMenu();
        if (hMenu.IsNull)
        {
            return;
        }

        try
        {
            // 追加菜单项（使用手动 P/Invoke 声明的 AppendMenuW，因为 CsWin32 生成的重载仅接受 SafeHandle）
            // ID 1: 开发者工具（F12）
            // ID 2: 重新加载
            // ID 3: 分隔符
            // ID 4: 检查元素（Inspect Element）
            AppendMenuW((IntPtr)hMenu, MENU_ITEM_FLAGS.MF_STRING, (UIntPtr)1, "开发者工具 (F12)");
            AppendMenuW((IntPtr)hMenu, MENU_ITEM_FLAGS.MF_STRING, (UIntPtr)2, "重新加载");
            AppendMenuW((IntPtr)hMenu, MENU_ITEM_FLAGS.MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW((IntPtr)hMenu, MENU_ITEM_FLAGS.MF_STRING, (UIntPtr)4, "检查元素");

            // 弹出菜单前必须将所有者窗口设为前台，否则菜单可能无法正常关闭。
            PInvoke.SetForegroundWindow(_hwnd);

            // 显示菜单并获取用户选择
            // TPM_RETURNCMD 使 TrackPopupMenu 返回用户选择的菜单项 ID 而非 BOOL
            var cmd = PInvoke.TrackPopupMenu(
                hMenu,
                TRACK_POPUP_MENU_FLAGS.TPM_LEFTALIGN | TRACK_POPUP_MENU_FLAGS.TPM_TOPALIGN |
                TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY,
                screenX, screenY, 0, _hwnd, null);

            // TrackPopupMenu 返回 BOOL，但使用 TPM_RETURNCMD 时实际返回命令 ID（int）。
            var selectedId = *(int*)&cmd;

            // 处理用户选择
            switch (selectedId)
            {
                case 1:
                    OpenDevTools();
                    break;
                case 2:
                    _webview?.Reload();
                    break;
                case 4:
                    // 检查元素：直接打开 DevTools
                    _webview?.OpenDevToolsWindow();
                    break;
            }
        }
        finally
        {
            PInvoke.DestroyMenu(hMenu);
        }
    }

    /// <summary>
    /// AppendMenuW P/Invoke 声明。
    /// CsWin32 生成的 AppendMenu 重载仅接受 SafeHandle，无法直接传入 HMENU，
    /// 此处手动声明以支持 HMENU 句柄（通过 IntPtr 传递）。
    /// </summary>
    /// <param name="hMenu">父菜单句柄（IntPtr 形式）。</param>
    /// <param name="uFlags">菜单项标志（MF_* 组合）。</param>
    /// <param name="uIDNewItem">命令 ID 或子菜单句柄（MF_POPUP 时为菜单句柄）。</param>
    /// <param name="lpNewItem">菜单项文本，分隔符时为 null。</param>
    /// <returns>成功返回 true，否则 false。</returns>
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, MENU_ITEM_FLAGS uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    /// <summary>
    /// 清除窗口菜单（设置为 null 并重绘菜单栏）。
    /// </summary>
    internal void ClearMenu()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        PInvoke.SetMenu(_hwnd, default);
        PInvoke.DrawMenuBar(_hwnd);
    }

    /// <summary>
    /// 设置窗口菜单句柄。
    /// </summary>
    /// <param name="menu">Win32 菜单句柄。</param>
    internal void SetMenuHandle(HMENU menu)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        PInvoke.SetMenu(_hwnd, menu);
        PInvoke.DrawMenuBar(_hwnd);
    }

    /// <summary>
    /// 设置窗口图标句柄（同时设置大图标和小图标）。
    /// </summary>
    /// <param name="icon">Win32 图标句柄。</param>
    internal unsafe void SetIconHandle(HICON icon)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // ICON_BIG = 1, ICON_SMALL = 0
        PInvoke.SendMessage(_hwnd, WmSetIcon, (WPARAM)(nuint)1, (LPARAM)(nint)icon.Value);
        PInvoke.SendMessage(_hwnd, WmSetIcon, (WPARAM)(nuint)0, (LPARAM)(nint)icon.Value);
    }

    /// <summary>
    /// 设置窗口图标句柄，并规避 Windows 在禁用图标状态下把图标加回标题栏。
    /// <para>
    /// 对应上游 <c>windowsApp.applyIcon</c>：临时清除 <c>WS_SYSMENU</c> → 设置图标 → 恢复样式。
    /// </para>
    /// </summary>
    /// <param name="icon">Win32 图标句柄。</param>
    internal void SetIconHandleWithoutSystemMenu(HICON icon)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var style = GetWindowStyle();
        SetWindowStyle(style & ~WINDOW_STYLE.WS_SYSMENU);
        SetIconHandle(icon);
        SetWindowStyle(style);
    }

    /// <summary>
    /// 禁用窗口图标：为扩展样式加上 <c>WS_EX_DLGMODALFRAME</c> 并刷新框架，
    /// 使标题栏、任务栏与 Alt+Tab 均不显示图标。
    /// <para>
    /// 对应上游 <c>windowsWebviewWindow.disableIcon</c>；由应用级
    /// <c>WindowsOptions.DisableIcon</c> 触发。
    /// </para>
    /// </summary>
    internal void DisableWindowIcon()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        SetWindowExStyle(GetWindowExStyle() | WINDOW_EX_STYLE.WS_EX_DLGMODALFRAME);
        ApplyFrameChange();
    }

    /// <inheritdoc />
    public void SetTitle(string title)
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.SetWindowText(_hwnd, title);
        }
    }

    /// <inheritdoc />
    public void SetSize(int width, int height)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        PInvoke.MoveWindow(_hwnd, rect.left, rect.top, width, height, true);
        UpdateBounds();
    }

    /// <inheritdoc />
    public void SetMinSize(int width, int height)
    {
        _minWidth = width;
        _minHeight = height;
    }

    /// <inheritdoc />
    public void SetMaxSize(int width, int height)
    {
        _maxWidth = width;
        _maxHeight = height;
    }

    /// <inheritdoc />
    public void SetPosition(int x, int y)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        var w = rect.right - rect.left;
        var h = rect.bottom - rect.top;
        PInvoke.MoveWindow(_hwnd, x, y, w, h, true);
    }

    /// <inheritdoc />
    public void Show()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_SHOWNORMAL);
        }

        // 分发 WindowShow 事件，通知应用层窗口已显示。
        Application.Get()?.DispatchWindowEvent(
            _id, (uint)WindowEventType.WindowShow);
    }

    /// <inheritdoc />
    public void Hide()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_HIDE);
        }

        // 分发 WindowHide 事件，通知应用层窗口已隐藏。
        Application.Get()?.DispatchWindowEvent(
            _id, (uint)WindowEventType.WindowHide);
    }

    /// <inheritdoc />
    public void Maximise()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_MAXIMIZE);
        }
    }

    /// <inheritdoc />
    public void UnMaximise()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_RESTORE);
        }
    }

    /// <inheritdoc />
    public void Minimise()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_MINIMIZE);
        }
    }

    /// <inheritdoc />
    public void UnMinimise()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_RESTORE);
        }
    }

    /// <inheritdoc />
    public void Fullscreen()
    {
        if (_hwnd.IsNull || _isFullscreen)
        {
            return;
        }

        _isFullscreen = true;

        // 保存当前样式和矩形
        _savedStyle = GetWindowStyle();
        PInvoke.GetWindowRect(_hwnd, out _savedRect);

        // 获取窗口所在显示器信息
        var hmon = PInvoke.MonitorFromWindow(_hwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var monitorInfo = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        PInvoke.GetMonitorInfo(hmon, ref monitorInfo);

        // 设置为弹出式样式（移除标题栏和边框）
        SetWindowStyle(WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_VISIBLE);

        // 调整窗口为全屏尺寸
        var rc = monitorInfo.rcMonitor;
        PInvoke.SetWindowPos(_hwnd, default, rc.left, rc.top,
            rc.right - rc.left, rc.bottom - rc.top,
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);

        UpdateBounds();

        // 分发 WindowFullscreen 事件，通知应用层窗口已进入全屏。
        Application.Get()?.DispatchWindowEvent(
            _id, (uint)WindowEventType.WindowFullscreen);
    }

    /// <inheritdoc />
    public void UnFullscreen()
    {
        if (_hwnd.IsNull || !_isFullscreen)
        {
            return;
        }

        _isFullscreen = false;

        // 恢复窗口样式
        SetWindowStyle(_savedStyle);

        // 恢复窗口矩形
        PInvoke.SetWindowPos(_hwnd, default, _savedRect.left, _savedRect.top,
            _savedRect.right - _savedRect.left, _savedRect.bottom - _savedRect.top,
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);

        UpdateBounds();

        // 分发 WindowUnfullscreen 事件，通知应用层窗口已退出全屏。
        Application.Get()?.DispatchWindowEvent(
            _id, (uint)WindowEventType.WindowUnfullscreen);
    }

    /// <inheritdoc />
    public void Restore()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_RESTORE);
        }
    }

    /// <inheritdoc />
    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;

        // P1-9：先关闭 CDP 逐请求取消会话（Fetch.disable 释放暂停请求、退订事件），
        // 必须在 _webview 置空之前、于 UI 线程调用。对应 Go windowsRequestCancellation.close。
        _requestCancellationCdp?.Close();
        _requestCancellationCdp = null;

        // P1-9：取消窗口级请求令牌，使在途请求管线（长轮询等）尽快结束，避免对已关闭窗口继续处理。
        // 应用关闭时各窗口经 Dispose → Close 走同一路径。
        try
        {
            _requestCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 重复关闭/已释放，忽略。
        }

        // P0-C2：从 NativeIpcTransport 注销窗口，避免向已销毁窗口投递消息。
        // RH-WIN-02 起该注销统一由 WindowManager.ReleaseWindow 在移除窗口记录时完成，
        // 此处不再直接访问 Application.Get() 静态定位器。

        if (!_hwnd.IsNull)
        {
            // 移除剪贴板格式监听器，避免销毁后仍接收 WM_CLIPBOARDUPDATE。
            PInvoke.RemoveClipboardFormatListener(_hwnd);
            PInvoke.DestroyWindow(_hwnd);
            _hwnd = default;
        }

        // P0-2：控制器可能已随浏览器进程退出而失效，关闭失败属预期情况
        // （对应 Wails v3 PR #6222 中 Chromium.Close 的可安全重复调用语义）。
        try
        {
            _controller?.Close();
        }
        catch (Exception ex)
        {
            Application.Get()?.Logger?.LogDebug(ex, "关闭 WebView2 控制器时出错：窗口 {WindowId}", _id);
        }

        _controller = null;
        _webview = null;
        _environment = null;
    }

    /// <inheritdoc />
    public void Focus()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.SetForegroundWindow(_hwnd);
        }
    }

    /// <inheritdoc />
    public void ShowMenuBar()
    {
        if (!_hwnd.IsNull && !_windowMenu.IsNull)
        {
            PInvoke.SetMenu(_hwnd, _windowMenu);
            PInvoke.DrawMenuBar(_hwnd);
        }
    }

    /// <inheritdoc />
    public void HideMenuBar()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.SetMenu(_hwnd, default);
            PInvoke.DrawMenuBar(_hwnd);
        }
    }

    /// <inheritdoc />
    public void ToggleMenuBar()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var current = PInvoke.GetMenu(_hwnd);
        if (current.IsNull)
        {
            ShowMenuBar();
        }
        else
        {
            HideMenuBar();
        }
    }

    /// <inheritdoc />
    public void SetAlwaysOnTop(bool onTop)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // HWND_TOPMOST = (HWND)-1, HWND_NOTOPMOST = (HWND)-2
        var hwndInsertAfter = onTop ? (HWND)new IntPtr(-1) : (HWND)new IntPtr(-2);
        PInvoke.SetWindowPos(_hwnd, hwndInsertAfter, 0, 0, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE);
    }

    /// <inheritdoc />
    public void SetBackgroundColour(byte r, byte g, byte b, byte a)
    {
        if (_controller is not null)
        {
            _controller.DefaultBackgroundColor = Color.FromArgb(a, r, g, b);
        }
    }

    /// <inheritdoc />
    public void SetBackgroundColour(int r, int g, int b, int a)
    {
        SetBackgroundColour((byte)r, (byte)g, (byte)b, (byte)a);
    }

    /// <summary>
    /// 设置窗口背景类型。对应 Go 版 SetBackgroundType。
    /// </summary>
    /// <param name="type">背景类型字符串（"transparent"、"translucent"、"solid"）。</param>
    public void SetBackgroundType(string type)
    {
        if (_controller is null)
        {
            return;
        }

        if (string.Equals(type, "transparent", StringComparison.OrdinalIgnoreCase))
        {
            _controller.DefaultBackgroundColor = Color.Transparent;
        }
        else
        {
            _controller.DefaultBackgroundColor = Color.White;
        }
    }

    /// <summary>
    /// 设置全屏按钮是否可用。对应 Go 版 SetFullscreenButtonEnabled。
    /// 通过修改窗口样式 WS_MAXIMIZEBOX 控制最大化（全屏）按钮的可用状态。
    /// </summary>
    /// <param name="enabled">是否可用。</param>
    public void SetFullscreenButtonEnabled(bool enabled)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 通过切换 WS_MAXIMIZEBOX 样式控制全屏（最大化）按钮的可用状态。
        var style = GetWindowStyle();
        if (enabled)
        {
            style |= WINDOW_STYLE.WS_MAXIMIZEBOX;
        }
        else
        {
            style &= ~WINDOW_STYLE.WS_MAXIMIZEBOX;
        }

        SetWindowStyle(style);
        ApplyFrameChange();
    }

    /// <inheritdoc />
    public bool IsFullscreen()
    {
        return _isFullscreen;
    }

    /// <inheritdoc />
    public bool IsMaximised()
    {
        return !_hwnd.IsNull && PInvoke.IsZoomed(_hwnd);
    }

    /// <inheritdoc />
    public bool IsMinimised()
    {
        return !_hwnd.IsNull && PInvoke.IsIconic(_hwnd);
    }

    /// <inheritdoc />
    public bool IsVisible()
    {
        return !_hwnd.IsNull && PInvoke.IsWindowVisible(_hwnd);
    }

    /// <inheritdoc />
    public bool IsFocused()
    {
        if (_hwnd.IsNull)
        {
            return false;
        }

        var foreground = PInvoke.GetForegroundWindow();
        return foreground == _hwnd;
    }

    /// <inheritdoc />
    public void SetFrameless(bool frameless)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var style = GetWindowStyle();
        if (frameless)
        {
            // 移除标题栏和边框相关样式
            style &= ~(WINDOW_STYLE.WS_CAPTION | WINDOW_STYLE.WS_THICKFRAME |
                       WINDOW_STYLE.WS_SYSMENU | WINDOW_STYLE.WS_MINIMIZEBOX |
                       WINDOW_STYLE.WS_MAXIMIZEBOX);
        }
        else
        {
            // 恢复标准窗口样式
            style |= WINDOW_STYLE.WS_CAPTION | WINDOW_STYLE.WS_THICKFRAME |
                     WINDOW_STYLE.WS_SYSMENU | WINDOW_STYLE.WS_MINIMIZEBOX |
                     WINDOW_STYLE.WS_MAXIMIZEBOX;
        }

        SetWindowStyle(style);
        ApplyFrameChange();
    }

    /// <summary>
    /// 应用明暗主题到本窗口（Wails.Net 扩展）：DWM 标题栏 + 原生菜单主题，
    /// 并刷新非客户区以重绘主题按钮。
    /// </summary>
    /// <param name="dark">是否暗色。</param>
    /// <remarks>
    /// 必须防重入：<see cref="Win32Theme.SetMenuTheme"/> 内部调用 <c>SetWindowTheme</c> 时，
    /// 系统会同步回送 <c>WM_THEMECHANGED</c>；若不拦截，消息处理里再次调用本方法就会
    /// 形成 <c>SetWindowTheme → WM_THEMECHANGED → ApplyThemeMode</c> 的无限递归。
    /// </remarks>
    internal void ApplyThemeMode(bool dark)
    {
        if (_applyingTheme)
        {
            return;
        }

        _applyingTheme = true;
        try
        {
            _isDarkTheme = dark;

            if (_hwnd.IsNull)
            {
                return;
            }

            WindowsPlatformApp.ApplyDarkModeToWindow(_hwnd, dark);
            RedrawNonClientArea();
        }
        finally
        {
            _applyingTheme = false;
        }
    }

    /// <summary>
    /// 重绘窗口非客户区（标题栏 / 边框）。用于自绘主题按钮状态变化后立即刷新。
    /// </summary>
    private void RedrawNonClientArea()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        PInvoke.RedrawWindow(
            _hwnd,
            null,
            default,
            REDRAW_WINDOW_FLAGS.RDW_FRAME | REDRAW_WINDOW_FLAGS.RDW_INVALIDATE);
    }

    /// <summary>
    /// 在窗口 DC 上叠加绘制主题按钮。由 <c>WM_NCPAINT</c> 在 <c>DefWindowProc</c> 之后调用，
    /// 以覆盖系统刚绘制完的标题栏。
    /// </summary>
    private void PaintThemeButton()
    {
        if (_themeButton is null || _hwnd.IsNull)
        {
            return;
        }

        var hdc = PInvoke.GetWindowDC(_hwnd);
        if (hdc.IsNull)
        {
            return;
        }

        try
        {
            _themeButton.Paint(hdc, Application.Get()?.ThemeMode ?? ThemeMode.System, _isDarkTheme);
        }
        finally
        {
            _ = PInvoke.ReleaseDC(_hwnd, hdc);
        }
    }

    /// <summary>
    /// 处理非客户区鼠标移动：刷新主题按钮悬停态并按需重绘。
    /// </summary>
    /// <param name="x">屏幕 X 坐标。</param>
    /// <param name="y">屏幕 Y 坐标。</param>
    private void UpdateThemeButtonHover(int x, int y)
    {
        if (_themeButton?.UpdateHover(x, y) == true)
        {
            RedrawNonClientArea();
        }
    }

    /// <summary>
    /// 处理非客户区左键按下：命中主题按钮时消费消息（阻止标题栏拖动）。
    /// </summary>
    /// <param name="x">屏幕 X 坐标。</param>
    /// <param name="y">屏幕 Y 坐标。</param>
    /// <returns>已消费返回 true。</returns>
    private bool HandleThemeButtonDown(int x, int y)
    {
        if (_themeButton?.HandleButtonDown(x, y) != true)
        {
            return false;
        }

        RedrawNonClientArea();
        return true;
    }

    /// <summary>
    /// 处理非客户区左键抬起：在主题按钮上抬起则切换主题模式。
    /// </summary>
    /// <param name="x">屏幕 X 坐标。</param>
    /// <param name="y">屏幕 Y 坐标。</param>
    /// <returns>已消费返回 true。</returns>
    private bool HandleThemeButtonUp(int x, int y)
    {
        if (_themeButton is null)
        {
            return false;
        }

        var handled = _themeButton.HandleButtonUp(x, y);
        RedrawNonClientArea();
        return handled;
    }

    /// <summary>
    /// 判断屏幕坐标点是否落在主题按钮内（用于拦截双击最大化）。
    /// </summary>
    /// <param name="x">屏幕 X 坐标。</param>
    /// <param name="y">屏幕 Y 坐标。</param>
    /// <returns>命中返回 true。</returns>
    private bool IsOverThemeButton(int x, int y) => _themeButton?.Contains(x, y) ?? false;

    /// <summary>
    /// 窗口激活状态变化时清理主题按钮的悬停 / 按下态。
    /// </summary>
    private void ApplyThemeActivationState()
    {
        _themeButton?.ResetState();
    }

    /// <inheritdoc />
    public void OpenDevTools()
    {
        _webview?.OpenDevToolsWindow();
    }

    /// <inheritdoc />
    public void CloseDevTools()
    {
        // WebView2 未提供直接关闭 DevTools 的 API。
        // 通过设置 AreDevToolsEnabled = false 再 = true 间接关闭已打开的 DevTools 窗口。
        if (_webview is not null)
        {
            try
            {
                _webview.Settings.AreDevToolsEnabled = false;
                _webview.Settings.AreDevToolsEnabled = true;
            }
            catch
            {
                // 忽略关闭失败
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 Wails v3 Go 版本 <c>webview_window_windows.go</c> 的 <c>SetZoom</c>：
    /// 非法值（<c>&lt;= 0</c>、<c>NaN</c>、<c>±Inf</c>）直接丢弃（WebView2 会抛
    /// <see cref="ArgumentException"/>），无边框窗口的缩放值钳制到不低于 1.0。
    /// </remarks>
    public void SetZoom(float zoom)
    {
        if (_controller is null || !ZoomValidator.TryNormalize(zoom, _options.Frameless, out var factor))
        {
            return;
        }

        _controller.ZoomFactor = factor;
    }

    /// <summary>
    /// 设置缩放比例（double 重载）。
    /// </summary>
    /// <param name="zoom">缩放比例。</param>
    /// <remarks>与 <see cref="SetZoom(float)"/> 共用 <see cref="ZoomValidator"/> 的校验规则。</remarks>
    public void SetZoom(double zoom)
    {
        if (_controller is null || !ZoomValidator.TryNormalize(zoom, _options.Frameless, out var factor))
        {
            return;
        }

        _controller.ZoomFactor = factor;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 与 <see cref="SetZoom(float)"/> 的差异：缩放「级别」在上游没有对应 API（WebView2 只暴露
    /// 比例 <c>ZoomFactor</c>），因此这里仅做值域守卫，<b>不</b>套用无边框窗口的钳制规则。
    /// </remarks>
    public void SetZoomLevel(float level)
    {
        if (_controller is not null && float.IsFinite(level) && level > 0)
        {
            _controller.ZoomFactor = level;
        }
    }

    /// <summary>
    /// 设置是否启用缩放控制。
    /// </summary>
    /// <param name="enabled">是否启用缩放。</param>
    public void SetZoomEnabled(bool enabled)
    {
        if (_webview is not null)
        {
            _webview.Settings.IsZoomControlEnabled = enabled;
        }
    }

    /// <inheritdoc />
    public (int Width, int Height) GetSize()
    {
        if (_hwnd.IsNull)
        {
            return (0, 0);
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        return (rect.Width, rect.Height);
    }

    /// <inheritdoc />
    public (int Width, int Height) GetContentSize()
    {
        if (_hwnd.IsNull)
        {
            return (0, 0);
        }

        PInvoke.GetClientRect(_hwnd, out var rect);
        return (rect.Width, rect.Height);
    }

    /// <inheritdoc />
    public (int Width, int Height) GetMinSize()
    {
        return (_minWidth, _minHeight);
    }

    /// <inheritdoc />
    public (int Width, int Height) GetMaxSize()
    {
        return (_maxWidth, _maxHeight);
    }

    /// <inheritdoc />
    public (int X, int Y) GetPosition()
    {
        if (_hwnd.IsNull)
        {
            return (0, 0);
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        return (rect.left, rect.top);
    }

    /// <inheritdoc />
    public float GetZoom()
    {
        return _controller is not null ? (float)_controller.ZoomFactor : 1.0f;
    }

    /// <inheritdoc />
    public float GetZoomLevel()
    {
        return _controller is not null ? (float)_controller.ZoomFactor : 1.0f;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>线程约束（2026-11-24 修复）</b>：<c>ExecuteScriptAsync</c> 同样只能在 WebView2 所属
    /// UI 线程调用。事件下行在未启用原生 IPC 时由
    /// <see cref="Wails.Net.Application.Transport.EventIPCTransport"/> 通过 ExecJS 注入
    /// <c>window._wailsEmitEvent(...)</c>，而该调用发生在线程池线程上，直接执行会抛
    /// <c>RPC_E_WRONG_THREAD</c> 并被上层按 Debug 级别吞掉。这里统一回到主线程执行。
    /// </para>
    /// </remarks>
    public void ExecJS(string js)
    {
        // P0-2：窗口已关闭或 WebView 尚未就绪/已失效时不再注入脚本。
        // 对应 Wails v3 PR #6222 中 Navigate/ExecuteScript 在 webview==nil 或
        // shuttingDown 时提前返回的守卫。
        if (_closed)
        {
            return;
        }

        var webview = _webview;
        if (webview is null)
        {
            return;
        }

        var app = Application.Get();
        if (app is null)
        {
            _ = webview.ExecuteScriptAsync(js);
            return;
        }

        app.DispatchOnMainThread(() =>
        {
            try
            {
                _ = webview.ExecuteScriptAsync(js);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Wails.Net] 注入脚本失败：{ex.Message}");
            }
        });
    }

    /// <inheritdoc />
    public void GoBack()
    {
        _webview?.GoBack();
    }

    /// <inheritdoc />
    public void GoForward()
    {
        _webview?.GoForward();
    }

    /// <inheritdoc />
    public void Reload()
    {
        _webview?.Reload();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 通过 FlashWindowEx 实现：启用时持续闪烁直到窗口获得焦点，禁用时立即停止。
    /// 对应 Wails v3 Go 版本 <c>window.flash(enabled)</c>（Windows 平台特有）。
    /// </remarks>
    public void Flash(bool enabled)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var flags = enabled
            ? FLASHWINFO_FLAGS.FLASHW_ALL | FLASHWINFO_FLAGS.FLASHW_TIMERNOFG
            : FLASHWINFO_FLAGS.FLASHW_STOP;

        var info = new FLASHWINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FLASHWINFO>(),
            hwnd = _hwnd,
            dwFlags = flags,
            uCount = 0,
            dwTimeout = 0,
        };
        PInvoke.FlashWindowEx(info);
    }

    /// <inheritdoc />
    public void SetURL(string url)
    {
        LoadURL(url);
    }

    /// <inheritdoc />
    public void SetHTML(string html)
    {
        // P0-2：窗口已关闭时不再导航，避免操作已失效的 WebView。
        if (_closed)
        {
            return;
        }

        if (_webview is not null)
        {
            _webview.NavigateToString(html);
        }
    }

    /// <inheritdoc />
    public void Print()
    {
        _webview?.ExecuteScriptAsync("window.print();");
    }

    /// <inheritdoc />
    public void PrintToPDF(string path)
    {
        // 异步打印 PDF：通过 WebView2 的 PrintToPdfAsync 实现。
        // 此处触发异步操作但不等待结果（同步方法签名限制）。
        if (_webview is not null)
        {
            _ = _webview.PrintToPdfAsync(path, null);
        }
    }

    /// <summary>
    /// 将窗口内容导出为 PDF（字节数组选项重载）。
    /// 简化实现：暂不支持自定义页面选项。
    /// </summary>
    /// <param name="pageOptions">PDF 导出选项字节数组，可为 null。</param>
    public void PrintToPDF(byte[]? pageOptions)
    {
        // 简化实现：暂不处理字节数组选项，使用默认设置
    }

    /// <inheritdoc />
    public void PrintToPDF(string path, PrintToPdfOptions? options)
    {
        if (_webview is null)
        {
            return;
        }

        // WebView2 的 PrintToPdfAsync 接受 CoreWebView2PrintSettings 参数。
        // PrintToPdfSettings 需通过 CoreWebView2Environment.CreatePrintSettings() 创建，
        // 当前实现暂不应用自定义选项（需存储 environment 引用以完整支持）。
        // 对应 Tauri v2 的 WebviewWindow.printToPDF(options) 功能。
        _ = _webview.PrintToPdfAsync(path, null);
    }

    /// <inheritdoc />
    public void RegisterCustomScheme(string scheme)
    {
        if (_webview is null || string.IsNullOrEmpty(scheme))
        {
            return;
        }

        // 注册自定义协议方案，拦截指定 scheme 的所有请求。
        // 对应 Tauri v2 的自定义协议（asset protocol）功能。
        var filter = $"{scheme}://*";
        _webview.AddWebResourceRequestedFilter(filter, CoreWebView2WebResourceContext.All);
    }

    /// <inheritdoc />
    public async Task<byte[]?> CapturePreviewAsync()
    {
        if (_webview is null)
        {
            return null;
        }

        using var ms = new MemoryStream();
        await _webview.CapturePreviewAsync(
            CoreWebView2CapturePreviewImageFormat.Png,
            ms);
        return ms.ToArray();
    }

    /// <inheritdoc />
    public void SetMenu(Menu? menu)
    {
        if (menu is null)
        {
            _contextMenu = default;
            return;
        }

        // 创建弹出式菜单用于上下文菜单显示
        var win32Menu = new Win32Menu(menu, isPopup: true);
        win32Menu.Build();
        _contextMenu = win32Menu.Hmenu;
    }

    /// <summary>
    /// 在指定坐标打开上下文菜单。
    /// </summary>
    /// <param name="x">X 坐标（屏幕坐标）。</param>
    /// <param name="y">Y 坐标（屏幕坐标）。</param>
    public unsafe void OpenContextMenu(int x, int y)
    {
        if (_hwnd.IsNull || _contextMenu.IsNull)
        {
            return;
        }

        PInvoke.SetForegroundWindow(_hwnd);
        var cmd = PInvoke.TrackPopupMenu(
            _contextMenu,
            TRACK_POPUP_MENU_FLAGS.TPM_LEFTALIGN | TRACK_POPUP_MENU_FLAGS.TPM_TOPALIGN |
            TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY,
            x, y, 0, _hwnd, null);

        // TrackPopupMenu 返回 BOOL，但使用 TPM_RETURNCMD 时实际返回命令 ID（int）。
        var cmdValue = *(int*)&cmd;
        if (cmdValue != 0)
        {
            Win32Menu.TryDispatchCommand((uint)cmdValue);
        }
    }

    /// <summary>
    /// 按 <see cref="IWebviewWindowImpl.OpenContextMenu(Menus.ContextMenuData)"/> 契约弹出已注册的上下文菜单（P1-4）。
    /// <para>
    /// 通过 <see cref="Application.MenuManager"/> 按 <see cref="Menus.ContextMenuData.Id"/> 查找已注册的
    /// <see cref="Menus.ContextMenu"/>，构造临时 <see cref="Win32Menu"/>（弹出式）并在屏幕坐标处弹出。
    /// </para>
    /// <para>
    /// <see cref="Menus.ContextMenuData.X"/> / <see cref="Menus.ContextMenuData.Y"/> 是浏览器视口坐标
    /// （clientX/clientY），需要转换为屏幕坐标：使用 WebView2 的 PointToScreen，
    /// 若 WebView2 未初始化完成则回退到 ClientToScreen(hwnd)。
    /// </para>
    /// </summary>
    /// <param name="data">上下文菜单数据。</param>
    public void OpenContextMenu(Menus.ContextMenuData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_hwnd.IsNull || string.IsNullOrEmpty(data.Id))
        {
            return;
        }

        // 通过 Application.MenuManager 查找已注册的 ContextMenu。
        var app = Application.Get();
        var menu = app?.MenuManager?.GetContextMenu(data.Id);
        if (menu is null)
        {
            // 未找到菜单时记录诊断日志，避免静默失败
            System.Diagnostics.Trace.WriteLine($"[ContextMenu] 未找到 ID 为 '{data.Id}' 的已注册上下文菜单");
            return;
        }

        // 构造临时弹出式 Win32Menu，使用后立即销毁避免 GDI 句柄泄漏。
        // 先将 ContextMenuData 传播到所有菜单项，使点击回调能通过 MenuContext 读取前端附加数据。
        menu.SetContextMenuData(data);
        var win32Menu = new Win32Menu(menu, isPopup: true);
        win32Menu.Build();
        try
        {
            // 将浏览器视口坐标（clientX/clientY）转换为屏幕坐标。
            // 优先使用 WebView2 的 PointToScreen（基于 WebView2 控件位置），
            // 回退到 Win32 ClientToScreen(hwnd)（基于窗口客户区）。
            var screenPoint = ViewportToScreen(data.X, data.Y);

            PInvoke.SetForegroundWindow(_hwnd);
            unsafe
            {
                var cmd = PInvoke.TrackPopupMenu(
                    win32Menu.Hmenu,
                    TRACK_POPUP_MENU_FLAGS.TPM_LEFTALIGN | TRACK_POPUP_MENU_FLAGS.TPM_TOPALIGN |
                    TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY,
                    screenPoint.X, screenPoint.Y, 0, _hwnd, null);

                var cmdValue = *(int*)&cmd;
                if (cmdValue != 0)
                {
                    Win32Menu.TryDispatchCommand((uint)cmdValue);
                }
            }
        }
        finally
        {
            win32Menu.Destroy();
        }
    }

    /// <summary>
    /// 将浏览器视口坐标（clientX/clientY）转换为屏幕坐标（P1-4）。
    /// <para>
    /// 浏览器视口原点相对于 WebView2 控件的左上角。WebView2 控件在 Win32 窗口客户区内有偏移
    /// （由窗口边框、标题栏等决定）。计算方式：
    /// <c>screen = ClientToScreen(hwnd) + webView2Offset + (clientX, clientY)</c>。
    /// </para>
    /// <para>
    /// 当 WebView2 未初始化完成时，WebView2 偏移按 (0,0) 处理，仅做窗口客户区坐标转换。
    /// </para>
    /// </summary>
    /// <param name="clientX">浏览器视口 X 坐标。</param>
    /// <param name="clientY">浏览器视口 Y 坐标。</param>
    /// <returns>屏幕坐标。</returns>
    private System.Drawing.Point ViewportToScreen(int clientX, int clientY)
    {
        // WebView2 控件在窗口客户区内的偏移（通常为 0,0，因为 WebView2 通常填充整个客户区）。
        // 若未来支持 WebView2 在窗口内偏移（如带工具栏），需读取 _controller.Bounds 转换。
        var webViewOffsetX = 0;
        var webViewOffsetY = 0;
        if (_controller is not null)
        {
            // CoreWebView2Controller.Bounds 返回相对于父窗口客户区的逻辑坐标。
            var bounds = _controller.Bounds;
            webViewOffsetX = bounds.X;
            webViewOffsetY = bounds.Y;
        }

        // 窗口客户区坐标 = WebView2 偏移 + 浏览器视口坐标
        var clientPoint = new POINT
        {
            x = webViewOffsetX + clientX,
            y = webViewOffsetY + clientY
        };

        // ClientToScreen 将窗口客户区坐标转换为屏幕坐标
        // CsWin32 源生成器未生成 ClientToScreen，使用手动 DllImport（见下方声明）。
        ClientToScreen(_hwnd, ref clientPoint);
        return new System.Drawing.Point(clientPoint.x, clientPoint.y);
    }

    /// <summary>
    /// ClientToScreen 的手动 P/Invoke 声明。
    /// CsWin32 源生成器未生成此函数，因此使用手动 DllImport 作为回退。
    /// 对应 Win32 user32.dll 中的 ClientToScreen 函数。
    /// </summary>
    /// <param name="hWnd">窗口句柄。</param>
    /// <param name="lpPoint">输入为客户区坐标，输出为屏幕坐标。</param>
    /// <returns>成功返回 true，否则 false。</returns>
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(HWND hWnd, ref POINT lpPoint);

    /// <inheritdoc />
    public void StartDrag()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 释放鼠标捕获并通过 WM_NCLBUTTONDOWN 模拟标题栏拖动
        PInvoke.ReleaseCapture();
        PInvoke.SendMessage(_hwnd, WmNclButtonDown, (WPARAM)(nuint)Htcaption, default);
    }

    /// <inheritdoc />
    public void StartResize()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 释放鼠标捕获并通过 WM_NCLBUTTONDOWN 模拟右下角调整大小
        PInvoke.ReleaseCapture();
        PInvoke.SendMessage(_hwnd, WmNclButtonDown, (WPARAM)(nuint)HtBottomRight, default);
    }

    /// <inheritdoc />
    public void SetEnabled(bool enabled)
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.EnableWindow(_hwnd, enabled);
        }
    }

    /// <inheritdoc />
    public void SetContentProtection(bool enabled)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // WDA_NONE = 0, WDA_MONITOR = 1
        PInvoke.SetWindowDisplayAffinity(_hwnd, (WINDOW_DISPLAY_AFFINITY)(enabled ? 1 : 0));
    }

    /// <inheritdoc />
    public void AttachAsModal(uint parentWindowId)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 查找父窗口实例，获取其 Win32 句柄。
        var parentWindow = Application.Get()?.GetWindow(parentWindowId);
        if (parentWindow?.Impl is not Win32WebviewWindow parentWin32)
        {
            return;
        }

        var parentHwnd = parentWin32.Hwnd;
        if (parentHwnd.IsNull)
        {
            return;
        }

        // 禁用父窗口，使其无法接收用户输入（模态行为）。
        // 对应 Go 版 webview_window_windows.go 中 AttachAsModal 的 EnableWindow 调用。
        PInvoke.EnableWindow(parentHwnd, false);
    }

    /// <inheritdoc />
    public void SetResizable(bool resizable)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var style = GetWindowStyle();
        if (resizable)
        {
            style |= WINDOW_STYLE.WS_THICKFRAME;
        }
        else
        {
            style &= ~WINDOW_STYLE.WS_THICKFRAME;
        }

        SetWindowStyle(style);
        ApplyFrameChange();
    }

    /// <inheritdoc />
    public void SetMaximisable(bool maximisable)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var style = GetWindowStyle();
        if (maximisable)
        {
            style |= WINDOW_STYLE.WS_MAXIMIZEBOX;
        }
        else
        {
            style &= ~WINDOW_STYLE.WS_MAXIMIZEBOX;
        }

        SetWindowStyle(style);
        ApplyFrameChange();
    }

    /// <inheritdoc />
    public void SetMinimisable(bool minimisable)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var style = GetWindowStyle();
        if (minimisable)
        {
            style |= WINDOW_STYLE.WS_MINIMIZEBOX;
        }
        else
        {
            style &= ~WINDOW_STYLE.WS_MINIMIZEBOX;
        }

        SetWindowStyle(style);
        ApplyFrameChange();
    }

    /// <inheritdoc />
    public void SetClosable(bool closable)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 通过系统菜单控制关闭按钮状态
        var hSysMenu = PInvoke.GetSystemMenu(_hwnd, false);
        if (hSysMenu.IsNull)
        {
            return;
        }

        var flags = closable
            ? MENU_ITEM_FLAGS.MF_BYCOMMAND | MENU_ITEM_FLAGS.MF_ENABLED
            : MENU_ITEM_FLAGS.MF_BYCOMMAND | MENU_ITEM_FLAGS.MF_GRAYED;
        PInvoke.EnableMenuItem(hSysMenu, ScClose, flags);
    }

    /// <inheritdoc />
    public void SetHasShadow(bool hasShadow)
    {
        // Windows 自动为 WS_OVERLAPPEDWINDOW 样式窗口添加阴影
        // 简化实现：暂不支持单独控制阴影
    }

    /// <summary>
    /// 设置窗口是否半透明。通过 WS_EX_LAYERED 扩展样式实现。
    /// </summary>
    /// <param name="translucent">是否半透明。</param>
    public void SetTranslucent(bool translucent)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var exStyle = GetWindowExStyle();
        if (translucent)
        {
            exStyle |= WINDOW_EX_STYLE.WS_EX_LAYERED;
            SetWindowExStyle(exStyle);
            // 设置 200/255 透明度
            PInvoke.SetLayeredWindowAttributes(_hwnd, new COLORREF(0), 200, (LAYERED_WINDOW_ATTRIBUTES_FLAGS)LwaAlpha);
        }
        else
        {
            exStyle &= ~WINDOW_EX_STYLE.WS_EX_LAYERED;
            SetWindowExStyle(exStyle);
        }
    }

    /// <summary>
    /// 设置窗口透明度（0.0 完全透明 ~ 1.0 完全不透明）。
    /// 通过 WS_EX_LAYERED 扩展样式和 SetLayeredWindowAttributes 实现。
    /// 对应 Wails v3 的 window.setOpacity 和 Tauri v2 的 window.setAlpha。
    /// </summary>
    /// <param name="opacity">透明度值，范围 0.0 到 1.0，会被截断到 [0, 1] 区间。</param>
    public void SetOpacity(float opacity)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 截断到 [0, 1] 区间
        opacity = Math.Max(0f, Math.Min(1f, opacity));

        // 确保窗口具有 WS_EX_LAYERED 扩展样式
        var exStyle = GetWindowExStyle();
        if ((exStyle & WINDOW_EX_STYLE.WS_EX_LAYERED) == 0)
        {
            exStyle |= WINDOW_EX_STYLE.WS_EX_LAYERED;
            SetWindowExStyle(exStyle);
        }

        // 将 0.0-1.0 映射到 0-255
        var alpha = (byte)(opacity * 255);
        PInvoke.SetLayeredWindowAttributes(_hwnd, new COLORREF(0), alpha, (LAYERED_WINDOW_ATTRIBUTES_FLAGS)LwaAlpha);
    }

    /// <summary>
    /// 获取窗口透明度（0.0 完全透明 ~ 1.0 完全不透明）。
    /// 通过 GetLayeredWindowAttributes 读取当前透明度设置。
    /// </summary>
    /// <returns>当前透明度值，范围 0.0 到 1.0。</returns>
    public float GetOpacity()
    {
        if (_hwnd.IsNull)
        {
            return 1.0f;
        }

        var exStyle = GetWindowExStyle();
        if ((exStyle & WINDOW_EX_STYLE.WS_EX_LAYERED) == 0)
        {
            return 1.0f;
        }

        // 读取分层窗口属性
        byte alpha = 255;
        LAYERED_WINDOW_ATTRIBUTES_FLAGS flags = 0;
        COLORREF crKey = default;
        PInvoke.GetLayeredWindowAttributes(_hwnd, out crKey, MemoryMarshal.CreateSpan(ref alpha, 1), out flags);

        // 如果未使用 LWA_ALPHA 标志，则完全不透明
        if ((flags & (LAYERED_WINDOW_ATTRIBUTES_FLAGS)LwaAlpha) == 0)
        {
            return 1.0f;
        }

        return alpha / 255f;
    }

    /// <inheritdoc />
    public void SetTitleBarStyle(TitleBarStyle style)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // Win32 平台仅支持 Hidden 样式（移除标题栏）
        if (style == TitleBarStyle.Hidden || style == TitleBarStyle.HiddenInset)
        {
            var winStyle = GetWindowStyle();
            winStyle &= ~WINDOW_STYLE.WS_CAPTION;
            SetWindowStyle(winStyle);
            ApplyFrameChange();
        }
    }

    /// <summary>
    /// 设置标题栏样式（字符串重载）。
    /// </summary>
    /// <param name="style">标题栏样式字符串（如 "hidden"、"hiddenInset"、"unified"）。</param>
    public void SetTitleBarStyle(string style)
    {
        if (Enum.TryParse<TitleBarStyle>(style, true, out var barStyle))
        {
            SetTitleBarStyle(barStyle);
        }
    }

    /// <summary>
    /// 注入 CSS 样式到当前页面。
    /// </summary>
    /// <param name="css">CSS 样式字符串。</param>
    public void InjectCSS(string css)
    {
        if (_webview is null || string.IsNullOrEmpty(css))
        {
            return;
        }

        // 转义 CSS 字符串中的特殊字符
        var escaped = css
            .Replace("\\", "\\\\")
            .Replace("'", "\\'")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r");
        var js = $"var s=document.createElement('style');s.textContent='{escaped}';document.head.appendChild(s);";
        _ = _webview.ExecuteScriptAsync(js);
    }

    /// <summary>
    /// 放大缩放。
    /// </summary>
    public void ZoomIn()
    {
        if (_controller is not null)
        {
            _controller.ZoomFactor *= 1.1;
        }
    }

    /// <summary>
    /// 缩小缩放。
    /// </summary>
    public void ZoomOut()
    {
        if (_controller is not null)
        {
            _controller.ZoomFactor /= 1.1;
        }
    }

    /// <summary>
    /// 重置缩放到 1.0。
    /// </summary>
    public void ZoomReset()
    {
        if (_controller is not null)
        {
            _controller.ZoomFactor = 1.0;
        }
    }

    /// <summary>
    /// 将窗口设置为最小化状态。
    /// </summary>
    public void SetMinimised()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_MINIMIZE);
        }
    }

    /// <summary>
    /// 将窗口设置为最大化状态。
    /// </summary>
    public void SetMaximised()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_MAXIMIZE);
        }
    }

    /// <summary>
    /// 将窗口设置为正常状态（恢复）。
    /// </summary>
    public void SetNormal()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_RESTORE);
        }
    }

    /// <summary>
    /// 注册窗口就绪回调。在 WebView2 初始化完成后执行回调。
    /// </summary>
    /// <param name="callback">窗口就绪时执行的回调。</param>
    public void Run(Action callback)
    {
        if (_initTcs.Task.IsCompletedSuccessfully)
        {
            callback();
        }
        else
        {
            _initTcs.Task.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    callback();
                }
            }, TaskScheduler.Default);
        }
    }

    /// <inheritdoc />
    public void Centre()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 获取窗口矩形和屏幕矩形，计算居中位置。
        PInvoke.GetWindowRect(_hwnd, out var windowRect);
        var hwndMonitor = PInvoke.MonitorFromWindow(_hwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var monitorInfo = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        PInvoke.GetMonitorInfo(hwndMonitor, ref monitorInfo);

        var workArea = monitorInfo.rcWork;
        var x = workArea.left + ((workArea.Width - windowRect.Width) / 2);
        var y = workArea.top + ((workArea.Height - windowRect.Height) / 2);

        PInvoke.MoveWindow(_hwnd, x, y, windowRect.Width, windowRect.Height, true);
    }

    /// <inheritdoc />
    public void SetDebuggingEnabled(bool enabled)
    {
        // 调试模式通过 WebView2 环境变量或 AreDevToolsEnabled 属性控制。
        if (_webview is not null)
        {
            _webview.Settings.AreDevToolsEnabled = enabled;
        }
    }

    /// <inheritdoc />
    public string GetURL()
    {
        return _webview?.Source ?? _currentUrl;
    }

    /// <inheritdoc />
    public void LoadURL(string url)
    {
        // P0-2：窗口已关闭时不再导航，避免操作已失效的 WebView。
        if (_closed)
        {
            return;
        }

        if (_webview is not null)
        {
            _webview.Navigate(url);
            _currentUrl = url;
        }
        else
        {
            // WebView2 尚未初始化完成，记录 URL 待初始化后加载。
            _currentUrl = url;
        }
    }

    /// <inheritdoc />
    public void LoadHTML(string html)
    {
        SetHTML(html);
    }

    /// <summary>
    /// ITaskbarList3 COM 实例，懒加载。
    /// 在首次调用任务栏相关方法时创建。
    /// </summary>
    private ITaskbarList3? _taskbarList;

    /// <inheritdoc />
    public void SetTaskbarProgress(TaskbarProgressState state, ulong completed, ulong total)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var taskbar = GetTaskbarList();
        if (taskbar is null)
        {
            return;
        }

        try
        {
            // 将 TaskbarProgressState 枚举值映射到 Windows TBPF 标志
            var tbpfFlag = (uint)state;

            unsafe
            {
                var hwndPtr = new IntPtr(_hwnd.Value);

                if (state == TaskbarProgressState.None)
                {
                    taskbar.SetProgressState(hwndPtr, tbpfFlag);
                    return;
                }

                if (state == TaskbarProgressState.Indeterminate)
                {
                    taskbar.SetProgressState(hwndPtr, tbpfFlag);
                    return;
                }

                // Normal/Paused/Error 需要设置状态和值
                taskbar.SetProgressState(hwndPtr, tbpfFlag);
                if (total > 0)
                {
                    taskbar.SetProgressValue(hwndPtr, completed, total);
                }
            }
        }
        catch
        {
            // COM 调用失败时静默处理
        }
    }

    /// <inheritdoc />
    public void SetOverlayIcon(byte[]? iconBytes, string? description)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var taskbar = GetTaskbarList();
        if (taskbar is null)
        {
            return;
        }

        try
        {
            unsafe
            {
                var hwndPtr = new IntPtr(_hwnd.Value);

                if (iconBytes is null || iconBytes.Length == 0)
                {
                    taskbar.SetOverlayIcon(hwndPtr, IntPtr.Zero, null);
                    return;
                }

                // 通过 WindowsPlatformApp 将 ICO 字节加载为 HICON
                var hIcon = LoadIconFromBytes(iconBytes);
                if (hIcon == IntPtr.Zero)
                {
                    return;
                }

                taskbar.SetOverlayIcon(hwndPtr, hIcon, description ?? string.Empty);

                // Taskbar 复制了图标，可销毁本地句柄
                PInvoke.DestroyIcon((HICON)hIcon);
            }
        }
        catch
        {
            // COM 调用失败时静默处理
        }
    }

    /// <summary>
    /// 从 ICO 字节数据加载 HICON。
    /// 复用 WindowsPlatformApp.LoadIconFromBytes 的逻辑。
    /// </summary>
    /// <param name="iconBytes">ICO 格式字节数据。</param>
    /// <returns>HICON 句柄，失败返回 IntPtr.Zero。</returns>
    private static IntPtr LoadIconFromBytes(byte[] iconBytes)
    {
        try
        {
            var tempPath = Path.Combine(Path.GetTempPath(), $"wails_overlay_{Guid.NewGuid():N}.ico");
            try
            {
                File.WriteAllBytes(tempPath, iconBytes);
                var handle = PInvoke.LoadImage(
                    default,
                    tempPath,
                    (GDI_IMAGE_TYPE)1, // IMAGE_ICON = 1
                    0,
                    0,
                    IMAGE_FLAGS.LR_LOADFROMFILE | IMAGE_FLAGS.LR_DEFAULTSIZE);

                var iconPtr = handle.DangerousGetHandle();
                GC.SuppressFinalize(handle);
                return iconPtr;
            }
            finally
            {
                try { File.Delete(tempPath); } catch { /* 忽略 */ }
            }
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// 获取或创建 ITaskbarList3 COM 实例。
    /// </summary>
    /// <returns>ITaskbarList3 实例，失败返回 null。</returns>
    private ITaskbarList3? GetTaskbarList()
    {
        if (_taskbarList is not null)
        {
            return _taskbarList;
        }

        _taskbarList = Win32Taskbar.CreateTaskbarList();
        return _taskbarList;
    }

    /// <summary>
    /// DWMWA_SYSTEMBACKDROP_TYPE 属性索引（38），Windows 11 22000+ 用于设置 Mica/Acrylic 特效。
    /// </summary>
    private const uint DwmwaSystemBackdropType = 38;

    /// <summary>
    /// DWMWA_BORDER_COLOR 属性索引（34），Windows 11 22000+ 用于设置窗口边框颜色。
    /// </summary>
    private const uint DwmwaBorderColor = 34;

    /// <summary>
    /// WS_EX_TOOLWINDOW 扩展样式标志（0x00000080），使窗口不在任务栏显示。
    /// </summary>
    private const uint WsExToolWindow = 0x00000080;

    /// <summary>
    /// WS_EX_TRANSPARENT 扩展样式标志（0x00000020），使鼠标事件穿透窗口。
    /// </summary>
    private const uint WsExTransparent = 0x00000020;

    /// <inheritdoc />
    public void SetSkipTaskbar(bool skip)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            var exStyle = (uint)PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);

            if (skip)
            {
                exStyle |= WsExToolWindow;
            }
            else
            {
                exStyle &= ~WsExToolWindow;
            }

            PInvoke.SetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle, (int)exStyle);

            // 同步任务栏列表
            var taskbar = GetTaskbarList();
            if (taskbar is not null)
            {
                unsafe
                {
                    var hwndPtr = new IntPtr(_hwnd.Value);
                    if (skip)
                    {
                        taskbar.DeleteTab(hwndPtr);
                    }
                    else
                    {
                        taskbar.AddTab(hwndPtr);
                    }
                }
            }
        }
        catch
        {
            // 静默处理
        }
    }

    /// <inheritdoc />
    public void SetIgnoreCursorEvents(bool ignore)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            var exStyle = (uint)PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);

            if (ignore)
            {
                exStyle |= WsExTransparent;
            }
            else
            {
                exStyle &= ~WsExTransparent;
            }

            PInvoke.SetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle, (int)exStyle);
        }
        catch
        {
            // 静默处理
        }
    }

    /// <summary>
    /// DWMWA_EXTENDED_FRAME_BOUNDS 常量（9），用于 DwmGetWindowAttribute 获取窗口扩展帧边界。
    /// </summary>
    private const uint DwmwaExtendedFrameBounds = 9;

    /// <summary>
    /// 获取窗口的 DPI 缩放比例（96 DPI 基准）。
    /// </summary>
    /// <returns>DPI 缩放比例，获取失败返回 1.0。</returns>
    private float GetWindowScaleFactor()
    {
        if (_hwnd.IsNull)
        {
            return 1.0f;
        }

        try
        {
            var dpi = PInvoke.GetDpiForWindow(_hwnd);
            return dpi > 0 ? dpi / 96.0f : 1.0f;
        }
        catch
        {
            return 1.0f;
        }
    }

    /// <inheritdoc />
    public Rect GetBounds()
    {
        if (_hwnd.IsNull)
        {
            return new Rect(0, 0, 0, 0);
        }

        // DIP 边界 = 物理像素边界 / 缩放比例
        var physical = GetPhysicalBounds();
        var scale = GetWindowScaleFactor();
        if (scale <= 0 || Math.Abs(scale - 1.0f) < 0.001f)
        {
            return physical;
        }

        return new Rect(
            (int)(physical.X / scale),
            (int)(physical.Y / scale),
            (int)(physical.Width / scale),
            (int)(physical.Height / scale));
    }

    /// <inheritdoc />
    public void SetBounds(Rect bounds)
    {
        // DIP → 物理像素
        var scale = GetWindowScaleFactor();
        var physical = scale <= 0 || Math.Abs(scale - 1.0f) < 0.001f
            ? bounds
            : new Rect(
                (int)(bounds.X * scale),
                (int)(bounds.Y * scale),
                (int)(bounds.Width * scale),
                (int)(bounds.Height * scale));
        SetPhysicalBounds(physical);
    }

    /// <inheritdoc />
    public Rect GetPhysicalBounds()
    {
        if (_hwnd.IsNull)
        {
            return new Rect(0, 0, 0, 0);
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        return new Rect(rect.left, rect.top, rect.Width, rect.Height);
    }

    /// <inheritdoc />
    public void SetPhysicalBounds(Rect bounds)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        PInvoke.SetWindowPos(_hwnd, default, bounds.X, bounds.Y,
            bounds.Width, bounds.Height,
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
        UpdateBounds();
    }

    /// <inheritdoc />
    public (int X, int Y) GetRelativePosition()
    {
        if (_hwnd.IsNull)
        {
            return (0, 0);
        }

        // 相对于所在屏幕工作区的位置
        var screen = GetScreen();
        if (screen is null)
        {
            return GetPosition();
        }

        var (absX, absY) = GetPosition();
        return (absX - screen.WorkAreaX, absY - screen.WorkAreaY);
    }

    /// <inheritdoc />
    public void SetRelativePosition(int x, int y)
    {
        // 相对工作区坐标 → 绝对坐标
        var screen = GetScreen();
        if (screen is null)
        {
            SetPosition(x, y);
            return;
        }

        SetPosition(x + screen.WorkAreaX, y + screen.WorkAreaY);
    }

    /// <inheritdoc />
    public LRTB GetBorderSizes()
    {
        if (_hwnd.IsNull)
        {
            return new LRTB(0, 0, 0, 0);
        }

        try
        {
            // 使用 DwmGetWindowAttribute 获取扩展帧边界（Windows 10+ 的不可见边框）
            var frame = new RECT();
            unsafe
            {
                PInvoke.DwmGetWindowAttribute(
                    _hwnd,
                    DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS,
                    &frame,
                    (uint)sizeof(RECT));
            }

            PInvoke.GetWindowRect(_hwnd, out var windowRect);
            return new LRTB(
                left: frame.left - windowRect.left,
                right: windowRect.right - frame.right,
                top: frame.top - windowRect.top,
                bottom: windowRect.bottom - frame.bottom);
        }
        catch
        {
            return new LRTB(0, 0, 0, 0);
        }
    }

    /// <inheritdoc />
    public Screen? GetScreen()
    {
        if (_hwnd.IsNull)
        {
            return null;
        }

        try
        {
            var hmon = PInvoke.MonitorFromWindow(_hwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
            var monitorInfo = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!PInvoke.GetMonitorInfo(hmon, ref monitorInfo))
            {
                return null;
            }

            var rc = monitorInfo.rcMonitor;
            var work = monitorInfo.rcWork;
            var scale = GetWindowScaleFactor();

            return new Screen(
                name: $"Monitor {hmon}",
                x: rc.left,
                y: rc.top,
                width: rc.right - rc.left,
                height: rc.bottom - rc.top,
                workAreaX: work.left,
                workAreaY: work.top,
                workAreaWidth: work.right - work.left,
                workAreaHeight: work.bottom - work.top,
                scaleFactor: scale,
                isPrimary: (monitorInfo.dwFlags & 1u) != 0);
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public int GetWidth()
    {
        if (_hwnd.IsNull)
        {
            return 0;
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        var scale = GetWindowScaleFactor();
        return scale <= 0 || Math.Abs(scale - 1.0f) < 0.001f
            ? rect.Width
            : (int)(rect.Width / scale);
    }

    /// <inheritdoc />
    public int GetHeight()
    {
        if (_hwnd.IsNull)
        {
            return 0;
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        var scale = GetWindowScaleFactor();
        return scale <= 0 || Math.Abs(scale - 1.0f) < 0.001f
            ? rect.Height
            : (int)(rect.Height / scale);
    }

    /// <inheritdoc />
    public bool IsResizable()
    {
        if (_hwnd.IsNull)
        {
            return false;
        }

        var style = GetWindowStyle();
        return (style & WINDOW_STYLE.WS_THICKFRAME) != 0;
    }

    /// <inheritdoc />
    public bool IsIgnoreMouseEvents()
    {
        if (_hwnd.IsNull)
        {
            return false;
        }

        try
        {
            var exStyle = (uint)PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);
            return (exStyle & WsExTransparent) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public bool IsAlwaysOnTop()
    {
        if (_hwnd.IsNull)
        {
            return false;
        }

        try
        {
            var exStyle = (uint)PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);
            // WS_EX_TOPMOST = 0x00000008
            return (exStyle & 0x00000008u) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void SetEffects(WindowEffects effects)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            unsafe
            {
                // DWMWA_SYSTEMBACKDROP_TYPE 值映射：
                // 0 = DWMSBT_AUTO, 1 = DWMSBT_NONE, 2 = DWMSBT_MAINWINDOW (Mica),
                // 3 = DWMSBT_TRANSIENTWINDOW (Acrylic), 4 = DWMSBT_BLURBEHIND
                uint backdropType = effects.State switch
                {
                    true => effects.Effect switch
                    {
                        WindowEffect.Mica => 2,
                        WindowEffect.Acrylic => 3,
                        WindowEffect.BlurBehind => 4,
                        WindowEffect.Transparent => 1, // 透明，无特效
                        _ => 1,
                    },
                    false => 1, // DWMSBT_NONE
                };

                var value = backdropType;
                PInvoke.DwmSetWindowAttribute(
                    _hwnd,
                    (DWMWINDOWATTRIBUTE)DwmwaSystemBackdropType,
                    &value,
                    (uint)sizeof(uint));
            }
        }
        catch
        {
            // DWM 调用失败时静默处理（可能非 Windows 11）
        }
    }

    /// <inheritdoc />
    public void SetBadgeCount(int count)
    {
        if (count <= 0)
        {
            SetOverlayIcon(null, null);
            return;
        }

        var iconBytes = GenerateBadgeIcon(count.ToString(), System.Drawing.Color.Red);
        SetOverlayIcon(iconBytes, count.ToString());
    }

    /// <inheritdoc />
    public void SetBadgeLabel(string? label)
    {
        if (string.IsNullOrEmpty(label))
        {
            SetOverlayIcon(null, null);
            return;
        }

        var iconBytes = GenerateBadgeIcon(label, System.Drawing.Color.Blue);
        SetOverlayIcon(iconBytes, label);
    }

    /// <inheritdoc />
    public void SetVisibleOnAllWorkspaces(bool visible)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            // Windows 上近似实现：通过 HWND_TOPMOST 让窗口始终在所有工作区之上
            var hwndInsertAfter = visible ? new HWND(new IntPtr(-1)) : new HWND(IntPtr.Zero); // HWND_TOPMOST = -1, HWND_NOTOPMOST = 0
            var flags = SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE;
            PInvoke.SetWindowPos(_hwnd, hwndInsertAfter, 0, 0, 0, 0, flags);
        }
        catch
        {
            // 静默处理
        }
    }

    /// <inheritdoc />
    public void SetBorderColor(string? color)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            unsafe
            {
                // DWMWA_BORDER_COLOR 接受 COLORREF (0xRRGGBB) 或 DWMWA_COLOR_DEFAULT = 0xFFFFFFFF
                uint colorRef;
                if (string.IsNullOrEmpty(color))
                {
                    colorRef = 0xFFFFFFFF; // 恢复默认
                }
                else
                {
                    colorRef = ParseColorToColorRef(color);
                }

                PInvoke.DwmSetWindowAttribute(
                    _hwnd,
                    (DWMWINDOWATTRIBUTE)DwmwaBorderColor,
                    &colorRef,
                    (uint)sizeof(uint));
            }
        }
        catch
        {
            // DWM 调用失败时静默处理
        }
    }

    /// <inheritdoc />
    public void SetFileDropEnabled(bool enabled)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            PInvoke.DragAcceptFiles(_hwnd, enabled);
        }
        catch
        {
            // 静默处理
        }
    }

    /// <summary>
    /// 解析十六进制颜色字符串为 Win32 COLORREF 值。
    /// </summary>
    /// <param name="color">颜色字符串（如 #FF0000 或 FF0000）。</param>
    /// <returns>COLORREF 值（0xRRGGBB）。</returns>
    private static uint ParseColorToColorRef(string color)
    {
        var hex = color.TrimStart('#');
        if (hex.Length == 6 && uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
        {
            return rgb;
        }

        return 0xFFFFFFFF; // 默认
    }

    /// <summary>
    /// 生成带有文本的 ICO 字节数组，用于任务栏徽章。
    /// 使用 System.Drawing 在内存中绘制文本，然后转换为 ICO 格式。
    /// </summary>
    /// <param name="text">徽章文本。</param>
    /// <param name="backgroundColor">背景颜色。</param>
    /// <returns>ICO 格式字节数组。</returns>
    private static byte[] GenerateBadgeIcon(string text, System.Drawing.Color backgroundColor)
    {
        const int size = 32;

        using var bitmap = new System.Drawing.Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bitmap))
        {
            g.Clear(backgroundColor);

            // 绘制文本
            using var font = new System.Drawing.Font("Segoe UI", text.Length <= 2 ? 16f : 12f, System.Drawing.FontStyle.Bold);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);

            var sf = new System.Drawing.StringFormat
            {
                Alignment = System.Drawing.StringAlignment.Center,
                LineAlignment = System.Drawing.StringAlignment.Center,
            };

            var rect = new System.Drawing.Rectangle(0, 0, size, size);
            g.DrawString(text, font, brush, rect, sf);
        }

        // 将 Bitmap 转换为 HICON
        var hIcon = bitmap.GetHicon();
        try
        {
            // 获取 ICO 字节
            using var icon = System.Drawing.Icon.FromHandle(hIcon);
            using var ms = new MemoryStream();
            icon.Save(ms);
            return ms.ToArray();
        }
        finally
        {
            PInvoke.DestroyIcon((HICON)hIcon);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Close();
    }

    /// <summary>
    /// Win32 POINT 结构，对应 native POINT（两个 LONG 坐标）。
    /// CsWin32 拒绝生成 POINT（PInvoke003：建议使用 System.Drawing.Point），
    /// 但此处需要可直接用于 unsafe 指针运算的 blittable 结构，
    /// 因此手动定义与 Win32 内存布局一致的 POINT。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        /// <summary>x 坐标。</summary>
        public int x;

        /// <summary>y 坐标。</summary>
        public int y;
    }

    /// <summary>
    /// MINMAXINFO 结构，用于 WM_GETMINMAXINFO 消息处理。
    /// CsWin32 未生成此结构，此处手动定义。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        /// <summary>保留点。</summary>
        public POINT ptReserved;

        /// <summary>最大尺寸。</summary>
        public POINT ptMaxSize;

        /// <summary>最大位置。</summary>
        public POINT ptMaxPosition;

        /// <summary>最小跟踪尺寸。</summary>
        public POINT ptMinTrackSize;

        /// <summary>最大跟踪尺寸。</summary>
        public POINT ptMaxTrackSize;
    }
}
