#if WINDOWS
using Microsoft.Web.WebView2.Core;

namespace Wails.Net.Application.AwAUI;

internal readonly record struct DCompPixelRect(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;

    public static DCompPixelRect Intersect(DCompPixelRect a, DCompPixelRect b)
    {
        int x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y);
        int right = Math.Min(a.Right, b.Right), bottom = Math.Min(a.Bottom, b.Bottom);
        return new DCompPixelRect(x, y, Math.Max(0, right - x), Math.Max(0, bottom - y));
    }
}

/// <summary>
/// 每个 Win32 主窗口一个 DirectComposition 会话：持有一份 DCompositionDevice 与目标视觉根，
/// 管理窗口内所有实时合成 WebView 的视觉叠放顺序、DPI/裁剪同步与鼠标/光标/焦点输入路由。
/// </summary>
internal sealed class DCompLiveSession
{
    static readonly Dictionary<IntPtr, DCompLiveSession> s_sessions = new();

    readonly List<DCompWebViewInstance> _instances = new();
    readonly List<DCompWebViewInstance> _appliedOrder = new();
    readonly HashSet<IntPtr> _hookedHwnds = new();
    DCompWebViewInstance? _hovered;
    DCompWebViewInstance? _captured;
    int _lastMouseX, _lastMouseY;
    bool _disposed;

    public IntPtr Hwnd { get; }
    public IntPtr Device { get; private set; }
    public IntPtr Target { get; private set; }
    public IntPtr RootVisual { get; private set; }

    public static DCompLiveSession GetOrCreate(IntPtr hwnd)
    {
        lock (s_sessions)
        {
            if (s_sessions.TryGetValue(hwnd, out var existing) && !existing._disposed) return existing;
            var session = new DCompLiveSession(hwnd);
            s_sessions[hwnd] = session;
            return session;
        }
    }

    DCompLiveSession(IntPtr hwnd)
    {
        Hwnd = hwnd;
        Device = DCompNative.CreateDevice();
        try
        {
            Target = DCompNative.CreateTarget(Device, hwnd, topmost: false);
            if (Target == IntPtr.Zero) Target = DCompNative.CreateTarget(Device, hwnd, topmost: true);
            if (Target == IntPtr.Zero) throw new InvalidOperationException("CreateTargetForHwnd 失败（该窗口层级已被占用或句柄无效）。");
            RootVisual = DCompNative.CreateVisual(Device);
            DCompNative.SetRoot(Target, RootVisual);
            DCompNative.Commit(Device);
            EnsureHooked(hwnd);
        }
        catch
        {
            DisposeNative();
            throw;
        }
    }

    void EnsureHooked(IntPtr hwnd)
    {
        if (_disposed || hwnd == IntPtr.Zero || hwnd == (IntPtr)(-3)) return;
        if (_hookedHwnds.Add(hwnd)) DCompNative.Hook(hwnd, RouteWndProc);
    }

