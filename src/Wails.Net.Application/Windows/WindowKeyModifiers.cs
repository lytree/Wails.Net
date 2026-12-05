namespace Wails.Net.Application.Windows;

/// <summary>
/// 快捷键修饰键标志。
/// 用于窗口级快捷键匹配，对应 Wails v3 Go 版本 accelerator 中的 Ctrl/Alt/Shift/Win。
/// </summary>
[Flags]
public enum WindowKeyModifiers
{
    /// <summary>无修饰键。</summary>
    None = 0,

    /// <summary>Alt。</summary>
    Alt = 1,

    /// <summary>Ctrl。</summary>
    Control = 2,

    /// <summary>Shift。</summary>
    Shift = 4,

    /// <summary>Win / Super。</summary>
    Win = 8,
}
