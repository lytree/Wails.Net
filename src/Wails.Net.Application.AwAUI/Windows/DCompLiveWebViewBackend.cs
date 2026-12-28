#if WINDOWS
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using AwAUI.Platform;
using AwAUI.WebView;
using AwAUI.Win32;
using Microsoft.Web.WebView2.Core;
using AwColor = AwAUI.Color;

namespace Wails.Net.Application.AwAUI;

/// <summary>
/// Windows 实时 WebView 合成后端：基于 WebView2 CompositionController（ICoreWebView2CompositionController）
/// 与 DirectComposition 视觉树渲染，不走原生网页 HWND 位图叠加，也不以截图冒充实时画面。
/// 对应 Wails 架构路线图的 P3 实时合成独立后端。
/// </summary>
public sealed class DCompLiveWebViewBackend : WebViewBackend
{
    static readonly object s_envGate = new();
    static readonly Dictionary<string, Task<CoreWebView2Environment>> s_environments = new(StringComparer.Ordinal);

    public override string Name => "Windows WebView2 (DirectComposition Live)";

    public override WebViewCapabilities Capabilities =>
        WebViewCapabilities.CustomSchemes
        | WebViewCapabilities.PreloadScripts
        | WebViewCapabilities.DevTools
        | WebViewCapabilities.SnapshotCapture
        | WebViewCapabilities.IncognitoProfile
        | WebViewCapabilities.ProcessCrashRecovery
        | WebViewCapabilities.CustomSchemeRequestHeaders
        | WebViewCapabilities.CustomSchemeRequestBody
        | WebViewCapabilities.CustomSchemeStreamingResponse
        | WebViewCapabilities.TransparentBackground;

    internal static Task<CoreWebView2Environment> GetEnvironmentAsync(WebViewCreationOptions options)
    {
        var schemes = new List<CustomSchemeRegistration>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in WebViewRegistry.GlobalSchemes) if (known.Add(s.Scheme)) schemes.Add(s);
        foreach (var s in options.CustomSchemes) if (known.Add(s.Scheme)) schemes.Add(s);
        if (known.Add("app")) schemes.Add(new CustomSchemeRegistration("app"));

        string schemesKey = string.Join(";", schemes.Select(s => $"{s.Scheme}:{s.IsStandard}:{s.IsSecure}:{s.AllowCors}").OrderBy(x => x, StringComparer.Ordinal));
        string key = $"{options.ProfileDirectory ?? string.Empty}|{options.IsIncognito}|{schemesKey}";

        lock (s_envGate)
        {
            if (s_environments.TryGetValue(key, out var cached)) return cached;
            var task = CreateEnvironmentAsync(options, schemes);
            s_environments[key] = task;
            return task;
        }
    }

    static async Task<CoreWebView2Environment> CreateEnvironmentAsync(WebViewCreationOptions options, List<CustomSchemeRegistration> schemes)
    {
        var envOptions = new CoreWebView2EnvironmentOptions();
        foreach (var scheme in schemes)
        {
            var reg = new CoreWebView2CustomSchemeRegistration(scheme.Scheme)
            {
                TreatAsSecure = scheme.IsSecure,
                HasAuthorityComponent = scheme.IsStandard
            };
            if (scheme.AllowCors) reg.AllowedOrigins.Add("*");
            envOptions.CustomSchemeRegistrations.Add(reg);
        }
        string? userDataFolder = string.IsNullOrWhiteSpace(options.ProfileDirectory) ? null : options.ProfileDirectory;
        return await CoreWebView2Environment.CreateAsync(null, userDataFolder, envOptions).ConfigureAwait(true);
    }

    public override Task<WebViewInstance> CreateInstanceAsync(
        WindowImpl hostWindow,
        WebViewCreationOptions options,
        IWebViewEvents events,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(hostWindow);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(events);
        return CreateAsync(hostWindow, options, events, ct);
    }

    static async Task<WebViewInstance> CreateAsync(WindowImpl hostWindow, WebViewCreationOptions options, IWebViewEvents events, CancellationToken ct)
    {
        var handle = hostWindow.TryGetPlatformHandle();
        IntPtr hwnd = handle?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            throw new WebViewInitializationException(WebViewFailureReason.NativeHostUnsupported, "AwAUI 实时合成需要 Win32 原生窗口句柄。");

        ct.ThrowIfCancellationRequested();
        var session = DCompLiveSession.GetOrCreate(hwnd);
        CoreWebView2Environment env;
        try
        {
            env = await GetEnvironmentAsync(options).WaitAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new WebViewInitializationException(WebViewFailureReason.RuntimeNotFound, $"WebView2 环境初始化失败：{ex.Message}", ex);
        }

        ct.ThrowIfCancellationRequested();
        CoreWebView2CompositionController controller;
        try
        {
            controller = await env.CreateCoreWebView2CompositionControllerAsync(session.Hwnd).WaitAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new WebViewInitializationException(WebViewFailureReason.InternalError, $"CreateCoreWebView2CompositionController 失败：{ex.Message}", ex);
        }

        var instance = new DCompWebViewInstance(session, hostWindow, controller, env, options, events);
        try
        {
            instance.InitializeVisual();
            await instance.InitializeCoreAsync(ct).ConfigureAwait(true);
            session.Register(instance);
            return instance;
        }
        catch
        {
            instance.Dispose();
            throw;
        }
    }
}

