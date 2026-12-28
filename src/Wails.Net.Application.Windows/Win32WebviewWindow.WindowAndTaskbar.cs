using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Wails.Net.Application.Webview;
using Wails.Net.Application.Options;
using Wails.Net.Application.Screens;
using Wails.Net.Application.Windows;
using Wails.Net.Events;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;
using Menu = Wails.Net.Application.Menus.Menu;
using Screen = Wails.Net.Application.Screens.Screen;

namespace Wails.Net.Application.Platform;

public sealed partial class Win32WebviewWindow
{

    /// <summary>
    /// 解析 WM_DROPFILES 消息中的拖放文件列表。
    /// 对应 Wails v3 Go 版本中的 parseDropFiles 方法。
    /// 使用 CsWin32 生成的 Win32 DragQueryFileW 和 DragFinish API 获取文件路径数组。
    /// </summary>
    /// <param name="hDropPtr">HDROP 句柄值（来自 WM_DROPFILES 的 wParam）。</param>
    /// <returns>拖放的文件路径数组。</returns>
    private string[] ParseDropFiles(nint hDropPtr)
    {
        var hDrop = new global::Windows.Win32.UI.Shell.HDROP((IntPtr)hDropPtr);
        var count = PInvoke.DragQueryFile(hDrop, 0xFFFFFFFFu, Span<char>.Empty);

        var files = new string[count];
        for (uint i = 0; i < count; i++)
        {
            var length = PInvoke.DragQueryFile(hDrop, i, Span<char>.Empty);
            if (length == 0)
            {
                continue;
            }

            var buffer = new char[length];
            var copied = PInvoke.DragQueryFile(hDrop, i, buffer.AsSpan());
            files[i] = new string(buffer, 0, (int)Math.Min(copied, length));
        }

        PInvoke.DragFinish(hDrop);
        return files;
    }

    /// <summary>
    /// 异步查询拖放目标 HTML 元素详情并触发 <see cref="KnownEvents.WindowFileDropTarget"/> 事件。
    /// 对应 Wails v3 Go 版本中通过 ExecJS 调用 <c>elementFromPoint</c> 提取 DropTargetDetails 的逻辑。
    /// </summary>
    /// <param name="x">拖放位置 X 坐标（客户端区坐标，DPI 物理像素）。</param>
    /// <param name="y">拖放位置 Y 坐标（客户端区坐标，DPI 物理像素）。</param>
    private async void QueryDropTargetAndEmit(int x, int y)
    {
        try
        {
            if (_webview is null)
            {
                return;
            }

            // 注入脚本通过 document.elementFromPoint 查询目标元素信息。
            var js = DragRegionHelper.GetDropTargetDetailsScript(x, y);
            var result = await _webview.ExecuteScriptAsync(js);
            if (string.IsNullOrEmpty(result))
            {
                return;
            }

            // ExecuteScriptAsync 返回值是 JSON 字符串字面量（带引号），需先解码外层引号。
            // 注入脚本返回的是 JSON.stringify 的结果，WebView2 会再包裹一层 JSON 字符串。
            string json;
            try
            {
                json = System.Text.Json.JsonSerializer.Deserialize<string>(result) ?? string.Empty;
            }
            catch
            {
                json = result;
            }

            if (string.IsNullOrEmpty(json))
            {
                return;
            }

            var details = System.Text.Json.JsonSerializer.Deserialize<DropTargetDetails>(json);
            if (details is not null)
            {
                Application.Get()?.Events.Emit(
                    KnownEvents.WindowFileDropTarget, details, _id);
            }
        }
        catch
        {
            // 查询目标元素失败不应中断文件拖放主流程
        }
    }

