using System.Net.NetworkInformation;
using Wails.Net.Events;

namespace Wails.Net.Application.Platform;

/// <summary>
/// Windows 系统级事件监听器，负责监听网络连通性变化。
/// 电源模式变化（睡眠/唤醒/电池状态）由顶层隐藏消息窗口 <see cref="Windows.PlatformMessageWindow"/>
/// 直接处理 Win32 <c>WM_POWERBROADCAST</c> 消息，不依赖 Microsoft.Win32.SystemEvents.dll。
/// 对应 Wails v3 Go 版本中通过 Win32 消息和系统 API 监听的系统事件。
/// </summary>
internal sealed class SystemEventWatcher : IDisposable
{
    private bool _disposed;
    private bool _registered;

    /// <summary>
    /// 开始监听网络可用性变化（<see cref="NetworkChange.NetworkAvailabilityChanged"/> 属于 Microsoft.NETCore.App 基础运行时）。
    /// </summary>
    public void Start()
    {
        if (_registered)
        {
            return;
        }

        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _registered = true;
    }

    /// <summary>
    /// 停止监听系统事件。
    /// </summary>
    public void Stop()
    {
        if (!_registered)
        {
            return;
        }

        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _registered = false;
    }

    /// <summary>
    /// 网络连通性变化回调，映射为 <c>NetworkChanged</c> 事件并携带当前网络可用状态。
    /// </summary>
    private static void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        Application.Get()?.HandlePlatformEvent(
            (uint)ApplicationEventType.NetworkChanged, e.IsAvailable);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _disposed = true;
    }
}
