using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Wails.Net.Application.Bindings;
using Wails.Net.Application.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wails.Net.Application.Security;

namespace Wails.Net.Application.Transport;

/// <summary>
/// 基于 WebSocket 的双向传输层实现。
/// 对应 Wails v3 Go 版本中的 WebSocket IPC 传输。
/// 使用 HttpListener 接收 WebSocket 连接，通过 MessageProcessor 处理前端消息，
/// 并支持多客户端连接（每个窗口一个 WebSocket）。
/// </summary>
public class WebSocketTransport : ITransport, IWailsEventListener, IAssetServerTransport
{
    /// <summary>
    /// 默认监听端口起始值，若被占用则自动递增。
    /// </summary>
    public const int DefaultPortStart = 34116;

    /// <summary>
    /// WebSocket 端点路径。
    /// </summary>
    public const string WebSocketPath = "/wails/ws";

    /// <summary>
    /// Streams 双向字节流的 WebSocket 端点路径。
    /// 与 <see cref="WebSocketPath"/>（IPC 调用通道）分离，前端通过 <c>?name=&lt;流名&gt;</c> 指定目标流。
    /// 对应 Wails v3 Go 版本 <c>pkg/application/stream_server.go</c> 中 server 构建注册的真实 WebSocket 流端点。
    /// </summary>
    public const string StreamWebSocketPath = "/wails/stream/ws";

    /// <summary>
    /// Streams 端点的流名最大长度（对齐 Go 侧边界校验）。
    /// </summary>
    private const int MaxStreamNameLength = 256;

    /// <summary>
    /// HTTP 监听器。
    /// </summary>
    private HttpListener? _listener;

    /// <summary>
    /// 当前监听端口。
    /// </summary>
    public int Port { get; private set; }

    /// <summary>
    /// 绑定的基地址。
    /// </summary>
    public string BaseUrl => $"http://localhost:{Port}";

    /// <summary>
    /// WebSocket 端点完整 URL（P0-D：Server 模式事件 API 完善）。
    /// 由 <see cref="BaseUrl"/> 与 <see cref="WebSocketPath"/> 拼接而成，
    /// 供 <see cref="Application.GenerateRuntimeJs"/> 注入到 <c>window._wails.webSocketUrl</c> 标志对象，
    /// 使 Server 模式前端的 <c>@wailsnet/runtime</c>（npm 包）<c>Transport.init()</c> 能连接到正确的端点。
    /// 前端运行时 JS 主体已迁往 <c>packages/wails-net-runtime/</c>。
    /// </summary>
    public string WebSocketUrl => $"ws://localhost:{Port}{WebSocketPath}";

    /// <summary>
    /// 消息处理器实例。
    /// </summary>
    private readonly MessageProcessor _processor;

    /// <summary>
    /// 事件广播器实例。
    /// </summary>
    private readonly WebSocketBroadcaster _broadcaster;

    /// <summary>
    /// 取消令牌源。
    /// </summary>
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// 监听任务。
    /// </summary>
    private Task? _listenTask;

    /// <summary>
    /// 绑定的资源服务器实例（可为 null）。
    /// </summary>
    private Wails.Net.AssetServer.AssetServer? _assetServer;

    /// <summary>
    /// 已连接的 WebSocket 客户端任务集合：客户端 ID → 接收循环任务。
    /// </summary>
    private readonly ConcurrentDictionary<string, Task> _clientTasks = new();

    /// <summary>
    /// 每连接消息分发器集合：客户端 ID → 分发器实例（R2-3：控制通道 + 受控并发）。
    /// </summary>
    private readonly ConcurrentDictionary<string, ClientMessageDispatcher> _dispatchers = new(StringComparer.Ordinal);

    /// <summary>
    /// 传输层指标（R2-3）。
    /// </summary>
    private readonly WebSocketTransportMetrics _metrics = new();

    /// <summary>
    /// 可选日志记录器（用于记录控制消息失败、并发上限等异常）。
    /// </summary>
    private ILogger<WebSocketTransport>? _logger;

    /// <summary>
    /// 每连接最大并发调用数（R2-3 受控并发）。
    /// </summary>
    private int _maxConcurrentCallsPerConnection = 32;

