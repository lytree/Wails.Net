using System.Text.RegularExpressions;

namespace Wails.Net.Application.Platform;

/// <summary>
/// ANSI 转义序列剥离工具。
/// <para>
/// 对应 Wails v3 Go 版本 <c>v3/pkg/application/systemtray.go:12-26</c> 中的 <c>stripANSI</c>：
/// 上游在 macOS 上按 ANSI 颜色分段渲染托盘标题（<c>SystemTrayLabelPart</c> + 可替换的
/// <c>SystemTrayLabelParser</c>）。.NET 侧没有等价的「包级变量替换函数」惯用法，
/// 因此这里只做<b>剥离</b>（方案 A）：托盘标题不含控制字符，颜色信息丢弃。
/// </para>
/// <para>
/// 覆盖范围：CSI（<c>ESC [ ... m</c> 颜色/光标移动/清屏等）、OSC（<c>ESC ] ... BEL/ST</c> 如终端标题）、
/// 以及两字节的 <c>ESC</c> 简单序列；不完整的序列原样保留（不抛异常）。
/// </para>
/// </summary>
internal static partial class AnsiStripper
{
    /// <summary>
    /// 移除字符串中的 ANSI 转义序列。
    /// </summary>
    /// <param name="value">原始文本，可为 null（返回空字符串）。</param>
    /// <returns>不含控制序列的文本；不含任何序列时原样返回。</returns>
    internal static string Strip(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        // 快速路径：绝大多数标签是纯文本，避免正则开销。
        if (value.IndexOf('\u001b') < 0)
        {
            return value;
        }

        return _escapeSequence().Replace(value, string.Empty);
    }

    /// <summary>
    /// 按 <see cref="Strip"/> 处理并返回结果是否发生变化。
    /// </summary>
    /// <param name="value">原始文本。</param>
    /// <param name="stripped">剥离后的文本。</param>
    /// <returns>发生剥离（含控制字符）返回 true。</returns>
    internal static bool TryStrip(string? value, out string stripped)
    {
        stripped = Strip(value);
        return !string.Equals(stripped, value ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// 匹配常见 ANSI 转义序列（CSI / OSC / 两字节 ESC 序列）。
    /// </summary>
    /// <returns>转义序列正则。</returns>
    [GeneratedRegex(
        @"\u001B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\u0007\u001B]*(?:\u0007|\u001B\\)|[@-Z\\-_])",
        RegexOptions.CultureInvariant)]
    private static partial Regex _escapeSequence();
}
