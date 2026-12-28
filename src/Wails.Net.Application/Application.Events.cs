using Wails.Net.Application.Events;
using Wails.Net.Application.Transport;
using Wails.Net.Events;

namespace Wails.Net.Application;

/// <summary>平台和窗口事件分发，对应 Wails v3 application.go 的事件入口。</summary>
public partial class Application
{
    /// <summary>
    /// 处理平台级事件，将事件 ID 转换为事件名并通过事件处理器分发。
    /// 对应 Wails v3 Go 版本 application.go 中的 handlePlatformEvent 方法。
    /// <para>
    /// 同时走两条分发路径：
    /// <list type="bullet">
    /// <item>自定义事件路径（<see cref="EventProcessor.Emit"/>）：按事件名广播到前端传输层和本地订阅者。</item>
    /// <item>应用事件路径（<see cref="EventProcessor.EmitApplicationEvent"/>）：触发
    /// <see cref="EventProcessor.OnApplicationEvent"/> 监听器和
    /// <see cref="EventProcessor.RegisterApplicationEventHook"/> 钩子。
    /// 仅当 <paramref name="eventId"/> 属于 <see cref="ApplicationEventType"/> 时触发。</item>
    /// </list>
    /// </para>
    /// </summary>
    /// <param name="eventId">平台事件 ID。</param>
    public void HandlePlatformEvent(uint eventId)
    {
        if (eventId == (uint)ApplicationEventType.ThemeChanged)
        {
            // 系统主题变化走统一负载（含当前应用级模式与解析后的明暗），
            // 供前端按「按系统 / 暗黑 / 明亮」三态同步页面主题。
            EmitThemeChanged();
        }
        else
        {
            var eventName = KnownEvents.GetEventName(eventId);
            Events.Emit(eventName, null, null);
        }

        // 同时触发应用事件路径，对齐 Wails v3 EventManager.handleApplicationEvent。
        if (Enum.IsDefined(typeof(ApplicationEventType), eventId))
        {
            Events.EmitApplicationEvent((ApplicationEventType)eventId, null, null);
        }
    }

    /// <summary>
    /// 处理平台级事件，将事件 ID 转换为事件名并携带数据通过事件处理器分发。
    /// </summary>
    /// <param name="eventId">平台事件 ID。</param>
    /// <param name="data">事件数据。</param>
    public void HandlePlatformEvent(uint eventId, object? data)
    {
        var eventName = KnownEvents.GetEventName(eventId);
        Events.Emit(eventName, data, null);

        // 同时触发应用事件路径，对齐 Wails v3 EventManager.handleApplicationEvent。
        if (Enum.IsDefined(typeof(ApplicationEventType), eventId))
        {
            Events.EmitApplicationEvent((ApplicationEventType)eventId, data, null);
        }
    }

    /// <summary>
    /// 分发窗口级事件：优先交给窗口实例（触发窗口级钩子/监听器，并传播到应用级事件处理器）；
    /// 窗口不存在时退化为直接通过事件处理器分发。
    /// 对应 Wails v3 Go 版本 application.go 中的 dispatchWindowEvent 方法。
    /// </summary>
    /// <param name="windowId">发生事件的窗口 ID。</param>
    /// <param name="eventType">窗口事件类型。</param>
    /// <param name="data">附加数据，可为 null。</param>
    public void DispatchWindowEvent(uint windowId, uint eventType, object? data = null)
    {
        if (eventType == (uint)WindowEventType.WindowRuntimeReady)
            SignalMilestone(ApplicationMilestone.RuntimeInjected);
        var window = GetWindow(windowId);
        if (window is not null)
        {
            // Window.Emit 内部会触发钩子/监听器，并在未被取消时传播到 Events。
            window.Emit(eventType, data);
            return;
        }

        var eventName = KnownEvents.GetEventName(eventType);
        Events.Emit(eventName, data, windowId);
    }

    /// <summary>
    /// 向所有已连接的前端客户端广播事件（P0-D：Server 模式事件 API 完善）。
    /// <para>
    /// 统一的事件广播入口，无论当前是桌面模式还是 Server 模式，均通过此方法广播事件：
    /// <list type="bullet">
    /// <item>桌面模式：通过 <see cref="NativeIpcTransport"/>（已注册窗口时）或
    /// <see cref="EventIPCTransport"/>（无窗口兜底）将事件注入到 webview。</item>
    /// <item>Server 模式：通过 <see cref="WebSocketTransport"/> 将事件推送到所有
    /// 已连接的 WebSocket 客户端，前端 <c>ServerRuntime</c> 接收并触发本地回调。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 对应 Wails v3 Go 版本 <c>Application.EmitEvent(name, data)</c>，
    /// 与直接调用 <see cref="Events.Emit(name, data)"/> 等价，提供更直观的 API 表面。
    /// </para>
    /// </summary>
    /// <param name="eventName">事件名称。</param>
    /// <param name="data">事件数据，可为 null。</param>
    public void BroadcastEvent(string eventName, object? data = null)
    {
        Events.Emit(eventName, data, null);
    }

    /// <summary>
    /// 向指定窗口派发跨窗口定向事件（OPT-EVENT-002，2026-08-15 新增）。
    /// <para>
    /// 对应 Wails v3 Go 版本 <c>Application.EmitEventTo(name, data, targetWindowId)</c>：
    /// 事件仅派发到目标窗口的前端（<c>wails.events.on</c> 订阅者），其他窗口不收到；
    /// 后端本地订阅者（<see cref="Events"/>）不受定向限制，仍会收到事件
    /// （可在回调中通过 <see cref="Wails.Net.Application.Events.CustomEvent.TargetWindowID"/> 判断是否定向派发）。
    /// </para>
    /// </summary>
    /// <param name="targetWindowId">目标窗口 ID。</param>
    /// <param name="eventName">事件名称。</param>
    /// <param name="data">事件数据，可为 null。</param>
    public void EmitTo(uint targetWindowId, string eventName, object? data = null)
    {
        Events.EmitTo(targetWindowId, eventName, data);
    }
}
