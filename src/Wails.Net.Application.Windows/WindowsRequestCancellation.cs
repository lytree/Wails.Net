using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace Wails.Net.Application.Platform;

/// <summary>
/// 单个 WebView2 的 Windows 逐请求取消（CDP <c>Fetch</c>/<c>Network</c>）。
/// 对应 Wails v3 Go 版本 <c>pkg/application/request_cancellation_windows.go</c> 中的
/// <c>windowsRequestCancellation</c> 结构及其 <c>enableSession</c>/<c>configure</c>/<c>event</c>/<c>close</c> 逻辑。
/// </summary>
/// <remarks>
/// <para>
/// 机制（与 Go 对齐）：
/// <list type="number">
/// <item>根会话命令序列：<c>Network.enable</c> → <c>Runtime.enable</c> →
/// <c>Runtime.addBinding(__wailsAssetKeepalive)</c> → <c>Page.enable</c> →
/// <c>Page.addScriptToEvaluateOnNewDocument(keepalive 脚本)</c> → <c>Fetch.enable</c> →
/// <c>Target.setAutoAttach(autoAttach, waitForDebuggerOnStart, flatten)</c>；</item>
/// <item>收到 <c>Target.attachedToTarget</c> 时为该 worker 子会话重复配置（<c>Network</c>/<c>Runtime</c>/
/// <c>Runtime.evaluate(keepalive + 嵌套 Worker 转发)</c>），随后 <c>Runtime.runIfWaitingForDebugger</c>
/// 解除暂停；解除失败时用根会话 <c>Target.detachFromTarget</c> 兜底释放；</item>
/// <item><c>Fetch.requestPaused</c> 时为该请求登记一个不可猜测的私有标识
/// （经 <c>Fetch.continueRequest</c> 注入 <see cref="RequestIdHeader"/> 请求头）后立即放行；
/// URL fragment 含 <c>&amp;__wails_keepalive=&lt;uuid&gt;</c> 时复用 keepalive 身份对应的令牌；</item>
/// <item>CDP <c>Network</c> 终态事件（<c>loadingFailed</c> 表示浏览器中止、<c>loadingFinished</c> 表示完成）
/// 按请求身份取消对应令牌，使在途请求管线（尤其是 <c>/wails/stream/poll</c> 长轮询）得以提前结束。</item>
/// </list>
/// </para>
/// <para>
/// 与 Go 的差异（已在实现记录中说明）：keepalive 登记的「活跃句柄计数」未移植——上游在
/// JS 上下文销毁时只把登记标记为 failed，等已派发的处理器全部结束后才取消；本实现直接取消并移除，
/// 语义差异仅出现在「导航中断时处理器仍在流式写响应」这一极端场景。
/// </para>
/// <para>
/// 影响面：未取消请求行为不变——请求头仅多一个私有标识，且该标识在进入
/// <c>WebviewRequestPipeline</c> 之前被移除，响应与响应体完全一致；
/// <c>Fetch</c> 拦截范围严格限定为 <c>wails.localhost</c> 的 <c>Request</c> 阶段。
/// </para>
/// <para>
/// 验收方式：本机无 GUI，无法端到端验证，**以构建 + 代码审查 + 纯逻辑单测验收**；
/// GUI 手测项见 <c>docs/development/baseline-gap-fix-checklist-2026-12-01.md</c> FIX-03。
/// 若 <c>Fetch.enable</c> 在运行时不支持该域，调用会失败并降级为「不启用拦截」，
/// 退回既有 204 语义，不向用户暴露错误。
/// </para>
/// </remarks>
internal sealed class WindowsRequestCancellation
{
    /// <summary>
    /// 私有桥接标识请求头，对应 Go <c>internal/assetserver/webview/request_tracker.go</c>
    /// 的 <c>RequestIDHeader</c>（<c>X-Wails-Request-Id</c>）。
    /// 由 CDP <c>Fetch.continueRequest</c> 注入，进入请求管线前被移除。
    /// </summary>
    internal const string RequestIdHeader = "X-Wails-Request-Id";

    /// <summary>
    /// keepalive 上报绑定名，对应 Go 的 <c>keepaliveBinding</c> 常量。
    /// 由 <c>Runtime.addBinding</c> 注册，前端脚本通过 <c>globalThis.__wailsAssetKeepalive</c> 调用。
    /// </summary>
    internal const string KeepaliveBinding = "__wailsAssetKeepalive";

    /// <summary>
    /// keepalive 请求的 URL fragment 标记，对应 Go 的 <c>keepaliveFragment</c> 常量。
    /// </summary>
    internal const string KeepaliveFragment = "&__wails_keepalive=";

    /// <summary>
    /// keepalive 身份已失效时下发的占位标识（对应 Go 的 <c>"cancelled-keepalive"</c>），
    /// 使请求管线立即观察到已取消状态，避免复活已被中止的请求。
    /// </summary>
    internal const string CancelledKeepaliveToken = "cancelled-keepalive";

    /// <summary>
    /// keepalive 登记上限（对应 Go <c>maxKeepaliveRequests</c>），避免脚本无限制登记造成内存增长。
    /// </summary>
    internal const int MaxKeepaliveRequests = 1024;

    /// <summary>keepalive 登记的字典键前缀（对应 Go 的 <c>"keepalive:" + id</c>）。</summary>
    private const string KeepaliveKeyPrefix = "keepalive:";

    /// <summary>keepalive 身份（UUID）的标准长度，对应 Go 校验的 <c>len(state.ID) != 36</c>。</summary>
    private const int KeepaliveIdLength = 36;

    /// <summary>CDP <c>Fetch.enable</c> 方法名。</summary>
    private const string MethodFetchEnable = "Fetch.enable";

    /// <summary>CDP <c>Fetch.disable</c> 方法名。</summary>
    private const string MethodFetchDisable = "Fetch.disable";

    /// <summary>CDP <c>Fetch.continueRequest</c> 方法名。</summary>
    private const string MethodFetchContinue = "Fetch.continueRequest";

    /// <summary>CDP <c>Target.setAutoAttach</c> 方法名。</summary>
    private const string MethodTargetAutoAttach = "Target.setAutoAttach";

    /// <summary>CDP <c>Target.detachFromTarget</c> 方法名（解除暂停的 worker 兜底手段）。</summary>
    private const string MethodTargetDetach = "Target.detachFromTarget";

    /// <summary>CDP <c>Runtime.runIfWaitingForDebugger</c> 方法名。</summary>
    private const string MethodRunIfWaitingForDebugger = "Runtime.runIfWaitingForDebugger";

    /// <summary>CDP <c>Page.addScriptToEvaluateOnNewDocument</c> 方法名。</summary>
    private const string MethodAddScriptToEvaluate = "Page.addScriptToEvaluateOnNewDocument";

