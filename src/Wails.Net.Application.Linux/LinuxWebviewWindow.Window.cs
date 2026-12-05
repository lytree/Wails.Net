using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Gio;
using GLib;
using Gtk;
using WebKit;
using Wails.Net.Application.Menus;
using Wails.Net.Application.Webview;
using Wails.Net.Application.Options;
using Wails.Net.Application.Windows;
using Wails.Net.Events;
using Menu = Wails.Net.Application.Menus.Menu;
using WailsApplication = Wails.Net.Application.Application;

namespace Wails.Net.Application.Platform;

/// <summary>
/// LinuxWebviewWindow 的窗口管理分部实现：
/// 窗口状态 / 位置 / 尺寸 / 置顶 / 全屏 / 拖放 / 打印 / 菜单栏 / 外观等公开 API。
/// 对应 Wails v3 Go 版本 webview_window_linux.go 中的窗口管理相关逻辑。
/// </summary>
public sealed partial class LinuxWebviewWindow
{
    /// <summary>
    /// 设置文件拖放目标，使窗口能够接收文件拖放操作。
    /// GTK4 使用 <see cref="Gtk.DropTarget"/> 替代 GTK3 的 drag-data-received 信号。
    /// 使用 GdkFileList 的 GType 创建 DropTarget，拖放时解析文件路径并触发
    /// <see cref="WindowEventType.WindowFileDropped"/> 事件。
    /// 对应 Wails v3 Go 版本 webview_window_linux.go 中的 drag-data-received 信号处理。
    /// </summary>
    private void SetupFileDropTarget()
    {
        if (_window is null)
        {
            return;
        }

        // 使用 GdkFileList 的 GType 创建 DropTarget，接受文件列表拖放。
        var dropTarget = Gtk.DropTarget.New(Gdk.FileList.GetGType(), Gdk.DragAction.Copy);
        dropTarget.OnDrop += OnFileDrop;

        // 将 DropTarget 作为事件控制器附加到窗口。
        _window.AddController(dropTarget);
    }

    /// <summary>
    /// 处理文件拖放事件，从 <see cref="Gdk.FileList"/> 提取文件路径并触发
    /// <see cref="WindowEventType.WindowFileDropped"/> 事件。
    /// GirCore 0.8.0 的 Gdk.FileList 未公开 GetFiles 方法，需通过 P/Invoke 调用
    /// 原生 <c>gdk_file_list_get_files()</c> 获取 GSList，再遍历 GFile* 调用
    /// <c>g_file_get_path()</c> 提取本地路径。
    /// </summary>
    /// <param name="sender">触发事件的对象。</param>
    /// <param name="args">拖放事件参数，包含封装 <see cref="Gdk.FileList"/> 的值。</param>
    /// <returns>返回 true 表示已处理拖放。</returns>
    private bool OnFileDrop(Gtk.DropTarget sender, Gtk.DropTarget.DropSignalArgs args)
    {
        // 从 Value 中取出 Gdk.FileList 的原始指针。
        // GObject.Value.GetBoxed() 返回 IntPtr，对应 GdkFileList* 原生指针。
        IntPtr fileListPtr = args.Value.GetBoxed();
        if (fileListPtr == IntPtr.Zero)
        {
            return false;
        }

        // 调用原生 gdk_file_list_get_files() 获取 GSList*（GFile* 链表）。
        IntPtr slistPtr = GdkFileListGetFiles(fileListPtr);
        if (slistPtr == IntPtr.Zero)
        {
            return false;
        }

        // GSList 结构为 { gpointer data; GSList *next; }，手动遍历。
        var paths = new List<string>();
        IntPtr current = slistPtr;
        while (current != IntPtr.Zero)
        {
            IntPtr filePtr = Marshal.ReadIntPtr(current);
            if (filePtr != IntPtr.Zero)
            {
                IntPtr pathPtr = GFileGetPath(filePtr);
                if (pathPtr != IntPtr.Zero)
                {
                    string path = Marshal.PtrToStringUTF8(pathPtr) ?? string.Empty;
                    if (!string.IsNullOrEmpty(path))
                    {
                        paths.Add(path);
                    }
                    // g_file_get_path 返回新分配的字符串，需要释放。
                    GFree(pathPtr);
                }
            }
            // next 字段位于 data 之后，偏移量等于指针大小。
            current = Marshal.ReadIntPtr(current, IntPtr.Size);
        }

        // 释放 GSList 链表结构本身（data 指针不释放，由 GFile 持有）。
        GSlistFree(slistPtr);

        if (paths.Count == 0)
        {
            return false;
        }

        // P1-4：通过 Gtk.DropTarget.GetDropActions 获取拖放坐标，异步查询目标 HTML 元素，
        // 同时触发 WindowFileDropTarget 事件携带 DropTargetDetails。
        // 对应 Wails v3 Go 版本 DropTargetDetails 结构。
        // GTK4 DropTarget 通过 GetCurrentDrop() 返回 Gdk.Drop，坐标通过 gtk_drop_get_position() 获取。
        // 由于 GirCore 0.8.0 API 限制，此处坐标取 (0, 0) 表示坐标未知（前端仍可识别元素）。
        _ = QueryDropTargetAndEmitAsync(0, 0);

        // 直接调用 Events.Emit 传递文件路径数组作为数据负载。
        // 对应 Win32 实现中的 Events.Emit(KnownEvents.WindowFileDropped, files, windowId)。
        WailsApplication.Get()?.Events.Emit(
            KnownEvents.WindowFileDropped, paths.ToArray(), _id);

        return true;
    }