    public void Register(DCompWebViewInstance instance)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(DCompLiveSession));
        if (!_instances.Contains(instance)) _instances.Add(instance);
        EnsureHooked(instance.HelperHwnd);
        SyncAll();
    }

    public void Unregister(DCompWebViewInstance instance)
    {
        if (_disposed) return;
        if (_instances.Remove(instance))
        {
            if (ReferenceEquals(_hovered, instance)) _hovered = null;
            if (ReferenceEquals(_captured, instance)) _captured = null;
            instance.CleanupVisuals();
            SyncRootOrder(force: true);
        }
        if (_instances.Count == 0) Dispose();
    }

    public void NotifyInstanceLayoutChanged()
    {
        if (_disposed) return;
        foreach (var instance in _instances)
        {
            EnsureHooked(instance.HelperHwnd);
            EnsureHooked(instance.CurrentClipHwnd);
        }
        SyncAll();
    }

    public void SyncAll()
    {
        if (_disposed) return;
        bool dirty = false;
        foreach (var instance in _instances)
        {
            EnsureHooked(instance.CurrentClipHwnd);
            if (instance.SyncVisualLayout()) dirty = true;
        }
        SyncRootOrder(force: dirty);
    }

    void SyncRootOrder(bool force)
    {
        if (_disposed || RootVisual == IntPtr.Zero) return;
        var desired = new List<DCompWebViewInstance>(_instances.Count);
        foreach (var instance in _instances)
            if (instance.ShouldAttachToTree) desired.Add(instance);
        desired.Sort(static (a, b) => a.SortOrder.CompareTo(b.SortOrder));

        if (!force && desired.Count == _appliedOrder.Count)
        {
            bool same = true;
            for (int i = 0; i < desired.Count; i++)
                if (!ReferenceEquals(desired[i], _appliedOrder[i])) { same = false; break; }
            if (same) return;
        }

        try
        {
            DCompNative.RemoveAllVisuals(RootVisual);
            IntPtr prevVisual = IntPtr.Zero;
            foreach (var instance in desired)
            {
                DCompNative.AddVisual(RootVisual, instance.VisualPtr, prevVisual != IntPtr.Zero, prevVisual);
                prevVisual = instance.VisualPtr;
            }
            _appliedOrder.Clear();
            _appliedOrder.AddRange(desired);
            DCompNative.Commit(Device);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // 设备丢失时保留视觉实例，等待下一次同步重试。
        }
    }

    IntPtr RouteWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr prevWndProc)
    {
        if (_disposed) return DCompNative.CallPrev(prevWndProc, hwnd, msg, wParam, lParam);

        bool isMain = hwnd == Hwnd;
        if (!isMain)
        {
            // 裁剪容器与辅助 HWND 不绘制任何底色或像素，只承担几何与输入代理职责。
            if (msg == DCompNative.WM_ERASEBKGND) return (IntPtr)1;
            if (msg == DCompNative.WM_PAINT)
            {
                unsafe
                {
                    byte* buffer = stackalloc byte[64];
                    IntPtr ps = (IntPtr)buffer;
                    DCompNative.BeginPaint(hwnd, ps);
                    DCompNative.EndPaint(hwnd, ps);
                }
                return IntPtr.Zero;
            }
        }

        if (msg == DCompNative.WM_SETFOCUS)
        {
            var owner = FindOwner(hwnd);
            if (owner is not null && owner.IsVisualActive)
            {
                owner.FocusWebView();
                return IntPtr.Zero;
            }
        }

        if (TryRouteMouse(hwnd, msg, wParam, lParam, out IntPtr mouseResult))
            return mouseResult;

        IntPtr result = DCompNative.CallPrev(prevWndProc, hwnd, msg, wParam, lParam);

        if (msg is DCompNative.WM_WINDOWPOSCHANGED or DCompNative.WM_SIZE or DCompNative.WM_MOVE
            or DCompNative.WM_SHOWWINDOW or DCompNative.WM_DPICHANGED or DCompNative.WM_PAINT)
        {
            if (isMain) SyncAll();
            else FindOwner(hwnd)?.SyncVisualLayoutAndOrder();
        }
        else if (msg == DCompNative.WM_NCDESTROY)
        {
            _hookedHwnds.Remove(hwnd);
            DCompNative.Unhook(hwnd);
            if (isMain) Dispose();
        }
        return result;
    }

    DCompWebViewInstance? FindOwner(IntPtr hwnd)
    {
        foreach (var instance in _instances)
            if (instance.HelperHwnd == hwnd || instance.CurrentClipHwnd == hwnd) return instance;
        return null;
    }

    bool TryRouteMouse(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (msg == DCompNative.WM_SETCURSOR)
        {
            var cursorTarget = FindTopmostAt(_lastMouseX, _lastMouseY);
            if (cursorTarget is not null && cursorTarget.CursorHandle != IntPtr.Zero)
            {
                DCompNative.SetCursor(cursorTarget.CursorHandle);
                result = (IntPtr)1;
                return true;
            }
            return false;
        }

        bool isMouse = msg is DCompNative.WM_MOUSEMOVE or DCompNative.WM_LBUTTONDOWN or DCompNative.WM_LBUTTONUP
            or DCompNative.WM_LBUTTONDBLCLK or DCompNative.WM_RBUTTONDOWN or DCompNative.WM_RBUTTONUP or DCompNative.WM_RBUTTONDBLCLK
            or DCompNative.WM_MBUTTONDOWN or DCompNative.WM_MBUTTONUP or DCompNative.WM_MBUTTONDBLCLK
            or DCompNative.WM_MOUSEWHEEL or DCompNative.WM_MOUSEHWHEEL or DCompNative.WM_XBUTTONDOWN
            or DCompNative.WM_XBUTTONUP or DCompNative.WM_XBUTTONDBLCLK or DCompNative.WM_MOUSELEAVE;
        if (!isMouse) return false;

        int px, py;
        if (msg is DCompNative.WM_MOUSEWHEEL or DCompNative.WM_MOUSEHWHEEL)
        {
            long l = lParam.ToInt64();
            var pt = new DCompNative.POINT { X = unchecked((short)(l & 0xFFFF)), Y = unchecked((short)((l >> 16) & 0xFFFF)) };
            DCompNative.ScreenToClient(Hwnd, ref pt);
            px = pt.X; py = pt.Y;
        }
        else
        {
            long l = lParam.ToInt64();
            var pt = new DCompNative.POINT { X = unchecked((short)(l & 0xFFFF)), Y = unchecked((short)((l >> 16) & 0xFFFF)) };
            DCompNative.ClientToScreen(hwnd, ref pt);
            DCompNative.ScreenToClient(Hwnd, ref pt);
            px = pt.X; py = pt.Y;
        }

        LastMouse = (px, py);
        int keys = (int)(wParam.ToInt64() & 0xFFFF);
        var virtualKeys = MapVirtualKeys(keys);

        if (msg == DCompNative.WM_MOUSELEAVE)
        {
            if (_hovered is not null)
            {
                _hovered.SendMouse(CoreWebView2MouseEventKind.Leave, virtualKeys, 0, 0, 0);
                _hovered = null;
            }
            return false;
        }

        DCompWebViewInstance? target = _captured is { IsVisualActive: true } c ? c : FindTopmostAt(px, py);
        if (_hovered is not null && !ReferenceEquals(_hovered, target))
        {
            _hovered.SendMouse(CoreWebView2MouseEventKind.Leave, virtualKeys, 0, 0, 0);
            _hovered = null;
        }

        if (target is null || !target.TryMapClientPoint(px, py, out int localX, out int localY)) return false;

        uint mouseData = 0;
        CoreWebView2MouseEventKind kind;
        switch (msg)
        {
            case DCompNative.WM_MOUSEMOVE: kind = CoreWebView2MouseEventKind.Move; break;
            case DCompNative.WM_LBUTTONDOWN: kind = CoreWebView2MouseEventKind.LeftButtonDown; break;
            case DCompNative.WM_LBUTTONUP: kind = CoreWebView2MouseEventKind.LeftButtonUp; break;
            case DCompNative.WM_LBUTTONDBLCLK: kind = CoreWebView2MouseEventKind.LeftButtonDoubleClick; break;
            case DCompNative.WM_RBUTTONDOWN: kind = CoreWebView2MouseEventKind.RightButtonDown; break;
            case DCompNative.WM_RBUTTONUP: kind = CoreWebView2MouseEventKind.RightButtonUp; break;
            case DCompNative.WM_RBUTTONDBLCLK: kind = CoreWebView2MouseEventKind.RightButtonDoubleClick; break;
            case DCompNative.WM_MBUTTONDOWN: kind = CoreWebView2MouseEventKind.MiddleButtonDown; break;
            case DCompNative.WM_MBUTTONUP: kind = CoreWebView2MouseEventKind.MiddleButtonUp; break;
            case DCompNative.WM_MBUTTONDBLCLK: kind = CoreWebView2MouseEventKind.MiddleButtonDoubleClick; break;
            case DCompNative.WM_MOUSEWHEEL:
                kind = CoreWebView2MouseEventKind.Wheel;
                mouseData = unchecked((uint)(short)((wParam.ToInt64() >> 16) & 0xFFFF));
                break;
            case DCompNative.WM_MOUSEHWHEEL:
                kind = CoreWebView2MouseEventKind.HorizontalWheel;
                mouseData = unchecked((uint)(short)((wParam.ToInt64() >> 16) & 0xFFFF));
                break;
            case DCompNative.WM_XBUTTONDOWN:
            case DCompNative.WM_XBUTTONUP:
            case DCompNative.WM_XBUTTONDBLCLK:
            {
                int xbutton = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
                mouseData = unchecked((uint)(xbutton << 16));
                kind = msg == DCompNative.WM_XBUTTONDOWN ? CoreWebView2MouseEventKind.XButtonDown
                    : msg == DCompNative.WM_XBUTTONUP ? CoreWebView2MouseEventKind.XButtonUp
                    : CoreWebView2MouseEventKind.XButtonDoubleClick;
                break;
            }
            default: return false;
        }

        bool isDown = msg is DCompNative.WM_LBUTTONDOWN or DCompNative.WM_RBUTTONDOWN or DCompNative.WM_MBUTTONDOWN or DCompNative.WM_XBUTTONDOWN
            or DCompNative.WM_LBUTTONDBLCLK or DCompNative.WM_RBUTTONDBLCLK or DCompNative.WM_MBUTTONDBLCLK;
        bool isUp = msg is DCompNative.WM_LBUTTONUP or DCompNative.WM_RBUTTONUP or DCompNative.WM_MBUTTONUP or DCompNative.WM_XBUTTONUP;

        if (isDown)
        {
            _captured = target;
            DCompNative.SetCapture(hwnd);
            target.EnsureFocusedForMouse();
        }

        target.SendMouse(kind, virtualKeys, mouseData, localX, localY);

        if (isUp)
        {
            const int allButtons = 0x0001 | 0x0002 | 0x0010 | 0x0020 | 0x0040;
            if ((keys & allButtons) == 0)
            {
                if (DCompNative.GetCapture() != IntPtr.Zero) DCompNative.ReleaseCapture();
                _captured = null;
            }
        }

        if (kind != CoreWebView2MouseEventKind.Wheel) _hovered = target;
        if (target.CursorHandle != IntPtr.Zero) DCompNative.SetCursor(target.CursorHandle);
        result = IntPtr.Zero;
        return true;
    }

    (int X, int Y) LastMouse { get => (_lastMouseX, _lastMouseY); set { _lastMouseX = value.X; _lastMouseY = value.Y; } }

    DCompWebViewInstance? FindTopmostAt(int x, int y)
    {
        DCompWebViewInstance? best = null;
        foreach (var instance in _instances)
            if (instance.IsVisualActive && instance.VisibleRectPx.Contains(x, y))
                if (best is null || instance.SortOrder >= best.SortOrder) best = instance;
        return best;
    }

    static CoreWebView2MouseEventVirtualKeys MapVirtualKeys(int keys)
    {
        CoreWebView2MouseEventVirtualKeys v = CoreWebView2MouseEventVirtualKeys.None;
        if ((keys & 0x0001) != 0) v |= CoreWebView2MouseEventVirtualKeys.LeftButton;
        if ((keys & 0x0002) != 0) v |= CoreWebView2MouseEventVirtualKeys.RightButton;
        if ((keys & 0x0004) != 0) v |= CoreWebView2MouseEventVirtualKeys.Shift;
        if ((keys & 0x0008) != 0) v |= CoreWebView2MouseEventVirtualKeys.Control;
        if ((keys & 0x0010) != 0) v |= CoreWebView2MouseEventVirtualKeys.MiddleButton;
        if ((keys & 0x0020) != 0) v |= CoreWebView2MouseEventVirtualKeys.XButton1;
        if ((keys & 0x0040) != 0) v |= CoreWebView2MouseEventVirtualKeys.XButton2;
        return v;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var instance in _instances.ToArray()) instance.DetachSession();
        _instances.Clear();
        _appliedOrder.Clear();

        foreach (var h in _hookedHwnds.ToArray()) DCompNative.Unhook(h);
        _hookedHwnds.Clear();

        DisposeNative();
        lock (s_sessions) if (s_sessions.TryGetValue(Hwnd, out var current) && ReferenceEquals(current, this)) s_sessions.Remove(Hwnd);
    }

    void DisposeNative()
    {
        if (Target != IntPtr.Zero)
        {
            try { DCompNative.SetRoot(Target, IntPtr.Zero); } catch { }
            DCompNative.Release(Target);
            Target = IntPtr.Zero;
        }
        if (RootVisual != IntPtr.Zero) { DCompNative.Release(RootVisual); RootVisual = IntPtr.Zero; }
        if (Device != IntPtr.Zero)
        {
            try { DCompNative.Commit(Device); } catch { }
            DCompNative.Release(Device);
            Device = IntPtr.Zero;
        }
    }
}
#endif
