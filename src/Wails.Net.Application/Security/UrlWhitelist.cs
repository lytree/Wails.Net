namespace Wails.Net.Application.Security;

/// <summary>
/// URL 白名单，用于限制外部导航和资源加载。
/// 对应 Tauri v2 的 allowedUrls 安全配置。
/// </summary>
public sealed class UrlWhitelist
{
    private readonly HashSet<string> _allowedPatterns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>添加允许的 URL 模式（支持 * 通配符，如 https://*.example.com）</summary>
    public void Add(string pattern)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        _allowedPatterns.Add(pattern);
    }

    /// <summary>检查 URL 是否在白名单中</summary>
    public bool IsAllowed(string url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        foreach (var pattern in _allowedPatterns)
        {
            if (MatchesPattern(url, pattern)) return true;
        }
        return false;
    }

    /// <summary>
    /// 匹配 URL 模式。HTTP(S) 按 scheme、host、port、path、query 分段匹配，
    /// <c>*</c> 不会跨越 authority 与 path；其他协议保留整串通配符语义。
    /// </summary>
    private static bool MatchesPattern(string url, string pattern)
    {
        if (string.Equals(url, pattern, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return WildcardMatch(url, pattern);
        }

        // 不同 WebView 对反斜杠和 userinfo 的解释可能不同；白名单不接受这类歧义输入。
        if (url.Contains('\\', StringComparison.Ordinal) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var schemeEnd = pattern.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            return false;
        }

        var scheme = pattern[..schemeEnd];
        if (!string.Equals(uri.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remainder = pattern[(schemeEnd + 3)..];
        var authorityEnd = remainder.IndexOfAny(['/', '?', '#']);
        var authority = authorityEnd >= 0 ? remainder[..authorityEnd] : remainder;
        if (authority.Length == 0 || authority.Contains('@', StringComparison.Ordinal))
        {
            return false;
        }

        var hostPattern = authority;
        var portPattern = string.Empty;
        var colonIndex = authority.LastIndexOf(':');
        if (colonIndex > 0 && authority.IndexOf(':') == colonIndex)
        {
            hostPattern = authority[..colonIndex];
            portPattern = authority[(colonIndex + 1)..];
        }

        if (!WildcardMatch(uri.Host, hostPattern))
        {
            return false;
        }

        var defaultPort = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80;
        if (portPattern == "*")
        {
            // 任意端口。
        }
        else if (portPattern.Length > 0)
        {
            if (!int.TryParse(portPattern, out var allowedPort) || uri.Port != allowedPort)
            {
                return false;
            }
        }
        else if (uri.Port != defaultPort)
        {
            return false;
        }

        var pathStart = authorityEnd >= 0 ? authorityEnd : remainder.Length;
        var pathAndQuery = remainder[pathStart..];
        var queryIndex = pathAndQuery.IndexOf('?');
        if (queryIndex >= 0)
        {
            var fragmentInQuery = pathAndQuery.IndexOf('#', queryIndex + 1);
            if (fragmentInQuery >= 0)
            {
                pathAndQuery = pathAndQuery[..fragmentInQuery];
            }
        }
        else
        {
            var fragmentIndex = pathAndQuery.IndexOf('#');
            if (fragmentIndex >= 0)
            {
                pathAndQuery = pathAndQuery[..fragmentIndex];
            }
        }

        queryIndex = pathAndQuery.IndexOf('?');
        var pathPattern = queryIndex >= 0 ? pathAndQuery[..queryIndex] : pathAndQuery;
        if (pathPattern.Length == 0)
        {
            pathPattern = "/";
        }

        if (pathPattern.Contains('*'))
        {
            if (!WildcardMatch(uri.AbsolutePath, pathPattern))
            {
                return false;
            }
        }
        else if (pathPattern is not "/" and not "")
        {
            var normalizedBase = pathPattern.TrimEnd('/');
            if (!uri.AbsolutePath.Equals(normalizedBase, StringComparison.OrdinalIgnoreCase)
                && !uri.AbsolutePath.StartsWith(normalizedBase + "/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (queryIndex >= 0)
        {
            var queryPattern = pathAndQuery[queryIndex..];
            if (!WildcardMatch(uri.Query, queryPattern))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 线性通配符匹配，仅 <c>*</c> 为元字符；大小写不敏感且无正则回溯。
    /// </summary>
    private static bool WildcardMatch(string value, string pattern)
    {
        var valueIndex = 0;
        var patternIndex = 0;
        var starIndex = -1;
        var retryValueIndex = 0;

        while (valueIndex < value.Length)
        {
            if (patternIndex < pattern.Length
                && (pattern[patternIndex] == '*'
                    || char.ToLowerInvariant(pattern[patternIndex]) == char.ToLowerInvariant(value[valueIndex])))
            {
                if (pattern[patternIndex] == '*')
                {
                    starIndex = patternIndex++;
                    retryValueIndex = valueIndex;
                }
                else
                {
                    patternIndex++;
                    valueIndex++;
                }
            }
            else if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                valueIndex = ++retryValueIndex;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }

    /// <summary>获取所有允许的模式</summary>
    public IReadOnlyCollection<string> Patterns => _allowedPatterns;
}
