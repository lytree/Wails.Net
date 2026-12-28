using System.Text;
using System.Globalization;
using System.Text.Json;
using Wails.Net.Application.Logging;
using Wails.Net.Application.Menus;
using Wails.Net.Application.Webview;
using Wails.Net.Application.Options;
using Wails.Net.Application.Windows;
using Wails.Net.Events;
using Menu = Wails.Net.Application.Menus.Menu;
using WailsApplication = Wails.Net.Application.Application;

#if MACOS
using System.Collections.Concurrent;
using AppKit;
using CoreGraphics;
using Foundation;
using WebKit;
using Wails.Net.Application.Screens;
#endif

namespace Wails.Net.Application.Platform;

#if MACOS
/// <summary>
/// WKWebView 脚本消息处理器（webkit.messageHandlers.external）。
/// </summary>
internal sealed class MacScriptMessageHandler : NSObject, IWKScriptMessageHandler
{
    /// <summary>
    /// 关联的窗口实现。
    /// </summary>
    private readonly MacOSWebviewWindow _window;

    /// <summary>
    /// 构造脚本消息处理器。
    /// </summary>
    /// <param name="window">关联窗口。</param>
    public MacScriptMessageHandler(MacOSWebviewWindow window)
    {
        _window = window;
    }

    /// <inheritdoc />
    [Export("userContentController:didReceiveScriptMessage:")]
    public void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
    {
        if (!message.FrameInfo.MainFrame) return;
        var body = message.Body?.ToString() ?? string.Empty;
        _window.HandleScriptMessage(body);
    }
}

/// <summary>
/// NSWindow 关闭代理：在原生关闭前执行可取消的 WindowClosing，并在关闭后完成清理。
/// </summary>
internal sealed class MacWindowDelegate : NSWindowDelegate
{
    /// <summary>
    /// 关联的窗口实现。
    /// </summary>
    private readonly MacOSWebviewWindow _window;

    /// <summary>
    /// 构造窗口代理。
    /// </summary>
    /// <param name="window">关联的窗口实现。</param>
    public MacWindowDelegate(MacOSWebviewWindow window)
    {
        _window = window;
    }

    /// <inheritdoc />
    public override bool WindowShouldClose(NSObject sender)
    {
        return _window.ShouldCloseNativeWindow();
    }

    /// <inheritdoc />
    public override void DidResize(NSNotification notification)
    {
        _window.DispatchWindowEvent(WindowEventType.WindowResized);
    }

    /// <inheritdoc />
    public override void DidMove(NSNotification notification)
    {
        _window.DispatchWindowEvent(WindowEventType.WindowMoved);
    }

    /// <inheritdoc />
    public override void DidBecomeKey(NSNotification notification)
    {
        _window.DispatchWindowEvent(WindowEventType.WindowFocus);
    }

    /// <inheritdoc />
    public override void DidResignKey(NSNotification notification)
    {
        _window.DispatchWindowEvent(WindowEventType.WindowFocusLost);
    }

    /// <inheritdoc />
    public override void DidMiniaturize(NSNotification notification)
    {
        _window.DispatchWindowEvent(WindowEventType.WindowMinimised);
    }

    /// <inheritdoc />
    public override void DidDeminiaturize(NSNotification notification)
    {
        _window.DispatchWindowEvent(WindowEventType.WindowUnminimised);
    }

    /// <inheritdoc />
    public override void DidEnterFullScreen(NSNotification notification)
    {
        _window.DispatchWindowEvent(WindowEventType.WindowEnterFullScreen);
    }

    /// <inheritdoc />
    public override void DidExitFullScreen(NSNotification notification)
    {
        _window.DispatchWindowEvent(WindowEventType.WindowExitFullScreen);
    }

    /// <inheritdoc />
    public override void DidChangeScreen(NSNotification notification)
    {
        _window.DispatchWindowEvent(WindowEventType.WindowDPIChanged);
    }

    /// <inheritdoc />
    public override void WillClose(NSNotification notification)
    {
        _window.OnNativeWindowWillClose();
    }
}

