using Wails.Net.Application.Hosting;
using Wails.Net.Application.Security;

namespace Wails.Net.Application.Webview;

/// <summary>受限文件不进入公共 AssetServer，避免开发代理、普通 HTTP 和自报窗口名绕过授权。</summary>
internal sealed class ScopedAssetRoutes
{
    private readonly Dictionary<string, (string File, string Permission)> _files = new(StringComparer.Ordinal);
    private readonly PermissionManager _permissions;

    internal ScopedAssetRoutes(DesktopHostOptions.AssetsOptions options, PermissionManager permissions)
    {
        _permissions = permissions;
        foreach (var (alias, entry) in options.ScopedFiles)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Path);
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Permission);
            if (options.PublishedFiles.ContainsKey(alias) || alias.Split('/').Any(part => part is "" or "." or ".."
                || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))))
                throw new ArgumentException($"受限资源别名无效或已公开发布：{alias}");
            const string prefix = "asset:allow-read-";
            if (!entry.Permission.StartsWith(prefix, StringComparison.Ordinal) || entry.Permission.Length == prefix.Length
                || entry.Permission[prefix.Length..].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                throw new ArgumentException($"受限资源 {alias} 需要 asset:allow-read-* 权限。");
            var file = Path.GetFullPath(entry.Path, AppContext.BaseDirectory);
            if (!File.Exists(file)) throw new FileNotFoundException($"受限资源不存在：{alias}", file);
            _files.Add("__wails_assets/" + alias, (file, entry.Permission));
            permissions.RegisterDeclaredPermission(entry.Permission, "读取宿主授权的本地资源");
        }
    }

    internal async Task<WebviewResponse?> TryServeAsync(Application app, WebviewRequest request, string path,
        Func<string, string> mimeType, CancellationToken ct)
    {
        if (!_files.TryGetValue(path, out var entry)) return null;
        var name = app.WindowManagerSlot?.GetWindowName(request.WindowId);
        if (!_permissions.Enabled || string.IsNullOrEmpty(name) || name != request.WindowName
            || !Uri.TryCreate(request.DocumentUrl, UriKind.Absolute, out var document)
            || request.Method is not ("GET" or "HEAD"))
            return WebviewResponse.Forbidden("资源未授权");

        var origin = document.GetLeftPart(UriPartial.Authority);
        if ((origin != "app://" + name && origin is not ("http://wails.localhost" or "https://wails.localhost" or "wails://localhost"))
            || (request.Headers.TryGetValue("Origin", out var initiator) && initiator != origin)
            || (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site != "same-origin")
            || !_permissions.HasExplicitGrant(entry.Permission, name)
            || !_permissions.ValidateScopes([(entry.Permission, entry.File)], name, origin))
            return WebviewResponse.Forbidden("资源未授权");
        try
        {
            await using var stream = new FileStream(entry.File, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
            var length = stream.Length;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Accept-Ranges"] = "bytes",
                ["Cache-Control"] = "no-store",
                ["Cross-Origin-Resource-Policy"] = "same-origin",
                ["X-Content-Type-Options"] = "nosniff"
            };
            var count = length;
            var partial = request.Method == "GET" && !request.Headers.ContainsKey("If-Range")
                && request.Headers.ContainsKey("Range");
            if (partial)
            {
                var range = AssetServer.AssetServer.ParseRangeHeader(request.Headers["Range"], length);
                if (range is not { } segment)
                {
                    headers["Content-Range"] = FormattableString.Invariant($"bytes */{length}");
                    return new WebviewResponse
                    {
                        StatusCode = 416, StatusText = "Range Not Satisfiable",
                        ContentType = mimeType(path), Headers = headers, Body = []
                    };
                }
                // 各平台响应体必须物化为 byte[]，限制开放区间请求的峰值内存。
                count = Math.Min(segment.end - segment.start + 1, 8L * 1024 * 1024);
                stream.Position = segment.start;
                headers["Content-Range"] = FormattableString.Invariant($"bytes {segment.start}-{segment.start + count - 1}/{length}");
            }
            if (request.Method != "HEAD" && count > Array.MaxLength)
                return new WebviewResponse
                {
                    StatusCode = 413, StatusText = "Content Too Large",
                    ContentType = mimeType(path), Headers = headers, Body = []
                };
            headers["Content-Length"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var data = request.Method == "HEAD" ? Array.Empty<byte>() : new byte[(int)count];
            if (data.Length > 0) await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
            return new WebviewResponse
            {
                StatusCode = partial ? 206 : 200, StatusText = partial ? "Partial Content" : "OK",
                ContentType = mimeType(path), Headers = headers, Body = data
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return WebviewResponse.Forbidden("资源不可用");
        }
    }
}
