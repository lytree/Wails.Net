using Android.Webkit;
using Wails.Net.Application.Platform;
using Wails.Net.Events;
using WailsApplication = Wails.Net.Application.Application;
using Wails.Net.Application.Webview;

namespace Wails.Net.Application.Android;

/// <summary>
/// Android WebView 资源拦截器，继承 <see cref="WebViewClient"/>。
/// 对应 ADR-0002 §4：通过重写 <c>ShouldInterceptRequest</c> 拦截 WebView 资源请求，
/// 将 <c>http://wails.localhost/</c> scheme 下的请求转发到 <see cref="Wails.Net.AssetServer.AssetServer"/>。
/// </summary>
/// <remarks>
/// 拦截规则：
/// <list type="bullet">
///   <item>仅当请求 URL 的 host 为 <c>wails.localhost</c> 时拦截，其他 host（外部 CDN、file://）放行由 WebView 默认处理。</item>
///   <item>路径以 <c>/api/</c> 开头的请求不触发 SPA 回退（IPC 请求应直接返回 404 由前端处理）。</item>
///   <item>未配置 AssetServer 时返回 null，使用 WebView 默认加载行为。</item>
/// </list>
/// </remarks>
public sealed class WailsWebViewClient : WebViewClient
{
    /// <summary>
    /// 自定义 scheme 的 host 名，对应 <c>http://wails.localhost/</c>。
    /// </summary>
    private const string WailsHost = "wails.localhost";

    /// <summary>
    /// 静态资源服务器引用，可能为 null（未配置 AssetServer 时）。
    /// </summary>
    private readonly Wails.Net.AssetServer.AssetServer? _assetServer;

    /// <summary>
    /// 关联的窗口名称，用于 per-window CSP 注入（P0-4，对应 Tauri v2 per-window CSP）。
    /// 可为 null（未指定窗口名时，不注入窗口级 CSP，仅回退到全局）。
    /// </summary>
    private readonly string? _windowName;

    /// <summary>
    /// 所属窗口 ID，用于页面加载完成后派发 <see cref="WindowEventType.WindowRuntimeReady"/>。
    /// 对应 Wails v3 Go 版本 WebView 导航完成后的 emit(WindowRuntimeReady) 行为（P0-2 审计项）。
    /// </summary>
    private readonly uint _windowId;

    /// <summary>
    /// 运行时引导协调器（RH-IPC-02）：统一 ready 派发的去重与前置条件。
    /// Android 不单独注入 runtime（<c>wails.runtime.js</c> 由资源拦截随文档供给），
    /// 故以 <c>runtimeInjectionRequired: false</c> 构造，只等导航完成即派发，
    /// 与改造前 <c>OnPageFinished</c> 的时机一致。窗口 ID 为 0 时不派发（纯资源拦截场景）。
    /// </summary>
    private readonly WindowRuntimeBootstrap? _runtimeBootstrap;

    /// <summary>
    /// R2-4：当前窗口的 <see cref="WebviewRequestPipeline"/>，懒加载并缓存。
    /// </summary>
    private WebviewRequestPipeline? _pipeline;

    /// <summary>
    /// 构造 WailsWebViewClient 实例。
    /// </summary>
    /// <param name="assetServer">静态资源服务器引用，可为 null。</param>
    /// <param name="windowName">关联的窗口名称，用于 per-window CSP 注入；可为 null。</param>
    /// <param name="windowId">所属窗口 ID，页面加载完成后用于派发 WindowRuntimeReady。</param>
    public WailsWebViewClient(Wails.Net.AssetServer.AssetServer? assetServer, string? windowName = null, uint windowId = 0)
    {
        _assetServer = assetServer;
        _windowName = windowName;
        _windowId = windowId;

        // RH-IPC-02：ready 事件的「只派发一次」由协调器统一保证。
        _runtimeBootstrap = windowId == 0
            ? null
            : new WindowRuntimeBootstrap(
                windowId,
                static wid => WailsApplication.Get()?.DispatchWindowEvent(wid, (uint)WindowEventType.WindowRuntimeReady),
                runtimeInjectionRequired: false);
    }

