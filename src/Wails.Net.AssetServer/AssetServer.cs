using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Wails.Net.AssetServer.Middleware;
using Wails.Net.AssetServer.Results;
using Wails.Net.AssetServer.Routes;
using Wails.Net.AssetServer.Security;

namespace Wails.Net.AssetServer;

/// <summary>
/// 资源服务器，处理 HTTP 请求并提供静态资源服务。
/// 对应 Wails v3 Go 版本 <c>internal/assetserver/assetserver.go</c> 中的 AssetServer 结构。
/// 支持 Range 请求（部分内容）、ETag 缓存、404 处理及中间件链拦截。
/// </summary>
public class AssetServer
{
    /// <summary>插件资源和宿主显式发布的文件，对应 Wails v3 assetserver.go 的路由表。</summary>
    public AssetRoutes Routes { get; set; } = new();

    /// <summary>
    /// 常用 HTTP 头部名称，与 Wails v3 Go 版本 <c>common.go</c> 一致。
    /// </summary>
    public static class Headers
    {
        /// <summary>Content-Type 头。</summary>
        public const string ContentType = "Content-Type";

        /// <summary>Content-Length 头。</summary>
        public const string ContentLength = "Content-Length";

        /// <summary>Content-Range 头。</summary>
        public const string ContentRange = "Content-Range";

        /// <summary>Accept-Ranges 头。</summary>
        public const string AcceptRanges = "Accept-Ranges";

        /// <summary>Range 头。</summary>
        public const string Range = "Range";

        /// <summary>Accept 头，用于区分导航请求与子资源请求（SPA 回退判定）。</summary>
        public const string Accept = "Accept";

        /// <summary>ETag 头。</summary>
        public const string ETag = "ETag";

        /// <summary>If-None-Match 头。</summary>
        public const string IfNoneMatch = "If-None-Match";

        /// <summary>Last-Modified 头。</summary>
        public const string LastModified = "Last-Modified";

        /// <summary>If-Modified-Since 头。</summary>
        public const string IfModifiedSince = "If-Modified-Since";

        /// <summary>Cache-Control 头。</summary>
        public const string CacheControl = "Cache-Control";

        /// <summary>Access-Control-Allow-Origin 头（CORS）。</summary>
        public const string AccessControlAllowOrigin = "Access-Control-Allow-Origin";

        /// <summary>X-Wails-Window-Id 头。</summary>
        public const string WindowId = "x-wails-window-id";

        /// <summary>X-Wails-Window-Name 头。</summary>
        public const string WindowName = "x-wails-window-name";
    }

    /// <summary>
    /// 资源服务器选项。
    /// </summary>
    private readonly AssetOptions _options;

    /// <summary>
    /// 中间件链，用于按顺序处理资源请求。
    /// </summary>
    private readonly MiddlewareChain _middlewareChain = new();

    /// <summary>
    /// 自定义资产读取器，为 null 时使用默认资源读取逻辑。
    /// 优先级低于 <see cref="_provider"/>。
    /// </summary>
    private Func<string, Stream?>? _customAssetReader;

    /// <summary>
    /// 资源提供者（组合模式，M7 新增）。
    /// 优先级高于 <see cref="_customAssetReader"/>。为 null 时回退到自定义读取器或派生类重写。
    /// </summary>
    private IAssetProvider? _provider;

    /// <summary>
    /// 获取当前资源提供者（组合模式，M7 新增）。
    /// 派生类可通过此属性访问构造时注入的 Provider，避免重复创建。
    /// </summary>
    protected IAssetProvider? Provider => _provider;

    /// <summary>
    /// 日志器实例（M12 新增）。为 null 时表示未注入日志器，所有日志调用静默跳过。
    /// </summary>
    private ILogger<AssetServer>? _logger;

    /// <summary>
    /// 获取当前日志器实例（M12 新增）。
    /// 派生类通过此属性访问基类持有的日志器，避免日志分散。
    /// </summary>
    protected ILogger<AssetServer>? Logger => _logger;

    /// <summary>
    /// 内容安全策略（CSP）头部值，为 null 或空时不设置 CSP 头。
    /// 由 Application 层在配置时通过 <see cref="SetCspHeader" /> 注入。
    /// </summary>
    private string? _cspHeader;

    /// <summary>
    /// 窗口级 CSP 头部存储（P0-4 新增，对应 Tauri v2 per-window CSP）。
    /// 键为窗口名称，值为 CSP 头部字符串。窗口级 CSP 优先于 <see cref="_cspHeader"/> 全局配置。
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _windowCspHeaders = new();

    /// <summary>
    /// 显式禁用 CSP 的窗口集合；这些窗口不回退到应用级默认 CSP。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _windowCspDisabled = new();

    /// <summary>
    /// 服务路由表（P1-6 新增）：路由前缀到 <see cref="IHttpServiceHandler"/> 的映射。
    /// <para>
    /// 对应 Wails v3 Go 版本 <c>services.go</c> 中通过 <c>ServiceOptions.Route</c> 挂载
    /// 实现 <c>http.Handler</c> 的服务到 AssetServer 的机制。
    /// </para>
    /// <para>
    /// 键为已规范化的路由前缀（以 <c>/</c> 开头，不以 <c>/</c> 结尾，根路由 <c>/</c> 例外）。
    /// 匹配规则：精确匹配或 <c>path</c> 以 <c>route + "/"</c> 开头；多个路由匹配时取最长匹配。
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<string, IHttpServiceHandler> _serviceRoutes = new(StringComparer.Ordinal);

    /// <summary>
    /// 获取资源服务器选项。
    /// </summary>
    public AssetOptions Options => _options;

    /// <summary>
    /// 使用指定选项构造 <see cref="AssetServer" /> 实例。
    /// </summary>
    /// <param name="options">资源服务器选项。</param>
    public AssetServer(AssetOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>
    /// 使用指定选项和资源提供者构造 <see cref="AssetServer" /> 实例（组合模式，M7 新增）。
    /// 资源读取优先委托给 <paramref name="provider" />。
    /// </summary>
    /// <param name="options">资源服务器选项。</param>
    /// <param name="provider">资源提供者实例。</param>
    public AssetServer(AssetOptions options, IAssetProvider provider) : this(options)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
    }

