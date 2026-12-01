using TUnit.Core;
using Wails.Net.Application.Platform;

namespace Wails.Net.Application.Tests;

/// <summary>
/// <see cref="AnsiStripper"/> 的单元测试（TUnit）。
/// 对应 Wails v3 Go 版本 <c>v3/pkg/application/systemtray.go:12-26</c> 的 <c>stripANSI</c>。
/// </summary>
public sealed class AnsiStripperTests
{
    /// <summary>
    /// 纯文本原样返回。
    /// </summary>
    [Test]
    public async Task Strip_PlainText_ReturnsUnchanged()
    {
        await Assert.That(AnsiStripper.Strip("Wails.Net")).IsEqualTo("Wails.Net");
    }

    /// <summary>
    /// null 与空字符串返回空字符串（不抛异常）。
    /// </summary>
    [Test]
    public async Task Strip_NullOrEmpty_ReturnsEmpty()
    {
        await Assert.That(AnsiStripper.Strip(null)).IsEqualTo(string.Empty);
        await Assert.That(AnsiStripper.Strip(string.Empty)).IsEqualTo(string.Empty);
    }

    /// <summary>
    /// 标准 SGR 颜色序列被移除。
    /// </summary>
    [Test]
    public async Task Strip_ColorSequence_RemovesEscapes()
    {
        await Assert.That(AnsiStripper.Strip("\u001b[31mred\u001b[0m")).IsEqualTo("red");
    }

    /// <summary>
    /// 多段嵌套与光标移动/清屏序列一并移除。
    /// </summary>
    [Test]
    public async Task Strip_NestedAndCursorSequences_RemovesAll()
    {
        const string input = "\u001b[1;32mOK\u001b[0m \u001b[2K\u001b[1Gdone";

        await Assert.That(AnsiStripper.Strip(input)).IsEqualTo("OK done");
    }

    /// <summary>
    /// 不完整的转义序列不抛异常（原样保留，便于排查异常输入）。
    /// </summary>
    [Test]
    public async Task Strip_IncompleteSequence_DoesNotThrow()
    {
        var result = AnsiStripper.Strip("ab\u001b[31");

        await Assert.That(result.Contains("ab", StringComparison.Ordinal)).IsTrue();
    }

    /// <summary>
    /// <see cref="AnsiStripper.TryStrip"/> 能区分「是否真的剥离过」。
    /// </summary>
    [Test]
    public async Task TryStrip_ReportsWhetherChanged()
    {
        var plainChanged = AnsiStripper.TryStrip("plain", out var plain);
        var coloredChanged = AnsiStripper.TryStrip("\u001b[31mred\u001b[0m", out var colored);

        await Assert.That(plainChanged).IsFalse();
        await Assert.That(plain).IsEqualTo("plain");
        await Assert.That(coloredChanged).IsTrue();
        await Assert.That(colored).IsEqualTo("red");
    }
}