/// <summary>基于 CompositionController 的实时网页实例；通过辅助 HWND 槽位接收 AwAUI 的布局与可见性同步。</summary>
internal sealed class DCompWebViewInstance : WebViewInstance
{
    static int s_nextSortOrder;

    readonly DCompLiveSession _session;
    readonly WindowImpl _hostWindow;
    readonly CoreWebView2CompositionController _controller;
    readonly CoreWebView2 _core;
    readonly CoreWebView2Environment _env;
    readonly WebViewCreationOptions _options;
    readonly IWebViewEvents _events;
    readonly Dictionary<string, WebResourceHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _filteredSchemes = new(StringComparer.OrdinalIgnoreCase);

    IntPtr _visualPtr;
    IntPtr _clipPtr;
    object? _visualComObject;
    bool _disposed;
    bool _visualsCleaned;
    bool _isWebViewFocused;
    int _boundsX, _boundsY, _boundsW, _boundsH;

    public IntPtr HelperHwnd { get; }
    public IntPtr ClipHwnd { get; private set; }
    public IntPtr VisualPtr => _visualPtr;
    public int SortOrder { get; }

    public override NativeViewHandle NativeHandle => new(HelperHwnd, "awaui-live");

    // WebView2 原生支持 window.chrome.webview.postMessage，控制器据此注入 window.awaui 桥垫片。
    public override string? NativePostMessageExpression => "window.chrome.webview.postMessage";

