using Wails.Net.Application.Options;

namespace Wails.Net.Application.Platform;

/// <summary>
/// <see cref="WebviewGpuPolicy"/> 到 WebKitGTK 硬件加速策略的映射。
/// 对应 Wails v3 Go 版本 <c>pkg/application/linux_cgo.go:1168-1181</c>（GTK4）与
/// <c>linux_cgo_gtk3.go:1595-1607</c>（GTK3）中的策略映射。
/// </summary>
/// <remarks>
/// 本项目使用 WebKitGTK 6.0（GTK4），其 <c>WEBKIT_HARDWARE_ACCELERATION_POLICY</c> 只有
/// <c>ALWAYS</c> / <c>NEVER</c> 两个取值，<c>ON_DEMAND</c> 已被上游移除；
/// 因此 <see cref="WebviewGpuPolicy.OnDemand"/> 回落为
/// <see cref="WebviewGpuPolicy.Always"/>（与上游 <c>default</c> 分支一致）。
/// </remarks>
internal static class LinuxGpuPolicyMapper
{
    internal static void ConfigureWaylandRenderer()
    {
        // Flatpak 下 /sys/module 可能不可见，PCI 驱动目录仍可用。
        if (Environment.GetEnvironmentVariable("WEBKIT_DISABLE_DMABUF_RENDERER") is not null ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
            Environment.GetEnvironmentVariable("GDK_BACKEND") == "x11" ||
            !(Directory.Exists("/sys/module/nvidia") || Directory.Exists("/sys/bus/pci/drivers/nvidia")))
            return;

        try
        {
            // 混合显卡机器仅在 NVIDIA 驱动已连接显示器时应用兼容设置。
            foreach (var output in Directory.EnumerateDirectories("/sys/class/drm", "card*-*"))
            {
                var card = Path.GetFileName(output).Split('-')[0];
                var driver = new DirectoryInfo($"/sys/class/drm/{card}/device/driver").LinkTarget;
                if (Path.GetFileName(driver) == "nvidia" && File.ReadAllText(Path.Combine(output, "status")).Trim() == "connected")
                {
                    Environment.SetEnvironmentVariable("WEBKIT_DISABLE_DMABUF_RENDERER", "1");
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceInformation("无法读取 DRM 设备状态：{0}", ex.Message);
        }
    }

    /// <summary>
    /// 将跨平台策略枚举映射为 WebKit 策略。
    /// </summary>
    /// <param name="policy">应用级 <see cref="LinuxOptions.WebviewGpuPolicy"/> 取值。</param>
    /// <returns>可直接传给 <c>webkit_settings_set_hardware_acceleration_policy</c> 的策略。</returns>
    internal static WebKit.HardwareAccelerationPolicy ToWebKit(WebviewGpuPolicy policy) => policy switch
    {
        WebviewGpuPolicy.Never => WebKit.HardwareAccelerationPolicy.Never,

        // Always 与 GTK4 不支持的 OnDemand 统一走 Always（Go 的 default 分支同样回落 ALWAYS）。
        _ => WebKit.HardwareAccelerationPolicy.Always
    };
}
