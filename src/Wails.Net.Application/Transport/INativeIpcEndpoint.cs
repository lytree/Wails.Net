namespace Wails.Net.Application.Transport;

/// <summary>网页的原生消息通道，对应 Wails v3 runtime_windows.go 的消息收发。每个窗口至多绑定一个端点。</summary>
public interface INativeIpcEndpoint
{
    /// <summary>获取宿主观测到的页面地址。</summary>
    string GetURL();

    /// <summary>设置入站处理器，传入 null 时解除绑定。</summary>
    void SetNativeMessageHandler(Func<string, Task>? callback);

    /// <summary>向页面投递一条 JSON 消息。</summary>
    Task PostNativeMessageAsync(string message);
}
