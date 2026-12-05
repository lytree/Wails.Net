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
/// LinuxWebviewWindow 的 WebView 导航与 IPC 分部实现：
/// wails 自定义 URI scheme 注册与请求处理、脚本执行、缩放、DevTools 与 CSS 注入。
/// 对应 Wails v3 Go 版本 webview_window_linux.go 中的导航与 IPC 相关逻辑。
/// </summary>
public sealed partial class LinuxWebviewWindow
{
    /// <summary>
    /// 注册 wails 自定义 URI scheme 到 WebKit WebContext。
    /// 通过 <see cref="WebContext.RegisterUriScheme"/> 注册后，所有
    /// <c>wails://localhost/...</c> 请求将由 <see cref="OnWailsSchemeRequest"/> 处理。
    /// 仿照 Wails v3 / Tauri v2 的静态资源处理方式，避免使用 file:// 协议。
    /// 全局只注册一次（所有窗口共享同一 WebContext）。
    /// </summary>
    private void EnsureWailsSchemeRegistered()
    {
        if (_wailsSchemeRegistered || _webView is null)
        {
            return;
        }

        _wailsSchemeRegistered = true;
        var context = _webView.GetContext();
        context.RegisterUriScheme("wails", OnWailsSchemeRequest);
    }

    /// <summary>
    /// 处理 wails:// URI scheme 请求。
    /// 支持两类请求：
    /// 1. <b>POST /wails/*</b>：IPC 消息端点，转发到 <see cref="WailsApplication.HandleMessageFromFrontend"/>。
    ///    运行时 API（call/window/dialog 等）通过 _wailsInvoke 发送到 /wails/&lt;type&gt; 端点，
    ///    对应 Win32 平台的 WebView2 WebResourceRequested 拦截。
    /// 2. <b>GET /&lt;path&gt;</b>：静态资源请求，由 <see cref="WailsApplication.AssetServer"/> 提供。
    ///    支持 SPA 路由回退：当资源不存在且路径无扩展名时，回退到 index.html。
    /// 使用 <see cref="URISchemeResponse"/> 设置状态码与 Content-Type，
    /// 避免直接构造 <see cref="GLib.Error"/>（GirCore 0.8.0 未公开便利构造器）。
    /// <para>
    /// Streams 长轮询：<c>/wails/stream/poll</c> 会挂起等待，若用同步包装会阻塞 GTK 主线程约 20s。
    /// 因此不再使用 <c>RunOnThreadPool</c> 同步包装，而是 <c>await</c> 管线任务（内部使用
    /// <c>ConfigureAwait(false)</c> 不捕获上下文），完成后在 GTK 主线程延续里写响应。
    /// 非流式请求（IPC / 静态资源）通常已同步完成，行为与改造前一致。
    /// </para>
    /// <para>
    /// 注意：此处将 <paramref name="request"/> 捕获进异步延续以保持托管包装存活；WebKitGTK 在
    /// 请求被 finish 或取消前持有原生请求引用，故可安全延迟完成。
    /// </para>
    /// </summary>
    /// <param name="request">URI scheme 请求对象。</param>
    private async void OnWailsSchemeRequest(URISchemeRequest request)
    {
        try
        {
            // R2-4：统一委托给 WebviewRequestPipeline。
            // Streams 控制数据通过 HTTP header（x-wails-stream-*）传递，需一并透传；
            // 二进制帧负载经 RequestBodyBytes 传递（batch / chunk 重组体无法用字符串承载）。
            // P1-9（未实现）：WebKitGTK 的 URISchemeRequest（libsoup）不暴露请求取消/中止钩子——
            // 仅提供 FinishWithResponse / FinishWithError，无对应 macOS 的 stopURLSchemeTask 回调，
            // 也无 Windows WebView2 的 CDP Fetch/Network 中止（见 request_cancellation_windows.go）。
            // 因此此处保持原行为，未接独立 CancellationTokenSource；如后续 GirCore 暴露取消信号可在此接入。
            var pipeline = GetOrCreatePipeline();
            var bodyBytes = ReadRequestBodyBytes(request);
            var method = request.GetHttpMethod();
            var path = request.GetPath();
            var headers = ReadRequestHeaders(request);

            // §11.2 第 3 项（GHSA-2p5f-2gx8-mh8m 缓解）：IPC 来源校验。
            // WebKitGTK 不暴露发起帧信息，改为校验 Origin / Sec-Fetch-Site 是否与窗口当前页面同源；
            // 可疑的跨源 / 不透明源 IPC 请求直接返回 403（纵深防御见 LinuxFrameGuard 脚本守卫）。
            if (!LinuxIpcOriginGuard.IsIpcRequestAllowed(method, path, headers, GetCurrentWindowUrl()))
            {
                WailsApplication.Get()?.Logger?.LogWarning(
                    "已拒绝跨源 IPC 请求：window={WindowName} method={Method} path={Path}",
                    _options.Name,
                    method,
                    path);
                FinishWithStatus(request, 403, "Forbidden");
                return;
            }

            headers.TryGetValue("Origin", out var requestOrigin);

            var webviewRequest = new WebviewRequest
            {
                Method = method,
                Path = path,
                // P2-12：WebKitGTK 的 URISchemeRequest 不暴露查询串 API，无法透传 HMR 查询（保持 null）。
                Query = null,
                RequestBody = bodyBytes.Length == 0 ? "{}" : System.Text.Encoding.UTF8.GetString(bodyBytes),
                RequestBodyBytes = bodyBytes,
                WindowId = _id,
                WindowName = _options.Name,
                Origin = requestOrigin,
                Headers = headers
            };
            var response = await pipeline.HandleAsync(webviewRequest, CancellationToken.None).ConfigureAwait(true);
            FinishWithResponse(request, response);
        }
        catch (Exception ex)
        {
            try
            {
                FinishWithStatus(request, 500, ex.Message);
            }
            catch
            {
                // 请求可能已被取消/销毁，忽略。
            }
        }
    }

