#if WINDOWS
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Wails.Net.Application.AwAUI;

/// <summary>
/// DirectComposition 原始 COM vtable 与 Win32 窗口输入互操作。
/// 槽位顺序按 Windows SDK 10.0.26100 dcomp.h 核对：IDCompositionDevice / Target / Visual / RectangleClip 均直接继承 IUnknown。
/// 不使用反射，函数指针与 IntPtr 均为 NativeAOT 友好形式。
/// </summary>
internal static unsafe class DCompNative
{
    public static readonly Guid IID_IDCompositionDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");
    public const int GWLP_WNDPROC = -4;

    // DirectComposition vtable 槽位
    const int SlotCommit = 3;
    const int SlotCreateTargetForHwnd = 6;
    const int SlotCreateVisual = 7;
    const int SlotCreateRectangleClip = 24;

    const int SlotTargetSetRoot = 3;

    const int SlotVisualSetOffsetXFloat = 3;
    const int SlotVisualSetOffsetYFloat = 5;
    const int SlotVisualSetClipObject = 13;
    const int SlotVisualAddVisual = 16;
    const int SlotVisualRemoveVisual = 17;
    const int SlotVisualRemoveAllVisuals = 18;

    // IDCompositionRectangleClip 仅 float 重载槽位（首个重载为 float，第二个为 IDCompositionAnimation*）
    const int ClipLeft = 3, ClipTop = 5, ClipRight = 7, ClipBottom = 9;
    const int ClipTlx = 11, ClipTly = 13, ClipTrx = 15, ClipTry = 17;
    const int ClipBrx = 19, ClipBry = 21, ClipBlx = 23, ClipBly = 25;

    public static IntPtr CreateDevice()
    {
        IntPtr device;
        Guid iid = IID_IDCompositionDevice;
        int hr = DCompositionCreateDevice(IntPtr.Zero, ref iid, out device);
        if (hr < 0 || device == IntPtr.Zero) Marshal.ThrowExceptionForHR(hr);
        return device;
    }

