using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wails.Net.Application.Diagnostics;
using Wails.Net.Application.Options;

namespace Wails.Net.Application.Hosting;

/// <summary>
/// 未处理异常的上报来源，用于选择默认日志文案。
/// 对应 Go <c>panic_handler.go</c> 中两类全局异常入口。
/// </summary>
internal enum PanicOrigin
{
    /// <summary><see cref="AppDomain.UnhandledException"/>。</summary>
    UnhandledException,

    /// <summary><see cref="TaskScheduler.UnobservedTaskException"/>。</summary>
    UnobservedTaskException
}

/// <summary>
/// 桌面应用宿主服务，将现有 <see cref="Application"/> 生命周期适配为 <see cref="IHostedService"/>。
/// 在 <see cref="StartAsync"/> 中后台启动 <see cref="Application.Run"/>（阻塞主循环），
/// 在 <see cref="StopAsync"/> 中触发 <see cref="Application.Shutdown"/>。
/// <para>
/// OPT-RUNTIME-002（2026-08-15）：<see cref="StartAsync"/> 不再立即返回，
/// 而是等待 <see cref="Application.WaitUntilPlatformStartedAsync"/>（平台消息循环就绪信号），
/// 使 Host 启动语义与 UI 就绪对齐。原 <c>_startedTcs</c>（从未被 await 的"退出信号"）已移除。
/// </para>
/// </summary>
internal sealed class DesktopHostedService : IHostedService, IDisposable
{
    private readonly ILogger<DesktopHostedService> _logger;
    private readonly Application _application;
    private readonly IHostApplicationLifetime _lifetime;
    private Thread? _uiThread;

    /// <summary>
    /// 已上报的异常集合，用于「同一异常经 AppDomain 与 TaskScheduler 各上报一次」时的去重。
    /// 键为异常实例（引用相等），不阻止异常被回收。
    /// </summary>
    private readonly ConditionalWeakTable<Exception, object> _reportedPanics = new();

    /// <summary>去重表的占位值（<see cref="ConditionalWeakTable{TKey, TValue}"/> 需要非 null 值）。</summary>
    private static readonly object _panicMarker = new();

    /// <summary>
    /// 构造函数，由 DI 容器注入依赖。
    /// </summary>
    /// <param name="logger">日志记录器。</param>
    /// <param name="application">兼容层 Application 实例。</param>
    /// <param name="lifetime">Host 应用生命周期，用于在 UI 线程退出后通知 Host 停止。</param>
    public DesktopHostedService(
        ILogger<DesktopHostedService> logger,
        Application application,
        IHostApplicationLifetime lifetime)
    {
        _logger = logger;
        _application = application;
        _lifetime = lifetime;
    }

    /// <summary>
    /// 启动服务，在专用 STA 线程运行 <see cref="Application.Run"/>（阻塞调用），
    /// 并等待平台就绪信号后返回（OPT-RUNTIME-002）。
    /// <para>
    /// Win32 消息循环和 WebView2 要求在 STA 线程上运行，因此不能使用线程池线程（MTA）。
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示平台启动就绪（或超时）的任务。</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("桌面应用启动中...");

        // 注册全局异常处理器，捕获未处理的异常和未观察的 Task 异常。
        // 防止应用因未捕获异常而静默崩溃，便于诊断问题。
        RegisterGlobalExceptionHandlers();

        // 在专用 STA 线程运行 Application.Run()（因为它是阻塞的，且需要 STA 线程）
        _uiThread = new Thread(() =>
        {
            try
            {
                _application.Run();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Application.Run() 发生异常");
                // 平台就绪信号失败：使 StartAsync 的等待快速失败（而非超时 30s）
                try
                {
                    _application.MarkPlatformStartFailed(ex);
                }
                catch
                {
                    // 标记失败不可用时忽略（信号可能已 SetResult，属竞态边界）
                }
            }
            finally
            {
                // 自定义 Run 可能在发出就绪信号之前直接结束。
                _application.MarkPlatformExited();
                // UI 线程退出后通知 Generic Host 停止，否则 Host 会一直等待导致进程不退出。
                // 对应窗口关闭按钮触发 PostQuitMessage(0) → 消息循环退出 → Application.Run() 返回的场景。
                try
                {
                    _lifetime.StopApplication();
                }
                catch
                {
                    // 通知 Host 停止失败时忽略，避免掩盖原始异常
                }
            }
        })
        {
            Name = "Wails.Net UI Thread",
            IsBackground = true,
        };
        // Win32 消息循环和 WebView2 要求 STA 线程；Linux/GTK 无此要求但设置为 STA 也不影响。
        if (OperatingSystem.IsWindows())
        {
            _uiThread.SetApartmentState(ApartmentState.STA);
        }
        _uiThread.Start();

        // OPT-RUNTIME-002：等待平台就绪（默认 30s 超时）。
        // 使 Host.StartAsync 的返回语义与 UI 主循环就绪对齐，而非启动线程后立即返回。
        // 平台主循环异常时此处直接抛出，Host 启动失败可正确传播。
        try
        {
            if (!await _application.WaitForPlatformSignalAsync(TimeSpan.FromSeconds(30), cancellationToken))
                throw new InvalidOperationException("平台在启动前退出或未在 30 秒内就绪。");
        }
        catch
        {
            _lifetime.StopApplication();
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        _lifetime.ApplicationStarted.Register(() => _application.SignalMilestone(ApplicationMilestone.HostStarted));
    }