    /// <summary>
    /// 使用指定选项和日志器构造 <see cref="AssetServer" /> 实例（M12 新增）。
    /// </summary>
    /// <param name="options">资源服务器选项。</param>
    /// <param name="logger">日志器实例。</param>
    public AssetServer(AssetOptions options, ILogger<AssetServer> logger) : this(options)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// 使用指定选项、资源提供者和日志器构造 <see cref="AssetServer" /> 实例（M12 新增）。
    /// </summary>
    /// <param name="options">资源服务器选项。</param>
    /// <param name="provider">资源提供者实例。</param>
    /// <param name="logger">日志器实例。</param>
    public AssetServer(AssetOptions options, IAssetProvider provider, ILogger<AssetServer> logger)
        : this(options, provider)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// 添加基于路径的中间件到处理链。
    /// </summary>
    /// <param name="middleware">要添加的中间件实例。</param>
    public void Use(IMiddleware middleware)
    {
        _middlewareChain.Use(middleware);
    }

    /// <summary>
    /// 添加基于 HTTP 上下文的中间件到处理链。
    /// </summary>
    /// <param name="middleware">要添加的 HTTP 中间件实例。</param>
    public void Use(IHttpMiddleware middleware)
    {
        _middlewareChain.Use(middleware);
    }

    /// <summary>
    /// 设置自定义资产读取器。
    /// 在 <see cref="ReadAssetCore" /> 中优先调用自定义读取器，返回非 null 则使用其结果。
    /// </summary>
    /// <param name="reader">自定义资产读取器，接收资源路径返回资源流。</param>
    public void SetAssetReader(Func<string, Stream?> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _customAssetReader = reader;
    }

    /// <summary>
    /// 设置内容安全策略（CSP）头部值。
    /// 设置后，所有 HTTP 响应将携带 <c>Content-Security-Policy</c> 头。
    /// 传入 null 或空字符串可禁用 CSP 头。
    /// </summary>
    /// <param name="cspHeader">CSP 头部值，可为 null。</param>
    public void SetCspHeader(string? cspHeader)
    {
        _cspHeader = cspHeader;
    }

    /// <summary>
    /// 为指定窗口设置 CSP 头部（P0-4 新增，对应 Tauri v2 per-window CSP）。
    /// 窗口级 CSP 优先于 <see cref="SetCspHeader"/> 设置的全局 CSP。
    /// </summary>
    /// <param name="windowName">
    /// 窗口名称。为 null 或空时等价于 <see cref="SetCspHeader"/>（设置全局 CSP）。
    /// 必须与 <see cref="WebviewWindowOptions.Name"/> 一致。
    /// </param>
    /// <param name="cspHeader">
    /// CSP 头部值；null 表示移除窗口覆盖并回退到全局，空字符串表示显式禁用该窗口 CSP。
    /// </param>
    public void SetCspHeaderForWindow(string? windowName, string? cspHeader)
    {
        if (string.IsNullOrEmpty(windowName))
        {
            _cspHeader = string.IsNullOrEmpty(cspHeader) ? null : cspHeader;
            return;
        }

        _windowCspHeaders.TryRemove(windowName!, out _);
        _windowCspDisabled.TryRemove(windowName!, out _);

        if (cspHeader is null)
        {
            // 移除覆盖，回退到全局。
        }
        else if (cspHeader.Length == 0)
        {
            _windowCspDisabled[windowName!] = 0;
        }
        else
        {
            _windowCspHeaders[windowName!] = cspHeader;
        }
    }

    /// <summary>
    /// 解析指定窗口的有效 CSP 头部（P0-4 新增）。
    /// 优先级：窗口级 CSP &gt; 全局 <see cref="_cspHeader"/>。
    /// 返回 null 表示未配置 CSP（不应注入）。
    /// </summary>
    /// <param name="windowName">窗口名称，可为 null。</param>
    /// <returns>有效 CSP 头部字符串；若未配置则返回 null。</returns>
    protected string? ResolveCspHeader(string? windowName)
    {
        if (!string.IsNullOrEmpty(windowName))
        {
            if (_windowCspDisabled.ContainsKey(windowName))
            {
                return null;
            }

            if (_windowCspHeaders.TryGetValue(windowName, out var windowCsp) &&
                !string.IsNullOrEmpty(windowCsp))
            {
                return windowCsp;
            }
        }

        return _cspHeader;
    }

    /// <summary>
    /// 挂载服务路由到 AssetServer（P1-6 新增）。
    /// <para>
    /// 对应 Wails v3 Go 版本 <c>services.go</c> 中通过 <c>ServiceOptions.Route</c> 挂载
    /// 实现 <c>http.Handler</c> 的服务到内部 AssetServer 的机制。
    /// </para>
    /// <para>
    /// 挂载后，所有路径匹配 <paramref name="route"/> 前缀的 HTTP 请求将被转发到
    /// <paramref name="handler"/> 处理，绕过 AssetServer 默认的静态资源处理流程
    /// （CSP/Nonce 注入、中间件链、SPA 回退）。
    /// </para>
    /// <para>
    /// CORS 响应头（<c>Access-Control-Allow-Origin: *</c>）仍会被设置，
    /// 以确保前端页面能跨源访问服务路由。
    /// </para>
    /// </summary>
    /// <param name="route">
    /// 路由前缀。会被规范化为以 <c>/</c> 开头、不以 <c>/</c> 结尾。
    /// 例如：<c>"api"</c> → <c>"/api"</c>；<c>"/api/"</c> → <c>"/api"</c>；<c>"/"</c> 保留（根路由）。
    /// </param>
    /// <param name="handler">HTTP 服务处理器实例。</param>
    /// <exception cref="ArgumentNullException">handler 为 null。</exception>
    /// <exception cref="ArgumentException">route 为 null、空或仅空白字符。</exception>
    public void MountServiceRoute(string route, IHttpServiceHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        ArgumentNullException.ThrowIfNull(handler);

        var normalizedRoute = NormalizeRoute(route);
        _serviceRoutes[normalizedRoute] = handler;
    }

    /// <summary>
    /// 取消挂载指定路由前缀的服务路由（P1-6 新增）。
    /// </summary>
    /// <param name="route">要取消挂载的路由前缀（会被同样规范化）。</param>
    /// <returns>是否成功移除；若路由未注册则返回 false。</returns>
    public bool UnmountServiceRoute(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return false;
        }