    /// <summary>
    /// CDP <c>Fetch.enable</c> 参数。
    /// 与 Go <c>request_cancellation_windows.go</c> 的两条 pattern 完全一致：
    /// 只拦截 <c>http://wails.localhost</c> 的请求阶段，避免影响其它主机与阶段。
    /// </summary>
    private const string FetchEnableParameters =
        "{\"patterns\":[" +
        "{\"urlPattern\":\"http://wails.localhost/*\",\"requestStage\":\"Request\"}," +
        "{\"urlPattern\":\"http://wails.localhost:*/*\",\"requestStage\":\"Request\"}]}";

    /// <summary>CDP 空参数（<c>Network.enable</c> / <c>Runtime.enable</c> / <c>Fetch.disable</c> 等）。</summary>
    private const string EmptyParameters = "{}";

    /// <summary>keepalive 绑定名参数（<c>Runtime.addBinding</c> / <c>Runtime.removeBinding</c>）。</summary>
    private const string KeepaliveBindingParameters = "{\"name\":\"__wailsAssetKeepalive\"}";

    /// <summary>
    /// <c>Target.setAutoAttach</c> 启用参数：自动附加到新目标，并在其首个脚本执行前暂停，
    /// 以便注入嵌套 Worker 转发脚本（wails#6128 的唯一可注入时机）。
    /// </summary>
    private const string AutoAttachParameters =
        "{\"autoAttach\":true,\"waitForDebuggerOnStart\":true,\"flatten\":true}";

    /// <summary><c>Target.setAutoAttach</c> 关闭参数：关闭时会同时释放暂停中的 worker。</summary>
    private const string AutoAttachDisabledParameters =
        "{\"autoAttach\":false,\"waitForDebuggerOnStart\":false,\"flatten\":true}";

    /// <summary>JSON 反序列化选项。</summary>
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary><c>Page.addScriptToEvaluateOnNewDocument</c> 参数（keepalive 脚本）。</summary>
    private static readonly string _addScriptParameters =
        JsonSerializer.Serialize(new Dictionary<string, string> { ["source"] = WindowsInjectedScripts.Keepalive });

    /// <summary>worker 子会话的 <c>Runtime.evaluate</c> 参数（keepalive 脚本）。</summary>
    private static readonly string _keepaliveEvaluateParameters =
        JsonSerializer.Serialize(new Dictionary<string, string> { ["expression"] = WindowsInjectedScripts.Keepalive });

    /// <summary>worker 子会话的 <c>Runtime.evaluate</c> 参数（嵌套 Worker 转发脚本，best-effort）。</summary>
    private static readonly string _workerForwardingEvaluateParameters = JsonSerializer.Serialize(
        new Dictionary<string, string> { ["expression"] = WindowsInjectedScripts.WorkerForwarding });

    /// <summary>
    /// 预置的「已取消」令牌。用于「非空标识但无对应登记」的场景
    /// （对应 Go <c>request_tracker.go</c> 的 <c>Wrap</c> 中对缺失/非法标识
    /// 返回立即取消上下文的语义），确保被提前中止的请求不会被复活。
    /// 该源永不释放，作为进程级常量使用。
    /// </summary>
    private static readonly CancellationToken _cancelledToken = CreateCancelledToken();

    private readonly CoreWebView2 _webview;
    private readonly ILogger? _logger;

    /// <summary>
    /// 把回调派发到创建 <see cref="CoreWebView2"/> 的 UI 线程。
    /// <see cref="CoreWebView2"/> 具有线程亲和性：CDP 调用必须在 UI 线程发起，
    /// 而本类的配置流程是 async 串行的（续体可能落在线程池），因此每次调用前显式派发。
    /// 为 null 时直接调用（仅用于无法取得派发器的测试场景）。
    /// </summary>
    private readonly Action<Action>? _dispatch;

    /// <summary>
    /// 窗口级取消令牌（<c>Win32WebviewWindow._requestCancellation</c>）。
    /// 各请求令牌链接到该令牌，窗口关闭时一并取消，对应 Go 中 tracker 的父上下文。
    /// </summary>
    private readonly CancellationToken _windowToken;

    /// <summary>保护登记字典与 <see cref="_closed"/> 的同步锁（CDP 回调可能来自不同线程）。</summary>
    private readonly object _sync = new();

    /// <summary>
    /// 按 CDP <c>networkId</c> 登记的请求（对应 Go <c>RequestTracker.byID</c>）。
    /// keepalive 登记同样存放在此字典，键为 <c>keepalive:&lt;uuid&gt;</c>（与 Go 一致）。
    /// </summary>
    private readonly Dictionary<string, TrackedRequest> _byNetworkId = new(StringComparer.Ordinal);

    /// <summary>按私有标识登记的请求（对应 Go <c>RequestTracker.byToken</c>）。</summary>
    private readonly Dictionary<string, TrackedRequest> _byToken = new(StringComparer.Ordinal);