    /// <summary>
    /// 是否已启动。
    /// </summary>
    public bool IsRunning { get; private set; }

    /// <summary>
    /// 获取或设置 CORS 配置选项。
    /// 设置后替换硬编码的 <c>Access-Control-Allow-Origin: *</c>，改用白名单回显。
    /// 对应主题 C：CORS 配置化。
    /// </summary>
    public CorsOptions? CorsOptions { get; set; }

    /// <summary>
    /// 获取或设置 IPC 来源校验器。
    /// 设置后在 WebSocket 升级请求时校验 Origin 是否可信，拒绝非白名单来源的连接。
    /// 对应主题 C：IpcOriginValidator 接入传输层。
    /// </summary>
    public IpcOriginValidator? OriginValidator { get; set; }

    /// <summary>
    /// 获取或设置 Server 模式请求安全闸门（P0 安全加固，对齐 Wails v3 `v3.0.0`）。
    /// 非空时启用以下策略：
    /// <list type="bullet">
    /// <item>全部请求校验 <c>Host</c> 头（loopback 绑定的 DNS rebinding 防护）；</item>
    /// <item>WebSocket 升级按「请求 Host 同源 / <see cref="IpcOptions.AllowedOrigins"/> 白名单」校验
    /// <c>Origin</c>（替代 <see cref="OriginValidator"/> 的本地源恒信任策略）；</item>
    /// <item>WebSocket 端点的非升级请求返回 405（<c>Allow: GET</c>），不回退到资源服务器。</item>
    /// </list>
    /// 由 <c>DefaultIpcTransportStrategy</c> / <c>UseServerModeTransport</c> 在 Server 模式装配；
    /// 为 null 时保持既有行为（裸构造传输层与既有单元测试不受影响）。
    /// </summary>
    public IpcRequestGuard? RequestGuard { get; set; }

    /// <summary>
    /// 获取或设置 IPC handshake token（OPT-IPC-002）。
    /// 由框架装配时注入进程级随机 token（<see cref="Wails.Net.Application.Security.IpcHandshakeToken.Current"/>），
    /// 前端通过查询参数 <c>?token=</c> 或 <c>x-wails-token</c> 头回传。
    /// 当 <see cref="RequireHandshakeToken"/> 为 true 且本值非空时，缺失或不匹配 token 的
    /// WebSocket 连接被拒绝（403）。
    /// </summary>
    public string? HandshakeToken { get; set; }

    /// <summary>
    /// 获取或设置是否要求 handshake token 校验（默认 true）。
    /// 裸构造传输层且 <see cref="HandshakeToken"/> 为 null 时不强制校验，保持低层 API 与测试兼容；
    /// 框架装配路径会注入 token，从而默认启用校验。
    /// </summary>
    public bool RequireHandshakeToken { get; set; } = true;

    /// <summary>
    /// handshake token 查询参数 / 请求头名称。
    /// 与前端 <c>@wailsnet/runtime</c> 保持一致（WebSocket 用查询参数，HTTP 用同名头）。
    /// </summary>
    public const string HandshakeTokenQuery = "token";

    /// <summary>
    /// 获取或设置每连接最大并发调用数（默认 32）。
    /// 控制消息（cancel 等）不受此限制，确保取消指令总能被处理。
    /// 对应 IpcOptions.MaxConcurrentCallsPerConnection。
    /// </summary>
    public int MaxConcurrentCallsPerConnection
    {
        get => _maxConcurrentCallsPerConnection;
        set => _maxConcurrentCallsPerConnection = value > 0 ? value : 32;
    }

    /// <summary>
    /// 获取传输层指标（R2-3）。线程安全。
    /// </summary>
    public WebSocketTransportMetrics Metrics => _metrics;

    /// <summary>
    /// 设置日志记录器（DI 装配时由 <c>UseServerModeTransport</c> 注入）。
    /// </summary>
    public ILogger<WebSocketTransport>? Logger
    {
        get => _logger;
        set => _logger = value;
    }

    /// <summary>
    /// 使用指定的消息处理器和事件广播器构造 WebSocketTransport 实例。
    /// </summary>
    /// <param name="processor">消息处理器。</param>
    /// <param name="broadcaster">事件广播器。</param>
    public WebSocketTransport(MessageProcessor processor, WebSocketBroadcaster broadcaster)
    {
        _processor = processor;
        _broadcaster = broadcaster;
    }