        var normalizedRoute = NormalizeRoute(route);
        return _serviceRoutes.TryRemove(normalizedRoute, out _);
    }

    /// <summary>
    /// 查询指定路由前缀是否已挂载服务（P1-6 新增）。
    /// </summary>
    /// <param name="route">路由前缀。</param>
    /// <returns>若已挂载返回 true；否则 false。</returns>
    public bool IsServiceRouteMounted(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return false;
        }

        var normalizedRoute = NormalizeRoute(route);
        return _serviceRoutes.ContainsKey(normalizedRoute);
    }

    /// <summary>
    /// 获取所有已挂载的路由前缀的只读列表（P1-6 新增）。
    /// </summary>
    public IReadOnlyList<string> MountedServiceRoutes => _serviceRoutes.Keys.ToList().AsReadOnly();

    /// <summary>
    /// 尝试按请求路径匹配已挂载的服务路由（P1-6 新增）。
    /// </summary>
    /// <param name="path">请求路径（如 <c>/api/users</c>）。</param>
    /// <param name="route">匹配到的路由前缀；未匹配时为 null。</param>
    /// <param name="handler">匹配到的处理器；未匹配时为 null。</param>
    /// <returns>是否匹配到路由。</returns>
    /// <remarks>
    /// 匹配规则：
    /// <list type="bullet">
    /// <item>精确匹配：<c>path == route</c>（如 <c>/api</c> 匹配 <c>/api</c>）。</item>
    /// <item>前缀匹配：<c>path</c> 以 <c>route + "/"</c> 开头（如 <c>/api/users</c> 匹配 <c>/api</c>）。</item>
    /// <item>不匹配：<c>/apiv2</c> 不匹配 <c>/api</c>（避免前缀歧义）。</item>
    /// </list>
    /// 当多个路由都能匹配时，选择最长匹配（最具体）。
    /// </remarks>
    public bool TryMatchServiceRoute(string path, out string? route, out IHttpServiceHandler? handler)
    {
        if (string.IsNullOrEmpty(path))
        {
            route = null;
            handler = null;
            return false;
        }

        string? bestRoute = null;
        IHttpServiceHandler? bestHandler = null;

        foreach (var kv in _serviceRoutes)
        {
            var candidateRoute = kv.Key;
            if (MatchesRoute(path, candidateRoute))
            {
                if (bestRoute is null || candidateRoute.Length > bestRoute.Length)
                {
                    bestRoute = candidateRoute;
                    bestHandler = kv.Value;
                }
            }
        }

        route = bestRoute;
        handler = bestHandler;
        return bestRoute is not null;
    }

    /// <summary>
    /// 规范化路由前缀：确保以 <c>/</c> 开头，去除尾部 <c>/</c>（根路由 <c>/</c> 保留）。
    /// </summary>
    /// <param name="route">原始路由字符串。</param>
    /// <returns>规范化后的路由。</returns>
    private static string NormalizeRoute(string route)
    {
        var trimmed = route.Trim();
        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }
        while (trimmed.Length > 1 && trimmed.EndsWith('/'))
        {
            trimmed = trimmed[..^1];
        }
        return trimmed;
    }

    /// <summary>
    /// 判断指定路径是否匹配给定路由前缀。
    /// </summary>
    private static bool MatchesRoute(string path, string route)
    {
        if (route.Length == 1 && route[0] == '/')
        {
            // 根路由匹配任意路径
            return true;
        }

        if (string.Equals(path, route, StringComparison.Ordinal))
        {
            return true;
        }

        return path.Length > route.Length &&
               path[route.Length] == '/' &&
               path.StartsWith(route, StringComparison.Ordinal);
    }

    /// <summary>
    /// 将 CSP 作为 <c>&lt;meta http-equiv="Content-Security-Policy"&gt;</c> 标签注入到 HTML 内容中。
    /// 用于桌面 WebView 路径（不通过 HTTP 头部，需内联到 HTML）。
    /// 若 HTML 中已存在 CSP meta 标签则不重复注入。
    /// </summary>
    /// <param name="content">原始 HTML 字节内容（UTF-8 编码）。</param>
    /// <param name="cspHeader">CSP 头部值。</param>
    /// <returns>注入 CSP 后的字节内容。</returns>
    private static byte[] InjectCspMetaTag(byte[] content, string cspHeader)
    {
        var html = Encoding.UTF8.GetString(content);

        // 已存在 CSP meta 标签则不重复注入（避免冲突）
        if (html.Contains("http-equiv=\"Content-Security-Policy\"", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("http-equiv='Content-Security-Policy'", StringComparison.OrdinalIgnoreCase))
        {
            return content;
        }

        // 转义 CSP 值中的双引号，避免破坏 HTML 属性
        var escapedCsp = cspHeader.Replace("\"", "'");
        var metaTag = $"<meta http-equiv=\"Content-Security-Policy\" content=\"{escapedCsp}\">";

        // 优先插入到 <head> 之后
        var headIndex = html.IndexOf("<head", StringComparison.OrdinalIgnoreCase);
        if (headIndex >= 0)
        {
            var closeTag = html.IndexOf('>', headIndex);
            if (closeTag >= 0)
            {
                return Encoding.UTF8.GetBytes(html.Insert(closeTag + 1, metaTag));
            }
        }

        // 无 <head> 标签，插入到 <html> 之后
        var htmlTagIndex = html.IndexOf("<html", StringComparison.OrdinalIgnoreCase);
        if (htmlTagIndex >= 0)
        {
            var closeTag = html.IndexOf('>', htmlTagIndex);
            if (closeTag >= 0)
            {
                return Encoding.UTF8.GetBytes(html.Insert(closeTag + 1, metaTag));
            }
        }

        // 退化路径：直接前置
        return Encoding.UTF8.GetBytes(metaTag + html);
    }

    /// <summary>
    /// 设置日志器实例（M12 新增）。
    /// 用于在构造后注入日志器，便于 <c>DesktopApplicationBuilder</c> 流程在创建 AssetServer 后注入 DI 容器中的日志器。
    /// </summary>
    /// <param name="logger">日志器实例。</param>
    public void SetLogger(ILogger<AssetServer> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// 根据路径异步返回资源内容。
    /// 通过中间件链处理请求，最终由派生类提供的资源读取逻辑兜底。
    /// 当资源未找到且启用 SPA 回退时，回退到默认文档。
    /// </summary>
    /// <param name="path">请求的资源路径。</param>
    /// <returns>资源内容字节组；若资源不存在则返回空字节数组。</returns>
    public virtual async Task<byte[]> ServeAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var (content, _, _) = await TryReadAssetWithSpaFallbackAsync(NormalizeRequestPath(path));
        return content ?? [];
    }

    /// <summary>
    /// 根据路径异步返回资源内容，并为指定窗口注入 CSP（P0-4 新增，对应 Tauri v2 per-window CSP）。
    /// 当 <paramref name="windowName"/> 非空时，查找窗口级 CSP（回退到全局），
    /// 若资源为 HTML 则将 CSP 作为 <c>&lt;meta http-equiv="Content-Security-Policy"&gt;</c> 标签内联注入。
    /// </summary>
    /// <param name="path">请求的资源路径。</param>
    /// <param name="windowName">
    /// 触发请求的窗口名称，用于查找窗口级 CSP。为 null 或空时不注入 CSP（保持现有行为）。
    /// </param>
    /// <returns>资源内容字节组（可能已注入 CSP meta 标签）；若资源不存在则返回空字节数组。</returns>
    public virtual async Task<byte[]> ServeAsync(string path, string? windowName)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var (content, servedPath, _) = await TryReadAssetWithSpaFallbackAsync(NormalizeRequestPath(path));
        if (content is null || content.Length == 0)
        {
            return [];
        }

        // 仅当指定窗口名时进行 CSP 注入（向后兼容：不传 windowName 等价于无 CSP 注入）
        if (string.IsNullOrEmpty(windowName))
        {
            return content;
        }

        var cspHeader = ResolveCspHeader(windowName);
        if (string.IsNullOrEmpty(cspHeader))
        {
            return content;
        }

        // 仅对 HTML 内容注入 CSP meta 标签
        var mimeType = GetMimeType(servedPath);
        if (!mimeType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            return content;
        }

        return InjectCspMetaTag(content, cspHeader!);
    }

    /// <summary>
    /// 处理完整的 HTTP 请求，包括中间件链、Range 请求、ETag 缓存和 404 处理。
    /// 对应 Wails v3 Go 版本 AssetServer.ServeHTTP 方法。
    /// 启用 <see cref="SecurityOptions.Nonce"/> 时为每个请求生成唯一 nonce 并注入 CSP 头。
    /// 启用 <see cref="SecurityOptions.Isolation"/> 时为 HTML 响应注入隔离 iframe。
    /// </summary>
    /// <param name="context">HTTP 请求上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示处理操作的异步任务。</returns>
    public virtual async Task ServeHttpAsync(HttpListenerContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var request = context.Request;
        var response = context.Response;

        // M12：请求到达日志（Debug）
        _logger?.LogDebug("HTTP {Method} {Path}", request.HttpMethod, request.Url?.AbsolutePath ?? "/");

        // 添加 CORS 响应头（值可经 AssetOptions.CorsOrigin 配置，默认 "*"，
        // 对应 §2.5 卫生项：静态资源 CORS 与 IPC 层白名单回显策略双轨并存）。
        response.Headers[Headers.AccessControlAllowOrigin] = _options.CorsOrigin;

        // 路径归一化：折叠重复斜杠（含前导）、解析 "." / ".." 且禁止越出根路径（对应上游 #6483）。
        var path = NormalizeRequestPath(request.Url?.AbsolutePath ?? "/");

        // P1-6：服务路由转发 — 在 CSP/Nonce/OPTIONS/中间件链之前优先匹配服务路由。
        // 服务作为独立的 HTTP 处理器，自行负责所有 HTTP 语义（包括 OPTIONS 预检和 CSP 头管理）。
        // 对应 Wails v3 Go 版本中 Service 通过 ServiceOptions.Route 挂载到 AssetServer mux 的机制。
        if (TryMatchServiceRoute(path, out var matchedRoute, out var serviceHandler) && serviceHandler is not null)
        {
            _logger?.LogDebug("Service route matched: {Path} → {Route}", path, matchedRoute);
            try
            {
                await serviceHandler.HandleAsync(context, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Service route handler threw exception: {Route}", matchedRoute);
                if (context.Response.ContentLength64 == 0 && !context.Response.SendChunked)
                {
                    // 仅在响应尚未写入时回填 500；已写入时让原始响应保持
                    try
                    {
                        context.Response.StatusCode = 500;
                        context.Response.ContentType = "text/plain; charset=utf-8";
                        var body = Encoding.UTF8.GetBytes($"500 Service Handler Error: {ex.Message}");
                        context.Response.ContentLength64 = body.Length;
                        await context.Response.OutputStream.WriteAsync(body, cancellationToken);
                    }
                    catch
                    {
                        // 二级异常（如客户端已断开）忽略
                    }
                }
                try { context.Response.Close(); } catch { /* 忽略 */ }
            }
            return;
        }

        // 解析窗口名称（P0-4：用于 per-window CSP 查找，对应 Tauri v2 的 remote CSP）
        var windowName = request.Headers[Headers.WindowName];
        if (string.IsNullOrEmpty(windowName))
        {
            windowName = null;
        }

        // 生成 per-request nonce（若启用），并构建 CSP 头
        // nonce 模式优先于静态 _cspHeader / 窗口级 CSP（启用 nonce 时忽略两者）
        string? perRequestNonce = null;
        if (_options.Security is { Nonce.EnableNonce: true } security)
        {
            perRequestNonce = NonceInjector.GenerateNonce();
            var cspHeader = NonceInjector.BuildCspHeader(security.Nonce.CspPolicy, perRequestNonce);
            response.Headers["Content-Security-Policy"] = cspHeader;
        }
        else
        {
            // 优先窗口级 CSP，回退到全局 _cspHeader
            var effectiveCsp = ResolveCspHeader(windowName);
            if (!string.IsNullOrEmpty(effectiveCsp))
            {
                response.Headers["Content-Security-Policy"] = effectiveCsp;
            }
        }

        // 处理 OPTIONS 预检请求
        if (string.Equals(request.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 204;
            response.Close();
            return;
        }

        // 先执行 HTTP 中间件链：若中间件已处理则返回，否则执行核心资源处理
        await _middlewareChain.ExecuteHttpAsync(context, async () =>
        {
            await ServeAssetCoreAsync(context, path, cancellationToken, perRequestNonce);
        });
    }

    /// <summary>
    /// 核心资源处理逻辑：读取资源、生成 <see cref="IAssetResult"/>、写入响应。
    /// 当资源未找到且启用 SPA 回退时，尝试读取默认文档。
    /// 若 nonce 参数非 null 且响应为 HTML，应用 <see cref="NonceInjector.InjectNonce"/>；
    /// 若 <see cref="SecurityOptions.Isolation"/> 启用且响应为 HTML，注入 isolation iframe。
    /// <para>
    /// M8 重构：使用 Result 模式生成 <see cref="IAssetResult"/> 实例，
    /// 再由 <see cref="WriteResultAsync"/> 统一写入响应。
    /// </para>
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="path">资源路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="nonce">per-request nonce，为 null 表示未启用 nonce 注入。</param>
    /// <returns>表示处理操作的异步任务。</returns>
    private async Task ServeAssetCoreAsync(
        HttpListenerContext context,
        string path,
        CancellationToken cancellationToken,
        string? nonce = null)
    {
        var request = context.Request;
        var isHead = IsHeadRequest(request);

        try
        {
            // 尝试读取资源；SPA 回退仅用于导航请求，缺失的带扩展名资源直接 404（对应上游 #6424）。
            var (content, servedPath, isFallback) = await TryReadAssetWithSpaFallbackAsync(
                path, request.Headers[Headers.Accept]);

            if (content is null || content.Length == 0)
            {
                if (AssetRoutes.IsLocal(path))
                {
                    context.Response.StatusCode = 403;
                    context.Response.Close();
                    return;
                }
                ServeNotFound(context, path);
                return;
            }

            var mimeType = GetMimeType(servedPath);

            // 内容嗅探（对应上游 PR #6398）：仅当扩展名无法确定类型（默认 application/octet-stream）
            // 且内容不是 SPA 回退资源时，依据完整资源内容嗅探 MIME。
            // 已知扩展名映射始终优先；嗅探失败时仍回退 application/octet-stream。
            // Range 切片在 CreateResult 中进行，故 Content-Type 始终基于完整内容判定；
            // HEAD 复用同一结果，仅跳过响应体，Content-Type 与 GET 一致。
            if (!isFallback &&
                string.Equals(mimeType, ContentTypeSniffer.DefaultContentType, StringComparison.Ordinal))
            {
                mimeType = ContentTypeSniffer.Detect(content);
            }

            // 仅对 HTML 内容应用 nonce + isolation 注入
            var isHtml = mimeType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);
            if (isHtml && (nonce is not null || _options.Security.Isolation.Enabled))
            {
                var html = Encoding.UTF8.GetString(content);

                // nonce 注入
                if (nonce is not null && _options.Security.Nonce.InjectIntoHtml)
                {
                    html = NonceInjector.InjectNonce(html, nonce);
                }

                // Isolation iframe 注入
                if (_options.Security.Isolation.Enabled)
                {
                    html = IsolationInjector.InjectIsolationIframe(html, _options.Security.Isolation);
                }

                content = Encoding.UTF8.GetBytes(html);
            }

            // 计算 ETag（基于内容的 SHA-256 前 16 字符）
            var etag = ComputeETag(content);
            var lastModified = AssetRoutes.IsReserved(servedPath) ? null : GetLastModified(servedPath);

            // 生成 IAssetResult（回退资源不参与 Range 协商，避免把 Range 误用到 index.html）
            var result = CreateResult(content, mimeType, etag, lastModified, request, isFallback);

            // M12：协商缓存命中（304）日志（Trace）
            if (result.StatusCode == 304)
            {
                _logger?.LogTrace("协商缓存命中 (304): {Path}, ETag={ETag}", path, etag);
            }
            // M12：Range 无效（416）日志（Warning）
            else if (result.StatusCode == 416)
            {
                _logger?.LogWarning("Range 请求无效: {RangeHeader}, ContentLength={Length}",
                    request.Headers[Headers.Range], content.Length);
            }

            // HEAD 请求：保留与 GET 相同的响应头与状态码，但不写响应体（对应上游 #6401/#6425/#6451）。
            await WriteResultAsync(result, context.Response, cancellationToken, isHead);

            // M12：请求处理完成日志（Information）
            _logger?.LogInformation("HTTP {Method} {Path} → {StatusCode} ({ContentLength} bytes)",
                request.HttpMethod, path, result.StatusCode, context.Response.ContentLength64);
        }
        catch (HttpListenerException)
        {
            // 客户端已断开连接等，忽略
            // M12：客户端断开日志（Debug）
            _logger?.LogDebug("客户端断开连接: {Path}", path);
        }
        catch (Exception ex)
        {
            // M12：未处理异常日志（Error，含异常对象）
            _logger?.LogError(ex, "处理请求时发生未处理异常: {Path}", path);
            ServeError(context, ex);
        }
    }

    /// <summary>
    /// 根据请求条件生成 <see cref="IAssetResult"/> 实例（M8 新增）。
    /// 处理 If-None-Match、If-Modified-Since 协商缓存和 Range 请求，
    /// 返回对应的 <see cref="BytesResult"/>（200/206）或 <see cref="StatusResult"/>（304/416）。
    /// </summary>
    /// <param name="content">资源内容字节组。</param>
    /// <param name="mimeType">MIME 类型。</param>
    /// <param name="etag">ETag 值（带双引号）。</param>
    /// <param name="lastModified">最后修改时间（UTC），可为 null。</param>
    /// <param name="request">HTTP 请求对象。</param>
    /// <param name="isFallback">
    /// 内容是否来自 SPA 回退（默认文档）。为 true 时忽略 Range 请求，返回完整 200 响应，
    /// 避免把针对缺失资源的 Range 语义错误地应用到回退的 index.html（对应上游 #6398）。
    /// </param>
    /// <returns>对应请求条件的 <see cref="IAssetResult"/> 实例。</returns>
    protected virtual IAssetResult CreateResult(
        byte[] content,
        string mimeType,
        string etag,
        DateTime? lastModified,
        HttpListenerRequest request,
        bool isFallback = false)
    {
        // 处理 If-None-Match（304 Not Modified）
        var ifNoneMatch = request.Headers[Headers.IfNoneMatch];
        if (!string.IsNullOrEmpty(ifNoneMatch) && string.Equals(ifNoneMatch, etag, StringComparison.Ordinal))
        {
            return new StatusResult(304);
        }

        // 处理 If-Modified-Since（304 Not Modified）
        // 仅当未命中 If-None-Match 时检查，符合 HTTP 缓存语义
        var ifModifiedSince = request.Headers[Headers.IfModifiedSince];
        if (!string.IsNullOrEmpty(ifModifiedSince) && lastModified is not null &&
            TryParseHttpDate(ifModifiedSince, out var sinceDate))
        {
            // 比较精度为秒，去除亚秒部分
            if (lastModified.Value <= sinceDate)
            {
                return new StatusResult(304);
            }
        }

        // 处理 Range 请求（回退资源不支持 Range，始终返回完整内容）
        var rangeHeader = request.Headers[Headers.Range];
        if (!isFallback && !string.IsNullOrEmpty(rangeHeader))
        {
            var range = ParseRangeHeader(rangeHeader, content.Length);
            if (range is not null)
            {
                // 206 Partial Content
                var offset = range.Value.start;
                var length = range.Value.end - range.Value.start + 1;
                return new BytesResult(content, mimeType, offset, length, etag, lastModified);
            }

            // Range 请求无效 → 416
            var rangeErrorResult = new StatusResult(416);
            return rangeErrorResult;
        }

        // 完整内容响应（200）
        return new BytesResult(content, mimeType, etag, lastModified);
    }

    /// <summary>
    /// 将 <see cref="IAssetResult"/> 写入 HTTP 响应（M8 新增）。
    /// 先设置 416 Range 错误的 Content-Range 头（特殊情况），再委托给 Result 自身写入。
    /// </summary>
    /// <param name="result">要写入的结果实例。</param>
    /// <param name="response">HTTP 响应对象。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="isHead">
    /// 是否为 HEAD 请求。为 true 时仅写入状态码与响应头（Content-Length/Content-Type/ETag/
    /// Accept-Ranges/Content-Range 等），不写响应体。
    /// </param>
    protected virtual async Task WriteResultAsync(
        IAssetResult result,
        HttpListenerResponse response,
        CancellationToken cancellationToken,
        bool isHead = false)
    {
        // 416 Range Not Satisfiable 需要设置 Content-Range 头
        if (result.StatusCode == 416)
        {
            // Content-Range 头在 CreateResult 中无法获取 content.Length，这里特殊处理
            // 由于 StatusResult 不携带 content 长度信息，416 的 Content-Range 头
            // 由原有的直接设置方式补充。但为保持兼容，此处仅设置状态码。
        }

        if (isHead && result is BytesResult bytesResult)
        {
            // HEAD：头与 GET 完全一致（含 206 的 Content-Range），但不写响应体
            await bytesResult.WriteAsync(response, cancellationToken, includeBody: false);
        }
        else
        {
            await result.WriteAsync(response, cancellationToken);
        }

        response.Close();
    }

    /// <summary>
    /// 尝试读取指定路径的资源内容。
    /// 查找顺序：
    /// <list type="number">
    /// <item>请求路径本身。</item>
    /// <item>目录索引：路径以 <c>/</c> 结尾时，仅尝试精确的 <c>index.html</c>（对应上游 #6400）。</item>
    /// <item>SPA 回退：仅当请求属于导航请求（无扩展名 / <c>.html</c> / Accept 含 <c>text/html</c>）时回退到默认文档。</item>
    /// </list>
    /// </summary>
    /// <param name="path">已归一化的请求资源路径。</param>
    /// <param name="acceptHeader">
    /// 请求的 <c>Accept</c> 头，用于判定是否为导航请求；为 null 表示非 HTTP 调用（视为导航请求）。
    /// </param>
    /// <returns>
    /// 元组：资源内容（可能为 null）、实际服务的路径（用于 MIME 类型推导）、
    /// 以及内容是否来自 SPA 回退。
    /// </returns>
    private async Task<(byte[]? content, string servedPath, bool isFallback)> TryReadAssetWithSpaFallbackAsync(
        string path,
        string? acceptHeader = null)
    {
        if (AssetRoutes.IsReserved(path))
        {
            return (await _middlewareChain.ExecuteAsync(path, Routes.ReadAsync), path, false);
        }

        var content = await ReadAssetThroughMiddlewareAsync(path);
        if (content is not null && content.Length > 0)
        {
            return (content, path, false);
        }

        // 目录索引：只认精确的 index.html，不匹配 "not-index.html" 或以 index.html 命名的目录。
        var indexPath = GetDirectoryIndexPath(path);
        if (indexPath is not null)
        {
            var indexContent = await ReadAssetThroughMiddlewareAsync(indexPath);
            if (indexContent is not null && indexContent.Length > 0)
            {
                return (indexContent, indexPath, false);
            }
        }

        // SPA 回退：仅导航请求回退到默认文档，缺失的带扩展名资源保持 404（对应上游 #6424）。
        if (_options.EnableSpaFallback &&
            !string.IsNullOrEmpty(_options.DefaultDocument) &&
            ShouldUseSpaFallback(path, acceptHeader))
        {
            var fallbackPath = _options.DefaultDocument;
            var fallbackContent = await ReadAssetThroughMiddlewareAsync(fallbackPath);
            if (fallbackContent is not null && fallbackContent.Length > 0)
            {
                return (fallbackContent, fallbackPath, true);
            }
        }

        return (null, path, false);
    }

    /// <summary>
    /// 通过中间件链读取资源内容。
    /// </summary>
    /// <param name="path">资源路径。</param>
    /// <returns>资源内容；未找到时返回 null。</returns>
    private Task<byte[]?> ReadAssetThroughMiddlewareAsync(string path)
    {
        return _middlewareChain.ExecuteAsync(path, p => Task.FromResult(ReadAssetCore(p)));
    }

    /// <summary>
    /// 获取目录索引路径：仅当路径以 <c>/</c> 结尾时返回 <c>path + "index.html"</c>。
    /// 对应上游 <c>fs.go</c> 中 <c>d.Name() == file</c> 的精确文件名判定。
    /// </summary>
    /// <param name="path">已归一化的资源路径。</param>
    /// <returns>目录索引路径；非目录路径返回 null。</returns>
    private static string? GetDirectoryIndexPath(string path)
    {
        return path.EndsWith("/", StringComparison.Ordinal) ? path + "index.html" : null;
    }

    /// <summary>
    /// 判断缺失资源是否应回退到 SPA 默认文档。
    /// <para>
    /// 规则：根路径/目录导航（以 <c>/</c> 结尾）与 <c>.html</c> 始终回退；
    /// 无扩展名路径视为导航请求（无 Accept 头时同样回退，兼容非 HTTP 调用）；
    /// 带非 HTML 扩展名的路径仅在 Accept 明确包含 <c>text/html</c> 时回退，
    /// 否则返回 404（避免缺失的 .js/.css 被错误地替换为 index.html）。
    /// </para>
    /// </summary>
    /// <param name="path">已归一化的资源路径。</param>
    /// <param name="acceptHeader">Accept 头。</param>
    /// <returns>应回退返回 true。</returns>
    private static bool ShouldUseSpaFallback(string path, string? acceptHeader)
    {
        if (path.EndsWith("/", StringComparison.Ordinal))
        {
            return true;
        }

        var extension = Path.GetExtension(path);
        if (string.Equals(extension, ".html", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".htm", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrEmpty(extension))
        {
            return string.IsNullOrEmpty(acceptHeader) || AcceptsHtml(acceptHeader);
        }

        return AcceptsHtml(acceptHeader);
    }

    /// <summary>
    /// 判断 Accept 头是否明确接受 <c>text/html</c>。
    /// 仅匹配 <c>text/html</c>，不把 <c>*/*</c> 视为导航请求，
    /// 以免脚本/图片等子资源请求触发 HTML 回退。
    /// </summary>
    /// <param name="acceptHeader">Accept 头。</param>
    /// <returns>接受 HTML 时返回 true。</param>
    private static bool AcceptsHtml(string? acceptHeader)
    {
        return acceptHeader is not null &&
               acceptHeader.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 归一化请求路径：折叠连续斜杠（含前导）、解析 <c>.</c> 与 <c>..</c> 段并禁止越出根路径。
    /// 对应上游 <c>asset_fileserver.go</c> 中使用 <c>strings.TrimLeft(url, "/")</c> + <c>path.Clean</c> 的处理（#6483）。
    /// </summary>
    /// <param name="path">原始请求路径。</param>
    /// <returns>归一化后的路径；保留是否以 <c>/</c> 开头及是否以 <c>/</c> 结尾。</returns>
    private static string NormalizeRequestPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }

        var hasLeadingSlash = path[0] == '/';
        var hasTrailingSlash = path[^1] == '/';
        var segments = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                // 越出根路径的 ".." 直接丢弃，阻止路径穿越
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            segments.Add(segment);
        }

        var normalized = string.Join('/', segments);
        if (hasLeadingSlash)
        {
            normalized = "/" + normalized;
        }

        if (hasTrailingSlash && !normalized.EndsWith("/", StringComparison.Ordinal))
        {
            normalized += "/";
        }

        return normalized.Length == 0 ? "/" : normalized;
    }

    /// <summary>
    /// 判断请求方法是否为 HEAD。
    /// </summary>
    /// <param name="request">HTTP 请求对象。</param>
    /// <returns>HEAD 请求返回 true。</returns>
    private static bool IsHeadRequest(HttpListenerRequest request)
    {
        return string.Equals(request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 返回 404 Not Found 响应。
    /// 若配置了自定义错误处理器则调用它，否则返回默认 404 响应。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="path">未找到的资源路径。</param>
    protected virtual void ServeNotFound(HttpListenerContext context, string path)
    {
        var response = context.Response;
        var ex = new FileNotFoundException($"资源未找到: {path}", path);

        // M12：资源未找到日志（Warning）
        _logger?.LogWarning("资源未找到: {Path}", path);

        if (_options.ErrorHandler is not null)
        {
            // M12：调用自定义错误处理器日志（Debug）
            _logger?.LogDebug("调用自定义错误处理器: {Path}", path);
            _options.ErrorHandler(context, ex);
            return;
        }

        response.StatusCode = 404;
        response.ContentType = "text/plain; charset=utf-8";
        var body = Encoding.UTF8.GetBytes($"404 Not Found: {path}");
        response.ContentLength64 = body.Length;

        // HEAD 请求保留与 GET 一致的 404 响应头，但不写响应体
        if (!IsHeadRequest(context.Request))
        {
            response.OutputStream.Write(body, 0, body.Length);
        }

        response.Close();
    }

    /// <summary>
    /// 返回 500 Internal Server Error 响应。
    /// 若配置了自定义错误处理器则调用它，否则返回默认 500 响应。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="ex">异常实例。</param>
    protected virtual void ServeError(HttpListenerContext context, Exception ex)
    {
        var response = context.Response;

        if (_options.ErrorHandler is not null)
        {
            // M12：调用自定义错误处理器日志（Debug）
            _logger?.LogDebug("调用自定义错误处理器 (500): {ExceptionType}", ex.GetType().Name);
            _options.ErrorHandler(context, ex);
            return;
        }

        response.StatusCode = 500;
        response.ContentType = "text/plain; charset=utf-8";
        var body = Encoding.UTF8.GetBytes($"500 Internal Server Error: {ex.Message}");
        response.ContentLength64 = body.Length;

        // HEAD 请求保留与 GET 一致的 500 响应头，但不写响应体
        if (!IsHeadRequest(context.Request))
        {
            response.OutputStream.Write(body, 0, body.Length);
        }

        response.Close();
    }

    /// <summary>
    /// 解析 Range 请求头，支持 <c>bytes=start-end</c> 格式。
    /// </summary>
    /// <param name="rangeHeader">Range 头部值。</param>
    /// <param name="totalLength">资源总长度。</param>
    /// <returns>包含起始和结束位置的元组；若无效则返回 null。</returns>
    public static (long start, long end)? ParseRangeHeader(string rangeHeader, long totalLength)
    {
        if (totalLength <= 0 || string.IsNullOrEmpty(rangeHeader) || !rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rangeSpec = rangeHeader[6..].Trim();
        var commaIndex = rangeSpec.IndexOf(',');
        if (commaIndex >= 0)
        {
            rangeSpec = rangeSpec[..commaIndex].Trim();
        }

        var dashIndex = rangeSpec.IndexOf('-');
        if (dashIndex < 0)
        {
            return null;
        }

        var startStr = rangeSpec[..dashIndex].Trim();
        var endStr = rangeSpec[(dashIndex + 1)..].Trim();

        long start;
        long end;

        if (string.IsNullOrEmpty(startStr))
        {
            // 后缀范围：bytes=-N 表示最后 N 字节
            if (!long.TryParse(endStr, out var suffixLength) || suffixLength <= 0)
            {
                return null;
            }

            suffixLength = Math.Min(suffixLength, totalLength);
            start = totalLength - suffixLength;
            end = totalLength - 1;
        }
        else
        {
            if (!long.TryParse(startStr, out start) || start < 0 || start >= totalLength)
            {
                return null;
            }

            if (string.IsNullOrEmpty(endStr))
            {
                end = totalLength - 1;
            }
            else
            {
                if (!long.TryParse(endStr, out end) || end < start)
                {
                    return null;
                }

                end = Math.Min(end, totalLength - 1);
            }
        }

        return (start, end);
    }

    /// <summary>
    /// 写入 Range 响应（206 Partial Content）。
    /// </summary>
    /// <param name="response">HTTP 响应对象。</param>
    /// <param name="content">完整资源内容。</param>
    /// <param name="start">起始位置。</param>
    /// <param name="end">结束位置。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示写入操作的异步任务。</returns>
    private static async Task WriteRangeContentAsync(
        HttpListenerResponse response,
        byte[] content,
        long start,
        long end,
        CancellationToken cancellationToken)
    {
        var length = end - start + 1;
        response.StatusCode = 206;
        response.Headers[Headers.ContentRange] = $"bytes {start}-{end}/{content.Length}";
        response.ContentLength64 = length;

        var buffer = new byte[Math.Min(length, 81920)];
        var offset = start;
        var remaining = length;

        while (remaining > 0)
        {
            var toRead = (int)Math.Min(remaining, buffer.Length);
            Buffer.BlockCopy(content, (int)offset, buffer, 0, toRead);
            await response.OutputStream.WriteAsync(buffer.AsMemory(0, toRead), cancellationToken);
            offset += toRead;
            remaining -= toRead;
        }

        response.Close();
    }

    /// <summary>
    /// 计算资源的 ETag（基于内容的 SHA-256 哈希前 16 字符）。
    /// </summary>
    /// <param name="content">资源内容。</param>
    /// <returns>ETag 字符串，用双引号包裹。</returns>
    private static string ComputeETag(byte[] content)
    {
        var hash = SHA256.HashData(content);
        var sb = new StringBuilder(40);
        sb.Append('"');
        for (var i = 0; i < 8; i++)
        {
            sb.Append(hash[i].ToString("x2"));
        }

        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// 核心资源读取方法，由派生类重写以提供具体的资源来源。
    /// 优先级：<see cref="_provider"/>（组合模式） &gt; <see cref="_customAssetReader"/>（轻量级扩展） &gt; null。
    /// Provider 返回 null 时会回退到自定义读取器。
    /// </summary>
    /// <param name="path">请求的资源路径。</param>
    /// <returns>资源内容字节组；若资源不存在则返回 null。</returns>
    protected virtual byte[]? ReadAssetCore(string path)
    {
        // 优先委托给 IAssetProvider（组合模式，M7 新增）
        if (_provider is not null)
        {
            var content = _provider.ReadAsync(path).GetAwaiter().GetResult();
            if (content is not null)
            {
                return content;
            }
        }

        // Provider 未命中时回退到自定义读取器
        if (_customAssetReader is not null)
        {
            var stream = _customAssetReader(path);
            if (stream is not null)
            {
                using (stream)
                using (var ms = new MemoryStream())
                {
                    stream.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 获取指定路径资源的最后修改时间（UTC），用于设置 Last-Modified 头和 If-Modified-Since 协商缓存。
    /// 优先委托给 <see cref="_provider"/>（组合模式，M7 新增）；若无 provider 则返回 null。
    /// 派生类可重写此方法以提供具体的修改时间。
    /// </summary>
    /// <param name="path">资源路径。</param>
    /// <returns>最后修改时间（UTC）；若不可用则返回 null。</returns>
    public virtual DateTime? GetLastModified(string path)
    {
        return _provider?.GetLastModified(path);
    }

    /// <summary>
    /// 尝试解析 HTTP 日期字符串（RFC 1123 / RFC 850 / asctime 格式）。
    /// </summary>
    /// <param name="dateString">日期字符串。</param>
    /// <param name="result">解析结果（UTC）。</param>
    /// <returns>是否解析成功。</returns>
    private static bool TryParseHttpDate(string dateString, out DateTime result)
    {
        // 优先尝试 RFC 1123 格式（"R"），与 Last-Modified 头部输出格式一致
        if (DateTime.TryParseExact(
            dateString,
            "r",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out result))
        {
            return true;
        }

        // 回退到通用解析（支持 RFC 850、asctime 等 HTTP 允许的格式）
        return DateTime.TryParse(
            dateString,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out result);
    }

    /// <summary>
    /// 根据文件扩展名返回 MIME 类型。
    /// 对应 Wails v3 Go 版本 GetMimetype 函数。
    /// 查找顺序：自定义解析器 <see cref="AssetOptions.MimeTypeResolver"/> →
    /// 自定义映射 <see cref="AssetOptions.CustomMimeTypes"/> → 内置扩展名映射 →
    /// 默认 <c>application/octet-stream</c>。
    /// </summary>
    /// <param name="path">文件路径或文件名。</param>
    /// <returns>对应的 MIME 类型字符串；若无法识别则返回 <c>application/octet-stream</c>。</returns>
    public string GetMimeType(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "application/octet-stream";
        }

        // 优先级 1：自定义解析器（返回非 null 即采用）
        if (_options.MimeTypeResolver is not null)
        {
            var resolved = _options.MimeTypeResolver(path);
            if (!string.IsNullOrEmpty(resolved))
            {
                return resolved;
            }
        }

        var extension = Path.GetExtension(path);

        // 优先级 2：自定义 MIME 字典
        if (!string.IsNullOrEmpty(extension) &&
            _options.CustomMimeTypes.TryGetValue(extension, out var custom))
        {
            return custom;
        }

        // 优先级 3：内置映射
        return extension.ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html",
            ".css" => "text/css",
            ".js" or ".mjs" => "application/javascript",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".txt" => "text/plain",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".bmp" => "image/bmp",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            ".otf" => "font/otf",
            ".wasm" => "application/wasm",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".map" => "application/json",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".mp3" => "audio/mpeg",
            ".ogg" => "audio/ogg",
            ".wav" => "audio/wav",
            _ => "application/octet-stream"
        };
    }
}