    /// <summary>
    /// 读取 WebKit URI scheme 请求头（<c>Soup.MessageHeaders</c>）为大小写不敏感字典。
    /// 供 Streams 双向字节流通过 HTTP header（<c>x-wails-stream-*</c>）传递控制数据。
    /// GirCore 0.8.0 的 <c>Soup.MessageHeaders.Foreach</c> 以 (name, value) 回调枚举全部请求头。
    /// </summary>
    /// <param name="request">URI scheme 请求对象。</param>
    /// <returns>大小写不敏感的请求头字典。</returns>
    private static IReadOnlyDictionary<string, string> ReadRequestHeaders(URISchemeRequest request)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var soupHeaders = request.GetHttpHeaders();
        if (soupHeaders is null)
        {
            return headers;
        }

        soupHeaders.Foreach((name, value) =>
        {
            if (!string.IsNullOrEmpty(name))
            {
                headers[name] = value ?? string.Empty;
            }
        });
        return headers;
    }

    /// <summary>
    /// 使用 <see cref="URISchemeResponse"/> 构造并完成请求响应。
    /// 通过 <c>MemoryInputStream</c> 包装字节数组，并设置状态码与 Content-Type。
    /// </summary>
    /// <param name="request">URI scheme 请求对象。</param>
    /// <param name="content">响应体字节。</param>
    /// <param name="contentType">MIME 类型。</param>
    /// <param name="statusCode">HTTP 状态码。</param>
    /// <param name="reasonPhrase">状态描述。</param>
    private static void FinishResponse(URISchemeRequest request, byte[] content, string contentType, uint statusCode, string reasonPhrase)
    {
        var bytes = GLib.Bytes.New(content);
        var stream = MemoryInputStream.NewFromBytes(bytes);
        var response = URISchemeResponse.New(stream, content.Length);
        response.SetContentType(contentType);
        response.SetStatus(statusCode, reasonPhrase);
        request.FinishWithResponse(response);
    }

    /// <summary>
    /// 使用空响应体完成请求，仅设置状态码与原因短语。
    /// 用于 404/500 等错误响应，避免构造 <see cref="GLib.Error"/>。
    /// </summary>
    /// <param name="request">URI scheme 请求对象。</param>
    /// <param name="statusCode">HTTP 状态码。</param>
    /// <param name="reasonPhrase">状态描述。</param>
    private static void FinishWithStatus(URISchemeRequest request, uint statusCode, string reasonPhrase)
    {
        var empty = System.Array.Empty<byte>();
        var bytes = GLib.Bytes.New(empty);
        var stream = MemoryInputStream.NewFromBytes(bytes);
        var response = URISchemeResponse.New(stream, 0);
        response.SetContentType("text/plain");
        response.SetStatus(statusCode, reasonPhrase);
        request.FinishWithResponse(response);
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
        var assetServer = app?.AssetServer;
        _pipeline = new WebviewRequestPipeline(
            ipcHandler: async (body, windowId, _, _) =>
            {
                if (app is null) return null;
                var msg = await app.HandleMessageFromFrontend(body, windowId).ConfigureAwait(false);
                return (object?)msg;
            },
            assetHandler: async (path, windowName, _) =>
            {
                if (assetServer is null) return null;
                var bytes = await assetServer.ServeAsync(path, windowName).ConfigureAwait(false);
                return (byte[]?)bytes;
            },
            mimeTypeResolver: path => assetServer?.GetMimeType(path) ?? "application/octet-stream");
        return _pipeline;
    }

    /// <summary>
    /// R2-4：读取 Linux URI scheme 请求体（POST）为原始字节。
    /// 保留原 HandleIpcRequest 中的 GInputStream → GLib.Bytes → Marshal.Copy 流程；
    /// 返回原始字节以便 Streams 二进制帧负载完整承载。
    /// </summary>
    private static byte[] ReadRequestBodyBytes(URISchemeRequest request)
    {
        var bodyStream = request.GetHttpBody();
        if (bodyStream is null)
        {
            return [];
        }
        var gBytes = bodyStream.ReadBytes(4 * 1024 * 1024, null);
        if (gBytes is null)
        {
            return [];
        }
        var dataPtr = GBytesGetData(gBytes.Handle.DangerousGetHandle(), out var size);
        if (dataPtr == IntPtr.Zero || size <= 0)
        {
            return [];
        }
        var data = new byte[(int)size];
        Marshal.Copy(dataPtr, data, 0, (int)size);
        return data;
    }

    /// <summary>
    /// R2-4：将 <see cref="WebviewResponse"/> 写入 <see cref="URISchemeRequest"/>。
    /// </summary>
    private void FinishWithResponse(URISchemeRequest request, WebviewResponse response)
    {
        FinishResponse(request, response.Body, response.ContentType, (uint)response.StatusCode, response.StatusText);
    }

    /// <inheritdoc />
    public void OpenDevTools()
    {
        var inspector = _webView?.GetInspector();
        inspector?.Show();
    }

    /// <inheritdoc />
    public void CloseDevTools()
    {
        var inspector = _webView?.GetInspector();
        inspector?.Close();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 Wails v3 Go 版本 <c>linux_cgo.go</c> 的 <c>SetZoom</c>：非法值（<c>&lt;= 0</c>、
    /// <c>NaN</c>、<c>±Inf</c>）直接丢弃，无边框窗口的缩放值钳制到不低于 1.0。
    /// </remarks>
    public void SetZoom(float zoom)
    {
        if (_webView is null || !ZoomValidator.TryNormalize(zoom, _options.Frameless, out var factor))
        {
            return;
        }

        _webView.SetZoomLevel(factor);
    }

    /// <inheritdoc />
    /// <remarks>
    /// WebKitGTK 的 <c>set_zoom_level</c> 语义即缩放比例，因此与 <see cref="SetZoom(float)"/> 同义；
    /// 这里只做值域守卫，不套用无边框窗口的钳制规则。
    /// </remarks>
    public void SetZoomLevel(float level)
    {
        if (_webView is not null && float.IsFinite(level) && level > 0)
        {
            _webView.SetZoomLevel(level);
        }
    }

    /// <inheritdoc />
    public float GetZoom()
    {
        return _webView is not null ? (float)_webView.GetZoomLevel() : 1.0f;
    }

    /// <inheritdoc />
    public float GetZoomLevel()
    {
        return _webView is not null ? (float)_webView.GetZoomLevel() : 1.0f;
    }

    /// <inheritdoc />
    public void ExecJS(string js)
    {
        if (_webView is not null)
        {
            _ = _webView.EvaluateJavascriptAsync(js);
        }
    }

    /// <inheritdoc />
    public System.Threading.Tasks.Task<byte[]?> CapturePreviewAsync()
    {
        // WebKitGTK 无直接的 CapturePreview API，返回 null 表示不支持。
        // 可通过 GTK 截图功能间接实现。
        return System.Threading.Tasks.Task.FromResult<byte[]?>(null);
    }

    /// <inheritdoc />
    public void GoBack()
    {
        _webView?.GoBack();
    }

    /// <inheritdoc />
    public void GoForward()
    {
        _webView?.GoForward();
    }

    /// <inheritdoc />
    public void Reload()
    {
        _webView?.Reload();
    }

    /// <inheritdoc />
    public void SetURL(string url)
    {
        LoadURL(url);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 Wails v3.1.0 <c>linux_purego.go</c> 的 <c>setHTML</c>：以 <c>wails://</c> 作为基线 URL，
    /// 而不是 <c>about:blank</c>。否则文档来源变成不透明源，<see cref="LinuxIpcOriginGuard"/>
    /// 会按安全策略拒绝该页面的 <c>/wails/*</c> 请求，导致 SetHTML 窗口无法调用绑定。
    /// </remarks>
    public void SetHTML(string html)
    {
        LoadHtmlWithWailsBase(html);
    }

    /// <summary>
    /// 以 <see cref="WailsBaseUrl"/> 为基线加载 HTML 文档，并同步记录当前 URL。
    /// 加载前确保 <c>wails</c> URI scheme 已注册，使页面内的 IPC 请求有处理器可用。
    /// </summary>
    /// <param name="html">HTML 内容。</param>
    private void LoadHtmlWithWailsBase(string html)
    {
        if (_webView is null)
        {
            return;
        }

        EnsureWailsSchemeRegistered();
        _webView.LoadHtml(html, WailsBaseUrl);
        _currentUrl = WailsBaseUrl;
    }

    /// <inheritdoc />
    public void Print()
    {
        _webView?.ExecuteEditingCommand("print");
    }

    /// <inheritdoc />
    public void SetDebuggingEnabled(bool enabled)
    {
        var settings = _webView?.GetSettings();
        if (settings is not null)
        {
            settings.SetEnableDeveloperExtras(enabled);
        }
    }

    /// <inheritdoc />
    public string GetURL()
    {
        var uri = _webView?.GetUri();
        return uri ?? _currentUrl;
    }

    /// <summary>
    /// 获取窗口当前页面的 URL，供 IPC 来源（Origin）同源校验使用。
    /// 优先读取 WebKit 当前 URI；WebView 尚未就绪或读取失败时回退到最近一次导航记录的 URL。
    /// </summary>
    /// <returns>窗口当前页面 URL；不可用时返回空字符串。</returns>
    private string GetCurrentWindowUrl()
    {
        try
        {
            var uri = _webView?.GetUri();
            return string.IsNullOrEmpty(uri) ? _currentUrl : uri;
        }
        catch
        {
            // WebView 已销毁 / 原生调用失败时回退到记录值。
            return _currentUrl;
        }
    }

    /// <inheritdoc />
    public void LoadURL(string url)
    {
        _webView?.LoadUri(url);
        _currentUrl = url;
    }

    /// <inheritdoc />
    public void LoadHTML(string html)
    {
        SetHTML(html);
    }

    /// <inheritdoc />
    public void InjectCSS(string css)
    {
        // 通过 JavaScript 将 CSS 注入到当前页面，对应 Go 版的 InjectCSS。
        if (_webView is not null && !string.IsNullOrEmpty(css))
        {
            var escapedCss = css.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\n", "\\n").Replace("\r", "\\r");
            var js = $"(function(){{var s=document.createElement('style');s.type='text/css';s.appendChild(document.createTextNode('{escapedCss}'));document.head.appendChild(s);}})();";
            _ = _webView.EvaluateJavascriptAsync(js);
        }
    }

    /// <inheritdoc />
    public void RegisterCustomScheme(string scheme)
    {
        // Linux WebKitGTK 自定义协议需通过 WebContext 的 security 注册。
        // 简化实现：不拦截自定义 scheme，由 WebKit 使用默认网络栈处理。
        // 完整实现需使用 webkit_web_context_register_uri_scheme() C API。
    }
}
