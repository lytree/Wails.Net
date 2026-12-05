namespace Wails.Net.Application.Windows;

/// <summary>
/// 标题栏按钮状态。
/// 对应 Wails v3 Go 版本 application 包中的 <c>ButtonState</c>（ButtonEnabled/ButtonDisabled/ButtonHidden）。
/// </summary>
public enum WindowButtonState
{
    /// <summary>按钮可用（默认）。</summary>
    Enabled,

    /// <summary>按钮显示但不可用（禁用态）。</summary>
    Disabled,

    /// <summary>按钮隐藏。</summary>
    Hidden,
}
