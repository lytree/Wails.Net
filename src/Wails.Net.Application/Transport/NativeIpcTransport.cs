using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Wails.Net.Application.Bindings;
using Wails.Net.Application.Windows;

namespace Wails.Net.Application.Transport;

/// <summary>
/// 原生 IPC 传输层默认实现（P0-C2）。
/// 通过 WebView 原生 postMessage 通道收发消息，避免 HTTP 协议栈开销。
/// <para>
/// 与平台 scheme 请求路径并存：
/// <list type="bullet">
/// <item>小消息（&lt; 512KB）：走原生 postMessage，低延迟。</item>
/// <item>大消息（&gt;= 512KB）：前端回退到 scheme <c>POST /wails/message</c>（单次发送，RH-IPC-04 已取消分块协议）。</item>
/// </list>
/// </para>
/// <para>
/// 实现策略：
/// <list type="number">
/// <item>窗口创建时由平台 <c>IPlatformApp</c> 调用 <see cref="RegisterWindow"/> 注册平台实现。</item>
/// <item>注册过程会调用 <c>impl.SetNativeMessageHandler</c> 安装消息路由回调。</item>
/// <item>前端通过 <c>window.chrome.webview.postMessage(jsonStr)</c> 发送消息。</item>
/// <item>平台实现接收消息并调用注册的回调（<see cref="HandleIncomingAsync"/>）。</item>
/// <item>回调将消息委托给 <see cref="MessageProcessor"/> 处理，响应通过 <see cref="PostToWindowAsync"/> 回推。</item>
/// <item>事件广播（<see cref="IWailsEventListener.NotifyEvent"/>）通过同一通道推送到所有窗口。</item>
/// </list>
/// </para>
/// </summary>
public sealed class NativeIpcTransport : INativeIpcTransport, IAsyncWailsEventListener
{
    /// <summary>
    /// 消息处理器实例。
    /// </summary>
    private readonly MessageProcessor _processor;

    /// <summary>
    /// 按窗口 ID 索引的平台实现实例。
    /// </summary>
    private readonly ConcurrentDictionary<uint, INativeIpcEndpoint> _windowImpls = new();
    internal Action? OnReady { get; init; }
    private readonly object _registrationLock = new();
    private readonly Dictionary<uint, Page> _pages = [];

    private sealed class Page
    {
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? Challenge { get; set; }
        internal bool Started { get; set; }
    }

    /// <inheritdoc />
    public Task WaitForIpcReadyAsync(uint windowId, CancellationToken cancellationToken = default)
    {
        lock (_registrationLock)
        {
            if (!_pages.TryGetValue(windowId, out var page))
                throw new InvalidOperationException($"窗口 {windowId} 未注册原生 IPC 端点。");
            return page.Ready.Task.WaitAsync(cancellationToken);
        }
    }

    /// <inheritdoc />
    public void BeginNavigation(uint windowId)
    {
        lock (_registrationLock)
        {
            if (!_pages.TryGetValue(windowId, out var page)) return;
            // 首次加载前即可等待，新导航则不能沿用旧页面的应答。
            if (page.Started || page.Challenge is not null)
            {
                page.Ready.TrySetCanceled();
                _pages[windowId] = page = new Page();
            }
            page.Started = true;
        }
    }

    private sealed class WindowEndpoint(IWebviewWindowImpl window) : INativeIpcEndpoint
    {
        public string GetURL() => window.GetURL();
        public void SetNativeMessageHandler(Func<string, Task>? callback) => window.SetNativeMessageHandler(callback);
        public Task PostNativeMessageAsync(string message) => window.PostNativeMessageAsync(message);
    }

    /// <summary>
    /// 每窗口有序事件投递队列（事件投递硬化 P0-1，对应 Wails v3 PR #5934）。
    /// <para>
    /// 事件此前以 fire-and-forget 方式 <c>_ = PostToWindowAsync(...)</c> 发出，同一窗口的
    /// 多次投递可能在 Task 调度上交错、乱序。改由本队列保证「每窗口 FIFO」：入队顺序
    /// 即前端接收顺序；队列满时阻塞生产者（实际为 <see cref="Events.EventMailbox{T}"/> 的
    /// 排空任务），形成有界背压。
    /// </para>
    /// </summary>
    private readonly PerWindowEventQueue _eventQueue;

