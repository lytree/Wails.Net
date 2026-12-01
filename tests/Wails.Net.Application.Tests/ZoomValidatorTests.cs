using TUnit.Core;
using Wails.Net.Application.Windows;

namespace Wails.Net.Application.Tests;

/// <summary>
/// <see cref="ZoomValidator"/> 的单元测试（TUnit）。
/// 对应 Wails v3 Go 版本 <c>v3/pkg/application/zoom.go</c> 的 <c>zoomFactor</c>。
/// </summary>
public sealed class ZoomValidatorTests
{
    /// <summary>
    /// 零与负值应被丢弃（上游返回 ok=false）。
    /// </summary>
    /// <param name="zoom">非法缩放比例。</param>
    [Test]
    [Arguments(0.0)]
    [Arguments(-1.0)]
    [Arguments(-0.5)]
    public async Task TryNormalize_NonPositive_Rejected(double zoom)
    {
        var ok = ZoomValidator.TryNormalize(zoom, frameless: false, out var factor);

        await Assert.That(ok).IsFalse();
        await Assert.That(factor).IsEqualTo(0.0);
    }

    /// <summary>
    /// 非有限值（NaN / ±Inf）应被丢弃。
    /// </summary>
    /// <param name="zoom">非法缩放比例。</param>
    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(double.NegativeInfinity)]
    public async Task TryNormalize_NonFinite_Rejected(double zoom)
    {
        await Assert.That(ZoomValidator.TryNormalize(zoom, frameless: false, out _)).IsFalse();
        await Assert.That(ZoomValidator.TryNormalize(zoom, frameless: true, out _)).IsFalse();
    }

    /// <summary>
    /// 无边框窗口的缩放值低于 1.0 时钳制为 1.0（wailsapp/wails#4590）。
    /// </summary>
    [Test]
    public async Task TryNormalize_FramelessAndBelowOne_ClampedToOne()
    {
        var ok = ZoomValidator.TryNormalize(0.5, frameless: true, out var factor);

        await Assert.That(ok).IsTrue();
        await Assert.That(factor).IsEqualTo(ZoomValidator.FramelessMinimumZoom);
    }

    /// <summary>
    /// 无边框窗口的放大请求原样下发。
    /// </summary>
    [Test]
    public async Task TryNormalize_FramelessAndAboveOne_Unchanged()
    {
        var ok = ZoomValidator.TryNormalize(2.0, frameless: true, out var factor);

        await Assert.That(ok).IsTrue();
        await Assert.That(factor).IsEqualTo(2.0);
    }

    /// <summary>
    /// 有框窗口的缩小请求必须原样下发（修复前 macOS 会静默忽略）。
    /// </summary>
    [Test]
    public async Task TryNormalize_FramedAndBelowOne_Unchanged()
    {
        var ok = ZoomValidator.TryNormalize(0.5, frameless: false, out var factor);

        await Assert.That(ok).IsTrue();
        await Assert.That(factor).IsEqualTo(0.5);
    }

    /// <summary>
    /// 边界值 1.0 在无边框窗口下原样下发。
    /// </summary>
    [Test]
    public async Task TryNormalize_FramelessBoundary_Unchanged()
    {
        var ok = ZoomValidator.TryNormalize(ZoomValidator.FramelessMinimumZoom, frameless: true, out var factor);

        await Assert.That(ok).IsTrue();
        await Assert.That(factor).IsEqualTo(1.0);
    }
}