    internal DCompWebViewInstance(
        DCompLiveSession session,
        WindowImpl hostWindow,
        CoreWebView2CompositionController controller,
        CoreWebView2Environment env,
        WebViewCreationOptions options,
        IWebViewEvents events)
    {
        _session = session;
        _hostWindow = hostWindow;
        _controller = controller;
        _env = env;
        _options = options;
        _events = events;
        _core = controller.CoreWebView2;
        SortOrder = Interlocked.Increment(ref s_nextSortOrder);

        // 辅助 HWND 仅用于承载 AwAUI NativeViewHostElement 的槽位几何计算，自身不绘制任何像素。
        HelperHwnd = DCompNative.CreateWindowEx(
            0, "STATIC", string.Empty, DCompNative.WS_CHILD | DCompNative.WS_CLIPSIBLINGS,
            0, 0, 0, 0, session.Hwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (HelperHwnd == IntPtr.Zero)
            throw new WebViewInitializationException(WebViewFailureReason.NativeHostUnsupported, "无法创建实时合成辅助槽位窗口。");
    }

    internal void InitializeVisual()
    {
        _visualPtr = DCompNative.CreateVisual(_session.Device);
        _clipPtr = DCompNative.CreateRectangleClip(_session.Device);
        DCompNative.SetClip(_visualPtr, _clipPtr);
        _visualComObject = Marshal.GetObjectForIUnknown(_visualPtr);
        _controller.RootVisualTarget = _visualComObject;
        _controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
        _controller.ShouldDetectMonitorScaleChanges = false;
        _controller.RasterizationScale = (float)Math.Max(0.5, _hostWindow.RenderScale);
        _controller.Bounds = new Rectangle(0, 0, 16, 16);
        _controller.IsVisible = true;
        SetBackgroundColor(_options.DefaultBackgroundColor ?? new AwColor(0f, 0f, 0f, 0f));

        _controller.CursorChanged += OnCursorChanged;
        _controller.GotFocus += OnControllerGotFocus;
        _controller.LostFocus += OnControllerLostFocus;
        _controller.MoveFocusRequested += OnMoveFocusRequested;
    }

    internal async Task InitializeCoreAsync(CancellationToken ct)
    {
        _core.Settings.IsScriptEnabled = _options.AllowJavaScript;
        _core.Settings.AreDevToolsEnabled = _options.EnableDevTools;
        if (!string.IsNullOrWhiteSpace(_options.UserAgent)) _core.Settings.UserAgent = _options.UserAgent;

        _core.NavigationStarting += OnNavigationStarting;
        _core.NavigationCompleted += OnNavigationCompleted;
        _core.DocumentTitleChanged += OnDocumentTitleChanged;
        _core.WebMessageReceived += OnWebMessageReceived;
        _core.NewWindowRequested += OnNewWindowRequested;
        _core.ProcessFailed += OnProcessFailed;
        _core.PermissionRequested += OnPermissionRequested;
        _core.WebResourceRequested += OnWebResourceRequested;

        if (_options.CustomSchemes.Count == 0)
        {
            EnsureSchemeFilter("app");
        }
        foreach (var s in _options.CustomSchemes) EnsureSchemeFilter(s.Scheme);
        foreach (var s in WebViewRegistry.GlobalSchemes) EnsureSchemeFilter(s.Scheme);

        ct.ThrowIfCancellationRequested();
    }

    void EnsureSchemeFilter(string scheme)
    {
        if (string.IsNullOrWhiteSpace(scheme)) return;
        if (_filteredSchemes.Add(scheme))
            _core.AddWebResourceRequestedFilter($"{scheme}://*", CoreWebView2WebResourceContext.All);
    }

    // ClipHwnd 由 Win32NativeViewSlot 在挂接后创建；读取辅助 HWND 的当前父句柄以获取实际裁剪容器。
    internal IntPtr CurrentClipHwnd
    {
        get
        {
            if (HelperHwnd == IntPtr.Zero) return _session.Hwnd;
            IntPtr parent = DCompNative.GetParent(HelperHwnd);
            return parent != IntPtr.Zero ? parent : _session.Hwnd;
        }
    }

    internal bool ShouldAttachToTree { get; private set; }
    internal bool IsVisualActive => !_disposed && ShouldAttachToTree && _visualPtr != IntPtr.Zero;
    internal DCompPixelRect VisibleRectPx { get; private set; }
    internal IntPtr CursorHandle { get; private set; }

    public void SyncVisualLayoutAndOrder()
    {
        if (_disposed) return;
        SyncVisualLayout();
        _session.NotifyInstanceLayoutChanged();
    }

    internal bool SyncVisualLayout()
    {
        if (_disposed || _visualPtr == IntPtr.Zero) return false;
        IntPtr clipHwnd = CurrentClipHwnd;

        // 通过辅助 HWND 与裁剪容器 HWND 的实际 Win32 几何还原 NativeViewLayout 的物理像素 Bounds 与 ClipRect。
        // Win32NativeViewSlot.UpdateLayout 已将 AwAUI 计算好的 Bounds/ClipRect 写入这两个窗口。
        bool clipVisible = DCompNative.IsWindow(clipHwnd) && DCompNative.IsWindowVisible(clipHwnd);
        DCompPixelRect boundsPx = ReadClientRectRelative(HelperHwnd, _session.Hwnd);
        DCompPixelRect clipPx = clipHwnd != _session.Hwnd
            ? ReadClientRectRelative(clipHwnd, _session.Hwnd)
            : boundsPx;

        // 如果槽位尚未完成第一次布局（尺寸仍为 0），暂不挂载视觉。
        bool visible = clipVisible && !boundsPx.IsEmpty && _hostWindow.IsVisible;
        var visibleIntersection = DCompPixelRect.Intersect(boundsPx, clipPx);

        double scale = _hostWindow.RenderScale > 0 ? _hostWindow.RenderScale : 1.0;
        bool changed = false;
        try
        {
            if (_boundsX != boundsPx.X || _boundsY != boundsPx.Y || _boundsW != boundsPx.Width || _boundsH != boundsPx.Height)
            {
                _boundsX = boundsPx.X; _boundsY = boundsPx.Y;
                _boundsW = boundsPx.Width; _boundsH = boundsPx.Height;
                DCompNative.SetOffset(_visualPtr, boundsPx.X, boundsPx.Y);
                _controller.Bounds = new Rectangle(0, 0, Math.Max(1, boundsPx.Width), Math.Max(1, boundsPx.Height));
                changed = true;
            }

            float left = visibleIntersection.X - boundsPx.X;
            float top = visibleIntersection.Y - boundsPx.Y;
            float right = Math.Max(left, visibleIntersection.Right - boundsPx.X);
            float bottom = Math.Max(top, visibleIntersection.Bottom - boundsPx.Y);
            DCompNative.SetClipRect(_clipPtr, left, top, right, bottom, 0f);

            float raster = (float)scale;
            if (Math.Abs(_controller.RasterizationScale - raster) > 0.001f)
                _controller.RasterizationScale = raster;

            VisibleRectPx = visible && visibleIntersection.Width > 0 && visibleIntersection.Height > 0
                ? visibleIntersection : default;
            ShouldAttachToTree = VisibleRectPx.Width > 0 && VisibleRectPx.Height > 0;
        }
        catch (COMException)
        {
            // 设备丢失或浏览器进程恢复期间视觉暂不可用；下次帧同步自动重试。
            ShouldAttachToTree = false;
        }
        return changed;
    }

    static DCompPixelRect ReadClientRectRelative(IntPtr window, IntPtr relativeTo)
    {
        if (!DCompNative.IsWindow(window) || !DCompNative.GetWindowRect(window, out var r)) return default;
        var tl = new DCompNative.POINT { X = r.Left, Y = r.Top };
        var br = new DCompNative.POINT { X = r.Right, Y = r.Bottom };
        DCompNative.ScreenToClient(relativeTo, ref tl);
        DCompNative.ScreenToClient(relativeTo, ref br);
        return new DCompPixelRect(tl.X, tl.Y, Math.Max(0, br.X - tl.X), Math.Max(0, br.Y - tl.Y));
    }

    internal bool TryMapClientPoint(int px, int py, out int localX, out int localY)
    {
        localX = px - _boundsX;
        localY = py - _boundsY;
        return IsVisualActive && localX >= 0 && localY >= 0 && localX < _boundsW && localY < _boundsH;
    }

    internal void SendMouse(CoreWebView2MouseEventKind kind, CoreWebView2MouseEventVirtualKeys keys, uint data, int x, int y)
    {
        if (_disposed) return;
        try { _controller.SendMouseInput(kind, keys, data, new Point(x, y)); }
        catch (COMException) { }
    }

    internal void EnsureFocusedForMouse()
    {
        if (_disposed || _isWebViewFocused) return;
        FocusWebView();
    }

    internal void FocusWebView()
    {
        if (_disposed) return;
        try { _controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch (COMException) { }
    }

    public override void Navigate(Uri uri)
    {
        if (_disposed || uri is null) return;
        _core.Navigate(uri.AbsoluteUri);
    }

    public override void LoadHtml(string html, Uri? baseUri) =>
        _core.NavigateToString(html ?? string.Empty);

    public override void GoBack() { if (_disposed || !_core.CanGoBack) return; _core.GoBack(); }
    public override void GoForward() { if (_disposed || !_core.CanGoForward) return; _core.GoForward(); }
    public override void Reload() { if (!_disposed) _core.Reload(); }
    public override void Stop() { if (!_disposed) _core.Stop(); }

    public override void SetZoomFactor(double zoom) { if (!_disposed) _controller.ZoomFactor = zoom; }

    public override void SetBackgroundColor(AwColor color)
    {
        if (_disposed) return;
        int r = (int)Math.Clamp(Math.Round(color.R * 255f), 0, 255);
        int g = (int)Math.Clamp(Math.Round(color.G * 255f), 0, 255);
        int b = (int)Math.Clamp(Math.Round(color.B * 255f), 0, 255);
        int a = (int)Math.Clamp(Math.Round(color.A * 255f), 0, 255);
        try { _controller.DefaultBackgroundColor = Color.FromArgb(a, r, g, b); }
        catch (COMException)
        {
            // 部分 WebView2 版本拒绝非 0/255 的半透明 alpha，退回全透明或不透明。
            int fallbackA = a < 128 ? 0 : 255;
            try { _controller.DefaultBackgroundColor = Color.FromArgb(fallbackA, r, g, b); } catch { }
        }
    }

    public override void AddPreloadScript(string script)
    {
        if (_disposed || string.IsNullOrEmpty(script)) return;
        _ = AddScriptSafeAsync(script);
    }

    async Task AddScriptSafeAsync(string script)
    {
        try { await _core.AddScriptToExecuteOnDocumentCreatedAsync(script).ConfigureAwait(true); }
        catch (COMException) { }
    }

    public override async Task<WebScriptResult> EvaluateScriptAsync(string script, CancellationToken ct)
    {
        if (_disposed) return WebScriptResult.Fail("WebView 已释放。");
        try
        {
            string json = await _core.ExecuteScriptAsync(script ?? string.Empty).WaitAsync(ct).ConfigureAwait(true);
            return WebScriptResult.Ok(json);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return WebScriptResult.Fail(ex.Message); }
    }

    public override void PostWebMessage(string message)
    {
        if (_disposed) return;
        // 与 AwAUI Win32 后端一致：通过 window.__awaui_dispatch 精确投递字符串给 window.awaui 监听器。
        _ = ExecuteDispatchAsync(WebViewBridgeProtocol.BuildDispatchCall(message ?? string.Empty));
    }

    async Task ExecuteDispatchAsync(string script)
    {
        try { _ = await _core.ExecuteScriptAsync(script).ConfigureAwait(true); }
        catch (COMException) { }
    }

    public override void RegisterResourceHandler(string scheme, WebResourceHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        ArgumentNullException.ThrowIfNull(handler);
        if (_disposed) return;
        _handlers[scheme] = handler;
        EnsureSchemeFilter(scheme);
    }

    public override async Task<global::AwAUI.Graphics.Bitmap?> CaptureSnapshotAsync(CancellationToken ct)
    {
        if (_disposed) return null;
        try
        {
            using var ms = new MemoryStream();
            await _core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms).WaitAsync(ct).ConfigureAwait(true);
            return global::AwAUI.Imaging.PngCodec.Decode(ms.ToArray());
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    public override void OpenDevTools() { if (!_disposed) _core.OpenDevToolsWindow(); }

    void OnCursorChanged(object? sender, object e) => CursorHandle = _controller.Cursor;
    void OnControllerGotFocus(object? sender, object e) => _isWebViewFocused = true;
    void OnControllerLostFocus(object? sender, object e) => _isWebViewFocused = false;

    void OnMoveFocusRequested(object? sender, CoreWebView2MoveFocusRequestedEventArgs e)
    {
        // WebView 内 Tab 循环由 WebView2 处理；当焦点需移出到宿主时交还主窗口。
        if (_disposed) return;
        if (e.Reason == CoreWebView2MoveFocusReason.Next || e.Reason == CoreWebView2MoveFocusReason.Previous)
        {
            // 保持默认循环行为，不拦截，让网页内表单可正常 Tab；仅当用户通过 AwAUI 焦点槽位移出时由 slot.Focus 接管。
        }
    }

    void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        var uri = new Uri(e.Uri, UriKind.Absolute);
        var args = new WebNavigationStartingEventArgs(uri, isMainFrame: true, isUserInitiated: true)
        {
            Cancel = false
        };
        _events.OnNavigationStarting(args);
        if (args.Cancel)
        {
            e.Cancel = true;
            return;
        }
    }

    void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        Uri uri = Uri.TryCreate(_core.Source, UriKind.Absolute, out var parsed) ? parsed : new Uri("about:blank");
        _events.OnNavigationCompleted(new WebNavigationCompletedEventArgs(uri, e.IsSuccess,
            (int?)e.HttpStatusCode, e.WebErrorStatus.ToString()));
        _events.OnHistoryStateChanged(_core.CanGoBack, _core.CanGoForward);
    }

    void OnDocumentTitleChanged(object? sender, object e) => _events.OnTitleChanged(_core.DocumentTitle ?? string.Empty);

    void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string message = e.TryGetWebMessageAsString() ?? e.WebMessageAsJson ?? string.Empty;
        string origin = string.Empty;
        try { origin = new Uri(e.Source).GetLeftPart(UriPartial.Authority); } catch { }
        _events.OnWebMessageReceived(message, origin);
    }