    /// <summary>
    /// 使用指定消息处理器构造 <see cref="NativeIpcTransport"/> 实例。
    /// </summary>
    /// <param name="processor">消息处理器实例，用于解析与路由 IPC 消息。</param>
    /// <param name="logger">可选日志记录器。</param>
    /// <param name="eventQueueCapacity">每窗口事件队列容量；&lt;= 0 时取默认值。</param>
    public NativeIpcTransport(
        MessageProcessor processor,
        ILogger<NativeIpcTransport>? logger = null,
        int eventQueueCapacity = PerWindowEventQueue.DefaultCapacity)
    {
        _processor = processor ?? throw new ArgumentNullException(nameof(processor));
        _eventQueue = new PerWindowEventQueue(eventQueueCapacity, logger);
    }

    /// <inheritdoc />
    public bool SupportsBinary => OperatingSystem.IsWindows();

    /// <inheritdoc />
    public int RegisteredWindowCount => _windowImpls.Count;

    /// <summary>
    /// 注册窗口与其平台实现。
    /// <para>
    /// 注册过程会调用 <paramref name="impl"/> 的 <c>SetNativeMessageHandler</c>，
    /// 将 <see cref="HandleIncomingAsync"/> 安装为消息回调。
    /// 之后前端通过原生 postMessage 发送的消息会自动路由到 <see cref="MessageProcessor"/>。
    /// </para>
    /// </summary>
    /// <param name="windowId">窗口 ID。</param>
    /// <param name="impl">平台特定的窗口实现（必须支持原生 postMessage 接收）。</param>
    public void RegisterWindow(uint windowId, IWebviewWindowImpl impl)
    {
        ArgumentNullException.ThrowIfNull(impl);
        RegisterEndpoint(windowId, new WindowEndpoint(impl));
    }

    /// <inheritdoc />
    public void RegisterEndpoint(uint windowId, INativeIpcEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        lock (_registrationLock)
        {
            if (_windowImpls.TryGetValue(windowId, out var previous))
                previous.SetNativeMessageHandler(null);
            _windowImpls[windowId] = endpoint;
            if (_pages.Remove(windowId, out var old)) old.Ready.TrySetCanceled();
            _pages[windowId] = new Page();
            try
            {
                endpoint.SetNativeMessageHandler(message => ProcessIncomingAsync(windowId, endpoint, message));
            }
            catch
            {
                _windowImpls.TryRemove(windowId, out _);
                if (_pages.Remove(windowId, out var failed)) failed.Ready.TrySetCanceled();
                throw;
            }
        }
    }

    /// <inheritdoc />
    public void UnregisterWindow(uint windowId)
    {
        lock (_registrationLock)
        {
            if (_pages.Remove(windowId, out var page)) page.Ready.TrySetCanceled();
            if (_windowImpls.TryRemove(windowId, out var impl)) impl.SetNativeMessageHandler(null);
            _ = _eventQueue.CloseWindowAsync(windowId);
        }
    }

    /// <inheritdoc />
    public async Task PostToWindowAsync(uint windowId, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!_windowImpls.TryGetValue(windowId, out var impl))
        {
            return;
        }