/// <summary>
/// WKWebView 导航代理：页面加载完成时注入 JS/CSS 并显示窗口。
/// </summary>
internal sealed class MacNavigationDelegate : WKNavigationDelegate
{
    /// <summary>
    /// 关联的窗口实现。
    /// </summary>
    private readonly MacOSWebviewWindow _window;

    /// <summary>
    /// 构造导航代理。
    /// </summary>
    /// <param name="window">关联窗口。</param>
    public MacNavigationDelegate(MacOSWebviewWindow window)
    {
        _window = window;
    }

    /// <inheritdoc />
    public override void DidCommitNavigation(WKWebView webView, WKNavigation navigation) =>
        WailsApplication.Get()?.BeginWindowNavigation(_window.Id);

    /// <inheritdoc />
    public override void DidFinishNavigation(WKWebView webView, WKNavigation navigation)
    {
        _window.OnNavigationFinished();
    }

    /// <inheritdoc />
    public override void DidFailNavigation(WKWebView webView, WKNavigation navigation, NSError error)
    {
        // 导航失败静默处理。
    }

    /// <inheritdoc />
    public override void DecidePolicy(
        WKWebView webView,
        WKNavigationAction navigationAction,
        Action<WKNavigationActionPolicy> decisionHandler)
    {
        // 外部链接策略（参照 DevToys BlazorWebViewManager.DecidePolicy + Wails v3 默认行为）：
        //   - wails:// 与 http(s)://localhost 留在 WebView 内；
        //   - 其余（http/https 外部站点或自定义 scheme）交由系统默认应用打开并取消导航。
        // 注意：DecidePolicy 仅拦截顶层导航，不影响页面内 fetch/XHR。
        try
        {
            var url = navigationAction.Request.Url;
            var scheme = url?.Scheme ?? string.Empty;
            var host = url?.Host ?? string.Empty;

            var policy = WailsApplication.Get()?.NavigationPolicy;
            var isAllowed = policy?.IsAllowed(url?.AbsoluteString)
                ?? (string.Equals(scheme, "wails", StringComparison.OrdinalIgnoreCase)
                    || ((string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
                        && string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)));

            if (isAllowed)
            {
                decisionHandler(WKNavigationActionPolicy.Allow);
                return;
            }

            // 未启用 AllowedUrls 时保持“外部链接转交系统浏览器”的既有行为；
            // 启用白名单后，被拒绝的 URL 必须直接取消，不能再借系统浏览器绕过限制。
            if (policy is not { HasWhitelist: true } && url is not null)
            {
                NSWorkspace.SharedWorkspace.OpenUrl(url);
            }

            decisionHandler(WKNavigationActionPolicy.Cancel);
        }
        catch
        {
            // 未配置白名单时保留失败放行；启用后无法确认安全性则取消。
            decisionHandler(WailsApplication.Get()?.NavigationPolicy is { HasWhitelist: true }
                ? WKNavigationActionPolicy.Cancel
                : WKNavigationActionPolicy.Allow);
        }
    }
}

/// <summary>
/// WKWebView UI 代理：JS alert/confirm/prompt 对话框转发到 NSAlert。
/// </summary>
internal sealed class MacUiDelegate : WKUIDelegate
{
    /// <summary>
    /// 关联的窗口实现。
    /// </summary>
    private readonly MacOSWebviewWindow _window;

    /// <summary>
    /// 构造 UI 代理。
    /// </summary>
    /// <param name="window">关联窗口。</param>
    public MacUiDelegate(MacOSWebviewWindow window)
    {
        _window = window;
    }

    /// <inheritdoc />
    public override void RunJavaScriptAlertPanel(WKWebView webView, string message, WKFrameInfo frame, Action completionHandler)
    {
        var alert = new NSAlert { MessageText = message, AlertStyle = NSAlertStyle.Informational };
        alert.RunModal();
        completionHandler();
    }

