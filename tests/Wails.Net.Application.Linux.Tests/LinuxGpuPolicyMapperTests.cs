using TUnit.Core;
using Wails.Net.Application.Options;
using Wails.Net.Application.Platform;

namespace Wails.Net.Application.Linux.Tests;

/// <summary>
/// <see cref="LinuxGpuPolicyMapper"/> 的单元测试（TUnit）。
/// 对应 Wails v3 Go 版本 <c>linux_cgo.go:1168-1181</c> 的硬件加速策略映射。
/// 纯逻辑测试，可在 Windows 主机运行（不触碰 GTK）。
/// </summary>
public sealed class LinuxGpuPolicyMapperTests
{
    /// <summary>
    /// <c>Never</c> 必须映射为 WebKit 的 <c>Never</c>（关闭硬件加速）。
    /// </summary>
    [Test]
    public async Task ToWebKit_Never_MapsToNever()
    {
        var policy = LinuxGpuPolicyMapper.ToWebKit(WebviewGpuPolicy.Never);

        await Assert.That(policy).IsEqualTo(WebKit.HardwareAccelerationPolicy.Never);
    }

    /// <summary>
    /// <c>Always</c> 映射为 WebKit 的 <c>Always</c>（默认值，行为与修复前一致）。
    /// </summary>
    [Test]
    public async Task ToWebKit_Always_MapsToAlways()
    {
        var policy = LinuxGpuPolicyMapper.ToWebKit(WebviewGpuPolicy.Always);

        await Assert.That(policy).IsEqualTo(WebKit.HardwareAccelerationPolicy.Always);
    }

    /// <summary>
    /// <c>OnDemand</c> 在 WebKitGTK 6.0（GTK4）中不存在，必须回落为 <c>Always</c>。
    /// </summary>
    [Test]
    public async Task ToWebKit_OnDemand_FallsBackToAlways()
    {
        var policy = LinuxGpuPolicyMapper.ToWebKit(WebviewGpuPolicy.OnDemand);

        await Assert.That(policy).IsEqualTo(WebKit.HardwareAccelerationPolicy.Always);
    }

    /// <summary>
    /// 枚举整数值必须与上游 iota 一致（<c>Always=0</c>），否则配置往返会错位。
    /// </summary>
    [Test]
    public async Task EnumValues_MatchUpstreamIota()
    {
        // 通过数组取值避免 TUnit 的「常量断言」分析器告警（常量在编译期即可判定）。
        var values = new[] { WebviewGpuPolicy.Always, WebviewGpuPolicy.OnDemand, WebviewGpuPolicy.Never };
        var numbers = values.Select(value => (int)value).ToArray();

        await Assert.That(numbers[0]).IsEqualTo(0);
        await Assert.That(numbers[1]).IsEqualTo(1);
        await Assert.That(numbers[2]).IsEqualTo(2);
    }
}