    /// <summary>
    /// 设置窗口图标句柄（同时设置大图标和小图标）。
    /// </summary>
    /// <param name="icon">Win32 图标句柄。</param>
    internal unsafe void SetIconHandle(HICON icon)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // ICON_BIG = 1, ICON_SMALL = 0
        PInvoke.SendMessage(_hwnd, WmSetIcon, (WPARAM)(nuint)1, (LPARAM)(nint)icon.Value);
        PInvoke.SendMessage(_hwnd, WmSetIcon, (WPARAM)(nuint)0, (LPARAM)(nint)icon.Value);
    }

    /// <summary>
    /// 设置窗口图标句柄，并规避 Windows 在禁用图标状态下把图标加回标题栏。
    /// <para>
    /// 对应上游 <c>windowsApp.applyIcon</c>：临时清除 <c>WS_SYSMENU</c> → 设置图标 → 恢复样式。
    /// </para>
    /// </summary>
    /// <param name="icon">Win32 图标句柄。</param>
    internal void SetIconHandleWithoutSystemMenu(HICON icon)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var style = GetWindowStyle();
        SetWindowStyle(style & ~WINDOW_STYLE.WS_SYSMENU);
        SetIconHandle(icon);
        SetWindowStyle(style);
    }

    /// <summary>
    /// 禁用窗口图标：为扩展样式加上 <c>WS_EX_DLGMODALFRAME</c> 并刷新框架，
    /// 使标题栏、任务栏与 Alt+Tab 均不显示图标。
    /// <para>
    /// 对应上游 <c>windowsWebviewWindow.disableIcon</c>；由应用级
    /// <c>WindowsOptions.DisableIcon</c> 触发。
    /// </para>
    /// </summary>
    internal void DisableWindowIcon()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        SetWindowExStyle(GetWindowExStyle() | WINDOW_EX_STYLE.WS_EX_DLGMODALFRAME);
        ApplyFrameChange();
    }

    /// <inheritdoc />
    public (int Width, int Height) GetSize()
    {
        if (_hwnd.IsNull)
        {
            return (0, 0);
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        return (rect.Width, rect.Height);
    }

    /// <inheritdoc />
    public (int Width, int Height) GetContentSize()
    {
        if (_hwnd.IsNull)
        {
            return (0, 0);
        }

        PInvoke.GetClientRect(_hwnd, out var rect);
        return (rect.Width, rect.Height);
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
    public (int X, int Y) GetPosition()
    {
        if (_hwnd.IsNull)
        {
            return (0, 0);
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        return (rect.left, rect.top);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 通过 FlashWindowEx 实现：启用时持续闪烁直到窗口获得焦点，禁用时立即停止。
    /// 对应 Wails v3 Go 版本 <c>window.flash(enabled)</c>（Windows 平台特有）。
    /// </remarks>
    public void Flash(bool enabled)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var flags = enabled
            ? FLASHWINFO_FLAGS.FLASHW_ALL | FLASHWINFO_FLAGS.FLASHW_TIMERNOFG
            : FLASHWINFO_FLAGS.FLASHW_STOP;

        var info = new FLASHWINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FLASHWINFO>(),
            hwnd = _hwnd,
            dwFlags = flags,
            uCount = 0,
            dwTimeout = 0,
        };
        PInvoke.FlashWindowEx(info);
    }

    /// <inheritdoc />
    public void StartDrag()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 释放鼠标捕获并通过 WM_NCLBUTTONDOWN 模拟标题栏拖动
        PInvoke.ReleaseCapture();
        PInvoke.SendMessage(_hwnd, WmNclButtonDown, (WPARAM)(nuint)Htcaption, default);
    }

    /// <inheritdoc />
    public void StartResize()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 释放鼠标捕获并通过 WM_NCLBUTTONDOWN 模拟右下角调整大小
        PInvoke.ReleaseCapture();
        PInvoke.SendMessage(_hwnd, WmNclButtonDown, (WPARAM)(nuint)HtBottomRight, default);
    }

    /// <inheritdoc />
    public void SetEnabled(bool enabled)
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.EnableWindow(_hwnd, enabled);
        }
    }

    /// <inheritdoc />
    public void SetContentProtection(bool enabled)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // WDA_NONE = 0, WDA_MONITOR = 1
        PInvoke.SetWindowDisplayAffinity(_hwnd, (WINDOW_DISPLAY_AFFINITY)(enabled ? 1 : 0));
    }

    /// <inheritdoc />
    public void AttachAsModal(uint parentWindowId)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 查找父窗口实例，获取其 Win32 句柄。
        var parentWindow = Application.Get()?.GetWindow(parentWindowId);
        if (parentWindow?.Impl is not Win32WebviewWindow parentWin32)
        {
            return;
        }

        var parentHwnd = parentWin32.Hwnd;
        if (parentHwnd.IsNull)
        {
            return;
        }

        // 禁用父窗口，使其无法接收用户输入（模态行为）。
        // 对应 Go 版 webview_window_windows.go 中 AttachAsModal 的 EnableWindow 调用。
        PInvoke.EnableWindow(parentHwnd, false);
    }

    /// <inheritdoc />
    public void SetResizable(bool resizable)
    {
        if (Application.Get()?.PlatformApp is WindowsPlatformApp platform && !platform.IsOnMainThread())
        {
            platform.DispatchOnMainThread(() => ApplyResizable(resizable));
            return;
        }
        ApplyResizable(resizable);
    }

    private void ApplyResizable(bool resizable)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var style = GetWindowStyle();
        if (resizable)
        {
            style |= WINDOW_STYLE.WS_THICKFRAME;
        }
        else
        {
            style &= ~WINDOW_STYLE.WS_THICKFRAME;
        }

        SetWindowStyle(style);
        ApplyFrameChange();
    }

    /// <inheritdoc />
    public void SetMaximisable(bool maximisable)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var style = GetWindowStyle();
        if (maximisable)
        {
            style |= WINDOW_STYLE.WS_MAXIMIZEBOX;
        }
        else
        {
            style &= ~WINDOW_STYLE.WS_MAXIMIZEBOX;
        }

        SetWindowStyle(style);
        ApplyFrameChange();
    }

    /// <inheritdoc />
    public void SetMinimisable(bool minimisable)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var style = GetWindowStyle();
        if (minimisable)
        {
            style |= WINDOW_STYLE.WS_MINIMIZEBOX;
        }
        else
        {
            style &= ~WINDOW_STYLE.WS_MINIMIZEBOX;
        }

        SetWindowStyle(style);
        ApplyFrameChange();
    }

    /// <inheritdoc />
    public void SetClosable(bool closable)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 通过系统菜单控制关闭按钮状态
        var hSysMenu = PInvoke.GetSystemMenu(_hwnd, false);
        if (hSysMenu.IsNull)
        {
            return;
        }

        var flags = closable
            ? MENU_ITEM_FLAGS.MF_BYCOMMAND | MENU_ITEM_FLAGS.MF_ENABLED
            : MENU_ITEM_FLAGS.MF_BYCOMMAND | MENU_ITEM_FLAGS.MF_GRAYED;
        PInvoke.EnableMenuItem(hSysMenu, ScClose, flags);
    }

    /// <inheritdoc />
    public void SetHasShadow(bool hasShadow)
    {
        // Windows 自动为 WS_OVERLAPPEDWINDOW 样式窗口添加阴影
        // 简化实现：暂不支持单独控制阴影
    }

    /// <summary>
    /// 设置窗口是否半透明。通过 WS_EX_LAYERED 扩展样式实现。
    /// </summary>
    /// <param name="translucent">是否半透明。</param>
    public void SetTranslucent(bool translucent)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var exStyle = GetWindowExStyle();
        if (translucent)
        {
            exStyle |= WINDOW_EX_STYLE.WS_EX_LAYERED;
            SetWindowExStyle(exStyle);
            // 设置 200/255 透明度
            PInvoke.SetLayeredWindowAttributes(_hwnd, new COLORREF(0), 200, (LAYERED_WINDOW_ATTRIBUTES_FLAGS)LwaAlpha);
        }
        else
        {
            exStyle &= ~WINDOW_EX_STYLE.WS_EX_LAYERED;
            SetWindowExStyle(exStyle);
        }
    }

    /// <summary>
    /// 设置窗口透明度（0.0 完全透明 ~ 1.0 完全不透明）。
    /// 通过 WS_EX_LAYERED 扩展样式和 SetLayeredWindowAttributes 实现。
    /// 对应 Wails v3 的 window.setOpacity 和 Tauri v2 的 window.setAlpha。
    /// </summary>
    /// <param name="opacity">透明度值，范围 0.0 到 1.0，会被截断到 [0, 1] 区间。</param>
    public void SetOpacity(float opacity)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 截断到 [0, 1] 区间
        opacity = Math.Max(0f, Math.Min(1f, opacity));

        // 确保窗口具有 WS_EX_LAYERED 扩展样式
        var exStyle = GetWindowExStyle();
        if ((exStyle & WINDOW_EX_STYLE.WS_EX_LAYERED) == 0)
        {
            exStyle |= WINDOW_EX_STYLE.WS_EX_LAYERED;
            SetWindowExStyle(exStyle);
        }

        // 将 0.0-1.0 映射到 0-255
        var alpha = (byte)(opacity * 255);
        PInvoke.SetLayeredWindowAttributes(_hwnd, new COLORREF(0), alpha, (LAYERED_WINDOW_ATTRIBUTES_FLAGS)LwaAlpha);
    }

    /// <summary>
    /// 获取窗口透明度（0.0 完全透明 ~ 1.0 完全不透明）。
    /// 通过 GetLayeredWindowAttributes 读取当前透明度设置。
    /// </summary>
    /// <returns>当前透明度值，范围 0.0 到 1.0。</returns>
    public float GetOpacity()
    {
        if (_hwnd.IsNull)
        {
            return 1.0f;
        }

        var exStyle = GetWindowExStyle();
        if ((exStyle & WINDOW_EX_STYLE.WS_EX_LAYERED) == 0)
        {
            return 1.0f;
        }

        // 读取分层窗口属性
        byte alpha = 255;
        LAYERED_WINDOW_ATTRIBUTES_FLAGS flags = 0;
        COLORREF crKey = default;
        PInvoke.GetLayeredWindowAttributes(_hwnd, out crKey, MemoryMarshal.CreateSpan(ref alpha, 1), out flags);

        // 如果未使用 LWA_ALPHA 标志，则完全不透明
        if ((flags & (LAYERED_WINDOW_ATTRIBUTES_FLAGS)LwaAlpha) == 0)
        {
            return 1.0f;
        }

        return alpha / 255f;
    }

    /// <inheritdoc />
    public void SetTitleBarStyle(TitleBarStyle style)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // Win32 平台仅支持 Hidden 样式（移除标题栏）
        if (style == TitleBarStyle.Hidden || style == TitleBarStyle.HiddenInset)
        {
            var winStyle = GetWindowStyle();
            winStyle &= ~WINDOW_STYLE.WS_CAPTION;
            SetWindowStyle(winStyle);
            ApplyFrameChange();
        }
    }

    /// <summary>
    /// 设置标题栏样式（字符串重载）。
    /// </summary>
    /// <param name="style">标题栏样式字符串（如 "hidden"、"hiddenInset"、"unified"）。</param>
    public void SetTitleBarStyle(string style)
    {
        if (Enum.TryParse<TitleBarStyle>(style, true, out var barStyle))
        {
            SetTitleBarStyle(barStyle);
        }
    }

    /// <summary>
    /// 将窗口设置为最小化状态。
    /// </summary>
    public void SetMinimised()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_MINIMIZE);
        }
    }

    /// <summary>
    /// 将窗口设置为最大化状态。
    /// </summary>
    public void SetMaximised()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_MAXIMIZE);
        }
    }

    /// <summary>
    /// 将窗口设置为正常状态（恢复）。
    /// </summary>
    public void SetNormal()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_RESTORE);
        }
    }

    /// <summary>
    /// 注册窗口就绪回调。在 WebView2 初始化完成后执行回调。
    /// </summary>
    /// <param name="callback">窗口就绪时执行的回调。</param>
    public void Run(Action callback)
    {
        if (_initTcs.Task.IsCompletedSuccessfully)
        {
            callback();
        }
        else
        {
            _initTcs.Task.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    callback();
                }
            }, TaskScheduler.Default);
        }
    }

    /// <inheritdoc />
    public void Centre()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        // 获取窗口矩形和屏幕矩形，计算居中位置。
        PInvoke.GetWindowRect(_hwnd, out var windowRect);
        var hwndMonitor = PInvoke.MonitorFromWindow(_hwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var monitorInfo = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        PInvoke.GetMonitorInfo(hwndMonitor, ref monitorInfo);

        var workArea = monitorInfo.rcWork;
        var x = workArea.left + ((workArea.Width - windowRect.Width) / 2);
        var y = workArea.top + ((workArea.Height - windowRect.Height) / 2);

        PInvoke.MoveWindow(_hwnd, x, y, windowRect.Width, windowRect.Height, true);
    }

    /// <summary>
    /// ITaskbarList3 COM 实例，懒加载。
    /// 在首次调用任务栏相关方法时创建。
    /// </summary>
    private ITaskbarList3? _taskbarList;

    /// <inheritdoc />
    public void SetTaskbarProgress(TaskbarProgressState state, ulong completed, ulong total)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var taskbar = GetTaskbarList();
        if (taskbar is null)
        {
            return;
        }

        try
        {
            // 将 TaskbarProgressState 枚举值映射到 Windows TBPF 标志
            var tbpfFlag = (uint)state;

            unsafe
            {
                var hwndPtr = new IntPtr(_hwnd.Value);

                if (state == TaskbarProgressState.None)
                {
                    taskbar.SetProgressState(hwndPtr, tbpfFlag);
                    return;
                }

                if (state == TaskbarProgressState.Indeterminate)
                {
                    taskbar.SetProgressState(hwndPtr, tbpfFlag);
                    return;
                }

                // Normal/Paused/Error 需要设置状态和值
                taskbar.SetProgressState(hwndPtr, tbpfFlag);
                if (total > 0)
                {
                    taskbar.SetProgressValue(hwndPtr, completed, total);
                }
            }
        }
        catch
        {
            // COM 调用失败时静默处理
        }
    }

    /// <inheritdoc />
    public void SetOverlayIcon(byte[]? iconBytes, string? description)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var taskbar = GetTaskbarList();
        if (taskbar is null)
        {
            return;
        }

        try
        {
            unsafe
            {
                var hwndPtr = new IntPtr(_hwnd.Value);

                if (iconBytes is null || iconBytes.Length == 0)
                {
                    taskbar.SetOverlayIcon(hwndPtr, IntPtr.Zero, null);
                    return;
                }

                // 通过 WindowsPlatformApp 将 ICO 字节加载为 HICON
                var hIcon = LoadIconFromBytes(iconBytes);
                if (hIcon == IntPtr.Zero)
                {
                    return;
                }

                taskbar.SetOverlayIcon(hwndPtr, hIcon, description ?? string.Empty);

                // Taskbar 复制了图标，可销毁本地句柄
                PInvoke.DestroyIcon((HICON)hIcon);
            }
        }
        catch
        {
            // COM 调用失败时静默处理
        }
    }

    /// <summary>
    /// 从 ICO 字节数据加载 HICON。
    /// 复用 WindowsPlatformApp.LoadIconFromBytes 的逻辑。
    /// </summary>
    /// <param name="iconBytes">ICO 格式字节数据。</param>
    /// <returns>HICON 句柄，失败返回 IntPtr.Zero。</returns>
    private static IntPtr LoadIconFromBytes(byte[] iconBytes)
    {
        try
        {
            var tempPath = Path.Combine(Path.GetTempPath(), $"wails_overlay_{Guid.NewGuid():N}.ico");
            try
            {
                File.WriteAllBytes(tempPath, iconBytes);
                var handle = PInvoke.LoadImage(
                    default,
                    tempPath,
                    (GDI_IMAGE_TYPE)1, // IMAGE_ICON = 1
                    0,
                    0,
                    IMAGE_FLAGS.LR_LOADFROMFILE | IMAGE_FLAGS.LR_DEFAULTSIZE);

                var iconPtr = handle.DangerousGetHandle();
                GC.SuppressFinalize(handle);
                return iconPtr;
            }
            finally
            {
                try { File.Delete(tempPath); } catch { /* 忽略 */ }
            }
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// 获取或创建 ITaskbarList3 COM 实例。
    /// </summary>
    /// <returns>ITaskbarList3 实例，失败返回 null。</returns>
    private ITaskbarList3? GetTaskbarList()
    {
        if (_taskbarList is not null)
        {
            return _taskbarList;
        }

        _taskbarList = Win32Taskbar.CreateTaskbarList();
        return _taskbarList;
    }

    /// <summary>
    /// DWMWA_SYSTEMBACKDROP_TYPE 属性索引（38），Windows 11 22000+ 用于设置 Mica/Acrylic 特效。
    /// </summary>
    private const uint DwmwaSystemBackdropType = 38;

    /// <summary>
    /// DWMWA_BORDER_COLOR 属性索引（34），Windows 11 22000+ 用于设置窗口边框颜色。
    /// </summary>
    private const uint DwmwaBorderColor = 34;

    /// <summary>
    /// WS_EX_TOOLWINDOW 扩展样式标志（0x00000080），使窗口不在任务栏显示。
    /// </summary>
    private const uint WsExToolWindow = 0x00000080;

    /// <summary>
    /// WS_EX_TRANSPARENT 扩展样式标志（0x00000020），使鼠标事件穿透窗口。
    /// </summary>
    private const uint WsExTransparent = 0x00000020;

    /// <inheritdoc />
    public void SetSkipTaskbar(bool skip)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            var exStyle = (uint)PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);

            if (skip)
            {
                exStyle |= WsExToolWindow;
            }
            else
            {
                exStyle &= ~WsExToolWindow;
            }

            PInvoke.SetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle, (int)exStyle);

            // 同步任务栏列表
            var taskbar = GetTaskbarList();
            if (taskbar is not null)
            {
                unsafe
                {
                    var hwndPtr = new IntPtr(_hwnd.Value);
                    if (skip)
                    {
                        taskbar.DeleteTab(hwndPtr);
                    }
                    else
                    {
                        taskbar.AddTab(hwndPtr);
                    }
                }
            }
        }
        catch
        {
            // 静默处理
        }
    }

    /// <inheritdoc />
    public void SetIgnoreCursorEvents(bool ignore)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            var exStyle = (uint)PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);

            if (ignore)
            {
                exStyle |= WsExTransparent;
            }
            else
            {
                exStyle &= ~WsExTransparent;
            }

            PInvoke.SetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle, (int)exStyle);
        }
        catch
        {
            // 静默处理
        }
    }

    /// <summary>
    /// DWMWA_EXTENDED_FRAME_BOUNDS 常量（9），用于 DwmGetWindowAttribute 获取窗口扩展帧边界。
    /// </summary>
    private const uint DwmwaExtendedFrameBounds = 9;

    /// <summary>
    /// 获取窗口的 DPI 缩放比例（96 DPI 基准）。
    /// </summary>
    /// <returns>DPI 缩放比例，获取失败返回 1.0。</returns>
    private float GetWindowScaleFactor()
    {
        if (_hwnd.IsNull)
        {
            return 1.0f;
        }

        try
        {
            var dpi = PInvoke.GetDpiForWindow(_hwnd);
            return dpi > 0 ? dpi / 96.0f : 1.0f;
        }
        catch
        {
            return 1.0f;
        }
    }

    /// <inheritdoc />
    public Rect GetBounds()
    {
        if (_hwnd.IsNull)
        {
            return new Rect(0, 0, 0, 0);
        }

        // DIP 边界 = 物理像素边界 / 缩放比例
        var physical = GetPhysicalBounds();
        var scale = GetWindowScaleFactor();
        if (scale <= 0 || Math.Abs(scale - 1.0f) < 0.001f)
        {
            return physical;
        }

        return new Rect(
            (int)(physical.X / scale),
            (int)(physical.Y / scale),
            (int)(physical.Width / scale),
            (int)(physical.Height / scale));
    }

    /// <inheritdoc />
    public void SetBounds(Rect bounds)
    {
        // DIP → 物理像素
        var scale = GetWindowScaleFactor();
        var physical = scale <= 0 || Math.Abs(scale - 1.0f) < 0.001f
            ? bounds
            : new Rect(
                (int)(bounds.X * scale),
                (int)(bounds.Y * scale),
                (int)(bounds.Width * scale),
                (int)(bounds.Height * scale));
        SetPhysicalBounds(physical);
    }

    /// <inheritdoc />
    public Rect GetPhysicalBounds()
    {
        if (_hwnd.IsNull)
        {
            return new Rect(0, 0, 0, 0);
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        return new Rect(rect.left, rect.top, rect.Width, rect.Height);
    }

    /// <inheritdoc />
    public void SetPhysicalBounds(Rect bounds)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        PInvoke.SetWindowPos(_hwnd, default, bounds.X, bounds.Y,
            bounds.Width, bounds.Height,
            SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
        UpdateBounds();
    }

    /// <inheritdoc />
    public (int X, int Y) GetRelativePosition()
    {
        if (_hwnd.IsNull)
        {
            return (0, 0);
        }

        // 相对于所在屏幕工作区的位置
        var screen = GetScreen();
        if (screen is null)
        {
            return GetPosition();
        }

        var (absX, absY) = GetPosition();
        return (absX - screen.WorkAreaX, absY - screen.WorkAreaY);
    }

    /// <inheritdoc />
    public void SetRelativePosition(int x, int y)
    {
        // 相对工作区坐标 → 绝对坐标
        var screen = GetScreen();
        if (screen is null)
        {
            SetPosition(x, y);
            return;
        }

        SetPosition(x + screen.WorkAreaX, y + screen.WorkAreaY);
    }

    /// <inheritdoc />
    public LRTB GetBorderSizes()
    {
        if (_hwnd.IsNull)
        {
            return new LRTB(0, 0, 0, 0);
        }

        try
        {
            // 使用 DwmGetWindowAttribute 获取扩展帧边界（Windows 10+ 的不可见边框）
            var frame = new RECT();
            unsafe
            {
                PInvoke.DwmGetWindowAttribute(
                    _hwnd,
                    DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS,
                    &frame,
                    (uint)sizeof(RECT));
            }

            PInvoke.GetWindowRect(_hwnd, out var windowRect);
            return new LRTB(
                left: frame.left - windowRect.left,
                right: windowRect.right - frame.right,
                top: frame.top - windowRect.top,
                bottom: windowRect.bottom - frame.bottom);
        }
        catch
        {
            return new LRTB(0, 0, 0, 0);
        }
    }

    /// <inheritdoc />
    public Screen? GetScreen()
    {
        if (_hwnd.IsNull)
        {
            return null;
        }

        try
        {
            var hmon = PInvoke.MonitorFromWindow(_hwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
            var monitorInfo = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!PInvoke.GetMonitorInfo(hmon, ref monitorInfo))
            {
                return null;
            }

            var rc = monitorInfo.rcMonitor;
            var work = monitorInfo.rcWork;
            var scale = GetWindowScaleFactor();

            return new Screen(
                name: $"Monitor {hmon}",
                x: rc.left,
                y: rc.top,
                width: rc.right - rc.left,
                height: rc.bottom - rc.top,
                workAreaX: work.left,
                workAreaY: work.top,
                workAreaWidth: work.right - work.left,
                workAreaHeight: work.bottom - work.top,
                scaleFactor: scale,
                isPrimary: (monitorInfo.dwFlags & 1u) != 0);
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public int GetWidth()
    {
        if (_hwnd.IsNull)
        {
            return 0;
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        var scale = GetWindowScaleFactor();
        return scale <= 0 || Math.Abs(scale - 1.0f) < 0.001f
            ? rect.Width
            : (int)(rect.Width / scale);
    }

    /// <inheritdoc />
    public int GetHeight()
    {
        if (_hwnd.IsNull)
        {
            return 0;
        }

        PInvoke.GetWindowRect(_hwnd, out var rect);
        var scale = GetWindowScaleFactor();
        return scale <= 0 || Math.Abs(scale - 1.0f) < 0.001f
            ? rect.Height
            : (int)(rect.Height / scale);
    }

    /// <inheritdoc />
    public bool IsResizable()
    {
        if (_hwnd.IsNull)
        {
            return false;
        }

        var style = GetWindowStyle();
        return (style & WINDOW_STYLE.WS_THICKFRAME) != 0;
    }

    /// <inheritdoc />
    public bool IsIgnoreMouseEvents()
    {
        if (_hwnd.IsNull)
        {
            return false;
        }

        try
        {
            var exStyle = (uint)PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);
            return (exStyle & WsExTransparent) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public bool IsAlwaysOnTop()
    {
        if (_hwnd.IsNull)
        {
            return false;
        }

        try
        {
            var exStyle = (uint)PInvoke.GetWindowLong(_hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);
            // WS_EX_TOPMOST = 0x00000008
            return (exStyle & 0x00000008u) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void SetEffects(WindowEffects effects)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            unsafe
            {
                // DWMWA_SYSTEMBACKDROP_TYPE 值映射：
                // 0 = DWMSBT_AUTO, 1 = DWMSBT_NONE, 2 = DWMSBT_MAINWINDOW (Mica),
                // 3 = DWMSBT_TRANSIENTWINDOW (Acrylic), 4 = DWMSBT_BLURBEHIND
                uint backdropType = effects.State switch
                {
                    true => effects.Effect switch
                    {
                        WindowEffect.Mica => 2,
                        WindowEffect.Acrylic => 3,
                        WindowEffect.BlurBehind => 4,
                        WindowEffect.Transparent => 1, // 透明，无特效
                        _ => 1,
                    },
                    false => 1, // DWMSBT_NONE
                };

                var value = backdropType;
                PInvoke.DwmSetWindowAttribute(
                    _hwnd,
                    (DWMWINDOWATTRIBUTE)DwmwaSystemBackdropType,
                    &value,
                    (uint)sizeof(uint));
            }
        }
        catch
        {
            // DWM 调用失败时静默处理（可能非 Windows 11）
        }
    }

    /// <inheritdoc />
    public void SetBadgeCount(int count)
    {
        if (count <= 0)
        {
            SetOverlayIcon(null, null);
            return;
        }

        var iconBytes = GenerateBadgeIcon(count.ToString(), 255, 0, 0);
        SetOverlayIcon(iconBytes, count.ToString());
    }

    /// <inheritdoc />
    public void SetBadgeLabel(string? label)
    {
        if (string.IsNullOrEmpty(label))
        {
            SetOverlayIcon(null, null);
            return;
        }

        var iconBytes = GenerateBadgeIcon(label, 0, 0, 255);
        SetOverlayIcon(iconBytes, label);
    }

    /// <inheritdoc />
    public void SetVisibleOnAllWorkspaces(bool visible)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            // Windows 上近似实现：通过 HWND_TOPMOST 让窗口始终在所有工作区之上
            var hwndInsertAfter = visible ? new HWND(new IntPtr(-1)) : new HWND(IntPtr.Zero); // HWND_TOPMOST = -1, HWND_NOTOPMOST = 0
            var flags = SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE;
            PInvoke.SetWindowPos(_hwnd, hwndInsertAfter, 0, 0, 0, 0, flags);
        }
        catch
        {
            // 静默处理
        }
    }

    /// <inheritdoc />
    public void SetBorderColor(string? color)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            unsafe
            {
                // DWMWA_BORDER_COLOR 接受 COLORREF (0xRRGGBB) 或 DWMWA_COLOR_DEFAULT = 0xFFFFFFFF
                uint colorRef;
                if (string.IsNullOrEmpty(color))
                {
                    colorRef = 0xFFFFFFFF; // 恢复默认
                }
                else
                {
                    colorRef = ParseColorToColorRef(color);
                }

                PInvoke.DwmSetWindowAttribute(
                    _hwnd,
                    (DWMWINDOWATTRIBUTE)DwmwaBorderColor,
                    &colorRef,
                    (uint)sizeof(uint));
            }
        }
        catch
        {
            // DWM 调用失败时静默处理
        }
    }

    /// <inheritdoc />
    public void SetFileDropEnabled(bool enabled)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        try
        {
            PInvoke.DragAcceptFiles(_hwnd, enabled);
        }
        catch
        {
            // 静默处理
        }
    }

    /// <summary>
    /// 解析十六进制颜色字符串为 Win32 COLORREF 值。
    /// </summary>
    /// <param name="color">颜色字符串（如 #FF0000 或 FF0000）。</param>
    /// <returns>COLORREF 值（0xRRGGBB）。</returns>
    private static uint ParseColorToColorRef(string color)
    {
        var hex = color.TrimStart('#');
        if (hex.Length == 6 && uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
        {
            return rgb;
        }

        return 0xFFFFFFFF; // 默认
    }

    /// <summary>
    /// 使用 Win32 GDI（DIB Section + DrawTextW）绘制任务栏徽章，再编码为 PNG 字节。
    /// 由 <see cref="WindowsPlatformApp.LoadIconFromBytes"/> 识别 PNG 后通过 WIC 转换为 HICON，不依赖 System.Drawing。
    /// </summary>
    /// <param name="text">徽章文本。</param>
    /// <param name="bgR">背景色 R 分量。</param>
    /// <param name="bgG">背景色 G 分量。</param>
    /// <param name="bgB">背景色 B 分量。</param>
    /// <returns>PNG 格式字节数组。</returns>
    private static unsafe byte[] GenerateBadgeIcon(string text, byte bgR, byte bgG, byte bgB)
    {
        const int size = 32;
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = size,
                biHeight = -size, // 自上而下 32bpp DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
            },
        };

        void* bits = null;
        var hbmp = PInvoke.CreateDIBSection(default(HDC), &bmi, DIB_USAGE.DIB_RGB_COLORS, &bits, default(HANDLE), 0);
        var memDc = PInvoke.CreateCompatibleDC(default(HDC));
        if (hbmp.IsNull || memDc.IsNull || bits == null)
        {
            if (!hbmp.IsNull) PInvoke.DeleteObject(hbmp);
            if (!memDc.IsNull) PInvoke.DeleteDC(memDc);
            return Win32BitmapHelper.EncodeBgraToPng(new byte[size * size * 4], size, size);
        }

        var oldBitmap = PInvoke.SelectObject(memDc, hbmp);
        var hfont = default(HFONT);
        var oldFont = default(HGDIOBJ);

        try
        {
            var span = new Span<byte>(bits, size * size * 4);
            for (var i = 0; i < size * size; i++)
            {
                span[i * 4] = bgB;
                span[i * 4 + 1] = bgG;
                span[i * 4 + 2] = bgR;
                span[i * 4 + 3] = 255;
            }

            var fontSize = text.Length <= 2 ? -20 : -14;
            fixed (char* face = "Segoe UI")
            {
                hfont = PInvoke.CreateFont(
                    fontSize, 0, 0, 0, 700, 0, 0, 0,
                    FONT_CHARSET.DEFAULT_CHARSET,
                    FONT_OUTPUT_PRECISION.OUT_DEFAULT_PRECIS,
                    FONT_CLIP_PRECISION.CLIP_DEFAULT_PRECIS,
                    FONT_QUALITY.CLEARTYPE_QUALITY,
                    0,
                    new PCWSTR(face));
            }

            oldFont = PInvoke.SelectObject(memDc, hfont);
            _ = PInvoke.SetBkMode(memDc, BACKGROUND_MODE.TRANSPARENT);
            _ = PInvoke.SetTextColor(memDc, new COLORREF(0x00FFFFFF));
            var textRect = new RECT { left = 0, top = 0, right = size, bottom = size };
            fixed (char* textPtr = text)
            {
                _ = PInvoke.DrawText(
                    memDc, new PCWSTR(textPtr), text.Length, ref textRect,
                    DRAW_TEXT_FORMAT.DT_CENTER | DRAW_TEXT_FORMAT.DT_VCENTER | DRAW_TEXT_FORMAT.DT_SINGLELINE);
            }

            // 强制不透明 Alpha（GDI 文本绘制会清零 Alpha 字节）。
            for (var i = 0; i < size * size; i++)
            {
                span[i * 4 + 3] = 255;
            }

            var result = new byte[size * size * 4];
            span.CopyTo(result);
            return Win32BitmapHelper.EncodeBgraToPng(result, size, size);
        }
        finally
        {
            if (!oldFont.IsNull)
            {
                PInvoke.SelectObject(memDc, oldFont);
            }

            PInvoke.SelectObject(memDc, oldBitmap);
            if (!hfont.IsNull)
            {
                PInvoke.DeleteObject(hfont);
            }

            PInvoke.DeleteObject(hbmp);
            PInvoke.DeleteDC(memDc);
        }
    }
}