    /// <summary>
    /// 子会话内的请求归属（对应 Go <c>owners</c>）：<c>networkId → sessionId</c>。
    /// 子会话 detach 时按此批量取消，避免 worker 被销毁后其请求永久挂起。
    /// </summary>
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);

    /// <summary>
    /// keepalive 身份归属（对应 Go <c>keepaliveOwners</c>）：<c>keepalive:&lt;uuid&gt; → (session, executionContextId)</c>。
    /// 用于 JS 上下文销毁时回收该上下文的 keepalive 登记。
    /// </summary>
    private readonly Dictionary<string, KeepaliveOwner> _keepaliveOwners = new(StringComparer.Ordinal);

    /// <summary>已订阅的 CDP 事件接收器，用于关闭时退订。</summary>
    private readonly List<(CoreWebView2DevToolsProtocolEventReceiver Receiver,
        EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> Handler)> _subscriptions = [];

    /// <summary>
    /// <c>Page.addScriptToEvaluateOnNewDocument</c> 返回的脚本标识，
    /// 关闭时用于移除预置脚本（对应 Go <c>scriptID</c>）。
    /// </summary>
    private string? _scriptId;

    /// <summary>keepalive 登记数量（对应 Go <c>keepalives</c>，用于 <see cref="MaxKeepaliveRequests"/> 限流）。</summary>
    private int _keepaliveCount;

    /// <summary>根会话是否已成功启用 <c>Target.setAutoAttach</c>（决定关闭时是否需要关闭它）。</summary>
    private bool _autoAttachEnabled;

    /// <summary>会话是否已关闭（此时不再调用 CDP，也不再登记请求）。</summary>
    private bool _closed;

    /// <summary>
    /// 创建某窗口的逐请求取消会话。
    /// </summary>
    /// <param name="webview">已初始化的 WebView2 核心实例（不得为 null；窗口关闭后不得再传入）。</param>
    /// <param name="windowToken">
    /// 窗口级取消令牌（<c>Win32WebviewWindow._requestCancellation</c>）。
    /// 各请求令牌链接到该令牌，窗口关闭时一并取消，对应 Go 中 tracker 的父上下文。
    /// </param>
    /// <param name="logger">日志记录器，可为 null。</param>
    /// <param name="dispatch">
    /// 派发到 UI 线程的委托（通常为 <c>Application.DispatchOnMainThread</c>）。
    /// 传 null 表示调用方已在 UI 线程且续体不会跨线程（仅测试场景使用）。
    /// </param>
    internal WindowsRequestCancellation(
        CoreWebView2 webview, CancellationToken windowToken, ILogger? logger, Action<Action>? dispatch = null)
    {
        _webview = webview;
        _windowToken = windowToken;
        _logger = logger;
        _dispatch = dispatch;
    }

    /// <summary>
    /// 启动 CDP 逐请求取消：订阅事件并在根会话启用 <c>Network</c>/<c>Runtime</c>/<c>Page</c>/
    /// <c>Fetch</c> 与 <c>Target.setAutoAttach</c>。
    /// 必须在首次导航之前调用，才能覆盖初始页面加载产生的自定义 scheme 请求。
    /// 对应 Go <c>startRequestCancellation</c> + <c>enableSession("")</c>。
    /// </summary>
    internal void Start()
    {
        if (_closed)
        {
            return;
        }

        // 必须先订阅事件，再启用 Fetch，避免漏掉首批 Fetch.requestPaused。
        // 任一订阅失败即整体放弃（对应 Go subscribe 失败即 close）：
        // 尤其 Target.attachedToTarget 订阅失败时若仍启用 setAutoAttach，
        // 会让 worker 永久停在被暂停状态，页面 JS 卡死。
        if (!SubscribeAll())
        {
            Disable();
            return;
        }

        _ = ConfigureRootSessionAsync();
    }

    /// <summary>
    /// 消费请求携带的私有标识，返回对应的在途取消令牌。
    /// 对应 Go <c>RequestTracker.Wrap</c>：
    /// <list type="bullet">
    /// <item>无标识（空/为 null）→ 返回 null，表示该请求不纳入 CDP 跟踪，行为与改造前一致；</item>
    /// <item>标识命中且未被认领 → 标记为已认领并返回其令牌（浏览器中止时该令牌会被取消）；
    /// keepalive 登记可被多次认领（跨重定向共享同一身份）；</item>
    /// <item>标识非空但无对应登记 → 请求在拦截回调前已被中止（或标识非法），
    /// 返回预置的已取消令牌，确保不复活该请求。</item>
    /// </list>
    /// </summary>
    /// <param name="token">从请求头读取到的私有标识，可为 null。</param>
    /// <returns>需要并入请求取消源的令牌；未纳入跟踪时返回 null。</returns>
    internal CancellationToken? Consume(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        lock (_sync)
        {
            if (!_closed && _byToken.TryGetValue(token, out var entry)
                && (entry.Persistent || !entry.Claimed))
            {
                if (!entry.Persistent)
                {
                    entry.Claimed = true;
                }

                return entry.Cancellation.Token;
            }
        }

        return _cancelledToken;
    }

    /// <summary>
    /// 关闭会话：释放 CDP 拦截、退订事件并取消全部在途请求。
    /// 对应 Go <c>windowsRequestCancellation.close</c>。命令按「先解除自动附加（释放暂停中的 worker）→
    /// 移除绑定与预置脚本 → 关闭 Fetch」的顺序下发，随后做本地清理。
    /// 必须在窗口销毁、<c>_webview</c> 置空之前、于 UI 线程调用。
    /// </summary>
    internal void Close()
    {
        if (_closed)
        {
            return;
        }

        // 关闭 setAutoAttach 会释放仍处于暂停状态的 worker（页面不再卡死）。
        if (_autoAttachEnabled)
        {
            _ = SendAsync(string.Empty, MethodTargetAutoAttach, AutoAttachDisabledParameters);
        }

        _ = SendAsync(string.Empty, "Runtime.removeBinding", KeepaliveBindingParameters);

        if (_scriptId is { Length: > 0 } scriptId)
        {
            _ = SendAsync(
                string.Empty,
                "Page.removeScriptToEvaluateOnNewDocument",
                JsonSerializer.Serialize(new Dictionary<string, string> { ["identifier"] = scriptId }));
        }

        // Fetch.disable 会释放任何仍处于暂停状态的请求（即使启用只完成了一半）。
        _ = SendAsync(string.Empty, MethodFetchDisable, EmptyParameters);

        Disable();
    }

    /// <summary>
    /// 构造某个会话（根会话传空字符串）需要顺序下发的 CDP 命令序列。
    /// 对应 Go <c>enableSession</c>；抽成纯函数以便单元测试断言顺序。
    /// </summary>
    /// <param name="session">目标会话标识；空字符串表示根会话。</param>
    /// <returns>按下发顺序排列的命令列表。</returns>
    internal static IReadOnlyList<CancellationCommand> BuildSessionCommands(string session)
    {
        var commands = new List<CancellationCommand>
        {
            new("Network.enable", EmptyParameters),
            new("Runtime.enable", EmptyParameters),
            new("Runtime.addBinding", KeepaliveBindingParameters),
        };

        if (string.IsNullOrEmpty(session))
        {
            commands.Add(new("Page.enable", EmptyParameters));
            commands.Add(new(MethodAddScriptToEvaluate, _addScriptParameters, CaptureScriptId: true));
            commands.Add(new(MethodFetchEnable, FetchEnableParameters));
        }
        else
        {
            // WebView2 在根 Fetch 会话上拦截 worker 请求，子会话只需开启 Network 观测终态事件。
            commands.Add(new("Runtime.evaluate", _keepaliveEvaluateParameters));

            // 此处 worker 尚未执行首个脚本，是重定向嵌套 Worker 的唯一时机（wails#6128）。
            // best-effort：评估被拒绝时只跳过转发，不得把整个会话判定为配置失败。
            commands.Add(new("Runtime.evaluate", _workerForwardingEvaluateParameters, Optional: true));
        }

        commands.Add(new(MethodTargetAutoAttach, AutoAttachParameters));
        return commands;
    }

    /// <summary>
    /// 解析 <c>Fetch.requestPaused</c> 中的 URL fragment，取出 keepalive 身份。
    /// 对应 Go <c>requestToken</c> 中的 <c>strings.LastIndex(urlFragment, keepaliveFragment)</c>。
    /// </summary>
    /// <param name="urlFragment">CDP 上报的 URL fragment（不含前导 <c>#</c>）。</param>
    /// <returns>keepalive 身份；不含标记或标记后为空时返回 null。</returns>
    internal static string? ParseKeepaliveId(string? urlFragment)
    {
        if (string.IsNullOrEmpty(urlFragment))
        {
            return null;
        }

        var position = urlFragment.LastIndexOf(KeepaliveFragment, StringComparison.Ordinal);
        if (position < 0)
        {
            return null;
        }

        var id = urlFragment[(position + KeepaliveFragment.Length)..];
        return id.Length == 0 ? null : id;
    }

    /// <summary>
    /// 解析 <c>Runtime.bindingCalled</c> 的 keepalive 载荷。
    /// 对应 Go <c>keepaliveEvent</c>：绑定名必须匹配、身份长度必须为 36、状态必须已知。
    /// </summary>
    /// <param name="payloadJson">事件参数 JSON（<c>{"name":"...","payload":"{\"ID\":\"...\",\"State\":\"start\"}","executionContextId":N}</c>）。</param>
    /// <returns>解析结果；绑定名不匹配时为 <see cref="KeepaliveEventParseKind.Ignored"/>。</returns>
    internal static KeepaliveEventParseResult ParseKeepalivePayload(string? payloadJson)
    {
        if (string.IsNullOrEmpty(payloadJson))
        {
            return KeepaliveEventParseResult.Ignored;
        }

        KeepaliveBindingPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<KeepaliveBindingPayload>(payloadJson, _jsonOptions);
        }
        catch (JsonException)
        {
            return KeepaliveEventParseResult.Invalid;
        }

        if (payload is null || string.IsNullOrEmpty(payload.Name))
        {
            return KeepaliveEventParseResult.Invalid;
        }

        // 其它绑定（若将来新增）与本机制无关，静默忽略。
        if (!string.Equals(payload.Name, KeepaliveBinding, StringComparison.Ordinal))
        {
            return KeepaliveEventParseResult.Ignored;
        }

        KeepaliveStatePayload? state;
        try
        {
            state = string.IsNullOrEmpty(payload.Payload)
                ? null
                : JsonSerializer.Deserialize<KeepaliveStatePayload>(payload.Payload, _jsonOptions);
        }
        catch (JsonException)
        {
            return KeepaliveEventParseResult.Invalid;
        }

        if (state is null || string.IsNullOrEmpty(state.Id) || state.Id.Length != KeepaliveIdLength)
        {
            return KeepaliveEventParseResult.Invalid;
        }

        var kind = state.State switch
        {
            "start" => KeepaliveState.Start,
            "failed" => KeepaliveState.Failed,
            "abort" => KeepaliveState.Abort,
            "end" => KeepaliveState.End,
            _ => (KeepaliveState?)null
        };

        return kind is null
            ? KeepaliveEventParseResult.Invalid
            : KeepaliveEventParseResult.Valid(state.Id, kind.Value, payload.ExecutionContextId);
    }

    /// <summary>
    /// 仅做本地清理（不调用 CDP），可从任意线程调用且幂等。
    /// 用于会话初始化失败后的降级，以及 <see cref="Close"/> 的收尾。
    /// </summary>
    private void Disable()
    {
        List<TrackedRequest> pending;
        lock (_sync)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            pending = [.. _byNetworkId.Values];
            _byNetworkId.Clear();
            _byToken.Clear();
            _owners.Clear();
            _keepaliveOwners.Clear();
            _keepaliveCount = 0;
        }

        // 在锁外取消，避免在持有 _sync 时同步触发管线回调。
        foreach (var entry in pending)
        {
            entry.Cancellation.Cancel();
        }

        foreach (var (receiver, handler) in _subscriptions)
        {
            try
            {
                receiver.DevToolsProtocolEventReceived -= handler;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "退订 WebView2 CDP 事件失败。");
            }
        }

        _subscriptions.Clear();
    }

    /// <summary>
    /// 订阅全部所需 CDP 事件。对应 Go <c>subscribe</c>（<c>OnDevTools</c>）。
    /// </summary>
    /// <returns>全部订阅成功返回 true；任一失败返回 false（调用方应整体降级）。</returns>
    private bool SubscribeAll()
    {
        // Network.requestWillBeSent：记录子会话请求归属；
        // Runtime.*：keepalive 上报与上下文销毁；
        // Target.*：worker 子会话附加/分离；
        // Fetch.requestPaused + Network 终态：既有取消路径。
        string[] events =
        [
            "Network.requestWillBeSent",
            "Runtime.bindingCalled",
            "Runtime.executionContextDestroyed",
            "Runtime.executionContextsCleared",
            "Fetch.requestPaused",
            "Network.loadingFailed",
            "Network.loadingFinished",
            "Target.attachedToTarget",
            "Target.detachedFromTarget"
        ];

        foreach (var eventName in events)
        {
            if (!Subscribe(eventName))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 订阅单个 CDP 事件。对应 Go <c>subscribe</c>（<c>OnDevTools</c>）。
    /// 子会话事件同样投递到根会话接收器，通过 <see cref="CoreWebView2DevToolsProtocolEventReceivedEventArgs.SessionId"/>
    /// 区分来源（对应 Go 回调的 <c>session</c> 参数）。
    /// </summary>
    /// <param name="eventName">CDP 事件全名（<c>{domain}.{event}</c>）。</param>
    /// <returns>订阅成功返回 true；运行时不支持该事件时返回 false 并静默降级。</returns>
    private bool Subscribe(string eventName)
    {
        try
        {
            var receiver = _webview.GetDevToolsProtocolEventReceiver(eventName);
            EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> handler =
                (_, args) => Dispatch(args.SessionId ?? string.Empty, eventName, args.ParameterObjectAsJson);
            receiver.DevToolsProtocolEventReceived += handler;
            _subscriptions.Add((receiver, handler));
            return true;
        }
        catch (Exception ex)
        {
            // 运行时不支持该事件时静默降级：不启用拦截，保持既有 204 语义。
            _logger?.LogDebug(ex, "订阅 WebView2 CDP 事件失败：{Event}", eventName);
            return false;
        }
    }

    /// <summary>
    /// 按事件名分派（对应 Go <c>event</c>）。异常一律在内部消化，避免影响 WebView2 回调线程。
    /// </summary>
    /// <param name="session">事件来源会话；空字符串表示根会话。</param>
    /// <param name="eventName">CDP 事件全名。</param>
    /// <param name="json">事件参数 JSON。</param>
    private void Dispatch(string session, string eventName, string json)
    {
        if (_closed)
        {
            return;
        }

        try
        {
            switch (eventName)
            {
                case "Fetch.requestPaused":
                    OnFetchRequestPaused(session, json);
                    break;
                case "Network.requestWillBeSent":
                    OnRequestWillBeSent(session, json);
                    break;
                case "Network.loadingFailed":
                case "Network.loadingFinished":
                    OnNetworkTerminal(json);
                    break;
                case "Runtime.bindingCalled":
                    OnKeepaliveBindingCalled(session, json);
                    break;
                case "Runtime.executionContextDestroyed":
                    OnExecutionContextDestroyed(session, json);
                    break;
                case "Runtime.executionContextsCleared":
                    RetireKeepalives(session, 0);
                    break;
                case "Target.attachedToTarget":
                case "Target.detachedFromTarget":
                    OnTargetEvent(eventName, json);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "处理 WebView2 CDP 事件失败：{Event}", eventName);
        }
    }

    /// <summary>
    /// 依次下发根会话命令；任一非 optional 命令失败即整体降级。
    /// 对应 Go <c>enableSession("")</c> + <c>configure</c> 的串行链。
    /// </summary>
    /// <returns>配置任务。</returns>
    private async Task ConfigureRootSessionAsync()
    {
        try
        {
            await ConfigureSessionAsync(string.Empty).ConfigureAwait(false);

            if (!_closed)
            {
                _autoAttachEnabled = true;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Windows 请求取消不可用，已降级为既有 204 语义。");
            Disable();
        }
    }

    /// <summary>
    /// 依次下发某会话的命令。失败的非 optional 命令会中止后续命令并抛出。
    /// </summary>
    /// <param name="session">目标会话；空字符串表示根会话。</param>
    /// <returns>配置任务。</returns>
    private async Task ConfigureSessionAsync(string session)
    {
        foreach (var command in BuildSessionCommands(session))
        {
            try
            {
                var result = await SendAsync(session, command.Method, command.Parameters).ConfigureAwait(false);

                if (command.CaptureScriptId && result is { Length: > 0 })
                {
                    CaptureScriptId(result);
                }
            }
            catch (Exception ex)
            {
                if (command.Optional)
                {
                    // best-effort 命令失败只记录，会话仍可继续使用。
                    _logger?.LogWarning(ex, "Windows 请求取消（{Method}）失败，已跳过。", command.Method);
                    continue;
                }

                throw;
            }
        }
    }

    /// <summary>
    /// 记录 <c>Page.addScriptToEvaluateOnNewDocument</c> 返回的脚本标识（对应 Go <c>scriptID</c>）。
    /// </summary>
    /// <param name="resultJson">CDP 返回值（<c>{"identifier":"..."}</c>）。</param>
    private void CaptureScriptId(string resultJson)
    {
        try
        {
            var result = JsonSerializer.Deserialize<AddScriptResult>(resultJson, _jsonOptions);
            _scriptId = result?.Identifier;
        }
        catch (JsonException ex)
        {
            _logger?.LogDebug(ex, "解析 Page.addScriptToEvaluateOnNewDocument 返回值失败。");
        }
    }

    /// <summary>
    /// 处理 <c>Target.attachedToTarget</c> / <c>Target.detachedFromTarget</c>。
    /// 对应 Go <c>targetEvent</c>。
    /// </summary>
    /// <param name="eventName">事件名。</param>
    /// <param name="json">事件参数 JSON。</param>
    private void OnTargetEvent(string eventName, string json)
    {
        TargetEventPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<TargetEventPayload>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            _logger?.LogDebug(ex, "解析 WebView2 Target 事件失败。");
            return;
        }

        if (payload is null || string.IsNullOrEmpty(payload.SessionId))
        {
            return;
        }

        var sessionId = payload.SessionId;

        if (string.Equals(eventName, "Target.detachedFromTarget", StringComparison.Ordinal))
        {
            RetireKeepalives(sessionId, 0);

            // 子会话销毁后其请求不会再收到终态事件，必须主动取消，避免管线挂起。
            List<string> orphaned;
            lock (_sync)
            {
                orphaned = [.. _owners
                    .Where(pair => string.Equals(pair.Value, sessionId, StringComparison.Ordinal))
                    .Select(pair => pair.Key)];

                foreach (var networkId in orphaned)
                {
                    _owners.Remove(networkId);
                }
            }

            foreach (var networkId in orphaned)
            {
                CancelById(networkId);
            }

            return;
        }

        _ = ConfigureAttachedTargetAsync(sessionId);
    }

    /// <summary>
    /// 配置新附加的 worker 子会话，并<b>始终</b>解除其启动暂停。
    /// 对应 Go <c>targetEvent</c> 中的 <c>enableSession</c> + <c>runIfWaitingForDebugger</c> 兜底。
    /// </summary>
    /// <param name="sessionId">子会话标识。</param>
    /// <returns>配置任务。</returns>
    private async Task ConfigureAttachedTargetAsync(string sessionId)
    {
        try
        {
            await ConfigureSessionAsync(sessionId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "worker 请求取消配置失败（会话 {Session}）。", sessionId);
        }

        try
        {
            await SendAsync(sessionId, MethodRunIfWaitingForDebugger, EmptyParameters).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 恢复失败会让该 worker 永久暂停（页面 JS 卡死），必须让根会话强制 detach 释放。
            _logger?.LogWarning(ex, "恢复暂停的 WebView 目标失败（会话 {Session}），改用 detach 兜底。", sessionId);

            try
            {
                await SendAsync(
                    string.Empty,
                    MethodTargetDetach,
                    JsonSerializer.Serialize(new Dictionary<string, string> { ["sessionId"] = sessionId }))
                    .ConfigureAwait(false);
            }
            catch (Exception detachException)
            {
                _logger?.LogDebug(detachException, "Target.detachFromTarget 兜底失败（会话 {Session}）。", sessionId);
            }
        }
    }

    /// <summary>
    /// 处理 CDP <c>Network.requestWillBeSent</c>：记录子会话内的请求归属（对应 Go <c>owners</c>）。
    /// </summary>
    /// <param name="session">事件来源会话。</param>
    /// <param name="json">事件参数 JSON。</param>
    private void OnRequestWillBeSent(string session, string json)
    {
        if (string.IsNullOrEmpty(session))
        {
            return;
        }

        var requestId = ReadRequestId(json);
        if (string.IsNullOrEmpty(requestId))
        {
            return;
        }

        lock (_sync)
        {
            if (!_closed)
            {
                _owners[requestId] = session;
            }
        }
    }

    /// <summary>
    /// 处理 CDP <c>Fetch.requestPaused</c>：登记请求标识并立即放行。
    /// 对应 Go <c>resumeRequest</c>（<c>Fetch.continueRequest</c>）。
    /// </summary>
    /// <param name="session">事件来源会话。</param>
    /// <param name="json">事件参数 JSON。</param>
    private void OnFetchRequestPaused(string session, string json)
    {
        PausedRequest? paused;
        try
        {
            paused = JsonSerializer.Deserialize<PausedRequest>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            _logger?.LogDebug(ex, "解析 WebView2 Fetch.requestPaused 失败。");
            return;
        }

        if (paused is null || string.IsNullOrEmpty(paused.RequestId))
        {
            return;
        }

        var token = ResolveRequestToken(paused);

        // 重建请求头：剔除任何既有的私有标识，注入本次令牌（对应 Go resumeRequest 的 headers 组装）。
        var headers = new List<HeaderEntry>();
        if (paused.Request?.Headers is { } original)
        {
            foreach (var pair in original)
            {
                if (!string.Equals(pair.Key, RequestIdHeader, StringComparison.OrdinalIgnoreCase))
                {
                    headers.Add(new HeaderEntry(pair.Key, pair.Value));
                }
            }
        }

        if (!string.IsNullOrEmpty(token))
        {
            headers.Add(new HeaderEntry(RequestIdHeader, token));
        }

        // 必须立即放行，否则该请求将永久挂起。
        var parameters = JsonSerializer.Serialize(
            new ContinueRequestParameters(paused.RequestId, headers), _jsonOptions);
        _ = ContinueAsync(session, parameters, paused.NetworkId);
    }

    /// <summary>
    /// 为暂停的请求确定私有标识。对应 Go <c>requestToken</c>：
    /// 命中 keepalive fragment 时复用该身份的令牌（失效则返回 <see cref="CancelledKeepaliveToken"/>），
    /// 否则按 <c>networkId</c> 新建登记。
    /// </summary>
    /// <param name="paused">暂停的请求。</param>
    /// <returns>写入请求头的私有标识；无法登记时返回 null。</returns>
    private string? ResolveRequestToken(PausedRequest paused)
    {
        var keepaliveId = ParseKeepaliveId(paused.Request?.UrlFragment);
        if (keepaliveId is null)
        {
            return Register(paused.NetworkId);
        }

        var key = KeepaliveKeyPrefix + keepaliveId;
        lock (_sync)
        {
            if (!_closed && _byNetworkId.TryGetValue(key, out var entry))
            {
                return entry.Token;
            }
        }

        return CancelledKeepaliveToken;
    }

    /// <summary>
    /// 放行暂停的请求；失败时取消该请求登记（对应 Go <c>resumeRequest</c> 的错误分支）。
    /// </summary>
    /// <param name="session">请求所属会话。</param>
    /// <param name="parameters">改动后的 <c>Fetch.continueRequest</c> 参数。</param>
    /// <param name="networkId">CDP 网络标识。</param>
    /// <returns>放行任务。</returns>
    private async Task ContinueAsync(string session, string parameters, string? networkId)
    {
        try
        {
            await SendAsync(session, MethodFetchContinue, parameters).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(networkId))
            {
                CancelById(networkId);
            }

            _logger?.LogDebug(ex, "放行 Windows 资产请求失败。");
        }
    }

    /// <summary>
    /// 处理 CDP <c>Network.loadingFailed</c> / <c>Network.loadingFinished</c>：
    /// 按请求身份取消对应令牌。
    /// 对应 Go <c>event</c> 中非 <c>requestWillBeSent</c> 分支的 <c>tracker.Cancel(requestId)</c>。
    /// </summary>
    /// <param name="json">事件参数 JSON。</param>
    private void OnNetworkTerminal(string json)
    {
        var requestId = ReadRequestId(json);
        if (string.IsNullOrEmpty(requestId))
        {
            return;
        }

        CancelById(requestId);
        lock (_sync)
        {
            _owners.Remove(requestId);
        }
    }

    /// <summary>
    /// 处理 CDP <c>Runtime.bindingCalled</c>：驱动 keepalive 身份的建立与取消。
    /// 对应 Go <c>keepaliveEvent</c>。
    /// </summary>
    /// <param name="session">事件来源会话（worker 内发起的 keepalive 归属其子会话）。</param>
    /// <param name="json">事件参数 JSON。</param>
    private void OnKeepaliveBindingCalled(string session, string json)
    {
        var parsed = ParseKeepalivePayload(json);

        if (parsed.Kind == KeepaliveEventParseKind.Invalid)
        {
            _logger?.LogDebug("忽略非法的 keepalive 上报。");
            return;
        }

        if (parsed.Kind != KeepaliveEventParseKind.Valid)
        {
            return;
        }

        var key = KeepaliveKeyPrefix + parsed.Id;

        switch (parsed.State)
        {
            case KeepaliveState.Start:
                if (RegisterKeepalive(key))
                {
                    lock (_sync)
                    {
                        if (!_closed)
                        {
                            _keepaliveOwners[key] = new KeepaliveOwner(session, parsed.ContextId);
                        }
                    }
                }

                break;

            case KeepaliveState.Failed:
                FailKeepalive(key);
                RemoveKeepaliveOwner(key);
                break;

            case KeepaliveState.Abort:
            case KeepaliveState.End:
                CancelById(key);
                RemoveKeepaliveOwner(key);
                break;
        }
    }

    /// <summary>
    /// 处理 CDP <c>Runtime.executionContextDestroyed</c>：回收该上下文的 keepalive 登记。
    /// </summary>
    /// <param name="session">事件来源会话。</param>
    /// <param name="json">事件参数 JSON。</param>
    private void OnExecutionContextDestroyed(string session, string json)
    {
        long contextId = 0;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("executionContextId", out var id)
                && id.TryGetInt64(out var value))
            {
                contextId = value;
            }
        }
        catch (JsonException ex)
        {
            _logger?.LogDebug(ex, "解析 WebView2 executionContextDestroyed 失败。");
            return;
        }

        RetireKeepalives(session, contextId);
    }

    /// <summary>
    /// 回收某会话（可限定上下文）内的全部 keepalive 登记。对应 Go <c>retireKeepalives</c>。
    /// </summary>
    /// <param name="session">会话标识。</param>
    /// <param name="contextId">执行上下文标识；0 表示该会话的全部上下文。</param>
    private void RetireKeepalives(string session, long contextId)
    {
        List<string> retired;
        lock (_sync)
        {
            retired = [.. _keepaliveOwners
                .Where(pair => string.Equals(pair.Value.Session, session, StringComparison.Ordinal)
                    && (contextId == 0 || pair.Value.ContextId == contextId))
                .Select(pair => pair.Key)];
        }

        foreach (var key in retired)
        {
            FailKeepalive(key);
            RemoveKeepaliveOwner(key);
        }
    }

    /// <summary>
    /// 登记一个 keepalive 身份（跨重定向、可多次认领）。
    /// 对应 Go <c>RequestTracker.StartKeepalive</c>，并施加上限 <see cref="MaxKeepaliveRequests"/>。
    /// </summary>
    /// <param name="key">keepalive 登记键（<c>keepalive:&lt;uuid&gt;</c>）。</param>
    /// <returns>新建成功返回 true；已存在或已达上限返回 false。</returns>
    private bool RegisterKeepalive(string key)
    {
        lock (_sync)
        {
            if (_closed || _keepaliveCount >= MaxKeepaliveRequests || _byNetworkId.ContainsKey(key))
            {
                return false;
            }

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowToken);
            var entry = new TrackedRequest(key, Guid.NewGuid().ToString("N"), cancellation, persistent: true);
            _byNetworkId[key] = entry;
            _byToken[entry.Token] = entry;
            _keepaliveCount++;
            return true;
        }
    }

    /// <summary>
    /// 标记 keepalive 投递失败并释放登记。对应 Go <c>FailKeepalive</c>
    /// （本实现未移植「等活跃处理器结束再取消」的延迟语义，见类型注释）。
    /// </summary>
    /// <param name="key">keepalive 登记键。</param>
    private void FailKeepalive(string key)
    {
        TrackedRequest? entry;
        lock (_sync)
        {
            if (!_byNetworkId.TryGetValue(key, out entry) || !entry.Persistent)
            {
                return;
            }

            _byNetworkId.Remove(key);
            _byToken.Remove(entry.Token);
            _keepaliveCount--;
        }

        entry.Cancellation.Cancel();
    }

    /// <summary>
    /// 移除 keepalive 的会话归属记录。
    /// </summary>
    /// <param name="key">keepalive 登记键。</param>
    private void RemoveKeepaliveOwner(string key)
    {
        lock (_sync)
        {
            _keepaliveOwners.Remove(key);
        }
    }

    /// <summary>
    /// 登记一个在途请求，返回其私有标识。
    /// 对应 Go <c>RequestTracker.start</c>：重定向可能复用 <c>networkId</c>，先移除旧登记。
    /// </summary>
    /// <param name="networkId">CDP 请求网络标识。</param>
    /// <returns>私有标识；无法登记（会话已关闭或标识为空）时返回 null。</returns>
    private string? Register(string? networkId)
    {
        if (string.IsNullOrEmpty(networkId))
        {
            return null;
        }

        TrackedRequest? superseded = null;
        string token;
        lock (_sync)
        {
            if (_closed)
            {
                return null;
            }

            if (_byNetworkId.TryGetValue(networkId, out superseded))
            {
                _byNetworkId.Remove(networkId);
                _byToken.Remove(superseded.Token);

                if (superseded.Persistent)
                {
                    _keepaliveCount--;
                }
            }

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowToken);
            var entry = new TrackedRequest(networkId, Guid.NewGuid().ToString("N"), cancellation);
            _byNetworkId[networkId] = entry;
            _byToken[entry.Token] = entry;
            token = entry.Token;
        }

        // 旧请求（被重定向取代）在锁外取消。
        superseded?.Cancellation.Cancel();
        return token;
    }

    /// <summary>
    /// 按 CDP 请求标识取消并移除登记。
    /// 对应 Go <c>RequestTracker.Cancel</c>。
    /// </summary>
    /// <param name="networkId">CDP 请求网络标识（或 keepalive 登记键）。</param>
    private void CancelById(string networkId)
    {
        TrackedRequest? entry;
        lock (_sync)
        {
            if (!_byNetworkId.TryGetValue(networkId, out entry))
            {
                return;
            }

            _byNetworkId.Remove(networkId);
            _byToken.Remove(entry.Token);

            if (entry.Persistent)
            {
                _keepaliveCount--;
            }
        }

        // 只取消、不释放：请求管线可能仍持有由该令牌派生的链接取消源，
        // 由管线的 Dispose 释放注册，避免释放竞态。
        entry.Cancellation.Cancel();
    }

    /// <summary>
    /// 读取事件参数中的 <c>requestId</c>。
    /// </summary>
    /// <param name="json">事件参数 JSON。</param>
    /// <returns>请求标识；缺失时返回 null。</returns>
    private string? ReadRequestId(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("requestId", out var id) ? id.GetString() : null;
        }
        catch (JsonException ex)
        {
            _logger?.LogDebug(ex, "解析 WebView2 Network 事件失败。");
            return null;
        }
    }

    /// <summary>
    /// 向指定会话发出一条 CDP 调用，返回原始结果字符串。
    /// 根会话传空字符串（对应 Go <c>CallDevToolsForSession("")</c>）。
    /// <para>
    /// CDP 调用必须在创建 WebView2 的 UI 线程上<b>发起</b>，因此这里先派发、
    /// 再由 <see cref="CallCoreAsync"/> 在 UI 线程上调用 SDK。
    /// </para>
    /// </summary>
    /// <param name="session">目标会话；空字符串表示根会话。</param>
    /// <param name="method">CDP 方法全名（<c>{domain}.{method}</c>）。</param>
    /// <param name="parameters">JSON 参数。</param>
    /// <returns>CDP 返回的 JSON 字符串；会话已关闭时返回 null。</returns>
    private Task<string?> SendAsync(string session, string method, string parameters)
    {
        if (_closed)
        {
            return Task.FromResult<string?>(null);
        }

        if (_dispatch is null)
        {
            return CallCoreAsync(session, method, parameters);
        }

        var completion = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _dispatch(() => _ = CallCoreAndCompleteAsync(session, method, parameters, completion));

        return completion.Task;
    }

    /// <summary>
    /// 在 UI 线程上执行 CDP 调用并把结果回填到 <paramref name="completion"/>。
    /// 续体只操作 <see cref="TaskCompletionSource{TResult}"/>，不直接触达 SDK，避免线程亲和性问题。
    /// </summary>
    /// <param name="session">目标会话；空字符串表示根会话。</param>
    /// <param name="method">CDP 方法全名。</param>
    /// <param name="parameters">JSON 参数。</param>
    /// <param name="completion">结果回填目标。</param>
    /// <returns>调用任务。</returns>
    private async Task CallCoreAndCompleteAsync(
        string session, string method, string parameters, TaskCompletionSource<string?> completion)
    {
        try
        {
            completion.TrySetResult(await CallCoreAsync(session, method, parameters).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    /// <summary>
    /// 直接调用 WebView2 SDK（必须在 UI 线程上调用）。
    /// </summary>
    /// <param name="session">目标会话；空字符串表示根会话。</param>
    /// <param name="method">CDP 方法全名。</param>
    /// <param name="parameters">JSON 参数。</param>
    /// <returns>CDP 返回的 JSON 字符串。</returns>
    private Task<string?> CallCoreAsync(string session, string method, string parameters) =>
        string.IsNullOrEmpty(session)
            ? _webview.CallDevToolsProtocolMethodAsync(method, parameters)
            : _webview.CallDevToolsProtocolMethodForSessionAsync(session, method, parameters);

    /// <summary>
    /// 创建一个立即处于取消状态的令牌（用于预置的 <see cref="_cancelledToken"/>）。
    /// </summary>
    /// <returns>已取消的令牌。</returns>
    private static CancellationToken CreateCancelledToken()
    {
        var source = new CancellationTokenSource();
        source.Cancel();
        return source.Token;
    }

    /// <summary>
    /// 一条待下发的 CDP 命令（对应 Go <c>cancellationCommand</c>）。
    /// </summary>
    /// <param name="Method">CDP 方法全名。</param>
    /// <param name="Parameters">JSON 参数。</param>
    /// <param name="Optional">为 true 时失败只记录日志，不判定会话配置失败。</param>
    /// <param name="CaptureScriptId">为 true 时解析返回值并记录脚本标识。</param>
    internal sealed record CancellationCommand(
        string Method, string Parameters, bool Optional = false, bool CaptureScriptId = false);

    /// <summary>keepalive 会话归属（对应 Go <c>keepaliveOwner</c>）。</summary>
    /// <param name="Session">会话标识。</param>
    /// <param name="ContextId">JavaScript 执行上下文标识。</param>
    private readonly record struct KeepaliveOwner(string Session, long ContextId);

    /// <summary>keepalive 上报状态（对应 Go <c>keepaliveEvent</c> 的状态分支）。</summary>
    internal enum KeepaliveState
    {
        /// <summary>请求已发出，登记身份。</summary>
        Start,

        /// <summary>投递失败（导航中断等），释放登记。</summary>
        Failed,

        /// <summary>被 AbortSignal 取消。</summary>
        Abort,

        /// <summary>响应已返回。</summary>
        End
    }

    /// <summary>keepalive 载荷解析结果类别。</summary>
    internal enum KeepaliveEventParseKind
    {
        /// <summary>非 keepalive 绑定，忽略。</summary>
        Ignored,

        /// <summary>格式非法或状态未知。</summary>
        Invalid,

        /// <summary>有效载荷。</summary>
        Valid
    }

    /// <summary>keepalive 载荷解析结果。</summary>
    /// <param name="Kind">结果类别。</param>
    /// <param name="Id">keepalive 身份（仅 <see cref="KeepaliveEventParseKind.Valid"/> 时有效）。</param>
    /// <param name="State">上报状态（仅 <see cref="KeepaliveEventParseKind.Valid"/> 时有效）。</param>
    /// <param name="ContextId">发起调用的执行上下文标识（仅 <see cref="KeepaliveEventParseKind.Valid"/> 时有效）。</param>
    internal readonly record struct KeepaliveEventParseResult(
        KeepaliveEventParseKind Kind,
        string? Id = null,
        KeepaliveState State = KeepaliveState.Start,
        long ContextId = 0)
    {
        /// <summary>非 keepalive 绑定。</summary>
        internal static KeepaliveEventParseResult Ignored => new(KeepaliveEventParseKind.Ignored);

        /// <summary>非法载荷。</summary>
        internal static KeepaliveEventParseResult Invalid => new(KeepaliveEventParseKind.Invalid);

        /// <summary>构造有效结果。</summary>
        /// <param name="id">keepalive 身份。</param>
        /// <param name="state">上报状态。</param>
        /// <param name="contextId">执行上下文标识。</param>
        /// <returns>有效解析结果。</returns>
        internal static KeepaliveEventParseResult Valid(string id, KeepaliveState state, long contextId) =>
            new(KeepaliveEventParseKind.Valid, id, state, contextId);
    }

    /// <summary>
    /// 已登记的在途请求（对应 Go <c>request_tracker.go</c> 的 <c>trackedRequest</c>）。
    /// </summary>
    /// <param name="networkId">CDP 请求网络标识（keepalive 登记为 <c>keepalive:&lt;uuid&gt;</c>）。</param>
    /// <param name="token">不可猜测的私有标识。</param>
    /// <param name="cancellation">该请求的取消源（链接到窗口级令牌）。</param>
    /// <param name="persistent">是否为 keepalive 登记（可多次认领、跨重定向存活）。</param>
    private sealed class TrackedRequest(
        string networkId, string token, CancellationTokenSource cancellation, bool persistent = false)
    {
        /// <summary>CDP 请求网络标识。</summary>
        public string NetworkId { get; } = networkId;

        /// <summary>私有标识。</summary>
        public string Token { get; } = token;

        /// <summary>该请求的取消源。</summary>
        public CancellationTokenSource Cancellation { get; } = cancellation;

        /// <summary>是否已被请求管线认领（对应 Go <c>trackedRequest.claimed</c>）。</summary>
        public bool Claimed { get; set; }

        /// <summary>是否为 keepalive 登记（对应 Go <c>trackedRequest.persistent</c>）。</summary>
        public bool Persistent { get; } = persistent;
    }

    /// <summary>CDP <c>Fetch.requestPaused</c> 事件参数。</summary>
    private sealed class PausedRequest
    {
        /// <summary>本次暂停的请求标识（用于 <c>Fetch.continueRequest</c>）。</summary>
        [JsonPropertyName("requestId")]
        public string? RequestId { get; init; }

        /// <summary>网络层请求标识（用于与 <c>Network</c> 事件关联）。</summary>
        [JsonPropertyName("networkId")]
        public string? NetworkId { get; init; }

        /// <summary>原始请求信息。</summary>
        [JsonPropertyName("request")]
        public PausedRequestData? Request { get; init; }
    }

    /// <summary>CDP <c>Fetch.requestPaused</c> 中的请求信息。</summary>
    private sealed class PausedRequestData
    {
        /// <summary>原始请求头。</summary>
        [JsonPropertyName("headers")]
        public Dictionary<string, string>? Headers { get; init; }

        /// <summary>URL fragment（不含前导 <c>#</c>），keepalive 身份标记位于其中。</summary>
        [JsonPropertyName("urlFragment")]
        public string? UrlFragment { get; init; }
    }

    /// <summary>CDP <c>Target.*</c> 事件中的会话信息（对应 Go <c>targetEvent</c> 的匿名结构）。</summary>
    private sealed class TargetEventPayload
    {
        /// <summary>被附加/分离的目标会话标识。</summary>
        [JsonPropertyName("sessionId")]
        public string? SessionId { get; init; }
    }

    /// <summary>CDP <c>Page.addScriptToEvaluateOnNewDocument</c> 返回值。</summary>
    private sealed class AddScriptResult
    {
        /// <summary>预置脚本标识。</summary>
        [JsonPropertyName("identifier")]
        public string? Identifier { get; init; }
    }

    /// <summary>CDP <c>Runtime.bindingCalled</c> 事件参数。</summary>
    private sealed class KeepaliveBindingPayload
    {
        /// <summary>绑定名（应为 <see cref="KeepaliveBinding"/>）。</summary>
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        /// <summary>脚本传入的载荷字符串（<c>{"ID":"...","State":"..."}</c>）。</summary>
        [JsonPropertyName("payload")]
        public string? Payload { get; init; }

        /// <summary>发起调用的执行上下文标识。</summary>
        [JsonPropertyName("executionContextId")]
        public long ExecutionContextId { get; init; }
    }

    /// <summary>keepalive 载荷中的状态字段（对应 Go <c>var state struct{ ID, State string }</c>）。</summary>
    private sealed class KeepaliveStatePayload
    {
        /// <summary>keepalive 身份（36 位 UUID）。</summary>
        [JsonPropertyName("ID")]
        public string? Id { get; init; }

        /// <summary>状态字符串。</summary>
        [JsonPropertyName("State")]
        public string? State { get; init; }
    }

    /// <summary>CDP 请求头键值对（用于 <c>Fetch.continueRequest</c> 参数）。</summary>
    /// <param name="name">请求头名称。</param>
    /// <param name="value">请求头值。</param>
    private sealed class HeaderEntry(string name, string value)
    {
        /// <summary>请求头名称。</summary>
        [JsonPropertyName("name")]
        public string Name { get; } = name;

        /// <summary>请求头值。</summary>
        [JsonPropertyName("value")]
        public string Value { get; } = value;
    }

    /// <summary>CDP <c>Fetch.continueRequest</c> 参数。</summary>
    /// <param name="requestId">本次暂停的请求标识。</param>
    /// <param name="headers">重建后的请求头。</param>
    private sealed class ContinueRequestParameters(string requestId, List<HeaderEntry> headers)
    {
        /// <summary>本次暂停的请求标识。</summary>
        [JsonPropertyName("requestId")]
        public string RequestId { get; } = requestId;

        /// <summary>重建后的请求头。</summary>
        [JsonPropertyName("headers")]
        public List<HeaderEntry> Headers { get; } = headers;
    }
}