    /// <summary>
    /// 返回前端 JS 客户端代码（占位实现；实际运行时 JS 已迁往 npm 包 @wailsnet/runtime，本方法仅保留用于诊断输出）。
    /// </summary>
    /// <returns>JS 客户端代码字符串。</returns>
    public string JSClient()
    {
        return $"// Wails.Net WebSocket Transport Client, endpoint: ws://localhost:{Port}{WebSocketPath}";
    }

    /// <summary>
    /// 启动 WebSocket 传输服务器。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示启动操作的异步任务。</returns>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return;
        }

        _listener = new HttpListener();

        // 查找可用端口
        Port = FindAvailablePort(DefaultPortStart);
        _listener.Prefixes.Add($"{BaseUrl}/");

        _listener.Start();
        IsRunning = true;

        // 启动消息处理器
        _processor.Start();

        // 启动后台监听循环
        _listenTask = ListenLoopAsync(_cts.Token);

        await Task.CompletedTask;
    }

    /// <summary>
    /// 停止 WebSocket 传输服务器。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示停止操作的异步任务。</returns>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!IsRunning)
        {
            return;
        }

        _cts.Cancel();
        _listener?.Stop();

        if (_listenTask is not null)
        {
            await _listenTask;
            _listenTask = null;
        }

        // 等待所有客户端任务完成
        await Task.WhenAll(_clientTasks.Values);
        _clientTasks.Clear();

        await _processor.StopAsync();
        await _broadcaster.StopAsync();

        IsRunning = false;
    }

    /// <summary>
    /// 处理前端传入的事件通知（实现 IWailsEventListener）。
    /// 将事件广播到所有连接的 WebSocket 客户端。
    /// </summary>
    /// <param name="eventName">事件名称。</param>
    /// <param name="data">事件数据。</param>
    /// <param name="senderWindowId">事件来源窗口 ID，可为 null（应用级事件）。</param>
    /// <param name="targetWindowId">定向目标窗口 ID（OPT-EVENT-002）；null 表示广播。</param>
    public void NotifyEvent(string eventName, object? data, uint? senderWindowId = null, uint? targetWindowId = null)
    {
        _broadcaster.BroadcastEvent(eventName, data, senderWindowId, targetWindowId);
    }

    /// <summary>
    /// 将资源服务器绑定到当前传输层（实现 IAssetServerTransport）。
    /// 传输层在收到非 WebSocket 端点的 HTTP 请求时，将请求转发给 AssetServer 处理。
    /// </summary>
    /// <param name="assetServer">Wails 内部资源服务器实例。</param>
    public void ServeAssets(Wails.Net.AssetServer.AssetServer assetServer)
    {
        _assetServer = assetServer;
    }

    /// <summary>
    /// HTTP 请求监听循环。
    /// 根据请求路径决定升级为 WebSocket 连接还是转发给资源服务器。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示监听操作的异步任务。</returns>
    private async Task ListenLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _listener?.IsListening == true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (HttpListenerException)
            {
                break; // 监听器已停止（Windows 上的上报形式）
            }
            catch (ObjectDisposedException)
            {
                // Linux 上 Stop()/Close() 会让挂起的 GetContextAsync 以
                // ObjectDisposedException 结束（Windows 抛 HttpListenerException）。
                // 这是正常关闭路径，向上冒泡会让 StopAsync 抛异常，调用方误判为停止失败。
                // 本类的监听器只在停止/释放时关闭。
                break;
            }
            catch (InvalidOperationException) when (cancellationToken.IsCancellationRequested)
            {
                break; // 部分平台上监听器停止后抛 "Listener was stopped"
            }

            // 并发处理请求
            _ = Task.Run(() => HandleRequestAsync(context, cancellationToken), cancellationToken);
        }
    }

    /// <summary>
    /// 处理单个 HTTP 请求。
    /// 若为 WebSocket 升级请求则建立 WebSocket 连接，否则转发给资源服务器。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示处理操作的异步任务。</returns>
    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        var response = context.Response;

        // P0 安全加固：loopback 绑定时拒绝非 localhost / IP 字面量 / 绑定主机 / 白名单的 Host 头，
        // 防止 DNS rebinding 页面通过同源判定（对齐 Wails v3 v3.0.0 host_guard_server.go）。
        if (RequestGuard is { } hostGuard && !hostGuard.IsHostAllowed(request))
        {
            await WriteTextResponseAsync(
                response, 403, "403 Forbidden: Host not allowed", cancellationToken);
            return;
        }

        // 添加 CORS 响应头（使用 CorsOptions 若已设置，否则回退到默认 *）
        ApplyCorsHeaders(request, response);

        // 处理 OPTIONS 预检请求
        if (string.Equals(request.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 204;
            response.Close();
            return;
        }

        var path = request.Url?.AbsolutePath ?? "/";

        // WebSocket 升级请求
        if (string.Equals(request.Headers["Upgrade"], "websocket", StringComparison.OrdinalIgnoreCase))
        {
            // Streams 双向字节流端点：与 /wails/ws（IPC 通道）分流处理，
            // 不影响既有 IPC WebSocket 行为与资源回退逻辑。
            if (string.Equals(path, StreamWebSocketPath, StringComparison.Ordinal))
            {
                await HandleStreamWebSocketAsync(context, cancellationToken);
                return;
            }

            // IPC 来源校验：
            // - 已装配 Server 模式闸门时按「请求 Host 同源 / AllowedOrigins 白名单」严格校验；
            // - 否则保持既有 IpcOriginValidator 行为（本地源恒允许）。
            var originAllowed = RequestGuard is { } originGuard
                ? originGuard.IsWebSocketOriginAllowed(request)
                : OriginValidator is null || OriginValidator.Validate(request.Headers["Origin"]);

            if (!originAllowed)
            {
                response.StatusCode = 403;
                response.Close();
                return;
            }

            // IPC handshake token 校验（OPT-IPC-002）：
            // 当框架注入了 token（HandshakeToken 非空）且 RequireHandshakeToken=true 时，
            // 连接必须携带匹配的 token（查询参数 ?token= 或 x-wails-token 头），否则拒绝。
            if (RequireHandshakeToken && !string.IsNullOrEmpty(HandshakeToken))
            {
                var suppliedToken = request.QueryString[HandshakeTokenQuery] ?? request.Headers[IpcProtocol.HandshakeTokenHeader];
                if (!string.Equals(suppliedToken, HandshakeToken, StringComparison.Ordinal))
                {
                    response.StatusCode = 403;
                    response.Close();
                    return;
                }
            }

            await HandleWebSocketAsync(context, cancellationToken);
            return;
        }

        // P0 安全加固：WebSocket 端点的非升级请求返回 405（Allow: GET），
        // 不再回退到资源服务器（对齐 Wails v3 仅允许升级语义）。
        if (RequestGuard is not null &&
            (string.Equals(path, WebSocketPath, StringComparison.Ordinal) ||
             string.Equals(path, StreamWebSocketPath, StringComparison.Ordinal)))
        {
            await WriteTextResponseAsync(
                response, 405, "405 Method Not Allowed", cancellationToken, allow: "GET");
            return;
        }

        // 资源请求：转发给 AssetServer
        if (_assetServer is not null)
        {
            await _assetServer.ServeHttpAsync(context, cancellationToken);
            return;
        }

        // 无资源服务器时返回 404
        response.StatusCode = 404;
        response.ContentType = "text/plain; charset=utf-8";
        var body = Encoding.UTF8.GetBytes($"404 Not Found: {path}");
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body, cancellationToken);
        response.Close();
    }

    /// <summary>
    /// 处理 WebSocket 连接：接收客户端消息并处理。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示处理操作的异步任务。</returns>
    private async Task HandleWebSocketAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        HttpListenerWebSocketContext? wsContext = null;
        try
        {
            wsContext = await context.AcceptWebSocketAsync(subProtocol: null);
        }
        catch (WebSocketException ex)
        {
            // WebSocket 升级失败：客户端未按协议握手，记录后放弃该连接。
            _logger?.LogWarning(ex, "WebSocket 升级失败，已放弃该连接");
            return;
        }

        var webSocket = wsContext.WebSocket;
        var clientId = _broadcaster.AddClient(webSocket);

        // R2-3：每连接创建独立消息分发器（控制通道 + 受控并发）。
        var dispatcher = new ClientMessageDispatcher(
            clientId,
            _maxConcurrentCallsPerConnection,
            _processor,
            _broadcaster,
            _metrics,
            null /* per-dispatcher logger; 后续接入 ILoggerFactory */);
        _dispatchers[clientId] = dispatcher;

        try
        {
            // 创建绑定到当前 cancellationToken 的接收循环任务
            var receiveTask = ReceiveLoopAsync(clientId, webSocket, dispatcher, cancellationToken);
            _clientTasks[clientId] = receiveTask;

            await receiveTask;
        }
        finally
        {
            // R2-3：先释放 dispatcher（不再接受新的派发），再等待 mailbox 排空。
            if (_dispatchers.TryRemove(clientId, out var d))
            {
                await d.DrainAsync().ConfigureAwait(false);
                d.Dispose();
            }
            await _broadcaster.RemoveClientAsync(clientId);
            _clientTasks.TryRemove(clientId, out _);
            webSocket.Dispose();
        }
    }

    /// <summary>
    /// 处理 Streams 双向字节流的 WebSocket 连接。
    /// 校验来源（<see cref="IsStreamOriginAllowed"/>）与流名后升级连接，
    /// 并把 socket 独占交给 <c>Application.Streams</c>（StreamManager）承载读写。
    /// 对应 Wails v3 Go 版本 <c>pkg/application/stream_server.go</c> 中 server 构建的流 WebSocket 服务。
    /// </summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示处理操作的异步任务。</returns>
    private async Task HandleStreamWebSocketAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        var response = context.Response;

        // 来源校验：请求 host 恒允许，跨源默认拒绝（403）。
        // 复用既有传输层 OriginValidator（本地源恒允许 + 白名单）；未装配时回退到同源判定。
        if (!IsStreamOriginAllowed(request))
        {
            response.StatusCode = 403;
            response.Close();
            return;
        }

        // 流名来自查询参数 ?name=...；HttpListener 已对查询字符串做百分号解码。
        // 名称为空或超过 256 字符 → 400（对齐 Go 侧边界校验）。
        var name = request.QueryString["name"];
        if (string.IsNullOrEmpty(name) || name.Length > MaxStreamNameLength)
        {
            response.StatusCode = 400;
            response.ContentType = "text/plain; charset=utf-8";
            var badBody = Encoding.UTF8.GetBytes("400 Bad Request: invalid stream name");
            response.ContentLength64 = badBody.Length;
            await response.OutputStream.WriteAsync(badBody, cancellationToken).ConfigureAwait(false);
            response.Close();
            return;
        }

        // streams == nil（未启用 Streams 子系统）→ 503（对齐 Go：streams==nil → 503）。
        var streams = Application.Get()?.Streams;
        if (streams is null)
        {
            response.StatusCode = 503;
            response.ContentType = "text/plain; charset=utf-8";
            var unavailableBody = Encoding.UTF8.GetBytes("503 Service Unavailable: streams not enabled");
            response.ContentLength64 = unavailableBody.Length;
            await response.OutputStream.WriteAsync(unavailableBody, cancellationToken).ConfigureAwait(false);
            response.Close();
            return;
        }

        HttpListenerWebSocketContext? wsContext;
        try
        {
            wsContext = await context.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // 升级失败（客户端异常断开），按正常断开处理。
            response.StatusCode = 400;
            response.Close();
            return;
        }

        var socket = wsContext.WebSocket;
        // 注意：服务端（HttpListener 升级得到）的 WebSocket 抽象类型不暴露 Options，
        // 无法设置 KeepAliveInterval，沿用平台默认心跳；保活由客户端 ping 维持。

        // 注意（任务约束 6）：socket 交出后由 StreamManager 独占读写，
        // 传输层不再注册广播器与接收循环，也不在其后重复关闭/释放该 socket。
        try
        {
            await streams.HandleWebSocketAsync(socket, name, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 应用停止或调用取消：正常断开，不记录为错误。
        }
        catch (IOException)
        {
            // 网络中断：正常断开，不记录为错误。
        }
        catch (WebSocketException)
        {
            // WebSocket 异常断开：正常断开，不记录为错误。
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "处理流 \"{Name}\" 的 WebSocket 会话时发生未处理异常", name);
        }
    }

    /// <summary>
    /// 判定 Streams 端点的请求来源是否允许。
    /// 对齐 Go 简化策略：请求 host 恒允许，跨源默认拒绝（403）。
    /// 若传输层已装配 <see cref="OriginValidator"/> 则复用其白名单校验；
    /// 否则回退到「Origin 为空（非浏览器跨源上下文 / 同进程客户端）或与请求 host 同源」。
    /// 对应 Wails v3 Go 版本 <c>pkg/application/stream_server.go</c> 的 origin 校验逻辑。
    /// </summary>
    /// <param name="request">HTTP 请求。</param>
    /// <returns>若允许返回 true；否则返回 false。</returns>
    private bool IsStreamOriginAllowed(HttpListenerRequest request)
    {
        var origin = request.Headers["Origin"];

        // 无 Origin：非浏览器跨源上下文，请求 host 恒允许。
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        // P0 安全加固：已装配 Server 模式闸门时按「请求 Host 同源 / 白名单」严格校验。
        if (RequestGuard is { } guard)
        {
            return guard.IsWebSocketOriginAllowed(origin, request.Headers["Host"]);
        }

        // 复用既有传输层来源校验（本地源恒允许 + 白名单）。
        if (OriginValidator is { } validator)
        {
            return validator.Validate(origin);
        }

        // 回退：仅允许与请求 host 同源。
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
        {
            return false;
        }

        var host = request.Url?.Host;
        return host is not null
            && string.Equals(originUri.Host, host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// WebSocket 接收循环：持续接收客户端消息并处理。
    /// </summary>
    /// <param name="clientId">客户端 ID。</param>
    /// <param name="webSocket">WebSocket 连接。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示接收循环的异步任务。</returns>
    private async Task ReceiveLoopAsync(string clientId, WebSocket webSocket, ClientMessageDispatcher dispatcher, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        var messageBuilder = new StringBuilder();

        while (!cancellationToken.IsCancellationRequested && webSocket.State == WebSocketState.Open)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await webSocket.ReceiveAsync(
                    new ArraySegment<byte>(buffer),
                    cancellationToken);
            }
            catch (WebSocketException)
            {
                break; // 客户端异常断开
            }
            catch (OperationCanceledException)
            {
                break; // 取消
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            // 累积消息片段
            messageBuilder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));

            if (!result.EndOfMessage)
            {
                continue;
            }

            var messageText = messageBuilder.ToString();
            messageBuilder.Clear();

            // R2-3：仅解析 + 分窗映射留在接收循环；后续处理通过 dispatcher
            // 派发到后台，接收循环立即回到 ReceiveAsync，
            // 确保 cancel/ping 等控制消息不会被长调用阻塞读取。
            DispatchMessage(clientId, messageText, dispatcher);
        }
    }

    /// <summary>
    /// 解析单条消息并根据类型选择控制通道或调用通道派发。
    /// </summary>
    private void DispatchMessage(string clientId, string messageText, ClientMessageDispatcher dispatcher)
    {
        var message = _processor.ParseMessage(messageText);
        if (message is null)
        {
            _ = SendParseErrorAsync(clientId);
            return;
        }

        // 建立客户端 → 窗口映射（§2.5 卫生项）：首条携带 windowId 的消息即握手，
        // 供事件真定向（OPT-EVENT-002）过滤发送目标。
        if (message.WindowId is { } windowId)
        {
            _broadcaster.SetClientWindow(clientId, windowId);
        }

        if (IsControlMessageType(message.Type))
        {
            dispatcher.DispatchControl(message);
        }
        else
        {
            dispatcher.DispatchCall(message);
        }
    }

    /// <summary>
    /// 判断消息类型是否为控制类（cancel 等）。
    /// 控制消息走独立通道，不占用调用并发槽位，确保长调用期间也能被及时处理。
    /// </summary>
    private static bool IsControlMessageType(string type)
    {
        if (string.IsNullOrEmpty(type))
        {
            return false;
        }

        var dotIndex = type.IndexOf('.');
        var baseType = dotIndex > 0 ? type[..dotIndex] : type;
        return baseType == MessageProcessor.MessageTypes.Cancel;
    }

    /// <summary>
    /// 发送解析失败错误响应（异步非阻塞）。
    /// </summary>
    private async Task SendParseErrorAsync(string clientId)
    {
        var errorJson = JsonSerializer.Serialize(new
        {
            type = "error",
            error = "无法解析消息"
        }, JsonOptions.DefaultSerializerOptions);
        await _broadcaster.SendToClientAsync(clientId, errorJson).ConfigureAwait(false);
    }


    /// <summary>
    /// 写入纯文本错误响应（供 P0 安全加固的 403/405 分支使用）。
    /// </summary>
    /// <param name="response">HTTP 响应。</param>
    /// <param name="statusCode">HTTP 状态码。</param>
    /// <param name="message">响应正文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="allow">可选的 <c>Allow</c> 响应头（405 时使用）。</param>
    private static async Task WriteTextResponseAsync(
        HttpListenerResponse response,
        int statusCode,
        string message,
        CancellationToken cancellationToken,
        string? allow = null)
    {
        if (allow is not null)
        {
            response.Headers["Allow"] = allow;
        }

        response.StatusCode = statusCode;
        response.ContentType = "text/plain; charset=utf-8";
        var body = Encoding.UTF8.GetBytes(message);
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 应用 CORS 响应头。
    /// 若设置了 <see cref="CorsOptions"/>，使用白名单回显 Origin（仅允许的 Origin 返回）；
    /// 否则回退到默认的通配符 <c>*</c>（向后兼容）。
    /// 对应主题 C：CORS 配置化，替代硬编码的 <c>Access-Control-Allow-Origin: *</c>。
    /// </summary>
    /// <param name="request">HTTP 请求对象，用于读取 Origin 头。</param>
    /// <param name="response">HTTP 响应对象。</param>
    private void ApplyCorsHeaders(HttpListenerRequest request, HttpListenerResponse response)
    {
        var origin = request.Headers["Origin"];

        if (CorsOptions is { Enabled: true } cors)
        {
            var allowedOrigin = cors.ResolveAllowedOrigin(origin);
            if (allowedOrigin is not null)
            {
                response.Headers["Access-Control-Allow-Origin"] = allowedOrigin;
                response.Headers["Access-Control-Allow-Methods"] = cors.AllowedMethods;
                response.Headers["Access-Control-Allow-Headers"] = cors.AllowedHeaders;
                if (cors.AllowCredentials)
                {
                    response.Headers["Access-Control-Allow-Credentials"] = "true";
                }
                response.Headers["Access-Control-Max-Age"] = cors.MaxAgeSeconds.ToString();
            }
            return;
        }

        // 回退：默认通配符（向后兼容）
        response.Headers["Access-Control-Allow-Origin"] = "*";
    }

    /// <summary>
    /// 从指定起始端口查找可用端口。
    /// </summary>
    /// <param name="startPort">起始端口。</param>
    /// <returns>可用的端口号。</returns>
    private static int FindAvailablePort(int startPort)
    {
        // Windows 上连接未监听的 localhost 端口可能触发多次重试。
        // 一次读取监听快照，仅在平台无法提供快照时回退到连接检查。
        HashSet<int>? occupied = null;
        try
        {
            occupied = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Where(ep => IPAddress.IsLoopback(ep.Address) || ep.Address.Equals(IPAddress.Any)
                    || ep.Address.Equals(IPAddress.IPv6Any))
                .Select(ep => ep.Port).ToHashSet();
        }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException
            or PlatformNotSupportedException or System.Net.Sockets.SocketException)
        {
            System.Diagnostics.Trace.TraceInformation("无法读取 TCP 监听列表：{0}", ex.Message);
        }
        for (var port = startPort; port < startPort + 1000; port++)
        {
            if (!(occupied?.Contains(port) ?? IsPortInUse(port)))
            {
                return port;
            }
        }

        return startPort; // 回退
    }

    /// <summary>
    /// 检查指定端口是否被占用。
    /// </summary>
    /// <param name="port">端口号。</param>
    /// <returns>如果端口被占用则返回 true。</returns>
    private static bool IsPortInUse(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            client.Connect("localhost", port);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