    void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var args = new WebNewWindowRequestedEventArgs(new Uri(e.Uri, UriKind.Absolute), e.IsUserInitiated);
        _events.OnNewWindowRequested(args);
        if (args.Handled || !args.IsUserInitiated) e.Handled = true;
    }

    void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        var kind = e.ProcessFailedKind.ToString() switch
        {
            "OutOfMemory" or "OutOfMemoryProcess" => WebProcessTerminationKind.OutOfMemory,
            "BrowserProcessExited" or "RenderProcessKilled" => WebProcessTerminationKind.Crashed,
            _ => WebProcessTerminationKind.Unknown
        };
        _events.OnProcessTerminated(kind);
    }

    void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        var kind = e.PermissionKind.ToString() switch
        {
            "VideoCapture" => WebPermissionKind.Camera,
            "AudioCapture" => WebPermissionKind.Microphone,
            "Geolocation" => WebPermissionKind.Geolocation,
            "Notifications" => WebPermissionKind.Notifications,
            "ClipboardRead" => WebPermissionKind.ClipboardRead,
            _ => WebPermissionKind.Unknown
        };
        string origin = Uri.TryCreate(e.Uri, UriKind.Absolute, out var originUri) ? originUri.GetLeftPart(UriPartial.Authority) : (e.Uri ?? string.Empty);
        var args = new WebPermissionRequestedEventArgs(origin, kind);
        _events.OnPermissionRequested(args);
        if (args.Decision == WebPermissionDecision.Default) return;
        e.State = args.Decision == WebPermissionDecision.Allow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
        e.Handled = true;
    }

    void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!_handlers.TryGetValue(e.Request.Uri.Split("://")[0], out var handler))
        {
            string uri = e.Request.Uri;
            int idx = uri.IndexOf("://", StringComparison.Ordinal);
            string scheme = idx > 0 ? uri[..idx] : string.Empty;
            if (!_handlers.TryGetValue(scheme, out handler)) return;
        }

        var deferral = e.GetDeferral();
        _ = ServeResourceAsync(e, handler, deferral);
    }

    async Task ServeResourceAsync(CoreWebView2WebResourceRequestedEventArgs e, WebResourceHandler handler, CoreWebView2Deferral deferral)
    {
        try
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in e.Request.Headers) headers[h.Key] = h.Value;
            byte[]? body = null;
            if (e.Request.Content is { } contentStream && contentStream.CanRead)
            {
                using var ms = new MemoryStream();
                await contentStream.CopyToAsync(ms).ConfigureAwait(false);
                if (ms.Length > 0) body = ms.ToArray();
            }

            var request = new WebResourceRequest(
                new Uri(e.Request.Uri), e.Request.Method, headers, e.ResourceContext == CoreWebView2WebResourceContext.Document,
                body is null ? null : new MemoryStream(body, writable: false), body?.Length);

            byte[] responseBytes;
            string contentType;
            int statusCode;
            string reasonPhrase;
            var headerLines = new StringBuilder();

            WebResourceResponse? response = await handler.HandleAsync(request, CancellationToken.None).ConfigureAwait(true);
            if (response is null)
            {
                e.Response = _env.CreateWebResourceResponse(
                    new MemoryStream(ReadOnlySpan<byte>.Empty.ToArray()), 404, "Not Found", "Content-Length: 0\r\n");
                return;
            }

            using (response)
            {
                using (var ms = new MemoryStream())
                {
                    response.Content.CopyTo(ms);
                    responseBytes = ms.ToArray();
                }
                contentType = response.ContentType;
                statusCode = response.StatusCode;
                reasonPhrase = response.ReasonPhrase;
                bool hasContentType = false;
                foreach (var (name, value) in response.Headers)
                {
                    if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) hasContentType = true;
                    headerLines.Append(name).Append(": ").Append(value).Append("\r\n");
                }
                if (!hasContentType) headerLines.Append("Content-Type: ").Append(contentType).Append("\r\n");
            }

            // 拷贝到独立字节数组，避免释放处理器 response 时关闭 WebView2 正在读取的底层流。
            e.Response = _env.CreateWebResourceResponse(
                new MemoryStream(responseBytes, writable: false), statusCode, reasonPhrase, headerLines.ToString());
        }
        catch (Exception ex)
        {
            try
            {
                e.Response = _env.CreateWebResourceResponse(
                    new MemoryStream(Encoding.UTF8.GetBytes(ex.Message)), 500, "Internal Error", "Content-Type: text/plain; charset=utf-8\r\n");
            }
            catch { }
        }
        finally
        {
            deferral.Complete();
        }
    }

    internal void DetachSession() => CleanupVisuals();

    internal void CleanupVisuals()
    {
        if (_visualsCleaned) return;
        _visualsCleaned = true;
        ShouldAttachToTree = false;
        if (_visualPtr != IntPtr.Zero)
        {
            try { DCompNative.SetClip(_visualPtr, IntPtr.Zero); } catch { }
            DCompNative.Release(_visualPtr);
            _visualPtr = IntPtr.Zero;
        }
        if (_clipPtr != IntPtr.Zero) { DCompNative.Release(_clipPtr); _clipPtr = IntPtr.Zero; }
        try { _controller.RootVisualTarget = null; } catch { }
        if (_visualComObject is not null)
        {
            try { Marshal.FinalReleaseComObject(_visualComObject); } catch { }
            _visualComObject = null;
        }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _session.Unregister(this); } catch { }
        CleanupVisuals();

        _core.WebMessageReceived -= OnWebMessageReceived;
        _core.NavigationStarting -= OnNavigationStarting;
        _core.NavigationCompleted -= OnNavigationCompleted;
        _core.WebResourceRequested -= OnWebResourceRequested;
        _core.PermissionRequested -= OnPermissionRequested;
        _core.ProcessFailed -= OnProcessFailed;

        try { _controller.IsVisible = false; _controller.Close(); } catch { }
        if (HelperHwnd != IntPtr.Zero && DCompNative.IsWindow(HelperHwnd)) DCompNative.DestroyWindow(HelperHwnd);
        GC.SuppressFinalize(this);
    }
}
#endif
