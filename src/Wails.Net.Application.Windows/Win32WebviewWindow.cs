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
public sealed partial class Win32WebviewWindow : IWebviewWindowImpl, IDisposable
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
    private volatile bool _closed;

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
    private WindowRuntimeBootstrap _runtimeBootstrap;

    /// <inheritdoc />
    public WindowRuntimeStatus? RuntimeStatus => Volatile.Read(ref _runtimeBootstrap).Status;

    private WindowRuntimeBootstrap CreateRuntimeBootstrap() => new(
        _id,
        static wid => Application.Get()?.DispatchWindowEvent(wid, (uint)WindowEventType.WindowRuntimeReady),
        static () => Application.Get()?.GenerateRuntimeJs(false));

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
        _runtimeBootstrap = CreateRuntimeBootstrap();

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
                if (shouldQuit && ShouldExitAfterLastWindow())
                {
                    // 关闭回调可创建替代窗口，退出前必须重新检查。
                    lock (_instancesLock)
                    {
                        if (_instancesByHwnd.Count == 0) PInvoke.PostQuitMessage(0);
                    }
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

        PInvoke.SetWindowPos(_hwnd, default, x, y, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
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
        _initTcs.TrySetCanceled();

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

    private static bool ShouldExitAfterLastWindow()
    {
        var app = Application.Get();
        if (app is null || app.LifecycleState == Hosting.ApplicationLifecycleState.Stopping) return true;
        if (app.Options.DisableQuitOnLastWindowClosed) return false;
        try { return app.ShouldQuit(); }
        catch (Exception ex)
        {
            app.Logger?.LogWarning(ex, "最后窗口退出回调失败，保留消息循环");
            return false;
        }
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
