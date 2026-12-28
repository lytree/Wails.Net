using global::AwAUI.Desktop;
using global::AwAUI.Graphics;
using global::AwAUI.Platform;
using global::AwAUI.Render;

namespace Wails.Net.Application.AwAUI;

/// <summary>
/// 显式按当前 OS 注册 AwAUI 桌面平台与渲染后端。
/// 对应 AwAUI 各平台元包的后端注册逻辑，但不依赖编译期注入的 ModuleInitializer，
/// 以便同一个跨平台类库程序集在 Windows / Linux / macOS 上各自正确初始化。
/// </summary>
internal static class AwDesktopBackends
{
    public static void RegisterCurrentPlatform()
    {
        if (OperatingSystem.IsWindows()) RegisterWindows();
        else if (OperatingSystem.IsMacOS()) RegisterMacOS();
        else if (OperatingSystem.IsLinux()) RegisterLinux();
        else throw new PlatformNotSupportedException($"AwAUI 自绘宿主不支持当前操作系统：{Environment.OSVersion.Platform}。");
    }

    static void RegisterWindows()
    {
        DesktopPlatform.Register(
            "Windows",
            "AwAUI.Win32",
            static () => new global::AwAUI.Win32.Win32Platform(),
            static preferGpu => DesktopPlatform.IsGpuRendererEnabled && preferGpu
                ? global::AwAUI.Rhi.D3D11.D3D11Renderer.CreateDeferred(preferGpu: true)
                : new SoftwareRenderBackend());
    }

    static void RegisterMacOS()
    {
        DesktopPlatform.Register(
            "macOS",
            "AwAUI.MacOS",
            static () => new global::AwAUI.MacOS.MacPlatform(),
            static preferGpu => DesktopPlatform.IsGpuRendererEnabled && preferGpu
                ? global::AwAUI.Rhi.Metal.MetalRenderer.Create(preferGpu: true)
                : new SoftwareRenderBackend());
    }

    static void RegisterLinux()
    {
        string? explicitBackend = Environment.GetEnvironmentVariable("AWAUI_LINUX_BACKEND");
        bool framebuffer = IsFramebuffer(explicitBackend);
        bool preferWayland = !framebuffer &&
            !string.Equals(explicitBackend, "x11", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(explicitBackend, "wayland", StringComparison.OrdinalIgnoreCase) ||
             global::AwAUI.Wayland.WaylandPlatform.IsAvailable());

        DesktopPlatform.Register(
            "Linux",
            framebuffer ? "AwAUI.Framebuffer" : preferWayland ? "AwAUI.Wayland" : "AwAUI.X11",
            static () => CreateLinuxPlatform(),
            preferGpu => CreateLinuxRenderer(DesktopPlatform.IsGpuRendererEnabled && preferGpu));
    }

    static bool IsFramebuffer(string? value) =>
        string.Equals(value, "framebuffer", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "fbdev", StringComparison.OrdinalIgnoreCase);

    static PlatformBackend CreateLinuxPlatform()
    {
        string? explicitBackend = Environment.GetEnvironmentVariable("AWAUI_LINUX_BACKEND");
        if (IsFramebuffer(explicitBackend)) return new global::AwAUI.Framebuffer.FramebufferPlatform();
        if (string.Equals(explicitBackend, "x11", StringComparison.OrdinalIgnoreCase)) return new global::AwAUI.X11.X11Platform();
        if (string.Equals(explicitBackend, "wayland", StringComparison.OrdinalIgnoreCase)) return new global::AwAUI.Wayland.WaylandPlatform();

        if (global::AwAUI.Wayland.WaylandPlatform.IsAvailable())
        {
            try
            {
                var wayland = new global::AwAUI.Wayland.WaylandPlatform();
                if (!wayland.SupportsServerSideDecorations &&
                    !DesktopPlatform.PreferWaylandWithoutServerDecorations &&
                    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
                {
                    try
                    {
                        var x11 = new global::AwAUI.X11.X11Platform();
                        wayland.Dispose();
                        return x11;
                    }
                    catch (PlatformNotSupportedException)
                    {
                        return wayland;
                    }
                }
                return wayland;
            }
            catch (PlatformNotSupportedException)
            {
                // 无可用 Wayland 会话时回退 X11 / XWayland。
            }
        }
        return new global::AwAUI.X11.X11Platform();
    }

    static RenderBackend CreateLinuxRenderer(bool useGpu)
    {
        if (IsFramebuffer(Environment.GetEnvironmentVariable("AWAUI_LINUX_BACKEND"))) useGpu = false;
        if (!useGpu) return new SoftwareRenderBackend();
        return string.Equals(Environment.GetEnvironmentVariable("AWAUI_RENDERER"), "vulkan", StringComparison.OrdinalIgnoreCase)
            ? global::AwAUI.Rhi.Vulkan.VulkanRenderer.CreateDeferred()
            : global::AwAUI.Rhi.Gles.GlesRenderer.CreateDeferred();
    }
}
