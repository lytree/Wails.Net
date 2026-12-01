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
