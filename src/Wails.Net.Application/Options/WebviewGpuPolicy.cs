namespace Wails.Net.Application.Options;

/// <summary>
/// WebView 的硬件加速（GPU）策略。
/// 对应 Wails v3 Go 版本 <c>webview_window_options.go:889-899</c> 中的 <c>WebviewGpuPolicy</c> 枚举。
/// <para>
/// <b>顺序必须与上游 Go 的 iota 一致</b>（<c>Always = 0</c>）：配置序列化、JSON 往返与用户已有配置
/// 都以整数值存储，顺序错位会让 <c>Never</c> 变成 <c>Always</c>。
/// </para>
/// </summary>
public enum WebviewGpuPolicy
{
    /// <summary>
    /// 始终启用硬件加速（Go 的零值，也是默认值）。
    /// </summary>
    Always = 0,

    /// <summary>
    /// 按需启用硬件加速。
    /// <para>
    /// 仅上游 GTK3 路径支持；本项目使用 WebKitGTK 6.0（GTK4），该策略已被上游移除，
    /// 因此会被降级为 <see cref="Always"/> 并记一条调试日志（对应上游 <c>default</c> 分支的回落行为）。
    /// </para>
    /// </summary>
    OnDemand = 1,

    /// <summary>
    /// 禁用硬件加速（虚拟机、远程桌面等无 GPU 环境使用）。
    /// </summary>
    Never = 2
}
