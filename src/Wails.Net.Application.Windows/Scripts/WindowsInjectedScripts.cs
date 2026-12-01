namespace Wails.Net.Application.Platform;

/// <summary>
/// Windows（WebView2）CDP 注入脚本。
/// <para>
/// 两个脚本均<b>逐字</b>取自 Wails v3 Go 版本 <c>v3/pkg/application/</c> 目录：
/// <list type="bullet">
/// <item><see cref="Keepalive"/> ← <c>request_keepalive_windows.js</c>（导航时保留 keepalive 请求的身份标记）</item>
/// <item><see cref="WorkerForwarding"/> ← <c>worker_forwarding_windows.js</c>（修复嵌套 Worker 无法启动，wails#6128）</item>
/// </list>
/// </para>
/// <para>
/// <b>修改约束</b>：脚本内的英文注释（含 wails#6128 背景与 blob/importScripts 解析细节）必须保留，
/// 它们是排查回归的唯一依据；如需调整行为，应先确认上游是否同步修改，避免与基线偏离。
/// </para>
/// </summary>
internal static class WindowsInjectedScripts
{
    /// <summary>
    /// keepalive 请求身份脚本：包裹 <c>fetch</c>，仅对 <c>http://wails.localhost</c> 且
    /// <c>keepalive: true</c> 的请求追加 <c>&amp;__wails_keepalive=&lt;uuid&gt;</c> 片段，
    /// 并通过 <see cref="WindowsRequestCancellation.KeepaliveBinding"/> 上报 <c>start/end/abort/failed</c>。
    /// 在页面与 Worker 脚本执行前注入（<c>Page.addScriptToEvaluateOnNewDocument</c> / 子会话 <c>Runtime.evaluate</c>）。
    /// </summary>
    internal const string Keepalive = """
// DevTools reports page teardown as ERR_ABORTED even for keepalive fetches.
// Preserve those requests until completion or explicit AbortSignal cancellation.
// This script runs before page/worker scripts and only marks local keepalive calls.
(() => {
    const notify = globalThis.__wailsAssetKeepalive;
    const nativeFetch = globalThis.fetch;
    if (typeof notify !== 'function' || typeof nativeFetch !== 'function') return;
    globalThis.fetch = function(input, init) {
        // Leave the usual fetch path untouched, including external requests.
        if (!(init && init.keepalive) && !(input instanceof Request && input.keepalive)) {
            return Reflect.apply(nativeFetch, this, arguments);
        }
        let request;
        try { request = new Request(input, init); }
        catch (error) { return Promise.reject(error); }
        const url = new URL(request.url);
        if (!request.keepalive || request.signal.aborted || url.protocol !== 'http:' || url.hostname !== 'wails.localhost') {
            return nativeFetch.call(this, request);
        }
        const id = crypto.randomUUID();
        const send = state => notify(JSON.stringify({ ID: id, State: state }));
        const abort = () => send('abort');
        url.hash += '&__wails_keepalive=' + id;
        send('start');
        request.signal.addEventListener('abort', abort, { once: true });
        const dispatch = async () => {
            const options = {
                method: request.method, headers: request.headers, mode: request.mode,
                credentials: request.credentials, cache: request.cache, redirect: request.redirect,
                referrer: request.referrer, referrerPolicy: request.referrerPolicy,
                integrity: request.integrity, keepalive: true, signal: request.signal,
            };
            // A Request body is exposed as a stream, which keepalive forbids as
            // input. Materialise it before rebuilding the URL; native fetch
            // still enforces its keepalive body-size limit.
            if (request.body !== null) options.body = await request.arrayBuffer();
            return nativeFetch.call(this, url, options);
        };
        return dispatch().then(response => {
            request.signal.removeEventListener('abort', abort);
            send('end');
            return response;
        }, error => {
            request.signal.removeEventListener('abort', abort);
            // WebView2 rejects the promise on navigation even though keepalive
            // permits an already dispatched Go handler to finish its work.
            send(request.signal.aborted ? 'abort' : 'failed');
            throw error;
        });
    };
})();
""";