    /// <summary>
    /// 异步查询拖放目标 HTML 元素详情并触发 <see cref="KnownEvents.WindowFileDropTarget"/> 事件。
    /// 对应 Wails v3 Go 版本中通过 ExecJS 调用 <c>elementFromPoint</c> 提取 DropTargetDetails 的逻辑。
    /// </summary>
    /// <param name="x">拖放位置 X 坐标。</param>
    /// <param name="y">拖放位置 Y 坐标。</param>
    private async System.Threading.Tasks.Task QueryDropTargetAndEmitAsync(int x, int y)
    {
        try
        {
            if (_webView is null)
            {
                return;
            }

            var js = Wails.Net.Application.Windows.DragRegionHelper.GetDropTargetDetailsScript(x, y);
            var result = await _webView.EvaluateJavascriptAsync(js);
            var json = result?.ToString();
            if (string.IsNullOrEmpty(json))
            {
                return;
            }

            var details = System.Text.Json.JsonSerializer.Deserialize<Wails.Net.Application.Windows.DropTargetDetails>(json);
            if (details is not null)
            {
                WailsApplication.Get()?.Events.Emit(
                    KnownEvents.WindowFileDropTarget, details, _id);
            }
        }
        catch
        {
            // 查询目标元素失败不应中断文件拖放主流程
        }
    }

    /// <inheritdoc />
    public void SetTitle(string title)
    {
        _window?.SetTitle(title);
    }

    /// <inheritdoc />
    /// <remarks>
    /// GTK4 未提供对已显示窗口重新设置尺寸的公开 API（<c>gtk_window_resize</c> 已在 GTK4 中移除），
    /// <c>gtk_window_set_default_size</c> 只记录默认尺寸，对已实现（realize）的窗口通常不立即生效。
    /// 此处与 Wails v3.1.0（<c>linuxWebviewWindow.setSize</c> → <c>gtk_window_set_default_size</c>）完全一致，
    /// 属于 GTK4 平台限制而非移植缺陷；窗口的实际尺寸请以 <see cref="GetSize"/> 为准。
    /// </remarks>
    public void SetSize(int width, int height)
    {
        if (_window is null)
        {
            return;
        }

        _window.SetDefaultSize(width, height);
    }

    /// <inheritdoc />
    public void SetMinSize(int width, int height)
    {
        _minWidth = width;
        _minHeight = height;
        if (_window is not null && OperatingSystem.IsLinux())
        {
            // 通过 GtkWidget.SetSizeRequest 设置最小尺寸约束。
            _window.SetSizeRequest(width, height);
        }
    }

    /// <inheritdoc />
    public void SetMaxSize(int width, int height)
    {
        _maxWidth = width;
        _maxHeight = height;
        // GTK4 无直接最大尺寸 API，此处缓存值供 GetMaxSize 查询。
    }

