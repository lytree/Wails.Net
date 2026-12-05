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
    /// 显示默认的右键上下文菜单，包含 DevTools 和重新加载选项。
    /// 对应 Tauri v2 的默认右键菜单和 Wails v3 的上下文菜单功能。
    /// 使用 CreatePopupMenu + AppendMenuW + TrackPopupMenu 构建 Win32 弹出菜单。
    /// </summary>
    /// <param name="screenX">屏幕 X 坐标。</param>
    /// <param name="screenY">屏幕 Y 坐标。</param>
    private unsafe void ShowDefaultContextMenu(int screenX, int screenY)
    {
        // 创建弹出式菜单
        var hMenu = PInvoke.CreatePopupMenu();
        if (hMenu.IsNull)
        {
            return;
        }

        try
        {
            // 追加菜单项（使用手动 P/Invoke 声明的 AppendMenuW，因为 CsWin32 生成的重载仅接受 SafeHandle）
            // ID 1: 开发者工具（F12）
            // ID 2: 重新加载
            // ID 3: 分隔符
            // ID 4: 检查元素（Inspect Element）
            AppendMenuW((IntPtr)hMenu, MENU_ITEM_FLAGS.MF_STRING, (UIntPtr)1, "开发者工具 (F12)");
            AppendMenuW((IntPtr)hMenu, MENU_ITEM_FLAGS.MF_STRING, (UIntPtr)2, "重新加载");
            AppendMenuW((IntPtr)hMenu, MENU_ITEM_FLAGS.MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW((IntPtr)hMenu, MENU_ITEM_FLAGS.MF_STRING, (UIntPtr)4, "检查元素");

            // 弹出菜单前必须将所有者窗口设为前台，否则菜单可能无法正常关闭。
            PInvoke.SetForegroundWindow(_hwnd);

            // 显示菜单并获取用户选择
            // TPM_RETURNCMD 使 TrackPopupMenu 返回用户选择的菜单项 ID 而非 BOOL
            var cmd = PInvoke.TrackPopupMenu(
                hMenu,
                TRACK_POPUP_MENU_FLAGS.TPM_LEFTALIGN | TRACK_POPUP_MENU_FLAGS.TPM_TOPALIGN |
                TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY,
                screenX, screenY, 0, _hwnd, null);

            // TrackPopupMenu 返回 BOOL，但使用 TPM_RETURNCMD 时实际返回命令 ID（int）。
            var selectedId = *(int*)&cmd;

            // 处理用户选择
            switch (selectedId)
            {
                case 1:
                    OpenDevTools();
                    break;
                case 2:
                    _webview?.Reload();
                    break;
                case 4:
                    // 检查元素：直接打开 DevTools
                    _webview?.OpenDevToolsWindow();
                    break;
            }
        }
        finally
        {
            PInvoke.DestroyMenu(hMenu);
        }
    }

    /// <summary>
    /// AppendMenuW P/Invoke 声明。
    /// CsWin32 生成的 AppendMenu 重载仅接受 SafeHandle，无法直接传入 HMENU，
    /// 此处手动声明以支持 HMENU 句柄（通过 IntPtr 传递）。
    /// </summary>
    /// <param name="hMenu">父菜单句柄（IntPtr 形式）。</param>
    /// <param name="uFlags">菜单项标志（MF_* 组合）。</param>
    /// <param name="uIDNewItem">命令 ID 或子菜单句柄（MF_POPUP 时为菜单句柄）。</param>
    /// <param name="lpNewItem">菜单项文本，分隔符时为 null。</param>
    /// <returns>成功返回 true，否则 false。</returns>
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, MENU_ITEM_FLAGS uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    /// <summary>
    /// 清除窗口菜单（设置为 null 并重绘菜单栏）。
    /// </summary>
    internal void ClearMenu()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        PInvoke.SetMenu(_hwnd, default);
        PInvoke.DrawMenuBar(_hwnd);
    }

    /// <summary>
    /// 设置窗口菜单句柄。
    /// </summary>
    /// <param name="menu">Win32 菜单句柄。</param>
    internal void SetMenuHandle(HMENU menu)
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        PInvoke.SetMenu(_hwnd, menu);
        PInvoke.DrawMenuBar(_hwnd);
    }

    /// <inheritdoc />
    public void ShowMenuBar()
    {
        if (!_hwnd.IsNull && !_windowMenu.IsNull)
        {
            PInvoke.SetMenu(_hwnd, _windowMenu);
            PInvoke.DrawMenuBar(_hwnd);
        }
    }

    /// <inheritdoc />
    public void HideMenuBar()
    {
        if (!_hwnd.IsNull)
        {
            PInvoke.SetMenu(_hwnd, default);
            PInvoke.DrawMenuBar(_hwnd);
        }
    }

    /// <inheritdoc />
    public void ToggleMenuBar()
    {
        if (_hwnd.IsNull)
        {
            return;
        }

        var current = PInvoke.GetMenu(_hwnd);
        if (current.IsNull)
        {
            ShowMenuBar();
        }
        else
        {
            HideMenuBar();
        }
    }

    /// <inheritdoc />
    public void SetMenu(Menu? menu)
    {
        if (menu is null)
        {
            _contextMenu = default;
            return;
        }

        // 创建弹出式菜单用于上下文菜单显示
        var win32Menu = new Win32Menu(menu, isPopup: true);
        win32Menu.Build();
        _contextMenu = win32Menu.Hmenu;
    }

    /// <summary>
    /// 在指定坐标打开上下文菜单。
    /// </summary>
    /// <param name="x">X 坐标（屏幕坐标）。</param>
    /// <param name="y">Y 坐标（屏幕坐标）。</param>
    public unsafe void OpenContextMenu(int x, int y)
    {
        if (_hwnd.IsNull || _contextMenu.IsNull)
        {
            return;
        }

        PInvoke.SetForegroundWindow(_hwnd);
        var cmd = PInvoke.TrackPopupMenu(
            _contextMenu,
            TRACK_POPUP_MENU_FLAGS.TPM_LEFTALIGN | TRACK_POPUP_MENU_FLAGS.TPM_TOPALIGN |
            TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY,
            x, y, 0, _hwnd, null);

        // TrackPopupMenu 返回 BOOL，但使用 TPM_RETURNCMD 时实际返回命令 ID（int）。
        var cmdValue = *(int*)&cmd;
        if (cmdValue != 0)
        {
            Win32Menu.TryDispatchCommand((uint)cmdValue);
        }
    }

    /// <summary>
    /// 按 <see cref="IWebviewWindowImpl.OpenContextMenu(Menus.ContextMenuData)"/> 契约弹出已注册的上下文菜单（P1-4）。
    /// <para>
    /// 通过 <see cref="Application.MenuManager"/> 按 <see cref="Menus.ContextMenuData.Id"/> 查找已注册的
    /// <see cref="Menus.ContextMenu"/>，构造临时 <see cref="Win32Menu"/>（弹出式）并在屏幕坐标处弹出。
    /// </para>
    /// <para>
    /// <see cref="Menus.ContextMenuData.X"/> / <see cref="Menus.ContextMenuData.Y"/> 是浏览器视口坐标
    /// （clientX/clientY），需要转换为屏幕坐标：使用 WebView2 的 PointToScreen，
    /// 若 WebView2 未初始化完成则回退到 ClientToScreen(hwnd)。
    /// </para>
    /// </summary>
    /// <param name="data">上下文菜单数据。</param>
    public void OpenContextMenu(Menus.ContextMenuData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_hwnd.IsNull || string.IsNullOrEmpty(data.Id))
        {
            return;
        }

        // 通过 Application.MenuManager 查找已注册的 ContextMenu。
        var app = Application.Get();
        var menu = app?.MenuManager?.GetContextMenu(data.Id);
        if (menu is null)
        {
            // 未找到菜单时记录诊断日志，避免静默失败
            System.Diagnostics.Trace.WriteLine($"[ContextMenu] 未找到 ID 为 '{data.Id}' 的已注册上下文菜单");
            return;
        }

        // 构造临时弹出式 Win32Menu，使用后立即销毁避免 GDI 句柄泄漏。
        // 先将 ContextMenuData 传播到所有菜单项，使点击回调能通过 MenuContext 读取前端附加数据。
        menu.SetContextMenuData(data);
        var win32Menu = new Win32Menu(menu, isPopup: true);
        win32Menu.Build();
        try
        {
            // 将浏览器视口坐标（clientX/clientY）转换为屏幕坐标。
            // 优先使用 WebView2 的 PointToScreen（基于 WebView2 控件位置），
            // 回退到 Win32 ClientToScreen(hwnd)（基于窗口客户区）。
            var screenPoint = ViewportToScreen(data.X, data.Y);

            PInvoke.SetForegroundWindow(_hwnd);
            unsafe
            {
                var cmd = PInvoke.TrackPopupMenu(
                    win32Menu.Hmenu,
                    TRACK_POPUP_MENU_FLAGS.TPM_LEFTALIGN | TRACK_POPUP_MENU_FLAGS.TPM_TOPALIGN |
                    TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY,
                    screenPoint.X, screenPoint.Y, 0, _hwnd, null);

                var cmdValue = *(int*)&cmd;
                if (cmdValue != 0)
                {
                    Win32Menu.TryDispatchCommand((uint)cmdValue);
                }
            }
        }
        finally
        {
            win32Menu.Destroy();
        }
    }

    /// <summary>
    /// 将浏览器视口坐标（clientX/clientY）转换为屏幕坐标（P1-4）。
    /// <para>
    /// 浏览器视口原点相对于 WebView2 控件的左上角。WebView2 控件在 Win32 窗口客户区内有偏移
    /// （由窗口边框、标题栏等决定）。计算方式：
    /// <c>screen = ClientToScreen(hwnd) + webView2Offset + (clientX, clientY)</c>。
    /// </para>
    /// <para>
    /// 当 WebView2 未初始化完成时，WebView2 偏移按 (0,0) 处理，仅做窗口客户区坐标转换。
    /// </para>
    /// </summary>
    /// <param name="clientX">浏览器视口 X 坐标。</param>
    /// <param name="clientY">浏览器视口 Y 坐标。</param>
    /// <returns>屏幕坐标。</returns>
    private System.Drawing.Point ViewportToScreen(int clientX, int clientY)
    {
        // WebView2 控件在窗口客户区内的偏移（通常为 0,0，因为 WebView2 通常填充整个客户区）。
        // 若未来支持 WebView2 在窗口内偏移（如带工具栏），需读取 _controller.Bounds 转换。
        var webViewOffsetX = 0;
        var webViewOffsetY = 0;
        if (_controller is not null)
        {
            // CoreWebView2Controller.Bounds 返回相对于父窗口客户区的逻辑坐标。
            var bounds = _controller.Bounds;
            webViewOffsetX = bounds.X;
            webViewOffsetY = bounds.Y;
        }

        // 窗口客户区坐标 = WebView2 偏移 + 浏览器视口坐标
        var clientPoint = new POINT
        {
            x = webViewOffsetX + clientX,
            y = webViewOffsetY + clientY
        };

        // ClientToScreen 将窗口客户区坐标转换为屏幕坐标
        // CsWin32 源生成器未生成 ClientToScreen，使用手动 DllImport（见下方声明）。
        ClientToScreen(_hwnd, ref clientPoint);
        return new System.Drawing.Point(clientPoint.x, clientPoint.y);
    }

    /// <summary>
    /// ClientToScreen 的手动 P/Invoke 声明。
    /// CsWin32 源生成器未生成此函数，因此使用手动 DllImport 作为回退。
    /// 对应 Win32 user32.dll 中的 ClientToScreen 函数。
    /// </summary>
    /// <param name="hWnd">窗口句柄。</param>
    /// <param name="lpPoint">输入为客户区坐标，输出为屏幕坐标。</param>
    /// <returns>成功返回 true，否则 false。</returns>
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(HWND hWnd, ref POINT lpPoint);
}
