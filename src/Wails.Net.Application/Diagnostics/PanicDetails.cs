namespace Wails.Net.Application.Diagnostics;

/// <summary>
/// 未处理异常的上报载荷。
/// 对应 Wails v3 Go 版本 <c>v3/pkg/application/panic_handler.go</c> 中的 <c>PanicDetails</c> 结构。
/// <para>
/// 由 <see cref="Options.ApplicationOptions.PanicHandler"/> 接收。上游的 <c>PanicDetails</c>
/// 还有 <c>Time</c> 字段，这里同样提供，取载荷创建时刻。
/// </para>
/// <para>
/// <b>命名空间说明</b>：清单原定 <c>Wails.Net.Application.Errors</c>，但该命名空间会遮蔽仓库既有
/// <c>Wails.Net.Errors</c> 的相对引用（<c>Bindings.cs</c> 中的 <c>Errors.CallErrorKind</c>），
/// 因此改用 <c>Wails.Net.Application.Diagnostics</c>。
/// </para>
/// <para>
/// <b>语义差异</b>：Go 的 <c>recover</c> 可以阻止 panic 展开；.NET 没有对等能力，
/// 本类型只用于「上报」，<b>不能</b>阻止进程终止。触发 <c>AppDomain.UnhandledException</c> 时，
/// 进程通常已在终止路径上，回调内不得同步阻塞、不得抛异常、不得操作 UI。
/// </para>
/// </summary>
public sealed class PanicDetails
{
    /// <summary>
    /// 构造未处理异常的上报载荷。
    /// </summary>
    /// <param name="error">触发上报的异常。</param>
    /// <param name="stackTrace">异常自身的堆栈文本（对应 Go <c>PanicDetails.StackTrace</c>）。</param>
    /// <param name="fullStackTrace">当前线程的完整堆栈快照（对应 Go <c>PanicDetails.FullStackTrace</c>，取自 <c>debug.Stack()</c>）。</param>
    public PanicDetails(Exception error, string stackTrace, string fullStackTrace)
    {
        ArgumentNullException.ThrowIfNull(error);

        Error = error;
        StackTrace = stackTrace ?? string.Empty;
        FullStackTrace = fullStackTrace ?? string.Empty;
        Time = DateTimeOffset.Now;
    }

    /// <summary>
    /// 触发上报的异常。对应 Go <c>PanicDetails.Error</c>。
    /// </summary>
    public Exception Error { get; }

    /// <summary>
    /// 异常自身的堆栈文本。对应 Go <c>PanicDetails.StackTrace</c>。
    /// </summary>
    public string StackTrace { get; }

    /// <summary>
    /// 当前线程的完整堆栈快照。对应 Go <c>PanicDetails.FullStackTrace</c>（<c>debug.Stack()</c>）。
    /// </summary>
    public string FullStackTrace { get; }

    /// <summary>
    /// 上报时刻。对应 Go <c>PanicDetails.Time</c>。
    /// </summary>
    public DateTimeOffset Time { get; }
}
