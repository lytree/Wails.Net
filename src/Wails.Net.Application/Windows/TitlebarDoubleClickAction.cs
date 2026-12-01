namespace Wails.Net.Application.Windows;

/// <summary>
/// 无边框窗口自定义标题栏的双击行为。
/// 对应 Wails v3 Go 版本 <c>v3/pkg/application/titlebar_doubleclick_action.go</c> 中的
/// <c>titlebarDoubleClickAction</c> 枚举。
/// </summary>
internal enum TitlebarDoubleClickAction
{
    /// <summary>不执行任何操作（用户把系统偏好设为"无操作"）。</summary>
    None,

    /// <summary>切换最大化（<c>Maximize</c> 偏好，或偏好缺失时的默认行为）。</summary>
    ToggleMaximise,

    /// <summary>最小化（<c>Minimize</c> 偏好）。</summary>
    Minimise
}

/// <summary>
/// macOS <c>AppleActionOnDoubleClick</c> 偏好的解析器。
/// 对应 Wails v3 Go 版本 <c>titlebar_doubleclick_action.go</c> 的
/// <c>parseMacTitlebarDoubleClickAction</c>。
/// </summary>
/// <remarks>
/// 上游只读取 macOS 偏好；Windows / Linux 恒为 <see cref="TitlebarDoubleClickAction.ToggleMaximise"/>，
/// 由调用方直接返回该值，无需经过本解析器。
/// </remarks>
internal static class TitlebarDoubleClickActionParser
{
    /// <summary>
    /// 解析 macOS 系统偏好值。
    /// </summary>
    /// <param name="preference">
    /// <c>NSUserDefaults</c> 中 <c>AppleActionOnDoubleClick</c> 的取值；
    /// 偏好缺失时为 null 或空字符串。
    /// </param>
    /// <returns>
    /// 空值或 <c>"Maximize"</c> → <see cref="TitlebarDoubleClickAction.ToggleMaximise"/>；
    /// <c>"Minimize"</c> → <see cref="TitlebarDoubleClickAction.Minimise"/>；
    /// 其它取值（含 <c>"None"</c> 与未知值）→ <see cref="TitlebarDoubleClickAction.None"/>。
    /// </returns>
    internal static TitlebarDoubleClickAction Parse(string? preference) => preference switch
    {
        null or "" => TitlebarDoubleClickAction.ToggleMaximise,
        "Maximize" => TitlebarDoubleClickAction.ToggleMaximise,
        "Minimize" => TitlebarDoubleClickAction.Minimise,
        _ => TitlebarDoubleClickAction.None
    };
}

/// <summary>
/// 无边框窗口标题栏双击的实际执行逻辑。
/// 对应 Wails v3 Go 版本 <c>webview_window_titlebar_doubleclick.go</c> 的 <c>handleTitlebarDoubleClick</c>：
/// 全屏时直接返回，否则按解析出的行为切换最大化或最小化。
/// </summary>
internal static class TitlebarDoubleClickHandler
{
    /// <summary>
    /// 按行为执行窗口状态切换。
    /// </summary>
    /// <param name="window">目标窗口（各平台的 <see cref="IWebviewWindowImpl"/> 实现）。</param>
    /// <param name="action">解析出的双击行为。</param>
    internal static void Apply(IWebviewWindowImpl window, TitlebarDoubleClickAction action)
    {
        ArgumentNullException.ThrowIfNull(window);

        // 全屏下不切换最大化（与上游一致，避免退出全屏与最大化状态互相干扰）。
        if (window.IsFullscreen())
        {
            return;
        }

        switch (action)
        {
            case TitlebarDoubleClickAction.ToggleMaximise:
                if (window.IsMaximised())
                {
                    window.UnMaximise();
                }
                else
                {
                    window.Maximise();
                }

                break;

            case TitlebarDoubleClickAction.Minimise:
                window.Minimise();
                break;

            case TitlebarDoubleClickAction.None:
            default:
                break;
        }
    }
}
