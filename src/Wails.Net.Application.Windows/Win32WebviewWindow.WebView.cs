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

public sealed partial class Win32WebviewWindow
{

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
            if (_closed)
            {
                _initTcs.TrySetCanceled();
                return;
            }
            _environment = environment;

            var controller = await CreateControllerWithTimeoutAsync(environment, hwndPtr).ConfigureAwait(true);
            if (_closed)
            {
                controller.Close();
                _initTcs.TrySetCanceled();
                return;
            }
            await AttachControllerAsync(controller, recovering: false).ConfigureAwait(true);

            _initTcs.TrySetResult(true);
        }
        catch (Exception ex)
        {
            // 窗口在异步创建期间关闭时，WebView2 会以 E_ABORT 结束初始化。
            if (_closed && (ex is OperationCanceledException || ex.HResult == unchecked((int)0x80004004)))
            {
                _initTcs.TrySetCanceled();
                return;
            }
            // 没有调用方等待初始化时也要观察故障。等待方仍然能收到原始异常。
            if (_initTcs.TrySetException(ex)) _ = _initTcs.Task.Exception;
            if (ex is not OperationCanceledException)
            {
                _runtimeBootstrap.ReportFailure(ex.Message);
            }
            Application.Get()?.Logger?.LogError(ex, "WebView2 初始化失败，窗口 {WindowId}", _id);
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
        try
        {
            return await createTask.WaitAsync(EmbedTimeout).ConfigureAwait(true);
        }
        catch (TimeoutException) when (!createTask.IsFaulted)
        {
            _ = CloseLateControllerAsync(createTask);
            throw new TimeoutException(
                $"等待 WebView2 控制器初始化超时（{EmbedTimeout.TotalSeconds:0} 秒）：" +
                "WebView2 运行时未能完成初始化。");
        }
    }

    private static async Task CloseLateControllerAsync(Task<CoreWebView2Controller> pending)
    {
        try { (await pending.ConfigureAwait(true)).Close(); }
        catch (Exception ex)
        {
            Application.Get()?.Logger?.LogDebug(ex, "回收超时的 WebView2 控制器时请求已终止");
        }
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
    private async Task AttachControllerAsync(CoreWebView2Controller controller, bool recovering)
    {
        if (_closed)
        {
            controller.Close();
            throw new OperationCanceledException("窗口已关闭，取消 WebView2 初始化。");
        }

        _controller = controller;
        _webview = controller.CoreWebView2;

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

        // AllowedUrls 对主框架导航和新窗口请求生效；未配置白名单时保持原有行为。
        _webview.NavigationStarting += OnNavigationStarting;
        _webview.NewWindowRequested += OnNewWindowRequested;

        // P1-3-4：注入 console 拦截脚本，将前端 console 调用通过 postMessage 转发到后端。
        // WebView2 1.0.3240.44 未提供 CoreWebView2.ConsoleMessage 事件，
        // 这里通过 AddScriptToExecuteOnDocumentCreatedAsync 注入一段 JS 拦截脚本，
        // 重写 console.log/info/warn/error/debug 方法，将消息通过 WebMessage 通道回传。
        // OnWebMessageReceived 中识别 __wails_console 消息类型并转发到 _consoleMessageHandler。
        InjectConsoleHookScript();

        // 首次导航必须等 document-start 注册完成，重建期间旧控制器的回调不能修改新状态。
        var webview = _webview;
        if (Application.Get() is not null)
        {
            await _runtimeBootstrap.RegisterScriptAsync(
                webview.AddScriptToExecuteOnDocumentCreatedAsync,
                () => !_closed && ReferenceEquals(_controller, controller)).ConfigureAwait(true);
        }
        webview.NavigationCompleted += OnNavigationCompleted;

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
        if (_closed || !ReferenceEquals(sender, _webview))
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
                _runtimeBootstrap.ReportFailure(ex.Message);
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
        // 新控制器独占引导状态，旧脚本的延迟完成不能覆盖新控制器的结果。
        Volatile.Write(ref _runtimeBootstrap, CreateRuntimeBootstrap());

        var controller = await CreateControllerWithTimeoutAsync(environment, (IntPtr)_hwnd).ConfigureAwait(true);
        await AttachControllerAsync(controller, recovering: true).ConfigureAwait(true);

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
            && additionalArgs.Count == 0 && !_windowsOptions.AllowSingleSignOnUsingOSPrimaryAccount)
        {
            return CoreWebView2Environment.CreateAsync();
        }

        var environmentOptions = additionalArgs.Count > 0 || _windowsOptions.AllowSingleSignOnUsingOSPrimaryAccount
            ? new CoreWebView2EnvironmentOptions
            {
                AllowSingleSignOnUsingOSPrimaryAccount = _windowsOptions.AllowSingleSignOnUsingOSPrimaryAccount,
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
    /// 主框架导航开始前应用 <see cref="Application.NavigationPolicy"/>。
    /// </summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        var policy = Application.Get()?.NavigationPolicy;
        if (policy is { HasWhitelist: true } && !policy.IsAllowed(args.Uri))
        {
            args.Cancel = true;
        }
    }

    /// <summary>
    /// 新窗口请求复用同一导航白名单，避免通过 <c>window.open</c> 绕过主框架限制。
    /// </summary>
    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        var policy = Application.Get()?.NavigationPolicy;
        if (policy is { HasWhitelist: true } && !policy.IsAllowed(args.Uri))
        {
            args.Handled = true;
        }
    }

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
        if (_webview is null || !ReferenceEquals(sender, _webview))
        {
            return;
        }

        if (!args.IsSuccess)
        {
            _runtimeBootstrap.ReportFailure($"WebView2 导航失败：{args.WebErrorStatus}");
            Application.Get()?.Logger?.LogWarning("WebView2 导航失败，窗口 {WindowId}，状态 {Status}",
                _id, args.WebErrorStatus);
            return;
        }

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
    /// 向 WebView 前端发送消息。
    /// 对应 Wails v3 Go 版本中的 postMessage 方法。
    /// 后端通过此方法将消息推送到前端 JavaScript。
    /// </summary>
    /// <param name="message">要发送的消息字符串。</param>
    public void PostMessageToWebView(string message)
    {
        _webview?.PostWebMessageAsString(message);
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
}
