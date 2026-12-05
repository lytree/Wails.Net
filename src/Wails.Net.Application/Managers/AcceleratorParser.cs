using Wails.Net.Application.Windows;

namespace Wails.Net.Application.Managers;

/// <summary>
/// accelerator 字符串解析器（窗口级与应用级快捷键共用）。
/// 支持 "Ctrl+C"、"Alt+F4"、"Shift+Tab"、"Ctrl+Shift+P" 等格式（用 + 分隔）。
/// </summary>
internal static class AcceleratorParser
{
    /// <summary>
    /// VK_F1 虚拟键码基值（0x70），F1-F24 为 0x70-0x87。
    /// </summary>
    private const uint VkF1 = 0x70;

    /// <summary>
    /// 解析 accelerator 字符串为修饰键标志和虚拟键码。
    /// </summary>
    /// <param name="accelerator">快捷键描述字符串。</param>
    /// <returns>修饰键标志和虚拟键码的元组。</returns>
    /// <exception cref="ArgumentException">无法解析的修饰键或主键。</exception>
    public static (WindowKeyModifiers Modifiers, uint VirtualKey) Parse(string accelerator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accelerator);

        var parts = accelerator.Split('+');
        var modifiers = WindowKeyModifiers.None;

        // 除最后一部分外均为修饰键
        for (var i = 0; i < parts.Length - 1; i++)
        {
            modifiers |= ParseModifier(parts[i].Trim());
        }

        return (modifiers, ParseVirtualKey(parts[^1].Trim()));
    }

    /// <summary>
    /// 解析修饰键字符串为对应的修饰键标志。
    /// </summary>
    /// <param name="modifier">修饰键字符串（如 "Ctrl"、"Alt"、"Shift"、"Win"）。</param>
    /// <returns>修饰键标志。</returns>
    /// <exception cref="ArgumentException">未知的修饰键。</exception>
    private static WindowKeyModifiers ParseModifier(string modifier)
    {
        return modifier.ToUpperInvariant() switch
        {
            "CTRL" or "CONTROL" => WindowKeyModifiers.Control,
            "ALT" or "OPTION" or "OPT" => WindowKeyModifiers.Alt,
            "SHIFT" => WindowKeyModifiers.Shift,
            "WIN" or "SUPER" or "META" => WindowKeyModifiers.Win,
            _ => throw new ArgumentException($"未知的修饰键: {modifier}", nameof(modifier))
        };
    }

    /// <summary>
    /// 解析主键字符串为对应的虚拟键码。
    /// 支持 A-Z（0x41-0x5A）、0-9（0x30-0x39）、F1-F24（0x70-0x87）及常用特殊键。
    /// </summary>
    /// <param name="key">主键字符串。</param>
    /// <returns>虚拟键码。</returns>
    /// <exception cref="ArgumentException">无法解析的主键。</exception>
    private static uint ParseVirtualKey(string key)
    {
        // 单字符键：A-Z 或 0-9
        if (key.Length == 1)
        {
            var c = char.ToUpperInvariant(key[0]);
            if (c >= 'A' && c <= 'Z')
            {
                return (uint)c; // 0x41-0x5A
            }

            if (c >= '0' && c <= '9')
            {
                return (uint)c; // 0x30-0x39
            }

            throw new ArgumentException($"无法解析的按键: {key}", nameof(key));
        }

        // 功能键 F1-F24
        if (key.StartsWith("F", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(key[1..], out var n)
            && n >= 1
            && n <= 24)
        {
            return VkF1 + (uint)(n - 1);
        }

        // 常用特殊键
        return key.ToUpperInvariant() switch
        {
            "SPACE" or "SPACEBAR" => 0x20,
            "ENTER" or "RETURN" => 0x0D,
            "TAB" => 0x09,
            "ESC" or "ESCAPE" => 0x1B,
            "BACKSPACE" => 0x08,
            "DELETE" or "DEL" => 0x2E,
            "INSERT" or "INS" => 0x2D,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" or "PGUP" => 0x21,
            "PAGEDOWN" or "PGDN" => 0x22,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            _ => throw new ArgumentException($"无法解析的按键: {key}", nameof(key))
        };
    }
}