    /// <inheritdoc />
    public override void RunJavaScriptConfirmPanel(WKWebView webView, string message, WKFrameInfo frame, Action<bool> completionHandler)
    {
        var alert = new NSAlert { MessageText = message, AlertStyle = NSAlertStyle.Informational };
        alert.AddButton("确定");
        alert.AddButton("取消");
        // 参照 DevToys：以 sheet 形式呈现，不阻塞主线程。
        alert.BeginSheetForResponse(webView.Window!, result =>
        {
            completionHandler(result == 1000); // NSAlertFirstButtonReturn
        });
    }

    /// <inheritdoc />
#pragma warning disable CS0672 // 重写过时的 WKUIDelegate 成员：保留以兼容 WebKit 的原生调用路径。
    public override void RunJavaScriptTextInputPanel(
        WKWebView webView,
        string prompt,
        string? defaultText,
        WKFrameInfo frame,
        Action<string> completionHandler)
    {
        var alert = new NSAlert { MessageText = prompt, AlertStyle = NSAlertStyle.Informational };
        var textField = new NSTextField(new CGRect(0, 0, 300, 22))
        {
            PlaceholderString = defaultText ?? string.Empty,
            StringValue = defaultText ?? string.Empty,
        };
        alert.AccessoryView = textField;
        alert.AddButton("确定");
        alert.AddButton("取消");
        alert.BeginSheetForResponse(webView.Window!, result =>
        {
            completionHandler(result == 1000 ? textField.StringValue : null!);
        });
    }
#pragma warning restore CS0672

    /// <summary>
    /// 处理 getUserMedia 相机 / 麦克风捕获权限请求（macOS 12.0+）。
    /// 对应 Wails v3 Go 版本 webview_window_darwin.m 中的
    /// <c>webView:requestMediaCapturePermissionForOrigin:initiatedByFrame:type:decisionHandler:</c>，
    /// 决定由 <see cref="MacOSWebviewWindow.ResolveMediaCapturePermission"/> 依据窗口权限策略给出。
    /// </summary>
    /// <param name="webView">发起请求的 WebView。</param>
    /// <param name="origin">请求来源安全域（Go 实现同样不参与判定）。</param>
    /// <param name="frame">发起请求的 frame（Go 实现同样不参与判定）。</param>
    /// <param name="type">媒体捕获类型（相机 / 麦克风 / 二者）。</param>
    /// <param name="decisionHandler">权限决定回调。</param>
    public override void RequestMediaCapturePermission(
        WKWebView webView,
        WKSecurityOrigin origin,
        WKFrameInfo frame,
        WKMediaCaptureType type,
        Action<WKPermissionDecision> decisionHandler)
    {
        // 对照 Go webview_window_darwin.m：由 type 推导是否请求音频 / 视频后交给窗口策略判定。
        var needAudio = type == WKMediaCaptureType.Microphone
            || type == WKMediaCaptureType.CameraAndMicrophone;
        var needVideo = type == WKMediaCaptureType.Camera
            || type == WKMediaCaptureType.CameraAndMicrophone;
        decisionHandler(_window.ResolveMediaCapturePermission(needAudio, needVideo));
    }
}

/// <summary>
/// wails:// 自定义协议处理器（资源 + IPC）。
/// </summary>
internal sealed class MacUrlSchemeHandler : NSObject, IWKUrlSchemeHandler
{
    /// <summary>
    /// 关联的窗口实现。
    /// </summary>
    private readonly MacOSWebviewWindow _window;

    /// <summary>
    /// 记录已被 WebKit 停止（取消）的 scheme task，供异步完成时检测任务是否失效。
    /// 长轮询等延迟完成场景下，若任务已被停止则不能再回调，否则会崩溃。
    /// </summary>
    private readonly HashSet<IWKUrlSchemeTask> _stoppedTasks = new();