    /// <summary>
    /// 主框架导航前应用 AllowedUrls；子资源请求仍由 <see cref="ShouldInterceptRequest"/> 处理，
    /// 因此不会把白名单误用为图片、脚本或 fetch 的来源限制。
    /// </summary>
    /// <param name="view">发起导航的 WebView。</param>
    /// <param name="request">导航请求。</param>
    /// <returns>取消主框架导航返回 true；否则返回 false。</returns>
    public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
    {
        if (request?.IsForMainFrame == true)
        {
            var policy = WailsApplication.Get()?.NavigationPolicy;
            if (policy is { HasWhitelist: true } && !policy.IsAllowed(request.Url?.ToString()))
            {
                return true;
            }
        }

        return base.ShouldOverrideUrlLoading(view, request);
    }

    /// <summary>
    /// 主框架导航前应用 AllowedUrls（兼容仅提供 URL 字符串的 Android 版本回调）。
    /// </summary>
    /// <param name="view">发起导航的 WebView。</param>
    /// <param name="url">目标 URL。</param>
    /// <returns>取消导航返回 true；否则返回 false。</returns>
    public override bool ShouldOverrideUrlLoading(WebView? view, string? url)
    {
        var policy = WailsApplication.Get()?.NavigationPolicy;
        if (policy is { HasWhitelist: true } && !policy.IsAllowed(url))
        {
            return true;
        }

        return base.ShouldOverrideUrlLoading(view, url);
    }

    /// <summary>
    /// 拦截 WebView 资源请求。
    /// 仅当配置了 AssetServer 且请求指向 <c>wails.localhost</c> 时拦截，其他请求放行。
    /// </summary>
    /// <param name="view">发起请求的 WebView 实例。</param>
    /// <param name="request">Web 资源请求信息。</param>
    /// <returns>自定义的 <see cref="WebResourceResponse"/>，或 null 使用默认加载。</returns>
    public override WebResourceResponse? ShouldInterceptRequest(WebView? view, IWebResourceRequest? request)
    {
        if (_assetServer is null || request is null)
        {
            return null;
        }

        var url = request.Url;
        if (url is null)
        {
            return null;
        }

        // 仅拦截 wails.localhost host，放行外部资源（CDN、字体、图片等）
        if (!IsWailsLocalhost(url))
        {
            return null;
        }

        // 提取路径部分（去除 scheme 与 host）
        var path = url.Path;
        if (string.IsNullOrEmpty(path))
        {
            path = "/";
        }

        // 规范化路径：去除前导斜杠
        var assetPath = path.TrimStart('/');
        if (string.IsNullOrEmpty(assetPath))
        {
            assetPath = "index.html";
        }

        // R2-4：统一委托给 WebviewRequestPipeline。
        // Android 主线程存在同步上下文，同步包装使用 WebviewPipelineSync.RunOnThreadPool
        // 通过 Task.Run 强制不捕获调用方上下文，避免死锁。
        //
        // 注意：Android 不支持桌面版 Streams 长轮询。ShouldInterceptRequest 的契约要求在同一回调内
        // 同步返回 WebResourceResponse，无法像 Windows/Linux/macOS 那样延迟完成，
        // 因此这里保持同步实现。Android 端的 Streams 依赖事件通道（或后续方案）传输，
        // 目标前端不应向 /wails/stream/poll 发起长轮询请求，否则会阻塞当前拦截线程。
        var pipeline = GetOrCreatePipeline();
        var webviewRequest = new WebviewRequest
        {
            Method = request.Method ?? "GET",
            Path = path,
            // P2-12：携带查询串（Android.Uri.Query 不含前导 '?'，由代理补齐），供 dev 代理透传 HMR 查询。
            Query = url.Query,
            RequestBody = null,
            WindowId = _windowId,
            WindowName = _windowName,
            Origin = request.RequestHeaders != null && request.RequestHeaders.TryGetValue("Referer", out var referer) ? referer : null,
            Headers = ReadRequestHeaders(request)
        };
        var response = pipeline.HandleAsync(webviewRequest).RunOnThreadPool();

        // 特殊处理：管线返回 404 且请求为 /api/ 路径时，交回 WebView 默认处理。
        if (response.StatusCode == 404 && assetPath.StartsWith("api/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return CreateWebResourceResponse(response);
    }

    /// <summary>
    /// R2-4：创建或获取当前窗口的 <see cref="WebviewRequestPipeline"/>，懒加载并缓存。
    /// </summary>
    private WebviewRequestPipeline GetOrCreatePipeline()
    {
        if (_pipeline is not null)
        {
            return _pipeline;
        }
        var app = WailsApplication.Get();
        _pipeline = new WebviewRequestPipeline(
            ipcHandler: async (body, windowId, _, _) =>
            {
                if (app is null) return null;
                var msg = await app.HandleMessageFromFrontend(body, windowId).ConfigureAwait(false);
                return (object?)msg;
            },
            assetHandler: async (path, windowName, _) =>
            {
                if (_assetServer is null) return null;
                var bytes = await _assetServer.ServeAsync(path, windowName).ConfigureAwait(false);
                return (byte[]?)bytes;
            },
            mimeTypeResolver: path => _assetServer?.GetMimeType(path) ?? "application/octet-stream");
        return _pipeline;
    }

    /// <summary>
    /// 读取 Android WebView 请求头（Java <c>Map&lt;String,String&gt;</c>，绑定为
    /// <see cref="IDictionary{TKey,TValue}"/>）为大小写不敏感字典。
    /// 供 Streams 双向字节流通过 HTTP header（<c>x-wails-stream-*</c>）传递控制数据。
    /// </summary>
    /// <param name="request">Web 资源请求。</param>
    /// <returns>大小写不敏感的请求头字典。</returns>
    private static IReadOnlyDictionary<string, string> ReadRequestHeaders(IWebResourceRequest request)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var source = request.RequestHeaders;
        if (source is null)
        {
            return headers;
        }

        foreach (var pair in source)
        {
            headers[pair.Key] = pair.Value ?? string.Empty;
        }
        return headers;
    }

    /// <summary>
    /// R2-4：将 <see cref="WebviewResponse"/> 转换为 Android <see cref="WebResourceResponse"/>。
    /// </summary>
    private static WebResourceResponse CreateWebResourceResponse(WebviewResponse response)
    {
        var stream = response.Body is { Length: > 0 } ? new MemoryStream(response.Body) : Stream.Null;
        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = response.ContentType
        };
        return new WebResourceResponse(
            response.ContentType,
            "utf-8",
            response.StatusCode,
            response.StatusText,
            headers,
            stream);
    }