    /// <summary>
    /// 嵌套 Worker 转发脚本：替换 <c>globalThis.Worker</c>，把同源 <c>wails.localhost</c> 的 Worker 脚本
    /// 改为「blob URL + <c>import</c> 原始绝对 URL」启动，绕开 WebView2 无法为 Worker 内发起的
    /// Worker 请求提供脚本的限制（wails#6128）。非受影响来源一律透传。
    /// </summary>
    internal const string WorkerForwarding = """
// WebView2 cannot start a dedicated Worker whose script is requested by another
// Worker from the asset server. The request does reach the server and is
// answered with the correct body and Content-Type, but the nested Worker still
// never starts and fires a silent error event (wails#6128). Scripts requested
// from the document, and blob-backed workers, are served normally.
//
// Injected into every attached Worker before its first script runs. It replaces
// globalThis.Worker so that a same-origin URL is fetched through a blob URL that
// only *imports* the original absolute URL, which WebView2 does serve. Inlining
// the source instead would change import.meta.url to the blob URL and break
// libraries such as Emscripten's pthread pool.
//
// The forward keeps the original script URL as the worker's base, so relative
// Worker(), importScripts(), fetch() and Request() URLs still resolve against
// the real script URL instead of the blob URL the forwarded worker runs from.
(() => {
    'use strict';

    if (globalThis.__wailsWorkerForwarding) return;
    const NativeWorker = globalThis.Worker;
    if (typeof NativeWorker !== 'function') return;
    globalThis.__wailsWorkerForwarding = true;

    const NativeFetch = globalThis.fetch;
    const NativeRequest = globalThis.Request;
    const NativeImportScripts = globalThis.importScripts;

    // The script URL this worker was created from. A forwarded worker runs from a
    // blob URL, so the generated entry records the original URL in
    // __wailsWorkerBase before the forwarded script is imported.
    const workerBase = () => {
        const forwarded = globalThis.__wailsWorkerBase;
        if (typeof forwarded === 'string' && forwarded !== '') return forwarded;
        const location = globalThis.location;
        return location && typeof location.href === 'string' ? location.href : undefined;
    };

    // Resolve a URL the way the worker's own script would, not against the blob
    // URL a forwarded worker actually runs from.
    const resolve = value => {
        const reference = workerBase();
        if (reference === undefined) return value;
        try { return new URL(value, reference).href; } catch (_) { return value; }
    };

    // Only asset-server requests from this worker's own origin are affected by
    // the WebView2 limitation. Cross-origin worker scripts keep their normal
    // CORS-checked handling.
    const sameOrigin = value => {
        const reference = workerBase();
        if (reference === undefined) return false;
        try { return new URL(value).origin === new URL(reference).origin; } catch (_) { return false; }
    };

    // Only the Wails asset-server origin is affected by the WebView2
    // limitation, so only its worker URLs need forwarding. A worker attached on
    // any other HTTP(S) origin keeps the native constructor: its requests go
    // through the normal network stack and a worker-src 'self' policy would
    // reject the replacement blob worker that the original URL satisfies.
    // This mirrors the asset host bound into the Fetch interception patterns.
    const affectedOrigin = value => {
        try { return new URL(value).hostname === 'wails.localhost'; } catch (_) { return false; }
    };

    const forward = (target, module) =>
        'globalThis.__wailsWorkerBase = ' + JSON.stringify(target) + ';\n' +
        (module
            // A static import is hoisted and would evaluate the target before the
            // base is recorded, so import it dynamically once the base is set.
            // The await is top-level on purpose: if the target fails to load, the
            // entry module's evaluation rejects and WebView2 fires the parent's
            // Worker error event. A discarded promise would surface the failure
            // only as a silent unhandled rejection in the child instead.
            ? 'await import(' + JSON.stringify(target) + ');\n'
            // importScripts is synchronous, so a failed load already throws and
            // fires the parent's Worker error event.
            : 'importScripts(' + JSON.stringify(target) + ');\n');

    globalThis.Worker = class extends NativeWorker {
        constructor(url, options) {
            const settings = options || {};
            const script = typeof url === 'string' ? url : url && typeof url.href === 'string' ? url.href : null;
            if (script === null) {
                super(url, settings);
                return;
            }
            const target = resolve(script);
            const forwardable = /^https?:/i.test(target) && sameOrigin(target) && affectedOrigin(target);
            if (!forwardable) {
                super(target, settings);
                return;
            }
            const objectURL = URL.createObjectURL(new Blob([forward(target, settings.type === 'module')], { type: 'text/javascript' }));
            try {
                super(objectURL, settings);
            } catch (error) {
                // The worker never started, so the blob is no longer needed.
                URL.revokeObjectURL(objectURL);
                throw error;
            }
            this.__wailsObjectURL = objectURL;
            // A script that fails to load can report its error after the
            // constructor returns, so the catch above would not run. Release the
            // blob when the child reports that error instead of retaining it for
            // the parent's lifetime. A separate listener never clobbers the
            // caller's own onerror handler.
            this.addEventListener('error', () => {
                const pending = this.__wailsObjectURL;
                if (pending) {
                    this.__wailsObjectURL = undefined;
                    URL.revokeObjectURL(pending);
                }
            }, { once: true });
        }

        terminate() {
            // The child can no longer fetch its entry script once terminated, so
            // release the blob instead of retaining it for the parent's lifetime.
            const objectURL = this.__wailsObjectURL;
            if (objectURL) {
                this.__wailsObjectURL = undefined;
                URL.revokeObjectURL(objectURL);
            }
            return super.terminate();
        }
    };

    // A classic worker's own importScripts("./helper.js") would otherwise resolve
    // against the blob entry URL. Resolve the arguments against the original
    // script URL first; absolute and cross-origin arguments are unchanged.
    if (typeof NativeImportScripts === 'function') {
        globalThis.importScripts = function () {
            return Reflect.apply(NativeImportScripts, this, Array.prototype.map.call(arguments, resolve));
        };
    }

    if (typeof NativeFetch === 'function') {
        globalThis.fetch = function (input, init) {
            if (typeof input === 'string') input = resolve(input);
            return Reflect.apply(NativeFetch, this, [input, init]);
        };
    }

    if (typeof NativeRequest === 'function') {
        globalThis.Request = class extends NativeRequest {
            constructor(input, init) {
                super(typeof input === 'string' ? resolve(input) : input, init);
            }
        };
    }
})();
""";
}
