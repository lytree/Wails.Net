namespace Wails.Net.Application.Security;

/// <summary>
/// 主框架导航 URL 策略：内部资源始终放行，外部 http(s) 地址受 <see cref="UrlWhitelist"/> 约束。
/// 空白名单表示未启用外部导航限制，保持既有兼容行为。
/// </summary>
public sealed class NavigationUrlPolicy
{
    /// <summary>
    /// 应用内部主机名（Windows/Android 资源服务器）。
    /// </summary>
    public const string WailsHost = "wails.localhost";

    /// <summary>
    /// 内部协议集合；这些协议承载应用资源或浏览器内部页面，不按外部 URL 处理。
    /// </summary>
    private static readonly HashSet<string> InternalSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "wails",
        "about",
        "data",
        "blob",
        "chrome",
        "devtools",
        "webkit",
        "ms-appx-web",
    };

    /// <summary>
    /// 允许的开发服务器来源；仅回环地址，避免把任意外部主机误当作内部资源。
    /// </summary>
    private readonly HashSet<string> _developmentOrigins = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 外部 URL 白名单；null 或没有任何模式表示不限制。
    /// </summary>
    private readonly UrlWhitelist? _allowedUrls;

    /// <summary>
    /// 构造导航策略。
    /// </summary>
    /// <param name="allowedUrls">应用级外部 URL 白名单。</param>
    /// <param name="devServerUrl">可选的前端开发服务器地址，始终视为内部来源。</param>
    public NavigationUrlPolicy(UrlWhitelist? allowedUrls, string? devServerUrl = null)
    {
        _allowedUrls = allowedUrls;
        if (Uri.TryCreate(devServerUrl, UriKind.Absolute, out var devServer)
            && (devServer.Scheme == Uri.UriSchemeHttp || devServer.Scheme == Uri.UriSchemeHttps)
            && IsLoopbackHost(devServer.Host))
        {
            _developmentOrigins.Add(GetOrigin(devServer));
        }
    }

    /// <summary>
    /// 判断 URL 是否允许在当前 WebView 主框架中导航。
    /// </summary>
    /// <param name="url">待检查的绝对或相对 URL。</param>
    /// <returns>允许返回 true；应取消导航返回 false。</returns>
    public bool IsAllowed(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        var trimmedUrl = url.Trim();
        if (HasWhitelist)
        {
            // 浏览器会把空白/反斜杠规范化为不同 URL；未编码输入不参与白名单匹配，避免解析差异绕过。
            if (trimmedUrl.Any(char.IsWhiteSpace) || trimmedUrl.Contains('\\', StringComparison.Ordinal))
            {
                return false;
            }

            // 协议相对地址会继承当前 scheme 并指向外部 authority，不能当作应用内路由。
            if (trimmedUrl.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri))
        {
            // 普通相对地址由当前页面解析，属于应用内部路由；无法识别的地址在启用白名单时拒绝。
            return !HasWhitelist || Uri.TryCreate(trimmedUrl, UriKind.Relative, out _);
        }

        if (HasWhitelist && !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (InternalSchemes.Contains(uri.Scheme))
        {
            return true;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            // 未配置白名单时保留平台原有行为；启用后未知外部协议默认拒绝。
            return !HasWhitelist || _allowedUrls!.IsAllowed(url);
        }

        if (IsInternalHttpOrigin(uri))
        {
            return true;
        }

        return !HasWhitelist || _allowedUrls!.IsAllowed(url);
    }

    /// <summary>
    /// 获取一个值，指示是否配置了非空白名单。
    /// </summary>
    public bool HasWhitelist => _allowedUrls?.Patterns.Count > 0;

    /// <summary>
    /// 判断 HTTP(S) URI 是否属于应用内部来源。
    /// </summary>
    /// <param name="uri">绝对 URI。</param>
    /// <returns>内部来源返回 true。</returns>
    public static bool IsInternalHttpUri(Uri uri)
    {
        if (string.Equals(uri.Host, WailsHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 回环地址上的开发服务器或本地 IPC 端点均属于应用内部来源，端口不受限制。
        return uri.IsLoopback;
    }

    /// <summary>
    /// 判断主机名是否为回环地址。
    /// </summary>
    private static bool IsLoopbackHost(string host)
    {
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase)
            || Uri.CheckHostName(host) == UriHostNameType.IPv6 && host == "::1";
    }

    /// <summary>
    /// 获取 URI 的来源（scheme + host + port）。
    /// </summary>
    private static string GetOrigin(Uri uri) => $"{uri.Scheme}://{uri.Authority}";

    /// <summary>
    /// 判断是否为内部 HTTP 来源，包括显式登记的开发服务器。
    /// </summary>
    private bool IsInternalHttpOrigin(Uri uri)
    {
        if (IsInternalHttpUri(uri))
        {
            return true;
        }

        return _developmentOrigins.Contains(GetOrigin(uri));
    }
}
