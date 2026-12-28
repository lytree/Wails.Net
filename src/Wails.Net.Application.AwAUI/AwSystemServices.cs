#if WINDOWS
using System.Runtime.InteropServices;
using Microsoft.Win32;
#endif
using global::AwAUI.Platform;
using Wails.Net.Application.Screens;
using WScreen = Wails.Net.Application.Screens.Screen;

namespace Wails.Net.Application.AwAUI;

/// <summary>平台显示器与外观查询。Windows 下使用物理像素枚举避免混合 DPI 坐标系混用；Linux/macOS 使用 AwAUI 平台服务。</summary>
internal static class AwSystemServices
{
#if WINDOWS
    private const string Personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MonitorInfo
    {
        public uint cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref NativeRect lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetColorizationColor(out uint pcrColorization, out int pfOpaqueBlend);

    internal static bool IsDarkMode(PlatformServices? services = null) =>
        Registry.GetValue(Personalize, "AppsUseLightTheme", null) is int value && value == 0;

    internal static string AccentColor(PlatformServices? services = null) =>
        DwmGetColorizationColor(out var value, out _) == 0
            ? $"#{(value >> 16) & 0xff:X2}{(value >> 8) & 0xff:X2}{value & 0xff:X2}"
            : "#0078D4";

    internal static uint GetWindowDpi(nint hwnd) => GetDpiForWindow(hwnd);

    internal static WScreen[] GetScreens(PlatformServices? services = null)
    {
        IntPtr previous = SetThreadDpiAwarenessContext((IntPtr)(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        if (previous == IntPtr.Zero) return GetLogicalScreens(services);
        try
        {
            var screens = new List<WScreen>();
            bool failed = false;
            var callback = new MonitorEnumProc((IntPtr monitor, IntPtr hdc, ref NativeRect lprc, IntPtr data) =>
            {
                var info = new MonitorInfo { cbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfo(monitor, ref info) ||
                    GetDpiForMonitor(monitor, 0, out var dx, out _) != 0 ||
                    dx == 0)
                {
                    failed = true;
                    return false;
                }
                ref var b = ref info.rcMonitor;
                ref var w = ref info.rcWork;
                string name = $"DISPLAY{screens.Count + 1}";
                screens.Add(new WScreen(name, b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top,
                    w.Left, w.Top, w.Right - w.Left, w.Bottom - w.Top, dx / 96f,
                    (info.dwFlags & 1) != 0)
                {
                    PhysicalX = b.Left, PhysicalY = b.Top, PhysicalWidth = b.Right - b.Left, PhysicalHeight = b.Bottom - b.Top,
                    PhysicalWorkAreaX = w.Left, PhysicalWorkAreaY = w.Top,
                    PhysicalWorkAreaWidth = w.Right - w.Left, PhysicalWorkAreaHeight = w.Bottom - w.Top
                });
                return true;
            });
            bool enumerated = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            if (!enumerated || failed || screens.Count == 0 || screens.Count(x => x.IsPrimary) != 1) return GetLogicalScreens(services);
            var result = screens.ToArray();
            new global::Wails.Net.Application.Managers.ScreenManager(null).LayoutScreens(result);
            foreach (var screen in result)
                if (screen.Width != screen.Scale(screen.PhysicalWidth, toDip: true) ||
                    screen.Height != screen.Scale(screen.PhysicalHeight, toDip: true)) screen.ApplyDPIScaling();
            return result;
        }
        finally
        {
            SetThreadDpiAwarenessContext(previous);
        }
    }
#else
    internal static bool IsDarkMode(PlatformServices? services = null) =>
        services?.Get<IAppearancePreference>()?.PrefersDark ?? false;

    internal static string AccentColor(PlatformServices? services = null)
    {
        var color = services?.Settings?.AccentColor;
        return color is { } c
            ? $"#{(int)Math.Clamp(c.R * 255f, 0f, 255f):X2}{(int)Math.Clamp(c.G * 255f, 0f, 255f):X2}{(int)Math.Clamp(c.B * 255f, 0f, 255f):X2}"
            : "#0078D4";
    }

    internal static WScreen[] GetScreens(PlatformServices? services = null) => GetLogicalScreens(services);
#endif

    static WScreen[] GetLogicalScreens(PlatformServices? services)
    {
        var provider = services?.Screens;
        if (provider is null || !provider.IsSupported) return [];
        return provider.All.Select(s =>
        {
            int x = (int)Math.Round(s.Bounds.X), y = (int)Math.Round(s.Bounds.Y);
            int w = (int)Math.Round(s.Bounds.Width), h = (int)Math.Round(s.Bounds.Height);
            int wx = (int)Math.Round(s.WorkingArea.X), wy = (int)Math.Round(s.WorkingArea.Y);
            int ww = (int)Math.Round(s.WorkingArea.Width), wh = (int)Math.Round(s.WorkingArea.Height);
            int px = (int)Math.Round(s.Bounds.X * s.Scaling), py = (int)Math.Round(s.Bounds.Y * s.Scaling);
            int pw = (int)Math.Round(s.Bounds.Width * s.Scaling), ph = (int)Math.Round(s.Bounds.Height * s.Scaling);
            int pwx = (int)Math.Round(s.WorkingArea.X * s.Scaling), pwy = (int)Math.Round(s.WorkingArea.Y * s.Scaling);
            int pww = (int)Math.Round(s.WorkingArea.Width * s.Scaling), pwh = (int)Math.Round(s.WorkingArea.Height * s.Scaling);
            return new WScreen(s.Name, x, y, w, h, wx, wy, ww, wh, (float)s.Scaling, s.IsPrimary)
            {
                PhysicalX = px, PhysicalY = py, PhysicalWidth = pw, PhysicalHeight = ph,
                PhysicalWorkAreaX = pwx, PhysicalWorkAreaY = pwy, PhysicalWorkAreaWidth = pww, PhysicalWorkAreaHeight = pwh
            };
        }).ToArray();
    }
}
