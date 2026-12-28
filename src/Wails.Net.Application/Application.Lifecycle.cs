using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wails.Net.Application.Bindings;
using Wails.Net.Application.Commands;
using Wails.Net.Application.Coordinators;
using Wails.Net.Application.Events;
using Wails.Net.Application.Hosting;
using Wails.Net.Application.Invocation;
using Wails.Net.Application.Managers;
using Wails.Net.Application.Menus;
using Wails.Net.Application.Options;
using Wails.Net.Application.Platform;
using Wails.Net.Application.Plugins;
using Wails.Net.Application.Screens;
using Wails.Net.Application.Services;
using Wails.Net.Application.Streams;
using Wails.Net.Application.Transport;
using Wails.Net.Application.Windows;
using Wails.Net.Events;

namespace Wails.Net.Application;

/// <summary>应用首次达到的就绪节点。对应 Wails v3 application.go 与窗口运行时事件的扩展。</summary>
public enum ApplicationMilestone
{
    /// <summary>Generic Host 已启动。</summary>
    HostStarted,
    /// <summary>平台已进入运行阶段。</summary>
    PlatformStarted,
    /// <summary>已创建首个窗口。</summary>
    FirstWindowCreated,
    /// <summary>首个网页运行时已加载。</summary>
    RuntimeInjected,
    /// <summary>首个网页已完成双向握手。</summary>
    IpcReady,
    /// <summary>平台已启动且首个交互界面已就绪，Server 模式只等待平台。</summary>
    AppReady
}

/// <summary>供托管服务订阅 Wails 应用生命周期，对应 application.go 的启动与窗口事件。</summary>
public interface IApplicationLifecycleState
{
    /// <summary>当前运行状态。</summary>
    Hosting.ApplicationLifecycleState LifecycleState { get; }

    /// <summary>等待指定的首次就绪节点。</summary>
    Task WaitForMilestoneAsync(ApplicationMilestone stage, CancellationToken cancellationToken = default);

    /// <summary>等待应用首次可交互。</summary>
    Task WaitUntilReadyAsync(CancellationToken cancellationToken = default);

    /// <summary>等待指定窗口当前文档完成握手。</summary>
    Task WaitForIpcReadyAsync(uint windowId, CancellationToken cancellationToken = default);
}

/// <summary>应用启动、平台运行和窗口 IPC 信号。</summary>
public partial class Application : IApplicationLifecycleState
{
    /// <summary>
    /// 平台启动就绪信号（OPT-RUNTIME-002，2026-08-15 新增）。
    /// <see cref="Run"/> 在进入平台主循环前 SetResult，<see cref="WaitUntilPlatformStartedAsync"/>
    /// 与 <see cref="Hosting.DesktopHostedService.StartAsync"/> 等待该信号。
    /// 平台主循环抛异常时 SetException，使等待方快速失败。
    /// </summary>
    private readonly TaskCompletionSource<bool> _platformStartedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Dictionary<ApplicationMilestone, TaskCompletionSource> _milestones =
        Enum.GetValues<ApplicationMilestone>().ToDictionary(stage => stage,
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    private int _interfaceReady;

    /// <summary>等待应用首次就绪。旧版网页运行时不支持握手时应传入超时令牌。</summary>
    public Task WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
        WaitForMilestoneAsync(ApplicationMilestone.AppReady, cancellationToken);

    /// <summary>等待独立的生命周期节点。Host 与平台启动顺序由宿主决定。</summary>
    public async Task WaitForMilestoneAsync(ApplicationMilestone stage, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ApplicationCancellationToken, cancellationToken);
        await _milestones[stage].Task.WaitAsync(linked.Token).ConfigureAwait(false);
    }

    internal void SignalMilestone(ApplicationMilestone stage) => _milestones[stage].TrySetResult();

    private void MarkPlatformStarted()
    {
        SignalMilestone(ApplicationMilestone.PlatformStarted);
        _platformStartedTcs.TrySetResult(true);
        if (_platformApp is null or Platform.ServerMode.ServerPlatformApp || Volatile.Read(ref _interfaceReady) != 0)
            SignalMilestone(ApplicationMilestone.AppReady);
    }

    private void MarkInterfaceReady()
    {
        Volatile.Write(ref _interfaceReady, 1);
        if (_milestones[ApplicationMilestone.PlatformStarted].Task.IsCompletedSuccessfully)
            SignalMilestone(ApplicationMilestone.AppReady);
    }

    private void MarkIpcReady()
    {
        SignalMilestone(ApplicationMilestone.RuntimeInjected);
        SignalMilestone(ApplicationMilestone.IpcReady);
        MarkInterfaceReady();
    }

    internal void MarkPlatformExited()
    {
        _platformStartedTcs.TrySetResult(false);
        foreach (var signal in _milestones.Values) signal.TrySetCanceled();
    }

    private sealed class SchemePage
    {
        internal bool Started;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? Challenge;
    }

    private readonly Dictionary<uint, SchemePage> _schemePages = new();

    internal void RegisterWindowReadiness(uint id, bool scheme, bool selfDrawn = false)
    {
        if (scheme)
        {
            lock (_schemePages) _schemePages.Add(id, new SchemePage());
        }
        SignalMilestone(ApplicationMilestone.FirstWindowCreated);
        if (selfDrawn) MarkInterfaceReady();
    }