    /// <summary>
    /// 每个 URL scheme task 独立的取消源（P1-9 请求取消/上下文转发）。
    /// <c>StopUrlSchemeTask</c> 触发 <see cref="CancellationTokenSource.Cancel"/>，
    /// 使在途管线任务（如 <c>/wails/stream/poll</c> 长轮询）尽快结束，
    /// 并将同一令牌贯穿到 <see cref="WebviewRequestPipeline.HandleAsync"/>。
    /// </summary>
    private readonly Dictionary<IWKUrlSchemeTask, CancellationTokenSource> _taskCancellations = new();

    /// <summary>
    /// 保护 <see cref="_stoppedTasks"/> 与 <see cref="_taskCancellations"/> 的锁
    /// （Stop 回调与完成延续可能并发）。
    /// </summary>
    private readonly object _stoppedLock = new();

    /// <summary>
    /// 构造协议处理器。
    /// </summary>
    /// <param name="window">关联窗口。</param>
    public MacUrlSchemeHandler(MacOSWebviewWindow window)
    {
        _window = window;
    }

    /// <summary>
    /// 记录某个 scheme task 已被 WebKit 停止，并取消其独立取消源（若有）。
    /// </summary>
    /// <param name="task">被停止的任务。</param>
    internal void MarkStopped(IWKUrlSchemeTask task)
    {
        CancellationTokenSource? cts;
        lock (_stoppedLock)
        {
            _stoppedTasks.Add(task);
            _taskCancellations.TryGetValue(task, out cts);
        }

        // 先记录 stopped 再取消，确保取消引发的 OperationCanceledException
        // 在完成延续里观察到 IsStopped 为真，从而不再回调任务（避免 crash）。
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 任务已完成并释放取消源，忽略。
            }
        }
    }

    /// <summary>
    /// 为某个 scheme task 建立独立的 <see cref="CancellationTokenSource"/> 并返回其令牌。
    /// 若该任务此前已被停止，则返回已取消的令牌，管线可立即结束。
    /// </summary>
    /// <param name="task">正在启动的任务。</param>
    /// <returns>该任务的取消令牌。</returns>
    internal CancellationToken TrackTask(IWKUrlSchemeTask task)
    {
        lock (_stoppedLock)
        {
            var cts = new CancellationTokenSource();
            if (_stoppedTasks.Contains(task))
            {
                // 任务在注册前已被停止：立即取消，使管线尽快结束。
                cts.Cancel();
            }
            _taskCancellations[task] = cts;
            return cts.Token;
        }
    }

    /// <summary>
    /// 判断某个 scheme task 是否已被 WebKit 停止。
    /// </summary>
    /// <param name="task">待检测的任务。</param>
    /// <returns>已停止返回 true；否则返回 false。</returns>
    internal bool IsStopped(IWKUrlSchemeTask task)
    {
        lock (_stoppedLock)
        {
            return _stoppedTasks.Contains(task);
        }
    }

    /// <summary>
    /// 清除停止记录并释放该任务的取消源（任务完成后调用，避免集合无限增长）。
    /// </summary>
    /// <param name="task">已完成的任务。</param>
    internal void ClearStopped(IWKUrlSchemeTask task)
    {
        lock (_stoppedLock)
        {
            _stoppedTasks.Remove(task);
            if (_taskCancellations.Remove(task, out var cts))
            {
                cts.Dispose();
            }
        }
    }

    /// <inheritdoc />
    [Export("webView:startURLSchemeTask:")]
    public void StartUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask)
    {
        _window.HandleSchemeTask(urlSchemeTask, this);
    }

    /// <inheritdoc />
    [Export("webView:stopURLSchemeTask:")]
    public void StopUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask)
    {
        // 任务被取消（页面导航/刷新）。记录该任务，供长轮询等异步完成场景检测，
        // 避免对已停止的任务调用 DidReceiveResponse/DidFinish 导致崩溃。
        MarkStopped(urlSchemeTask);
    }
}

/// <summary>
/// 承载 WKWebView 的内容视图，注册文件 URL 拖放并派发 <c>WindowFileDropped</c> 事件。
/// 对应 Wails v3 Go 版本 <c>webview_window_darwin.m</c> 中 registerForDraggedTypes 与
/// performDragOperation 的实现。
/// </summary>
[Register("WailsMacDropView")]
internal sealed class MacDropView : NSView
{
    /// <summary>文件 URL 的粘贴板类型（NSPasteboardTypeFileURL 的原始字符串）。</summary>
    private static readonly string[] FileUrlTypes = ["public.file-url"];

