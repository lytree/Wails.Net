namespace Wails.Net.Application.Windows;

/// <summary>
/// 窗口事件载荷。
/// 对应 Wails v3 Go 版本 <c>WindowEvent</c>：携带窗口上下文与取消能力，
/// 供 <see cref="WebviewWindow.OnWindowEvent"/> 与 <see cref="WebviewWindow.RegisterHook"/> 使用。
/// </summary>
public sealed class WindowEvent
{
    /// <summary>
    /// 取消标记（0 = 未取消，1 = 已取消）。
    /// </summary>
    private int _cancelled;

    /// <summary>
    /// 构造窗口事件实例。
    /// </summary>
    /// <param name="window">事件所属窗口。</param>
    /// <param name="type">窗口事件类型数值。</param>
    /// <param name="data">附加数据，可为 null。</param>
    public WindowEvent(WebviewWindow window, uint type, object? data = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        Window = window;
        Type = type;
        Data = data;
    }

    /// <summary>
    /// 事件所属窗口。
    /// </summary>
    public WebviewWindow Window { get; }

    /// <summary>
    /// 窗口事件类型数值（<see cref="WindowEventType"/>）。
    /// </summary>
    public uint Type { get; }

    /// <summary>
    /// 附加数据，可为 null。
    /// </summary>
    public object? Data { get; }

    /// <summary>
    /// 是否已被取消。
    /// </summary>
    public bool IsCancelled => Volatile.Read(ref _cancelled) != 0;

    /// <summary>
    /// 取消事件：取消后后续钩子/监听器与前端事件分发均不再执行。
    /// 对应 Wails v3 Go 版本 <c>WindowEvent.Cancel</c>。
    /// </summary>
    public void Cancel() => Interlocked.Exchange(ref _cancelled, 1);
}
