using AwAUI.Threading;
using AwAUI.WebView;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wails.Net.Application.Transport;

namespace Wails.Net.Application.AwAUI;

internal sealed class AwAssets(AssetServer.AssetServer server) : WebResourceHandler
{
    public override async Task<WebResourceResponse?> HandleAsync(WebResourceRequest request, CancellationToken ct)
    {
        if (request.Uri.Scheme != "app" ||
            !WebResourceMimeTypes.TryExtractSafeRelativePath(request.Uri, "index.html", out var path))
            return WebResourceResponse.FromText("Forbidden", statusCode: 403);

        var bytes = await server.ServeAsync("/" + path, request.Uri.Host).WaitAsync(ct).ConfigureAwait(false);
        return bytes.Length == 0 ? WebResourceResponse.NotFound()
            : WebResourceResponse.FromBytes(bytes, server.GetMimeType(path));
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