    /// <summary>
    /// 注册全局异常处理器，捕获两类未处理异常：
    /// 1. <see cref="AppDomain.UnhandledException"/> — CLR 未捕获的异常（所有线程）。
    /// 2. <see cref="TaskScheduler.UnobservedTaskException"/> — 未观察的 Task 异常。
    /// 两者统一交给 <see cref="ReportPanic"/>：设置了 <see cref="ApplicationOptions.PanicHandler"/>
    /// 时由它接管上报，否则写默认错误日志（保持改造前的日志行为与文案）。
    /// 对应 Wails v3 Go 版本 <c>v3/pkg/application/panic_handler.go</c> 的 <c>processPanic</c>。
    /// </summary>
    private void RegisterGlobalExceptionHandlers()
    {
        // AppDomain 级未处理异常：捕获所有线程抛出的未处理异常。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            ReportPanic(e.ExceptionObject as Exception, PanicOrigin.UnhandledException, e.IsTerminating);
        };

        // TaskScheduler 未观察异常：Task 中抛出但未被 await/检查 的异常。
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ReportPanic(e.Exception, PanicOrigin.UnobservedTaskException, isTerminating: false);
            e.SetObserved(); // 标记已观察，防止进程被强制终止
        };
    }

    /// <summary>
    /// 上报一次未处理异常（对应 Go <c>processPanic</c>）。
    /// <para>
    /// 同一异常可能先后经 <c>AppDomain</c> 与 <c>TaskScheduler</c> 上报，因此按异常实例去重，
    /// 避免第三方上报端重复计数。
    /// </para>
    /// </summary>
    /// <param name="exception">异常实例；<c>AppDomain</c> 上报非异常对象时为 null（此时只记日志）。</param>
    /// <param name="origin">上报来源，决定默认日志文案。</param>
    /// <param name="isTerminating">CLR 是否即将终止进程（仅 <see cref="PanicOrigin.UnhandledException"/> 有意义）。</param>
    /// <returns>本次调用是否真正上报（被去重或参数为空时返回 false）。</returns>
    internal bool ReportPanic(Exception? exception, PanicOrigin origin, bool isTerminating)
    {
        if (exception is null)
        {
            _logger.LogError("未处理异常的上报对象不是 Exception 实例（IsTerminating={IsTerminating}）", isTerminating);
            return false;
        }

        // 去重：ConditionalWeakTable 以引用相等为键，且不阻止异常被回收。
        if (!_reportedPanics.TryAdd(exception, _panicMarker))
        {
            return false;
        }

        var handler = _application.Options.PanicHandler;
        if (handler is not null)
        {
            var details = new PanicDetails(
                exception,
                exception.StackTrace ?? exception.ToString(),
                Environment.StackTrace);

            try
            {
                handler(details);
            }
            catch (Exception hookException)
            {
                // 钩子自身异常绝不允许外溢（此处可能已在终止路径上）。
                _logger.LogError(hookException, "PanicHandler 抛异常，已忽略");
            }

            return true;
        }

        // 默认处理器：文案与改造前完全一致，避免破坏既有日志检索。
        if (origin == PanicOrigin.UnobservedTaskException)
        {
            _logger.LogError(exception, "未观察的 Task 异常");
        }
        else
        {
            _logger.LogError(exception, "全局未处理异常 (IsTerminating={IsTerminating})", isTerminating);
        }

        return true;
    }

    /// <summary>
    /// 停止服务，触发 <see cref="Application.ShutdownAsync(CancellationToken)"/>（R1-4）。
    /// <para>
    /// 与 ASP.NET Core <c>IHostedService.StopAsync</c> 契约对齐：
    /// <list type="bullet">
    /// <item>外部 <paramref name="cancellationToken"/>（来自 Host.ShutdownTimeout）串联到 Application.ShutdownAsync，</item>
    /// <item>Application 内部进一步与 <c>ApplicationOptions.ShutdownTimeout</c> 组合，任一触发即取消关闭流程，</item>
    /// <item>UI 线程等待超时取 min(外部 cancellationToken 剩余时间, 5s)，避免 Host 关闭被卡住。</item>
    /// </list>
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">取消令牌。Host.ShutdownTimeout 触发时此令牌被取消。</param>
    /// <returns>关闭完成的任务。</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("桌面应用停止中...");

        // R1-4：使用 ShutdownAsync 异步关闭路径，串联 Host 取消令牌与 ApplicationOptions.ShutdownTimeout。
        try
        {
            await _application.ShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host 关闭超时取消时不视为错误，仅记录日志。
            _logger.LogWarning("Application.ShutdownAsync 因 Host 关闭超时被取消（ShutdownTimeout 已贯穿）");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Application.ShutdownAsync 发生异常");
        }

        // 等待 UI 线程退出。R1-4：使用 min(外部 cancellationToken 剩余时间, 5s) 作为上限，
        // 当 Host.ShutdownTimeout 已触发时立即放弃等待，避免拖慢 Host 整体关闭。
        if (_uiThread is not null && _uiThread.IsAlive)
        {
            TimeSpan joinTimeout;
            if (cancellationToken.CanBeCanceled && cancellationToken.IsCancellationRequested)
            {
                // Host 关闭超时已触发，立即放弃等待
                joinTimeout = TimeSpan.Zero;
            }
            else
            {
                joinTimeout = TimeSpan.FromSeconds(5);
            }

            try
            {
                if (!_uiThread.Join(joinTimeout))
                {
                    _logger.LogWarning("UI 线程未在 {Timeout} 内退出", joinTimeout);
                }
            }
            catch
            {
                // 超时后放弃等待
            }
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// 释放资源，确保应用已关闭。
    /// </summary>
    public void Dispose()
    {
        _application.Shutdown();
    }
}
