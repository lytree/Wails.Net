using AwAUI.Threading;
using AwAUI.WebView;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wails.Net.Application.Transport;
using Wails.Net.Application.Webview;
using System.Text;

namespace Wails.Net.Application.AwAUI;

// 全局处理器没有可信的窗口身份，只有每个控制器独立登记的处理器可以提供资源。
internal sealed class UnboundAssets : WebResourceHandler
{
    public override Task<WebResourceResponse?> HandleAsync(WebResourceRequest request, CancellationToken ct) =>
        Task.FromResult<WebResourceResponse?>(WebResourceResponse.FromText("Forbidden", statusCode: 403));
}

internal sealed class AwAssets(Application app, uint id, Uri source, CancellationToken closed) : WebResourceHandler
{
    private readonly WebviewRequestPipeline _pipeline = WebviewRequestPipeline.ForApplication(app);
    private readonly string _origin = source.GetLeftPart(UriPartial.Authority);

    public override async Task<WebResourceResponse?> HandleAsync(WebResourceRequest request, CancellationToken ct)
    {
        if (closed.IsCancellationRequested || request.Uri.GetLeftPart(UriPartial.Authority) != _origin ||
            (request.Headers.TryGetValue("Origin", out var origin) && origin != _origin) ||
            !WebResourceMimeTypes.TryExtractSafeRelativePath(request.Uri, "index.html", out var path))
            return WebResourceResponse.FromText("Forbidden", statusCode: 403);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, closed);
        var token = lifetime.Token;
        byte[]? body = null;
        if (request.Method == "POST")
        {
            if (origin != _origin || !path.StartsWith("wails/", StringComparison.Ordinal))
                return WebResourceResponse.FromText("Forbidden", statusCode: 403);
            if (request.ContentLength > IpcProtocol.MaxRuntimeBodyBytes)
                return WebResourceResponse.FromText("Payload Too Large", statusCode: 413);
            if (request.Content is { } content)
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int count;
                while ((count = await content.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + count > IpcProtocol.MaxRuntimeBodyBytes)
                        return WebResourceResponse.FromText("Payload Too Large", statusCode: 413);
                    buffer.Write(chunk, 0, count);
                }
                body = buffer.ToArray();
            }
        }
        else if (request.Method is not ("GET" or "HEAD"))
            return WebResourceResponse.FromText("Method Not Allowed", statusCode: 405);

        var response = await _pipeline.HandleAsync(new WebviewRequest
        {
            Method = request.Method, Path = "/" + path, Query = request.Uri.Query,
            WindowId = id, WindowName = source.Host, DocumentUrl = source.AbsoluteUri, Origin = _origin,
            Headers = request.Headers, RequestBodyBytes = body,
            RequestBody = body is null ? null : Encoding.UTF8.GetString(body)
        }, token).ConfigureAwait(false);
        var result = WebResourceResponse.FromBytes(response.Body, response.ContentType, response.StatusCode);
        if (response.Headers is not null)
            foreach (var (name, value) in response.Headers) result.AppendHeader(name, value);
        return result;
    }
}

internal sealed class AwEndpoint : INativeIpcEndpoint, IDisposable
{
    private readonly IDispatcher _dispatcher;
    private readonly ILogger<AwEndpoint> _logger;
    private readonly string _origin;
    private readonly CancellationTokenSource _closed = new();
    private readonly CancellationToken _token;
    private volatile Func<string, Task>? _receive;
    private int _disposed;
    internal WebViewController Controller { get; }
    internal CancellationToken Closed => _token;
    internal Uri Source { get; }

    internal AwEndpoint(string name, string entry, IDispatcher dispatcher, IServiceProvider services)
    {
        _dispatcher = dispatcher;
        _token = _closed.Token;
        _logger = services.GetRequiredService<ILogger<AwEndpoint>>();
        if (Uri.CheckHostName(name) != UriHostNameType.Dns || name != name.ToLowerInvariant())
            throw new ArgumentException("混合窗口名称必须是小写 DNS 主机名。", nameof(name));
        _origin = "app://" + name;
        if (string.IsNullOrWhiteSpace(entry) || entry.StartsWith("/") || entry.StartsWith("\\") ||
            !Uri.TryCreate(entry, UriKind.Relative, out _) ||
            !Uri.TryCreate(new Uri(_origin + "/"), entry, out var source) ||
            source.GetLeftPart(UriPartial.Authority) != _origin ||
            !WebResourceMimeTypes.TryExtractSafeRelativePath(source, "index.html", out _))
            throw new ArgumentException("入口页面必须位于窗口的本地源。", nameof(entry));
        Source = source;
        var options = new WebViewCreationOptions();
        options.CustomSchemes.Add(new CustomSchemeRegistration("app"));
        options.AllowedMessageOrigins.Add(_origin);
        Controller = new WebViewController(options);
        Controller.NavigationStarting += e => { if (e.Uri != Source) e.Cancel = true; };
        Controller.WebMessageReceived += Receive;
        // 上行由 Wails Runtime 识别 WebView2，AwAUI 下行使用独立的事件入口。
        Controller.AddPreloadScript("""
            window.awaui.addEventListener(json => window.__wailsNative?.onMessage(json));
            """);
    }

    private async void Receive(WebMessageReceivedEventArgs message)
    {
        if (message.SourceOrigin != _origin || Controller.Source != Source || _receive is not { } receive) return;
        try { await receive(message.Message); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception ex) { _logger.LogError(ex, "处理窗口 {Origin} 的原生 IPC 消息失败", _origin); }
    }

    public string GetURL() => Controller.Source?.AbsoluteUri ?? string.Empty;
    public void SetNativeMessageHandler(Func<string, Task>? callback) => _receive = callback;

    public async Task PostNativeMessageAsync(string message)
    {
        if (_receive is null) return;
        if (_dispatcher.CheckAccess())
        {
            Send(message);
            return;
        }

        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Post(() =>
        {
            try { Send(message); sent.TrySetResult(); }
            catch (Exception ex) { sent.TrySetException(ex); }
        });
        await sent.Task.WaitAsync(_token).ConfigureAwait(false);
    }

    private void Send(string message)
    {
        if (_receive != null && Controller.Source == Source) Controller.PostWebMessage(message);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _receive = null;
        _closed.Cancel();
        Controller.WebMessageReceived -= Receive;
        Controller.Dispose();
        _closed.Dispose();
    }
}