    internal void ReleaseWindowReadiness(uint id)
    {
        lock (_schemePages)
            if (_schemePages.Remove(id, out var page)) page.Ready.TrySetCanceled();
    }

    /// <summary>平台开始主文档导航时废弃上一页的 IPC 信号。</summary>
    public void BeginWindowNavigation(uint id)
    {
        NativeIpcTransport?.BeginNavigation(id);
        lock (_schemePages)
        {
            if (!_schemePages.TryGetValue(id, out var page)) return;
            if (page.Started || page.Challenge is not null)
            {
                page.Ready.TrySetCanceled();
                _schemePages[id] = page = new SchemePage();
            }
            page.Started = true;
        }
    }

    internal string? HandleSchemeHandshake(uint id, string body)
    {
        if (body != """{"type":"ipc.hello"}""" && !body.StartsWith("{\"type\":\"ipc.challenge\"", StringComparison.Ordinal))
            return null;
        lock (_schemePages)
        {
            if (!_schemePages.TryGetValue(id, out var page)) return "{}";
            if (body == """{"type":"ipc.hello"}""")
                return page.Challenge ??= $"{{\"type\":\"ipc.challenge\",\"id\":\"{Guid.NewGuid():N}\"}}";
            if (body == page.Challenge && page.Ready.TrySetResult()) MarkIpcReady();
            return "{}";
        }
    }

    /// <summary>等待指定原生或嵌入网页完成双向 IPC 握手。旧 runtime 请设置调用超时。对应 Wails v3 WindowRuntimeReady 扩展。</summary>
    public async Task WaitForIpcReadyAsync(uint windowId, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ApplicationCancellationToken, cancellationToken);
        SchemePage? page;
        lock (_schemePages) _schemePages.TryGetValue(windowId, out page);
        var ready = page?.Ready.Task.WaitAsync(linked.Token) ?? NativeIpcTransport?.WaitForIpcReadyAsync(windowId, linked.Token)
            ?? throw new InvalidOperationException($"窗口 {windowId} 未注册 IPC 端点。");
        await ready.ConfigureAwait(false);
    }

    /// <summary>
    /// 当前生命周期状态（OPT-RUNTIME-002）。
    /// 由 <see cref="Run"/> / <see cref="Shutdown"/> 推进，供诊断与测试等待。
    /// </summary>
    public Hosting.ApplicationLifecycleState LifecycleState { get; private set; } = Hosting.ApplicationLifecycleState.Created;

    /// <summary>
    /// 等待平台启动就绪（OPT-RUNTIME-002，2026-08-15 新增）。
    /// <para>
    /// 等待 <see cref="LifecycleState"/> 至少到达 <see cref="Hosting.ApplicationLifecycleState.PlatformStarted"/>
    /// （<see cref="Run"/> 已完成服务/资源服务器/传输层启动，即将进入平台主循环）。
    /// 供 <see cref="Hosting.DesktopHostedService.StartAsync"/>、测试与初始化逻辑等待明确就绪阶段，
    /// 避免依赖 sleep 或误用 Host lifecycle 返回语义。
    /// </para>
    /// </summary>
    /// <param name="timeout">等待超时；null 表示无限等待。默认 30 秒。</param>
    /// <returns>就绪返回 true；超时返回 false；平台主循环异常会抛出该异常。</returns>
    public async Task<bool> WaitUntilPlatformStartedAsync(TimeSpan? timeout = null)
    {
        timeout ??= TimeSpan.FromSeconds(30);

        // 已就绪则立即返回
        if (LifecycleState is Hosting.ApplicationLifecycleState.PlatformStarted or
            Hosting.ApplicationLifecycleState.Running)
        {
            return true;
        }

        // 未运行的应用（Run 从未被调用）快速返回
        if (!_isRunning && LifecycleState is Hosting.ApplicationLifecycleState.Created)
        {
            return false;
        }

        return await WaitForPlatformSignalAsync(timeout.Value);
    }

    // HostedService 已发起 Thread.Start，工作线程仍可能尚未进入 Run。
    internal async Task<bool> WaitForPlatformSignalAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _platformStartedTcs.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            _logger?.LogWarning("等待平台启动就绪超时（{Timeout}）", timeout);
            return false;
        }
    }

    /// <summary>
    /// 标记平台启动失败（OPT-RUNTIME-002）。
    /// 由 <see cref="Hosting.DesktopHostedService"/> 在 <see cref="Run"/> 抛出异常时调用，
    /// 使 <see cref="WaitUntilPlatformStartedAsync"/> 的等待快速失败（而非等待超时）。
    /// </summary>
    /// <param name="exception">启动异常。</param>
    internal void MarkPlatformStartFailed(Exception exception)
    {
        _platformStartedTcs.TrySetException(exception);
        foreach (var signal in _milestones.Values)
        {
            // 节点可选择性订阅，未订阅的异常不能触发全局未观察任务处理器。
            if (signal.TrySetException(exception)) _ = signal.Task.Exception;
        }
    }

}
