/**
 * Wails.Net 自包含前端传输层。
 *
 * 设计目标：前端不再依赖 C# 端注入的 `window.wails` / `window._wailsInvoke`，
 * 由本包自行完成通道选择、序列化、取消与响应解包。仅读取 C# 注入的
 * 小型 `window._wails` 标志对象（platform / isServerMode / 各 URL）作为配置。
 *
 * 二态通道策略（RH-IPC-04，2026-11-15 收敛）：
 *  1. Server 模式（isServerMode 或配置了 webSocketUrl）→ WebSocket（`ws://localhost:34116/wails/ws`）
 *  2. 桌面模式 → 原生 postMessage（WebView2 / WebKitGTK / macOS / Android），
 *     消息体超过 512KB 时改为单次 scheme `POST /wails/message`
 *     （由平台请求拦截承载，不再有分块上传协议）。
 * 取消消息始终走可靠通道（Server 模式走 WS，否则走 scheme POST）。
 *
 * 为什么去掉第三态（HTTP 分块）：分块端点 `POST /wails/message` 从未被独立 HTTP
 * 监听传输服务（该传输生产零装配），桌面模式下分块请求会落到平台拦截上并因
 * 单个 chunk 不是完整 JSON 而失败——即分块协议在任何路径上都不可用。
 */
import { toCallError } from "./call-error.js";
import { fnv1a } from "./fnv1a.js";
import { readRuntimeFlags, } from "./types.js";
/** 原生 postMessage 通道的单条消息上限（按 JSON 字符串长度）；超过则改走 scheme POST。 */
const NATIVE_MAX_LENGTH = 512 * 1024; // 512KB
const DEFAULT_WS_URL = "ws://localhost:34116/wails/ws";
/**
 * 通道下行事件名保留前缀（RH-IPC-05）。
 * 后端以 `wails:channel:<channelId>` 事件名经事件下行通道投递 Channel 消息，
 * 前端在派发用户事件回调之前拦截该命名空间。与后端 `ChannelProtocol.EventPrefix` 对齐。
 */