    public static void Release(IntPtr com)
    {
        if (com == IntPtr.Zero) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtable(com, 2))(com);
    }

    static IntPtr Vtable(IntPtr com, int slot) => ((IntPtr*)*(void**)com)[slot];

    public static void Commit(IntPtr device) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Vtable(device, SlotCommit))(device));

    public static IntPtr CreateTarget(IntPtr device, IntPtr hwnd, bool topmost)
    {
        IntPtr target;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, out IntPtr, int>)Vtable(device, SlotCreateTargetForHwnd))(device, hwnd, topmost ? 1 : 0, out target);
        return hr >= 0 ? target : IntPtr.Zero;
    }

    public static void SetRoot(IntPtr target, IntPtr rootVisual) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Vtable(target, SlotTargetSetRoot))(target, rootVisual));

    public static IntPtr CreateVisual(IntPtr device)
    {
        IntPtr visual;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)Vtable(device, SlotCreateVisual))(device, out visual));
        return visual;
    }

    public static IntPtr CreateRectangleClip(IntPtr device)
    {
        IntPtr clip;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)Vtable(device, SlotCreateRectangleClip))(device, out clip));
        return clip;
    }

    public static void SetOffset(IntPtr visual, float x, float y)
    {
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Vtable(visual, SlotVisualSetOffsetXFloat))(visual, x));
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Vtable(visual, SlotVisualSetOffsetYFloat))(visual, y));
    }

    public static void SetClip(IntPtr visual, IntPtr clip) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Vtable(visual, SlotVisualSetClipObject))(visual, clip));

    public static void RemoveAllVisuals(IntPtr parent) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Vtable(parent, SlotVisualRemoveAllVisuals))(parent));

    public static void AddVisual(IntPtr parent, IntPtr child, bool insertAbove, IntPtr referenceVisual) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr, int>)Vtable(parent, SlotVisualAddVisual))(parent, child, insertAbove ? 1 : 0, referenceVisual));

    public static void RemoveVisual(IntPtr parent, IntPtr child) =>
        _ = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Vtable(parent, SlotVisualRemoveVisual))(parent, child);

    public static void SetClipRect(IntPtr clip, float left, float top, float right, float bottom, float radius)
    {
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Vtable(clip, ClipLeft))(clip, left));
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Vtable(clip, ClipTop))(clip, top));
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Vtable(clip, ClipRight))(clip, right));
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Vtable(clip, ClipBottom))(clip, bottom));
        float maxR = Math.Max(0, Math.Min(radius, Math.Min(Math.Max(0, right - left), Math.Max(0, bottom - top)) / 2f));
        SetRadius(clip, ClipTlx, ClipTly, maxR);
        SetRadius(clip, ClipTrx, ClipTry, maxR);
        SetRadius(clip, ClipBrx, ClipBry, maxR);
        SetRadius(clip, ClipBlx, ClipBly, maxR);
    }

    static void SetRadius(IntPtr clip, int sx, int sy, float r)
    {
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Vtable(clip, sx))(clip, r));
        Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Vtable(clip, sy))(clip, r));
    }

    static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    [DllImport("dcomp.dll", EntryPoint = "DCompositionCreateDevice")]
    static extern int DCompositionCreateDevice(IntPtr dxgiDevice, ref Guid riid, out IntPtr device);

    public const int WM_ERASEBKGND = 0x0014;
    public const int WM_PAINT = 0x000F;
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_LBUTTONDBLCLK = 0x0203;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_RBUTTONUP = 0x0205;
    public const int WM_RBUTTONDBLCLK = 0x0206;
    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MBUTTONUP = 0x0208;
    public const int WM_MBUTTONDBLCLK = 0x0209;
    public const int WM_MOUSEWHEEL = 0x020A;
    public const int WM_XBUTTONDOWN = 0x020B;
    public const int WM_XBUTTONUP = 0x020C;
    public const int WM_XBUTTONDBLCLK = 0x020D;
    public const int WM_MOUSEHWHEEL = 0x020E;
    public const int WM_MOUSELEAVE = 0x02A3;
    public const int WM_SETCURSOR = 0x0020;
    public const int WM_SETFOCUS = 0x0007;
    public const int WM_KILLFOCUS = 0x0008;
    public const int WM_WINDOWPOSCHANGED = 0x0047;
    public const int WM_SIZE = 0x0005;
    public const int WM_MOVE = 0x0003;
    public const int WM_SHOWWINDOW = 0x0018;
    public const int WM_NCDESTROY = 0x0082;
    public const int WM_DPICHANGED = 0x02E0;
    public const int HTCLIENT = 1;

    public const uint WS_CHILD = 0x40000000;
    public const uint WS_CLIPSIBLINGS = 0x04000000;
    public const uint WS_CLIPCHILDREN = 0x02000000;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true)]
    public static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")]
    public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")]
    public static extern IntPtr GetParent(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern IntPtr SetCursor(IntPtr hCursor);
    [DllImport("user32.dll")]
    public static extern IntPtr SetCapture(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    public static extern IntPtr GetCapture();
    [DllImport("user32.dll")]
    public static extern IntPtr BeginPaint(IntPtr hWnd, IntPtr lpPaint);
    [DllImport("user32.dll")]
    public static extern bool EndPaint(IntPtr hWnd, IntPtr lpPaint);

    [DllImport("kernel32.dll", EntryPoint = "SetLastError")]
    static extern void SetLastErrorNative(uint dwErrCode);
    static void SetLastErrorZero() => SetLastErrorNative(0);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    public static IntPtr SetWndProc(IntPtr hWnd, IntPtr proc) =>
        Environment.Is64BitProcess ? SetWindowLongPtr64(hWnd, GWLP_WNDPROC, proc) : new IntPtr(SetWindowLong32(hWnd, GWLP_WNDPROC, proc.ToInt32()));

    public delegate IntPtr WndProcHandler(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr prevWndProc);

    sealed class HookEntry
    {
        public IntPtr PrevWndProc;
        public WndProcHandler Handler = null!;
    }

    static readonly Dictionary<IntPtr, HookEntry> s_hooks = new();
    // 保持委托实例存活，确保子类化期间回调不会被视为临时闭包丢弃。
    static readonly List<WndProcHandler> s_keepAlive = new();

    public static void Hook(IntPtr hWnd, WndProcHandler handler)
    {
        lock (s_hooks)
        {
            if (s_hooks.ContainsKey(hWnd))
                throw new InvalidOperationException($"HWND 0x{hWnd.ToInt64():X} 已被 DComp 输入钩子挂接。");

            IntPtr targetProc;
            unsafe
            {
                targetProc = (IntPtr)(nint)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WndProcEntry;
            }
            SetLastErrorZero();
            IntPtr prev = SetWndProc(hWnd, targetProc);
            if (prev == IntPtr.Zero && Marshal.GetLastWin32Error() != 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SetWindowLongPtr(GWLP_WNDPROC) 失败。");

            s_hooks[hWnd] = new HookEntry { PrevWndProc = prev, Handler = handler };
            s_keepAlive.Add(handler);
        }
    }

    public static void Unhook(IntPtr hWnd)
    {
        lock (s_hooks)
        {
            if (!s_hooks.TryGetValue(hWnd, out var entry)) return;
            if (IsWindow(hWnd)) SetWndProc(hWnd, entry.PrevWndProc);
            s_keepAlive.Remove(entry.Handler);
            s_hooks.Remove(hWnd);
        }
    }

    public static IntPtr CallPrev(IntPtr prev, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam) =>
        ((delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)prev)(hWnd, msg, wParam, lParam);

    [UnmanagedCallersOnly]
    static IntPtr WndProcEntry(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        WndProcHandler? handler;
        IntPtr prev;
        lock (s_hooks)
        {
            if (!s_hooks.TryGetValue(hWnd, out var entry)) return IntPtr.Zero;
            handler = entry.Handler;
            prev = entry.PrevWndProc;
        }
        return handler(hWnd, msg, wParam, lParam, prev);
    }
}
#endif