    /// <summary>
    /// 页面加载完成后触发 <see cref="WindowEventType.WindowRuntimeReady"/> 窗口事件（P0-2 审计项）。
    /// <para>
    /// 对应 Wails v3 Go 版本 WebView 导航完成后的 emit(WindowRuntimeReady) 调用：
    /// Windows 平台在 <c>CoreWebView2.NavigationCompleted</c> 中派发，
    /// Linux 平台在 runtime 注入完成后派发，Android 在此处通过 <c>OnPageFinished</c> 派发，
    /// 使 <see cref="WailsApplication"/> 的事件总线与生命周期等待（如
    /// <c>WaitUntilPlatformStartedAsync</c>）在三平台行为一致。
    /// </para>
    /// </summary>
    /// <param name="view">加载完成的 WebView。</param>
    /// <param name="url">完成加载的页面 URL。</param>
    public override void OnPageFinished(WebView? view, string? url)
    {
        base.OnPageFinished(view, url);

        // RH-IPC-02：上报「导航完成」由协调器裁决派发与去重；
        // 窗口 ID 为 0（纯资源拦截场景）时协调器为 null，不派发窗口事件。
        _runtimeBootstrap?.MarkNavigationCompleted();
    }

    /// <summary>
    /// 判断请求 URL 是否指向 <c>wails.localhost</c>。
    /// 同时兼容 <c>http://wails.localhost/</c> 与 <c>https://wails.localhost/</c>。
    /// </summary>
    /// <param name="url">请求 URL。</param>
    /// <returns>匹配返回 true；否则返回 false。</returns>
    private static bool IsWailsLocalhost(global::Android.Net.Uri url)
    {
        var host = url.Host;
        return string.Equals(host, WailsHost, StringComparison.OrdinalIgnoreCase);
    }

}