    private readonly MacOSWebviewWindow _window;
    private bool _enabled = true;

    /// <summary>
    /// 构造拖放视图。
    /// </summary>
    /// <param name="frame">视图尺寸。</param>
    /// <param name="window">关联窗口。</param>
    public MacDropView(CGRect frame, MacOSWebviewWindow window)
        : base(frame)
    {
        _window = window;
        RegisterForDraggedTypes(FileUrlTypes);
    }

    /// <summary>
    /// 启用或禁用文件拖放（对应 <c>SetFileDropEnabled</c>）。
    /// </summary>
    /// <param name="enabled">是否启用。</param>
    public void SetFileDropEnabled(bool enabled)
    {
        if (_enabled == enabled)
        {
            return;
        }

        _enabled = enabled;
        if (enabled)
        {
            RegisterForDraggedTypes(FileUrlTypes);
        }
        else
        {
            UnregisterDraggedTypes();
        }
    }

    /// <inheritdoc />
    public override NSDragOperation DraggingEntered(INSDraggingInfo sender) =>
        _enabled ? NSDragOperation.Copy : NSDragOperation.None;

    /// <inheritdoc />
    public override NSDragOperation DraggingUpdated(INSDraggingInfo sender) =>
        _enabled ? NSDragOperation.Copy : NSDragOperation.None;

    /// <inheritdoc />
    public override bool PerformDragOperation(INSDraggingInfo sender)
    {
        if (!_enabled)
        {
            return false;
        }

        var paths = new List<string>();
        var items = sender.DraggingPasteboard.PasteboardItems;
        if (items is not null)
        {
            foreach (var item in items)
            {
                var value = item.GetStringForType("public.file-url");
                if (string.IsNullOrEmpty(value))
                {
                    continue;
                }

                using var url = NSUrl.FromString(value);
                var path = url?.Path;
                if (!string.IsNullOrEmpty(path))
                {
                    paths.Add(path);
                }
            }
        }

        if (paths.Count == 0)
        {
            return false;
        }

        _window.HandleFilesDropped(paths);
        return true;
    }

    /// <summary>
    /// 鼠标进入视图：notch 面板在此获取 key 焦点。
    /// </summary>
    /// <param name="theEvent">鼠标事件。</param>
    public override void MouseEntered(NSEvent theEvent)
    {
        base.MouseEntered(theEvent);
        _window.HandleNotchMouseEntered();
    }

    /// <summary>
    /// 鼠标离开视图：notch 面板保持焦点，不做隐藏。
    /// </summary>
    /// <param name="theEvent">鼠标事件。</param>
    public override void MouseExited(NSEvent theEvent)
    {
        base.MouseExited(theEvent);
        _window.HandleNotchMouseExited();
    }
}

/// <summary>
/// notch 原生形状背景：按 Wails v3 Go 版本 <c>WailsNotchBackgroundView</c> 的
/// 贝塞尔路径绘制黑色刘海形状。
/// </summary>
[Register("WailsNotchBackgroundView")]
internal sealed class MacNotchBackgroundView : NSView
{
    /// <summary>侧翼内收宽度。</summary>
    private const float WingInset = 20f;

    /// <summary>底部圆角半径。</summary>
    private const float BottomCornerRadius = 28f;

    /// <summary>
    /// 构造背景视图。
    /// </summary>
    /// <param name="frame">视图尺寸。</param>
    public MacNotchBackgroundView(CGRect frame)
        : base(frame)
    {
    }

    /// <inheritdoc />
    public override bool IsOpaque => false;