        await impl.PostNativeMessageAsync(message);
    }

    /// <summary>
    /// 接收前端消息并转发到 <see cref="MessageProcessor"/>，将响应回推到前端。
    /// <para>
    /// 由 <c>IWebviewWindowImpl.SetNativeMessageHandler</c> 注册的回调调用。
    /// 调用方应在平台原生消息事件（如 WebView2 <c>WebMessageReceived</c>）中调用本方法。
    /// </para>
    /// </summary>
    /// <param name="windowId">来源窗口 ID。</param>
    /// <param name="message">前端发送的原始 JSON 字符串。</param>
    /// <returns>表示处理操作的异步任务。</returns>
    public async Task HandleIncomingAsync(uint windowId, string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (_windowImpls.TryGetValue(windowId, out var source))
            await ProcessIncomingAsync(windowId, source, message);
    }

    private async Task ProcessIncomingAsync(uint windowId, INativeIpcEndpoint source, string message)
    {
        if (!_windowImpls.TryGetValue(windowId, out var initial) || !ReferenceEquals(initial, source)) return;
        // GetURL 可能跨 UI 线程调度，不能在持有注册锁时访问原生控制器。
        var origin = ResolveOriginFromPlatform(source);
        Page? page;
        string? challenge = null;
        lock (_registrationLock)
        {
            if (!_windowImpls.TryGetValue(windowId, out var registered) || !ReferenceEquals(registered, source)
                || !_pages.TryGetValue(windowId, out page)) return;
            if (message == """{"type":"ipc.hello"}""")
            {
                if (origin is null) return;
                challenge = page.Challenge ??= $"{{\"type\":\"ipc.challenge\",\"id\":\"{Guid.NewGuid():N}\"}}";
            }
            else if (message.StartsWith("{\"type\":\"ipc.challenge\"", StringComparison.Ordinal))
            {
                if (message == page.Challenge && origin is not null && page.Ready.TrySetResult())
                    OnReady?.Invoke();
                return;
            }
        }
        if (challenge is not null)
        {
            await source.PostNativeMessageAsync(challenge);
            return;
        }
        var parsed = _processor.ParseMessage(message);
        if (parsed is null)
        {
            return;
        }

        // 审计 §3.3 / R0-3：传输层不再信任前端 JSON 携带的 windowId/origin。
        // WindowId：直接使用 RegisterWindow 时绑定的窗口 ID（来自平台观测），
        // 即便前端尝试伪造 windowId 也会被强制覆盖为真实来源窗口。
        // Origin：从平台 impl 的 GetURL() 解析 scheme + authority，
        // 这是 WebView 当前加载页面的真实源；前端无法跨域伪造 WebView 源。
        parsed.WindowId = windowId;
        // 无法观测页面地址时保留空来源，不接受网页自报的权限身份。
        if (origin is null && source is not WindowEndpoint) return;
        parsed.Origin = origin;

        var response = await _processor.ProcessAsync(parsed);
        if (response is null)
        {
            return;
        }

        // 将响应序列化为 JSON 并通过原生通道回推到前端
        var responseJson = JsonSerializer.Serialize(response, JsonOptions.DefaultSerializerOptions);
        lock (_registrationLock)
        {
            if (!_pages.TryGetValue(windowId, out var current) || !ReferenceEquals(current, page)) return;
        }
        await source.PostNativeMessageAsync(responseJson);
    }

    /// <summary>
    /// 从平台 impl 观测的 WebView 当前 URL 中解析出权威 Origin（scheme + authority）。
    /// <para>
    /// 审计 §3.3 / R0-3：作为 IPC 消息的 Origin 字段唯一可信来源，替代前端 JSON 自报的 origin。
    /// WebView 的 URL 由宿主应用加载（受同源策略约束），无法被前端脚本伪造为跨域值。
    /// </para>
    /// <para>
    /// 实现策略：从 <see cref="IWebviewWindowImpl.GetURL"/> 取当前 URL，
    /// 用 <see cref="Uri.GetLeftPart(UriPartial.Authority)"/> 取 scheme://host:port 段。
    /// 仅旧版窗口适配器保留解析失败后的兼容回退。
    /// </para>
    /// </summary>
    /// <param name="impl">本次消息的来源端点。</param>
    /// <returns>解析得到的 Origin；不可用时为 null。</returns>
    private static string? ResolveOriginFromPlatform(INativeIpcEndpoint impl)
    {
        try
        {
            var url = impl.GetURL();
            if (string.IsNullOrEmpty(url))
            {
                return null;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return null;
            }

            // GetLeftPart(Authority) 对 wails://app 返回 "wails://app"，
            // 对 http://localhost:34115 返回 "http://localhost:34115"。
            return uri.GetLeftPart(UriPartial.Authority);
        }
        catch
        {
            // 平台层观测失败时无法确认来源。
            return null;
        }
    }

    /// <summary>
    /// 实现 <see cref="IWailsEventListener.NotifyEvent"/>：将事件通过原生 postMessage 推送到所有已注册窗口。
    /// <para>
    /// 与 <see cref="EventIPCTransport"/> 互斥——应用启动时二选一。
    /// 当 <c>Application.UseNativeIpc = true</c> 时，由 <see cref="NativeIpcTransport"/> 替代
    /// <see cref="EventIPCTransport"/> 作为事件广播通道。
    /// </para>
    /// </summary>
    /// <param name="eventName">事件名称。</param>
    /// <param name="data">事件数据，可为 null。</param>
    /// <param name="senderWindowId">事件来源窗口 ID，可为 null（应用级事件）。
    /// 包含在事件载荷 <see cref="EventPayload.SenderWindowId"/> 中推送到前端，
    /// 使前端可识别事件发起方。</param>
    /// <summary>
    /// 通知事件：将事件通过原生 postMessage 推送到已注册窗口。
    /// <para>
    /// OPT-EVENT-002：<paramref name="targetWindowId"/> 非 null 时仅推送到目标窗口，
    /// 其他窗口不收到（跨窗口定向事件）；null 时广播到所有已注册窗口。
    /// </para>
    /// </summary>
    /// <param name="eventName">事件名称。</param>
    /// <param name="data">事件数据，可为 null。</param>
    /// <param name="senderWindowId">事件来源窗口 ID，可为 null（应用级事件）。</param>
    /// <param name="targetWindowId">定向目标窗口 ID；null 表示广播。</param>
    public void NotifyEvent(string eventName, object? data, uint? senderWindowId = null, uint? targetWindowId = null)
        => NotifyEventAsync(eventName, data, senderWindowId, targetWindowId).AsTask().GetAwaiter().GetResult();

    /// <summary>异步等待事件入队，对应 Wails v3 原生 IPC 事件投递。</summary>
    public async ValueTask NotifyEventAsync(string eventName, object? data, uint? senderWindowId = null, uint? targetWindowId = null)
    {
        if (_windowImpls.IsEmpty)
        {
            return;
        }

        // 构造事件消息：{ type: "event", name, data, senderWindowId }
        // 前端通过 __wailsNative.onMessage 接收，按 type 分发到事件监听器
        // P1-2：包含 senderWindowId 使前端可识别事件来源窗口
        // OPT-EVENT-002：包含 targetWindowId 使前端可识别定向事件（前端不强制过滤，仅透传）
        var payload = new EventPayload(eventName, data, senderWindowId, targetWindowId);
        var json = JsonSerializer.Serialize(payload, JsonOptions.DefaultSerializerOptions);

        // OPT-EVENT-002：定向事件仅推送目标窗口；广播则推送所有已注册窗口。
        // 事件投递硬化 P0-1（对应 Wails v3 PR #5934）：投递统一进入目标窗口的有序队列，
        // 由每窗口单消费者按 FIFO 串行调用 PostNativeMessageAsync，保证同窗口事件不乱序。
        if (targetWindowId is not null)
        {
            var target = targetWindowId.Value;
            if (_windowImpls.TryGetValue(target, out var endpoint))
            {
                await EnqueueAsync(target, endpoint).ConfigureAwait(false);
            }
            return;
        }

        foreach (var (id, endpoint) in _windowImpls)
        {
            await EnqueueAsync(id, endpoint).ConfigureAwait(false);
        }

        // 队列等待期间可能发生替换，旧页面的消息不能投递到新页面。
        async ValueTask EnqueueAsync(uint id, INativeIpcEndpoint endpoint)
        {
            Page? page;
            lock (_registrationLock)
            {
                if (!_windowImpls.TryGetValue(id, out var current) || !ReferenceEquals(current, endpoint)
                    || !_pages.TryGetValue(id, out page)) return;
            }
            await _eventQueue.EnqueueAsync(id, () =>
            {
                lock (_registrationLock)
                {
                    if (!_pages.TryGetValue(id, out var current) || !ReferenceEquals(current, page))
                        return Task.CompletedTask;
                }
                return endpoint.PostNativeMessageAsync(json);
            }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 事件推送载荷。
    /// </summary>
    private sealed class EventPayload
    {
        /// <summary>消息类型，固定为 "event"。</summary>
        public string Type => "event";

    /// <summary>事件名称。</summary>
    public string Name { get; }

    /// <summary>事件数据。</summary>
    public object? Data { get; }

    /// <summary>
    /// 事件来源窗口 ID，可为 null（应用级事件）。
    /// 对应 Wails v3 Go 版本 CustomEvent.Sender 字段语义。
    /// </summary>
    public uint? SenderWindowId { get; }

    /// <summary>
    /// 定向目标窗口 ID（OPT-EVENT-002），可为 null（广播）。
    /// 透传给前端供识别，前端对定向事件的过滤由发送方（后端）保证。
    /// </summary>
    public uint? TargetWindowId { get; }

    public EventPayload(string name, object? data, uint? senderWindowId, uint? targetWindowId = null)
    {
        Name = name;
        Data = data;
        SenderWindowId = senderWindowId;
        TargetWindowId = targetWindowId;
    }
    }
}