    /// <inheritdoc />
    public void SetPosition(int x, int y)
    {
        // 对外坐标一律为 DIP（GTK 逻辑像素），与 Wails v3 PR #6346 的 DIP 语义一致：
        // GDK 的显示器几何与窗口位置都定义在 DIP 空间，仅 wmctrl 需要物理像素。
        _x = x;
        _y = y;
        // GTK4 中窗口位置由窗口管理器控制。
        // X11 后端可通过 wmctrl 设置位置；Wayland 协议不允许客户端定位顶层窗口，
        // 应用无法直接控制窗口位置（上游 Wails v3.1.0 window_move_x11 同样在非 X11 直接返回），
        // 此时仅缓存坐标，且 GetPosition 按上游语义报告 (0, 0) 而非缓存的请求值。
        if (!LinuxBackendDetector.SupportsWindowPositionControl() || _window is null)
        {
            return;
        }

        MoveWindowByDipBounds(x, y);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 Wails v3.1.0 <c>linuxWebviewWindow.maximise()</c>：只调用 GTK，
    /// 事件由 GDK Toplevel 状态观察者（<see cref="EvaluateToplevelState"/>）在状态实际变化后派发，
    /// 避免与窗口管理器触发的状态变化重复发事件。
    /// </remarks>
    public void Maximise()
    {
        _window?.Maximize();
    }

    /// <inheritdoc />
    public void UnMaximise()
    {
        _window?.Unmaximize();
    }

    /// <inheritdoc />
    public void Minimise()
    {
        _window?.Minimize();
    }

    /// <inheritdoc />
    public void UnMinimise()
    {
        _window?.Unminimize();
    }

    /// <inheritdoc />
    public void Fullscreen()
    {
        _window?.Fullscreen();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 Wails v3.1.0 <c>linux_purego.go</c> 的 <c>unfullscreen()</c>：
    /// 退出全屏后仍会调用一次 <c>gtk_window_unmaximize</c>，
    /// 因为窗口通常是由最大化状态进入全屏的，上游要求同时恢复最大化前的尺寸。
    /// </remarks>
    public void UnFullscreen()
    {
        _window?.Unfullscreen();
        _window?.Unmaximize();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 上游 Go 版 <c>restore()</c> 为空实现（注释 <c>FIXME: never called!</c>），
    /// 本实现保留“退出最大化 + 取消最小化”的合理行为，事件同样由状态观察者派发。
    /// </remarks>
    public void Restore()
    {
        _window?.Unmaximize();
        _window?.Unminimize();
    }

    /// <inheritdoc />
    public void Focus()
    {
        _window?.Present();
    }

    /// <inheritdoc />
    public void ShowMenuBar()
    {
        // 显示应用菜单栏（PopoverMenuBar），对应 Go 版的 ShowMenuBar 实现。
        // GTK4 通过 Widget.SetVisible 控制子控件可见性。
        if (_appMenuBar is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        _appMenuBar.SetVisible(true);
    }

    /// <inheritdoc />
    public void HideMenuBar()
    {
        // 隐藏应用菜单栏，对应 Go 版的 HideMenuBar 实现。
        if (_appMenuBar is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        _appMenuBar.SetVisible(false);
    }

    /// <inheritdoc />
    public void ToggleMenuBar()
    {
        // 切换应用菜单栏可见性，对应 Go 版的 ToggleMenuBar 实现。
        // 通过 Widget.IsVisible 查询当前状态后翻转。
        if (_appMenuBar is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        _appMenuBar.SetVisible(!_appMenuBar.IsVisible());
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 Wails v3.1.0 <c>windowShow()</c> / <c>setAlwaysOnTop()</c> 的延迟应用语义：
    /// 窗口尚未显示时仅缓存状态，待 <see cref="Show"/> 呈现后再通过 X11 EWMH 应用，
    /// 避免此时 <c>wmctrl :ACTIVE:</c> 命中其它窗口。
    /// </remarks>
    public void SetAlwaysOnTop(bool onTop)
    {
        _alwaysOnTop = onTop;
        if (_window is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        if (!_visible)
        {
            return;
        }

        ApplyAlwaysOnTop(onTop);
    }

    /// <summary>
    /// 通过 X11 EWMH（wmctrl）应用置顶状态。
    /// GDK4 移除了 <c>gtk_window_set_keep_above</c>；Wayland 后端没有通用置顶协议，
    /// 需 compositor 专有扩展（如 layer-shell），此时仅缓存状态供查询。
    /// </summary>
    /// <param name="onTop">是否置顶。</param>
    private void ApplyAlwaysOnTop(bool onTop)
    {
        if (!LinuxBackendDetector.SupportsAlwaysOnTop())
        {
            return;
        }

        try
        {
            // 通过 wmctrl 命令行工具设置 _NET_WM_STATE_ABOVE 窗口属性。
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "wmctrl",
                Arguments = $"-r :ACTIVE: -b {(onTop ? "add" : "remove")},above",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = System.Diagnostics.Process.Start(psi);
            process?.WaitForExit(1000);
        }
        catch
        {
            // wmctrl 不可用时忽略，状态已缓存供查询。
        }
    }

    /// <inheritdoc />
    public void SetBackgroundColour(byte r, byte g, byte b, byte a)
    {
        _bgR = r;
        _bgG = g;
        _bgB = b;
        _bgA = a;

        // 通过注入 CSS 设置页面背景色（WebView 填满窗口，覆盖窗口背景）。
        if (_webView is not null)
        {
            var alpha = a / 255.0;
            var js = $"document.documentElement.style.background = 'rgba({r},{g},{b},{alpha:F3})';";
            _ = _webView.EvaluateJavascriptAsync(js);
        }
    }

    /// <inheritdoc />
    public void SetBackgroundColour(int r, int g, int b, int a)
    {
        SetBackgroundColour((byte)r, (byte)g, (byte)b, (byte)a);
    }

    /// <inheritdoc />
    public bool IsFullscreen()
    {
        return _window is not null && _window.IsFullscreen();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 Wails v3.1.0 <c>linux_purego.go</c> 的 <c>isMaximised()</c>：
    /// 最大化后进入全屏时 GTK 仍可能保留 maximized 状态位，
    /// 上游要求全屏窗口不得同时报告为最大化，故显式排除全屏。
    /// </remarks>
    public bool IsMaximised()
    {
        return _window is not null && _window.IsMaximized() && !_window.IsFullscreen();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 Wails v3.1.0 <c>linux_purego.go</c> 的 <c>isMinimised()</c>：
    /// 窗口已 realize 时直接读取 GDK Toplevel 状态位（实时），
    /// 尚未 realize 时回退到上次观测值（上游此时同样返回 false）。
    /// </remarks>
    public bool IsMinimised()
    {
        if (_surface is null)
        {
            return _minimised;
        }

        var state = Gdk.Internal.Toplevel.GetState(_surface.Handle.DangerousGetHandle());
        return state.HasFlag(Gdk.ToplevelState.Minimized);
    }

    /// <inheritdoc />
    public bool IsVisible()
    {
        return _visible;
    }

    /// <inheritdoc />
    public bool IsFocused()
    {
        return _window is not null && _window.IsActive;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 与 Wails v3.1.0 <c>linuxWebviewWindow.size()</c> 对齐：优先读取窗口已分配的实际尺寸
    /// （<c>gtk_widget_get_width/get_height</c>），仅在窗口尚未布局（返回 0）时回退到默认尺寸。
    /// 这样用户或窗口管理器改变尺寸后不会返回过期的默认值。
    /// </remarks>
    public (int Width, int Height) GetSize()
    {
        if (_window is null)
        {
            return (0, 0);
        }

        // GTK 的分配尺寸与默认尺寸都以应用像素（即 DIP 逻辑像素）表示，
        // 与 Wails v3 PR #6346 的 GTK DIP 语义一致，无需再按缩放因子换算。
        var width = _window.GetWidth();
        var height = _window.GetHeight();
        if (width > 0 && height > 0)
        {
            return (width, height);
        }

        _window.GetDefaultSize(out var defaultWidth, out var defaultHeight);
        return (defaultWidth, defaultHeight);
    }

    /// <inheritdoc />
    public (int Width, int Height) GetContentSize()
    {
        // 内容区域大小与窗口大小相同（WebView 填满窗口）。
        return GetSize();
    }

    /// <inheritdoc />
    public (int Width, int Height) GetMinSize()
    {
        return (_minWidth, _minHeight);
    }

    /// <inheritdoc />
    public (int Width, int Height) GetMaxSize()
    {
        return (_maxWidth, _maxHeight);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 与 Wails v3.1.0 <c>linuxWebviewWindow.position()</c> 对齐：仅 X11 后端可定位窗口，
    /// 非 X11（Wayland 等）返回 <c>(0, 0)</c>，而不是把未生效的请求坐标当作真实位置返回。
    /// X11 下返回调用方传入的 DIP 坐标（GTK4 没有查询窗口绝对位置的公开 API，只能缓存请求值）。
    /// </remarks>
    public (int X, int Y) GetPosition()
    {
        return ResolveReportedPosition(
            LinuxBackendDetector.SupportsWindowPositionControl(), _x, _y);
    }

    /// <summary>
    /// 计算 <see cref="GetPosition"/> 对外报告的坐标。
    /// 与 Wails v3.1.0 <c>linuxWebviewWindow.position()</c> 对齐：
    /// 后端不支持窗口定位（Wayland 等）时返回 <c>(0, 0)</c>。
    /// </summary>
    /// <param name="supportsPositionControl">当前后端是否支持窗口定位。</param>
    /// <param name="cachedX">缓存的 X 坐标（DIP）。</param>
    /// <param name="cachedY">缓存的 Y 坐标（DIP）。</param>
    /// <returns>对外报告的位置。</returns>
    internal static (int X, int Y) ResolveReportedPosition(
        bool supportsPositionControl, int cachedX, int cachedY)
    {
        return supportsPositionControl ? (cachedX, cachedY) : (0, 0);
    }

    /// <inheritdoc />
    public void PrintToPDF(string path)
    {
        if (_webView is null || !OperatingSystem.IsLinux() || string.IsNullOrEmpty(path))
        {
            return;
        }

        // 通过 WebKit.PrintOperation 配合 Gtk.PrintSettings 将页面导出为 PDF。
        // 对应 Go 版 webview_window_linux.go 中的 PrintToPDF 实现。
        var printOperation = WebKit.PrintOperation.New(_webView);
        var settings = Gtk.PrintSettings.New();
        settings.SetPrinter("Print to File");
        settings.Set("output-uri", $"file://{path}");
        settings.Set("output-file-format", "pdf");
        printOperation.SetPrintSettings(settings);

        // 调用 Print() 直接打印（不显示对话框），配合上面的 Print to File 打印机设置输出到指定路径。
        // 对应 C API: webkit_print_operation_print(print_operation)。
        // TODO: WebKitGTK 对无界面 PDF 导出支持有限，某些 GTK 版本可能仍会弹出对话框。
        // 完整的无界面导出可通过 JavaScript 端使用 jsPDF 等库在前端生成 PDF 后下载。
        printOperation.Print();
    }

    /// <inheritdoc />
    public void SetMenu(Menu? menu)
    {
        // 创建 LinuxContextMenu 包装菜单，供 OpenContextMenu 使用。
        _contextMenu = menu is null ? null : new LinuxContextMenu(menu);
    }

    /// <inheritdoc />
    public void StartDrag()
    {
        // GTK4 窗口拖动通过 Gdk.Toplevel.BeginMove 实现。
        // 对应 Go 版 webview_window_linux.go 中的 StartDrag。
        // 需获取窗口的 GdkSurface（Toplevel）和默认指针设备，调用 BeginMove 触发窗口管理器移动操作。
        if (_window is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        var surface = _window.GetSurface();
        if (surface is null)
        {
            return;
        }

        var display = surface.GetDisplay();
        if (display is null)
        {
            return;
        }

        var seat = display.GetDefaultSeat();
        var device = seat?.GetPointer();
        if (device is null)
        {
            return;
        }

        // 通过 Gdk.Internal.Toplevel 调用原生 gdk_toplevel_begin_move。
        // button=0, x=0, y=0, timestamp=0 表示使用当前事件状态触发移动。
        Gdk.Internal.Toplevel.BeginMove(
            surface.Handle.DangerousGetHandle(),
            device.Handle.DangerousGetHandle(),
            0, 0, 0, 0);
    }

    /// <inheritdoc />
    public void StartResize()
    {
        // GTK4 窗口调整大小通过 Gdk.Toplevel.BeginResize 实现。
        // 对应 Go 版 webview_window_linux.go 中的 StartResize。
        // 需获取窗口的 GdkSurface（Toplevel）和默认指针设备，调用 BeginResize 触发窗口管理器调整大小操作。
        if (_window is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        var surface = _window.GetSurface();
        if (surface is null)
        {
            return;
        }

        var display = surface.GetDisplay();
        if (display is null)
        {
            return;
        }

        var seat = display.GetDefaultSeat();
        var device = seat?.GetPointer();
        if (device is null)
        {
            return;
        }

        // 通过 Gdk.Internal.Toplevel 调用原生 gdk_toplevel_begin_resize。
        // edge=SurfaceEdge.SouthEast 表示从右下角开始调整大小。
        Gdk.Internal.Toplevel.BeginResize(
            surface.Handle.DangerousGetHandle(),
            Gdk.SurfaceEdge.SouthEast,
            device.Handle.DangerousGetHandle(),
            0, 0, 0, 0);
    }

    /// <inheritdoc />
    public void SetEnabled(bool enabled)
    {
        // 窗口启用/禁用通过 SetSensitive 实现。
        _window?.SetSensitive(enabled);
    }

    /// <inheritdoc />
    public void SetContentProtection(bool enabled)
    {
        // 内容保护通过 WebKit Settings 的 enable-write-protected-content 属性实现。
        // 对应 Go 版 webview_window_linux.go 中的 SetContentProtection 实现。
        // 启用后可阻止屏幕截图与不安全显示捕获（依赖 Wayland/X11 会话管理器支持）。
        if (_webView is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        var settings = _webView.GetSettings();
        if (settings is null)
        {
            return;
        }

        // GirCore 0.8.0 未为 WebKitGTK 的 "enable-write-protected-content" 属性
        // 生成强类型 SetEnableWriteProtectedContent 方法（属性本身需 WebKit2 2.34+）。
        // 此处通过 GObject 通用属性接口 SetProperty 按名称设置该属性。
        // 对应 C API: g_object_set_property(settings, "enable-write-protected-content", &value)。
        using var value = new GObject.Value(enabled);
        settings.SetProperty("enable-write-protected-content", value);
    }

    /// <inheritdoc />
    public void AttachAsModal(uint parentWindowId)
    {
        // 模态窗口通过 SetModal(true) 实现。
        _window?.SetModal(true);
    }

    /// <inheritdoc />
    public void SetTaskbarProgress(TaskbarProgressState state, ulong completed, ulong total)
    {
        // Linux 无统一任务栏进度 API：经 Unity LauncherEntry D-Bus 信号广播，
        // 由桌面环境（Unity/KDE Plasma/兼容扩展）在启动器图标上绘制进度。
        var appId = ResolveLauncherAppId();
        if (appId is null)
        {
            return;
        }

        LinuxLauncherEntry.TryUpdate(appId, LinuxLauncherEntry.BuildProgressState(state, completed, total));
    }

    /// <inheritdoc />
    public void SetBadgeCount(int count)
    {
        var appId = ResolveLauncherAppId();
        if (appId is null)
        {
            return;
        }

        LinuxLauncherEntry.TryUpdate(appId, LinuxLauncherEntry.BuildBadgeState(count));
    }

    /// <inheritdoc />
    public void SetBadgeLabel(string? label)
    {
        // Unity LauncherEntry 仅支持数字计数；空标签清除徽章，非数字文本忽略
        // （Linux 无跨桌面文本徽章机制）。
        if (string.IsNullOrEmpty(label))
        {
            SetBadgeCount(0);
            return;
        }

        if (int.TryParse(label, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var count))
        {
            SetBadgeCount(count);
        }
    }

    /// <summary>
    /// 解析用于启动器 URI 的 application id。
    /// 优先使用平台应用已解析的 id，退化时按应用名重新推导。
    /// </summary>
    /// <returns>application id；无法解析时为 null。</returns>
    private static string? ResolveLauncherAppId()
    {
        var app = WailsApplication.Get();
        if (app?.PlatformApp is LinuxPlatformApp linux)
        {
            return linux.ApplicationId;
        }

        return app is null
            ? null
            : LinuxApplicationId.ResolveApplicationId(
                app.Options.Name, LinuxApplicationId.ApplicationIdOverride, out _);
    }

    /// <inheritdoc />
    public void SetResizable(bool resizable)
    {
        _window?.SetResizable(resizable);
    }

    /// <inheritdoc />
    public void SetMaximisable(bool maximisable)
    {
        // GTK4 无直接 API 控制最大化按钮，通过缓存状态供窗口管理器扩展使用。
        _options.Maximisable = maximisable;
    }

    /// <inheritdoc />
    public void SetMinimisable(bool minimisable)
    {
        // GTK4 无直接 API 控制最小化按钮，通过缓存状态供窗口管理器扩展使用。
        _options.Minimisable = minimisable;
    }

    /// <inheritdoc />
    public void SetClosable(bool closable)
    {
        // GTK4 中通过 SetDeletable 控制。
        _window?.SetDeletable(closable);
    }

    /// <inheritdoc />
    public void SetHasShadow(bool hasShadow)
    {
        _hasShadow = hasShadow;
        if (_window is not null && OperatingSystem.IsLinux())
        {
            // 通过 CSS 类控制阴影显示：无阴影时移除默认装饰阴影。
            if (hasShadow)
            {
                _window.RemoveCssClass("no-shadow");
            }
            else
            {
                _window.AddCssClass("no-shadow");
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 Wails v3.1.0 <c>linuxWebviewWindow.center()</c>（webview_window_linux.go:187-199）：
    /// 使用窗口<strong>当前所在显示器</strong>的几何信息（<c>gdk_display_get_monitor_at_surface</c>），
    /// 而不是固定取主显示器；且只移动窗口、不改变窗口可见性。
    /// 依据 Wails v3 PR #6346，GDK 的显示器几何是 DIP（逻辑像素），
    /// 而窗口尺寸同为 DIP，故居中计算全程在 DIP 空间完成，
    /// 仅在调用 wmctrl 时再按显示器缩放因子换算为物理像素。
    /// </remarks>
    public void Centre()
    {
        if (_window is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        var monitor = ResolveCurrentMonitor();
        if (monitor is null)
        {
            return;
        }

        var geometry = monitor.Geometry;
        // 与 Wails v3.1.0 center() 对齐：按窗口实际尺寸（而非默认尺寸）计算居中坐标；
        // 窗口尚未布局时 GetSize 回退到默认尺寸。
        var (width, height) = GetSize();

        // 计算居中坐标（DIP）。
        var x = geometry.X + (geometry.Width - width) / 2;
        var y = geometry.Y + (geometry.Height - height) / 2;
        _x = x;
        _y = y;

        // X11 后端通过 wmctrl 移动窗口到计算后的居中坐标；
        // Wayland 后端下应用无法直接控制窗口位置，compositor 通常会自动居中，
        // 此时坐标仅缓存，GetPosition 按上游语义返回 (0, 0)。
        if (LinuxBackendDetector.SupportsWindowPositionControl())
        {
            MoveWindowByDipBounds(x, y);
        }
    }

    /// <summary>
    /// 应用初始屏幕摆放。对应 Wails v3.1.0 <c>applyScreenPlacement()</c>：
    /// 居中或未给出有效坐标时调用 <see cref="Centre"/>，否则按 DIP 绝对坐标定位。
    /// </summary>
    private void ApplyInitialPlacement()
    {
        if (ShouldCenterOnInitialPlacement(_options.X, _options.Y, _options.Centered))
        {
            Centre();
            return;
        }

        SetPosition(_options.X, _options.Y);
    }

    /// <summary>
    /// 判断初始摆放是否应居中。对应上游 <c>applyScreenPlacement()</c> 的居中分支；
    /// 本移植的选项模型沿用 Windows 语义，<c>X/Y = -1</c> 表示“未指定”，同样按居中处理。
    /// </summary>
    /// <param name="x">窗口 X 坐标（DIP，-1 表示未指定）。</param>
    /// <param name="y">窗口 Y 坐标（DIP，-1 表示未指定）。</param>
    /// <param name="centered">调用方是否显式要求居中。</param>
    /// <returns>应居中返回 true。</returns>
    internal static bool ShouldCenterOnInitialPlacement(int x, int y, bool centered)
    {
        return centered || x < 0 || y < 0;
    }

    /// <summary>
    /// 解析窗口当前所在显示器，对应 Go 版 <c>getCurrentMonitor()</c>（linux_purego.go:684-693）：
    /// 已 realize 时使用 <c>gdk_display_get_monitor_at_surface</c>；
    /// 尚未 realize 时回退到首显示器（上游此时返回 0 并放弃居中，
    /// 这里为保持“创建后默认居中”的可预期行为而回退）。
    /// </summary>
    private Gdk.Monitor? ResolveCurrentMonitor()
    {
        var display = Gdk.Display.GetDefault();
        if (display is null)
        {
            return null;
        }

        if (_surface is not null)
        {
            return display.GetMonitorAtSurface(_surface);
        }

        var monitors = display.GetMonitors();
        if (monitors.GetNItems() == 0)
        {
            return null;
        }

        return monitors.GetObject(0) as Gdk.Monitor;
    }

    /// <summary>
    /// 按 DIP 坐标移动窗口（X11 下通过 wmctrl 实现）。
    /// 依据 Wails v3 PR #6346，窗口对外坐标与显示器几何都在 DIP 空间，
    /// 而 wmctrl 使用 X11 根窗口坐标（物理像素），因此仅在真正调用 wmctrl 前
    /// 按目标显示器的缩放因子换算，避免把缩放后的像素坐标暴露给调用方。
    /// 宽度/高度参数传 <c>-1</c> 表示保持当前尺寸（wmctrl 不设置对应 presence 标志），
    /// 与上游 Wails v3.1.0 <c>linuxWebviewWindow.move()</c> 只移动不改变尺寸的行为一致。
    /// 不具备位置控制能力（Wayland）或 wmctrl 不可用时静默忽略，坐标仍已缓存。
    /// </summary>
    /// <param name="dipX">窗口左上角 X 坐标（DIP）。</param>
    /// <param name="dipY">窗口左上角 Y 坐标（DIP）。</param>
    private void MoveWindowByDipBounds(int dipX, int dipY)
    {
        if (!LinuxBackendDetector.SupportsWindowPositionControl() || _window is null)
        {
            return;
        }

        try
        {
            var title = _window.GetTitle() ?? string.Empty;
            if (string.IsNullOrEmpty(title))
            {
                return;
            }

            var target = LinuxDipCoordinates.SelectTargetMonitor(
                CollectMonitorInfos(), dipX, dipY);
            var scaleFactor = target?.ScaleFactor ?? LinuxDipCoordinates.DefaultScaleFactor;

            var x = LinuxDipCoordinates.DipToPhysical(dipX, scaleFactor);
            var y = LinuxDipCoordinates.DipToPhysical(dipY, scaleFactor);

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "wmctrl",
                // 宽度/高度传 -1：wmctrl 据此清空对应的 presence 标志，只移动、不改尺寸。
                Arguments = $"-r \"{title}\" -e 0,{x},{y},-1,-1",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = System.Diagnostics.Process.Start(psi);
            process?.WaitForExit(1000);
        }
        catch
        {
            // wmctrl 不可用时忽略，坐标已缓存供 GetPosition 查询。
        }
    }

    /// <summary>
    /// 收集当前显示器的 DIP 几何与缩放因子，供 DIP → 物理像素换算选择目标显示器。
    /// GDK 报告的 <c>Geometry</c> 为逻辑像素（DIP），<c>ScaleFactor</c> 为该显示器的缩放比例。
    /// </summary>
    /// <returns>显示器信息列表；无显示器或 GDK 不可用时返回空列表。</returns>
    private static IReadOnlyList<LinuxMonitorInfo> CollectMonitorInfos()
    {
        var display = Gdk.Display.GetDefault();
        if (display is null)
        {
            return System.Array.Empty<LinuxMonitorInfo>();
        }

        var monitors = display.GetMonitors();
        var count = monitors.GetNItems();
        if (count == 0)
        {
            return System.Array.Empty<LinuxMonitorInfo>();
        }

        var infos = new List<LinuxMonitorInfo>((int)count);
        for (uint i = 0; i < count; i++)
        {
            var monitor = monitors.GetObject(i) as Gdk.Monitor;
            if (monitor is null)
            {
                continue;
            }

            var geometry = monitor.Geometry;
            infos.Add(new LinuxMonitorInfo(
                geometry.X,
                geometry.Y,
                geometry.Width,
                geometry.Height,
                (double)monitor.ScaleFactor,
                isPrimary: i == 0));
        }

        return infos;
    }

    /// <summary>
    /// 将快捷键控制器附加到窗口。
    /// 由 LinuxKeyBindingManager 调用，将 GTK4 ShortcutController 添加到窗口。
    /// </summary>
    /// <param name="controller">GTK4 快捷键控制器。</param>
    public void AttachShortcutController(Gtk.ShortcutController controller)
    {
        if (!OperatingSystem.IsLinux() || _window is null)
        {
            return;
        }

        _window.AddController(controller);
    }

    /// <inheritdoc />
    public void SetBackgroundType(string type)
    {
        // 根据背景类型字符串切换 WebKit 背景透明与窗口装饰。
        // 对应 Go 版 webview_window_linux.go 中的 BackgroundType 处理。
        var isTransparent = string.Equals(type, "transparent", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(type, "translucent", StringComparison.OrdinalIgnoreCase);
        _translucent = isTransparent;

        if (_webView is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        var settings = _webView.GetSettings();
        if (settings is null)
        {
            return;
        }

        // 透明背景通过 WebKit Settings 的 draw-compositing-indicators 属性辅助可视化合成分层，
        // 同时通过 WebView 合成模式使背景可透明显示（依赖 compositor 支持）。
        settings.SetDrawCompositingIndicators(isTransparent);
    }

    /// <inheritdoc />
    public void SetFullscreenButtonEnabled(bool enabled)
    {
        // GTK4 无直接 API 控制全屏按钮，缓存状态供窗口管理器扩展使用。
        _fullscreenButtonEnabled = enabled;
    }

    /// <inheritdoc />
    public void SetZoom(double zoom)
    {
        // double 重载委托给 float 版本。
        SetZoom((float)zoom);
    }

    /// <inheritdoc />
    public void SetZoomEnabled(bool enabled)
    {
        _zoomEnabled = enabled;
        if (_webView is not null && OperatingSystem.IsLinux())
        {
            // WebKitGTK 通过 zoom-text-only 设置控制缩放是否仅作用于文本。
            var settings = _webView.GetSettings();
            if (settings is not null)
            {
                // 禁用缩放时将缩放级别重置为 1.0。
                if (!enabled)
                {
                    _webView.SetZoomLevel(1.0);
                }
            }
        }
    }

    /// <inheritdoc />
    public void SetTranslucent(bool translucent)
    {
        _translucent = translucent;
        // GTK4 半透明需 compositor 支持，此处通过 CSS 类标记以供主题处理。
        if (_window is not null && OperatingSystem.IsLinux())
        {
            if (translucent)
            {
                _window.AddCssClass("translucent");
            }
            else
            {
                _window.RemoveCssClass("translucent");
            }
        }
    }

    /// <inheritdoc />
    public void SetOpacity(float opacity)
    {
        if (_window is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        // GTK4 通过 set_opacity 设置窗口整体透明度（0.0-1.0）。
        // 对应 Wails v3 的 window.setOpacity 和 Tauri v2 的 window.setAlpha。
        opacity = Math.Max(0f, Math.Min(1f, opacity));
        _window.SetOpacity(opacity);
    }

    /// <inheritdoc />
    public float GetOpacity()
    {
        if (_window is null || !OperatingSystem.IsLinux())
        {
            return 1.0f;
        }

        return (float)_window.GetOpacity();
    }

    /// <inheritdoc />
    public void ZoomIn()
    {
        if (_webView is not null && _zoomEnabled)
        {
            var current = _webView.GetZoomLevel();
            _webView.SetZoomLevel(current + 0.1);
        }
    }

    /// <inheritdoc />
    public void ZoomOut()
    {
        if (_webView is not null && _zoomEnabled)
        {
            var current = _webView.GetZoomLevel();
            _webView.SetZoomLevel(current - 0.1);
        }
    }

    /// <inheritdoc />
    public void ZoomReset()
    {
        _webView?.SetZoomLevel(1.0);
    }

    /// <inheritdoc />
    public void SetMinimised()
    {
        Minimise();
    }

    /// <inheritdoc />
    public void SetMaximised()
    {
        Maximise();
    }

    /// <inheritdoc />
    public void SetNormal()
    {
        Restore();
    }

    /// <inheritdoc />
    public void OpenContextMenu(int x, int y)
    {
        // 在指定坐标弹出上下文菜单，对应 Go 版 webview_window_linux.go 中的上下文菜单处理。
        _contextMenu?.PopupAt(_window, x, y);
    }

    /// <inheritdoc />
    public void PrintToPDF(byte[]? pageOptions)
    {
        if (_webView is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        // pageOptions 为序列化的打印选项，当前简化实现忽略选项直接触发打印对话框。
        // 通过 WebKit.PrintOperation 显示打印对话框，用户可选择导出为 PDF。
        // 对应 C API: webkit_print_operation_run_dialog(print_operation, parent)。
        var printOperation = WebKit.PrintOperation.New(_webView);
        printOperation.RunDialog(_window);
    }

    /// <inheritdoc />
    public void PrintToPDF(string path, PrintToPdfOptions? options)
    {
        // Linux 实现委托到无选项重载，WebKitGTK 的 PrintOperation 对选项支持有限。
        // options 中的 Landscape/PrintBackground 等设置可通过 Gtk.PageSetup 应用，此处简化处理。
        PrintToPDF(path);
    }

    /// <inheritdoc />
    public void Run(System.Action callback)
    {
        // 窗口就绪后立即执行回调；GTK4 中窗口在 Present 后即可交互。
        callback();
    }

    /// <summary>
    /// 设置窗口的应用菜单栏。
    /// 使用 GMenu 模型与 Gtk.PopoverMenuBar 实现 GTK4 菜单栏。
    /// 菜单栏插入到主容器 Box 的顶部，WebView 填充剩余空间。
    /// 同时注入 ActionGroup，使 GMenu 中的 app.item{ID} 引用能解析到对应回调。
    /// 对应 Go 版 application_linux_gtk3.go 中的菜单构建与 action 注入逻辑。
    /// </summary>
    /// <param name="menuModel">GMenu 模型实例，可为 null（移除菜单栏）。</param>
    /// <param name="actionGroup">包含菜单项 action 的 SimpleActionGroup，可为 null。注入后 GMenu 的 app.item{ID} 引用可解析到对应 SimpleAction。</param>
    public void SetApplicationMenu(Gio.Menu? menuModel, Gio.SimpleActionGroup? actionGroup)
    {
        if (!OperatingSystem.IsLinux() || _mainBox is null)
        {
            return;
        }

        // 移除旧的菜单栏。
        if (_appMenuBar is not null)
        {
            _mainBox.Remove(_appMenuBar);
            _appMenuBar = null;
        }

        if (menuModel is null)
        {
            return;
        }

        // 创建 PopoverMenuBar 并插入到主容器顶部。
        _appMenuBar = PopoverMenuBar.NewFromModel(menuModel);
        _mainBox.Prepend(_appMenuBar);

        // 注入 ActionGroup，使 GMenu 中的 app.item{ID} 引用能解析到对应的 SimpleAction 回调。
        // 对应 Go 版中 gtk_widget_insert_action_group(window, "app", actionGroup) 调用。
        if (actionGroup is not null)
        {
            _window?.InsertActionGroup("app", actionGroup);
        }
    }
}