    /// <inheritdoc />
    public override void DrawRect(CGRect dirtyRect)
    {
        base.DrawRect(dirtyRect);

        nfloat width = Bounds.Width;
        nfloat height = Bounds.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        nfloat wing = WingInset;
        nfloat radius = BottomCornerRadius;
        var bodyBottom = radius;
        var path = new NSBezierPath();
        // 顶部横跨整个透明画布，两侧向内收窄到 body，再经更紧的下圆角收底。
        path.MoveTo(new CGPoint(0, height));
        path.LineTo(new CGPoint(width, height));
        path.CurveTo(
            new CGPoint(width - (wing * 0.58f), height),
            new CGPoint(width - wing, height - (wing * 0.42f)),
            new CGPoint(width - wing, height - wing));
        path.LineTo(new CGPoint(width - wing, bodyBottom));
        path.CurveTo(
            new CGPoint(width - wing, radius * 0.45f),
            new CGPoint(width - wing - (radius * 0.45f), 0),
            new CGPoint(width - wing - radius, 0));
        path.LineTo(new CGPoint(wing + radius, 0));
        path.CurveTo(
            new CGPoint(wing + (radius * 0.45f), 0),
            new CGPoint(wing, radius * 0.45f),
            new CGPoint(wing, bodyBottom));
        path.LineTo(new CGPoint(wing, height - wing));
        path.CurveTo(
            new CGPoint(wing, height - (wing * 0.42f)),
            new CGPoint(wing * 0.58f, height),
            new CGPoint(0, height));
        path.ClosePath();

        NSColor.Black.SetFill();
        path.Fill();
    }
}

/// <summary>
/// Dock 磁贴进度视图：绘制应用图标与底部进度条。
/// 对应 <c>IWebviewWindowImpl.SetTaskbarProgress</c> 在 macOS 上的实现
/// （macOS 无任务栏，改用 <c>NSDockTile.ContentView</c>）。
/// </summary>
[Register("WailsDockProgressView")]
internal sealed class MacDockProgressView : NSView
{
    private TaskbarProgressState _state;
    private double _fraction;

    /// <summary>
    /// 构造 Dock 进度视图。
    /// </summary>
    /// <param name="frame">视图尺寸（与 Dock 磁贴一致）。</param>
    public MacDockProgressView(CGRect frame)
        : base(frame)
    {
    }

    /// <summary>
    /// 更新进度状态并请求重绘。
    /// </summary>
    /// <param name="state">进度状态。</param>
    /// <param name="fraction">进度比例（0..1）。</param>
    public void Update(TaskbarProgressState state, double fraction)
    {
        _state = state;
        _fraction = fraction;
        NeedsDisplay = true;
    }

    /// <inheritdoc />
    public override void DrawRect(CGRect dirtyRect)
    {
        base.DrawRect(dirtyRect);

        var icon = NSApplication.SharedApplication.ApplicationIconImage;
        icon?.Draw(Bounds);

        nfloat width = Bounds.Width;
        nfloat height = Bounds.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var barHeight = (nfloat)Math.Max(6, height * 0.06);
        var inset = (nfloat)(width * 0.1);
        var barRect = new CGRect(inset, inset, width - (2 * inset), barHeight);
        var radius = barHeight / 2;
        var background = NSBezierPath.FromRoundedRect(barRect, radius, radius);
        NSColor.Black.ColorWithAlphaComponent((nfloat)0.55).SetFill();
        background.Fill();

        var fraction = _state == TaskbarProgressState.Indeterminate
            ? 0.35
            : Math.Clamp(_fraction, 0.0, 1.0);
        var fillWidth = (nfloat)(barRect.Width * fraction);
        if (fillWidth <= 0)
        {
            return;
        }

        var fillRect = new CGRect(barRect.X, barRect.Y, fillWidth, barHeight);
        var fill = NSBezierPath.FromRoundedRect(fillRect, radius, radius);
        var colour = _state switch
        {
            TaskbarProgressState.Error => NSColor.SystemRed,
            TaskbarProgressState.Paused => NSColor.SystemOrange,
            _ => NSColor.White,
        };
        colour.SetFill();
        fill.Fill();
    }
}
#endif
