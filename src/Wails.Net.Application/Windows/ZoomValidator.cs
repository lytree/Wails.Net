namespace Wails.Net.Application.Windows;

/// <summary>
/// 缩放比例（zoom factor）的值域校验与无边框窗口钳制。
/// <para>
/// 对应 Wails v3 Go 版本 <c>v3/pkg/application/zoom.go</c> 中的 <c>zoomFactor</c>。
/// 各平台实现（Windows / Linux / macOS / Android）在调用底层缩放 API 前必须经过本方法：
/// 非法值（<c>&lt;= 0</c>、<c>NaN</c>、<c>±Inf</c>）会被丢弃，因为 WebView2 对其返回错误、
/// WKWebView 会抛 <c>NSInvalidArgumentException</c>；无边框窗口的拖拽与缩放热区未随缩放调整
/// （wailsapp/wails#4590），因此其缩放值被钳制到不低于 <c>1.0</c>。
/// </para>
/// </summary>
internal static class ZoomValidator
{
    /// <summary>
    /// 无边框窗口允许的最小缩放比例。对应上游 <c>zoomFactor</c> 中的常量 <c>1</c>。
    /// </summary>
    internal const double FramelessMinimumZoom = 1.0;

    /// <summary>
    /// 校验并规范化缩放比例。
    /// </summary>
    /// <param name="zoom">调用方请求的缩放比例。</param>
    /// <param name="frameless">窗口是否为无边框窗口（<c>true</c> 时缩放值不低于 1.0）。</param>
    /// <param name="factor">可直接下发到底层平台 API 的缩放比例；方法返回 <c>false</c> 时为 0。</param>
    /// <returns>值合法返回 <c>true</c>；非法值（应丢弃，不调用平台 API）返回 <c>false</c>。</returns>
    internal static bool TryNormalize(double zoom, bool frameless, out double factor)
    {
        // 与上游保持一致：非有限值与非正值一律丢弃，不使用 Math.Abs 比较（避免 -0.0 等精度陷阱）。
        if (zoom <= 0 || double.IsNaN(zoom) || double.IsInfinity(zoom))
        {
            factor = 0;
            return false;
        }

        factor = frameless && zoom < FramelessMinimumZoom ? FramelessMinimumZoom : zoom;
        return true;
    }
}