const CHANNEL_EVENT_PREFIX = "wails:channel:";
/** 传输层实现。 */
export class Transport {
    constructor() {
        Object.defineProperty(this, "pending", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: new Map()
        });
        Object.defineProperty(this, "eventCallbacks", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: new Map()
        });
        /** 通道下行回调注册表（RH-IPC-05）：channelId → 回调集合。 */
        Object.defineProperty(this, "channelCallbacks", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: new Map()
        });
        Object.defineProperty(this, "counter", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: 0
        });
        Object.defineProperty(this, "nativePost", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: void 0
        });
        Object.defineProperty(this, "ws", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: void 0
        });
        Object.defineProperty(this, "wsUrl", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: DEFAULT_WS_URL
        });
        Object.defineProperty(this, "messageUrl", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: "/wails/message"
        });
        Object.defineProperty(this, "serverMode", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: false
        });
        Object.defineProperty(this, "initialized", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: false
        });
        Object.defineProperty(this, "reconnectTimer", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: void 0
        });
        /** IPC handshake token（OPT-IPC-002）：HTTP 请求头 / WS 查询参数回传。 */
        Object.defineProperty(this, "ipcToken", {
            enumerable: true,
            configurable: true,
            writable: true,
            value: ""
        });
    }
    /** 初始化通道检测与下行监听。幂等。 */
    init(nativeOnly = false) {
        if (this.initialized)
            return;
        const localPage = typeof window !== "undefined" &&
            (window.location?.protocol === "wails:" || window.location?.hostname === "wails.localhost");
        if (nativeOnly && !localPage && (typeof window === "undefined" || !this.detectNativePost()))
            return;
        this.initialized = true;
        const flags = readRuntimeFlags();
        this.serverMode = flags?.isServerMode === true || !!flags?.webSocketUrl;
        this.messageUrl = (flags?.assetServerUrl ?? "") + "/wails/message";
        this.wsUrl = flags?.webSocketUrl ?? DEFAULT_WS_URL;
        this.ipcToken = flags?.ipcToken ?? "";
        if (typeof globalThis === "undefined" || typeof globalThis.window === "undefined") {
            // 非浏览器环境（如测试）：跳过通道初始化。
            return;
        }
        this.nativePost = flags?.schemeOnly ? undefined : this.detectNativePost();
        this.registerDownlink();
        if (!this.serverMode && this.nativePost) {
            try {
                this.nativePost('{"type":"ipc.hello"}');
            }
            catch {
                if (localPage)
                    void this.handshakeScheme();
            }
        }
        else if (!this.serverMode && localPage) {
            void this.handshakeScheme();
        }
        if (this.serverMode)
            this.connectWs();
    }
    async handshakeScheme() {
        const post = (body) => fetch(this.messageUrl, {
            method: "POST", headers: this.buildHeaders(), body,
        });
        try {
            const response = await post('{"type":"ipc.hello"}');
            if (!response.ok)
                return;
            const challenge = await response.text();
            if (/^\{"type":"ipc\.challenge","id":"[0-9a-f]{32}"\}$/.test(challenge))
                await post(challenge);
        }
        catch { /* 旧宿主不支持握手，业务消息仍可独立调用。 */ }
    }
    /** 释放资源（清理 WS 与监听器）。 */
    destroy() {
        if (this.reconnectTimer)
            clearTimeout(this.reconnectTimer);
        if (this.ws) {
            this.ws.onmessage = null;
            this.ws.onclose = null;
            this.ws.onerror = null;
            try {
                this.ws.close();
            }
            catch {
                /* ignore */
            }
            this.ws = undefined;
        }
        this.pending.clear();
        this.eventCallbacks.clear();
        this.channelCallbacks.clear();
        this.initialized = false;
    }
    ensureInit() {
        if (!this.initialized)
            this.init();
    }
    // ----- 通道检测 -----
    detectNativePost() {
        const w = globalThis;
        if (w.chrome?.webview?.postMessage) {
            return (s) => w.chrome.webview.postMessage(s);
        }
        if (w.webkit?.messageHandlers?.external?.postMessage) {
            return (s) => w.webkit.messageHandlers.external.postMessage(s);
        }
        if (typeof w.WailsBridge?.invoke === "function") {
            // Android：AndroidWebviewWindow 通过 AddJavascriptInterface(listener, "WailsBridge")
            // 注入同步桥接对象，上行调用 window.WailsBridge.invoke(json)；下行仍由
            // __wailsNative.onMessage / _wailsEmitEvent 承接。
            // 注意：探测键必须是 WailsBridge 而非 wails——本包自身会挂载 window.wails.invoke，
            // 用 wails.invoke 探测会在任意平台产生误判，把消息发进自己的 API。
            return (s) => {
                const reply = w.WailsBridge.invoke(s);
                if (reply)
                    this.onNativeMessage(reply);
            };
        }
        return undefined;
    }
    registerDownlink() {
        const w = globalThis;
        const onMsg = (e) => {
            if (typeof e.data === "string")
                this.onNativeMessage(e.data);
        };
        if (w.chrome?.webview?.addEventListener) {
            w.chrome.webview.addEventListener("message", onMsg);
        }
        else if (typeof w.addEventListener === "function") {
            w.addEventListener("message", onMsg);
        }
        // 供原生 / Android 桥接调用
        w.__wailsNative = { onMessage: (json) => this.onNativeMessage(json) };
        // 桌面模式事件下行入口。
        // 后端 EventIPCTransport.DispatchWailsEvent 不走 postMessage 回传，而是对每个窗口执行
        //   ExecuteScriptAsync("window._wailsEmitEvent && window._wailsEmitEvent(name, data, senderWindowId, targetWindowId)")
        // 因为后端带 `&&` 短路保护，若此全局缺失，事件会被静默丢弃且不报错。
        // 必须挂载，否则桌面模式下 wails.events.on(...) 收不到任何后端事件。
        // OPT-EVENT-002：第四参数 targetWindowId 标识定向事件（null = 广播）。
        w._wailsEmitEvent = (name, data, senderWindowId, targetWindowId) => this._emitEvent(name, data, senderWindowId ?? null, targetWindowId ?? null);
    }
    connectWs() {
        if (typeof WebSocket === "undefined")
            return;
        try {
            // OPT-IPC-002：携带 handshake token（查询参数，WebSocket 无法自定义请求头）
            const tokenQuery = this.ipcToken ? `?token=${encodeURIComponent(this.ipcToken)}` : "";
            this.ws = new WebSocket(this.wsUrl + tokenQuery);
        }
        catch {
            return;
        }
        this.ws.onmessage = (e) => {
            try {
                const data = typeof e.data === "string" ? JSON.parse(e.data) : e.data;
                if (data && data.type === "event" && typeof data.name === "string") {
                    this._emitEvent(data.name, data.data, data.senderWindowId ?? null, data.targetWindowId ?? null);
                    return;
                }
                this.handleResponse(data);
            }
            catch {
                /* ignore malformed */
            }
        };
        this.ws.onclose = () => {
            this.ws = undefined;
            if (this.serverMode) {
                this.reconnectTimer = setTimeout(() => this.connectWs(), 3000);
            }
        };
        this.ws.onerror = () => {
            try {
                this.ws?.close();
            }
            catch {
                /* ignore */
            }
        };
    }
    // ----- 公共调用 API -----
    /**
     * 发起一次需要响应的调用（call / query 等）。
     * @param opts 可选参数。`channel`：绑定通道 ID（RH-IPC-05），payload 会附带
     *   `channelId` 字段，后端命令可通过 `ICommandContext.Channel` 取得通道实例。
     */
    invoke(type, payload, opts) {
        this.ensureInit();
        const id = this.nextId();
        const promise = new Promise((resolve, reject) => {
            this.pending.set(id, { resolve: resolve, reject, cancelled: false });
        });
        promise.callId = id;
        promise.cancel = () => this.cancel(id);
        const body = opts?.channel != null && payload !== null && typeof payload === "object"
            ? { ...payload, channelId: opts.channel }
            : payload;
        void this.dispatch({ id, type, payload: body }).catch(error => {
            const pending = this.pending.get(id);
            this.pending.delete(id);
            if (pending && !pending.cancelled)
                pending.reject(error);
        });
        return promise;
    }
    /** 发起一次无需响应的发送（event.emit / drag / contextmenu）。 */
    send(type, payload) {
        this.ensureInit();
        void this.dispatch({ id: this.nextId(), type, payload }).catch(error => console?.error?.("[wails] send failed:", error));
    }
    /** 取消一个进行中的调用。 */
    cancel(callId) {
        this.ensureInit();
        const p = this.pending.get(callId);
        if (p)
            p.cancelled = true;
        const msg = {
            id: "cancel-" + callId + "-" + Date.now(),
            type: "cancel",
            payload: { callId: String(callId) },
        };
        if (this.serverMode && this.ws && this.ws.readyState === WebSocket.OPEN) {
            this.ws.send(JSON.stringify(msg));
        }
        else {
            void this.sendCancelPost(msg);
        }
    }
    // ----- 事件订阅 -----
    /** 判断事件名是否为通配符模式（`*` 后缀，OPT-EVENT-001）。 */
    static isWildcardPattern(name) {
        return name.length > 0 && name.endsWith("*");
    }
    /** 判断事件名是否匹配订阅模式（精确或通配符前缀匹配，OPT-EVENT-001）。 */
    static matchesPattern(eventName, pattern) {
        if (eventName === pattern)
            return true;
        if (!Transport.isWildcardPattern(pattern))
            return false;
        return eventName.startsWith(pattern.slice(0, -1));
    }
    on(name, cb) {
        // 必须初始化：纯订阅型前端（只订阅、从不主动调用后端）否则永远不会挂载
        // window._wailsEmitEvent，Server 模式下也不会建立 WebSocket，导致事件全部丢失。
        this.ensureInit();
        let set = this.eventCallbacks.get(name);
        if (!set) {
            set = new Set();
            this.eventCallbacks.set(name, set);
        }
        set.add(cb);
        return () => this.off(name, cb);
    }
    once(name, cb) {
        const off = this.on(name, (data, senderWindowId, targetWindowId) => {
            off();
            cb(data, senderWindowId, targetWindowId);
        });
        return off;
    }
    off(name, cb) {
        this.eventCallbacks.get(name)?.delete(cb);
    }
    /** 向后端发送事件（fire-and-forget，event.emit 永不返回响应）。 */
    emit(name, data, targetWindowId) {
        const payload = targetWindowId != null
            ? { name, data, targetWindowId }
            : { name, data };
        this.send("event.emit", payload);
    }
    /**
     * 派发下行事件到本地订阅者（OPT-EVENT-001/002）。
     * 支持通配符模式匹配（`*` 后缀前缀匹配）与定向事件标识透传。
     * RH-IPC-05：`wails:channel:*` 保留命名空间在进入用户回调前被拦截并路由到通道订阅者。
     */
    _emitEvent(name, data, senderWindowId = null, targetWindowId = null) {
        // 通道下行（RH-IPC-05）：事件名 `wails:channel:<id>`，载荷 `{ event, payload, closed }`。
        // 在用户事件回调之前路由，通配符订阅（如 `wails:*`）不会看到通道消息。
        if (name.startsWith(CHANNEL_EVENT_PREFIX)) {
            this._emitChannelMessage(name.slice(CHANNEL_EVENT_PREFIX.length), data);
            return;
        }
        const callbacks = [];
        for (const [pattern, set] of this.eventCallbacks) {
            if (!Transport.matchesPattern(name, pattern))
                continue;
            callbacks.push(...set);
        }
        // 复制一份再遍历：回调内部调用 off()/once() 会改动原 Set，直接遍历会漏派发。
        // 同一回调不会重复触发：一个回调只属于一个订阅模式，此处按订阅集合聚合。
        for (const cb of callbacks) {
            try {
                cb(data, senderWindowId, targetWindowId);
            }
            catch (err) {
                // 单个订阅者异常不应影响其他订阅者
                console?.error?.(`[wails] event "${name}" callback threw:`, err);
            }
        }
    }
    // ----- 通道订阅（RH-IPC-05） -----
    /** 订阅通道下行消息，返回取消订阅函数。 */
    onChannelMessage(id, cb) {
        let set = this.channelCallbacks.get(id);
        if (!set) {
            set = new Set();
            this.channelCallbacks.set(id, set);
        }
        set.add(cb);
        return () => {
            const cur = this.channelCallbacks.get(id);
            if (!cur)
                return;
            cur.delete(cb);
            if (cur.size === 0)
                this.channelCallbacks.delete(id);
        };
    }
    /** 派发通道下行消息到订阅者。载荷形如 `{ event, payload, closed }`。 */
    _emitChannelMessage(id, data) {
        const d = (data ?? {});
        const set = this.channelCallbacks.get(id);
        if (!set)
            return;
        for (const cb of [...set]) {
            try {
                cb(d.payload, d.event ?? null, d.closed === true);
            }
            catch (err) {
                console?.error?.(`[wails] channel "${id}" callback threw:`, err);
            }
        }
    }
    // ----- 通道分发 -----
    async dispatch(msg) {
        if (this.serverMode && this.ws && this.ws.readyState === WebSocket.OPEN) {
            this.ws.send(JSON.stringify(msg));
            return;
        }
        const native = this.nativePost;
        if (native) {
            const s = JSON.stringify(msg);
            if (s.length <= NATIVE_MAX_LENGTH) {
                native(s);
                return;
            }
        }
        await this.sendSchemePost(msg);
    }
    /**
     * 通过 `POST /wails/message` 单次发送（不分块）。
     * 桌面模式由平台请求拦截（WebResourceRequested / wails:// scheme /
     * ShouldInterceptRequest）承载，Server 模式是 WS 断开时的兜底。
     */
    async sendSchemePost(msg) {
        const body = JSON.stringify(msg);
        const resp = await fetch(this.messageUrl, {
            method: "POST",
            headers: this.buildHeaders(),
            body,
        });
        if (!resp.ok)
            throw new Error(`IPC HTTP ${resp.status}`);
        const text = await resp.text();
        if (!text) {
            if (this.pending.has(msg.id))
                throw new Error("IPC 响应为空");
            return;
        }
        const response = JSON.parse(text);
        if (this.pending.has(msg.id) && response?.id !== msg.id)
            throw new Error("IPC 响应 ID 不匹配");
        this.handleResponse(response);
    }
    /**
     * 构造 HTTP 请求头（OPT-IPC-002）。
     * 当注入 ipcToken 时附带 `x-wails-token`，供后端校验 handshake token。
     */
    buildHeaders() {
        const headers = { "Content-Type": "application/json" };
        if (this.ipcToken) {
            headers["x-wails-token"] = this.ipcToken;
        }
        return headers;
    }
    async sendCancelPost(msg) {
        try {
            await fetch(this.messageUrl, {
                method: "POST",
                headers: this.buildHeaders(),
                body: JSON.stringify(msg),
            });
        }
        catch (err) {
            console?.error?.("[wails] cancel failed:", err);
        }
    }
    onNativeMessage(json) {
        try {
            if (/^\{"type":"ipc\.challenge","id":"[0-9a-f]{32}"\}$/.test(json)) {
                if (!this.serverMode)
                    this.nativePost?.(json);
                return;
            }
            const data = JSON.parse(json);
            if (data && data.type === "event" && typeof data.name === "string") {
                const evt = data;
                this._emitEvent(evt.name, evt.data, evt.senderWindowId ?? null, evt.targetWindowId ?? null);
                return;
            }
            this.handleResponse(data);
        }
        catch {
            /* ignore malformed */
        }
    }
    handleResponse(data) {
        const id = data?.id;
        if (!id)
            return;
        const p = this.pending.get(id);
        if (!p)
            return;
        this.pending.delete(id);
        if (p.cancelled)
            return; // 已取消，丢弃
        try {
            const value = unpack(data);
            p.resolve(value);
        }
        catch (err) {
            p.reject(err);
        }
    }
    nextId() {
        return String(++this.counter);
    }
}
/**
 * 解包双层响应：`result.result` 为业务值，`result.error` 为业务错误。
 * 兼容 `type === "error"` 的顶层错误信封，以及无嵌套的旧格式。
 */
export function unpack(data) {
    if (!data)
        throw toCallError("空响应");
    const outer = data.result;
    if (outer && typeof outer === "object" && "error" in outer) {
        if (outer.error)
            throw toCallError(outer.error);
        return outer.result;
    }
    return outer;
}
/** 计算绑定方法 ID（FNV-1a 32 位，对应后端 FullName 哈希）。 */
export function bindingId(fullName) {
    return fnv1a(fullName);
}
/**
 * 全局传输单例。
 *
 * 通过 `globalThis.__wailsTransport` 做跨副本交接：同一页面若因打包边界
 * （主 bundle + 动态 import 的子 chunk、或宿主注入脚本与应用 bundle 并存）
 * 加载了多份本模块，各副本必须共用同一个 Transport 实例，否则
 * pending 表与事件订阅表会被割裂，出现「调用无响应」「事件收不到」。
 */
const transportHost = globalThis;
transportHost.__wailsTransport ?? (transportHost.__wailsTransport = new Transport());
export const transport = transportHost.__wailsTransport;
// 仅加载模块而未发起业务调用的桌面页面也需要接收宿主事件。
transport.init(true);
//# sourceMappingURL=transport.js.map
