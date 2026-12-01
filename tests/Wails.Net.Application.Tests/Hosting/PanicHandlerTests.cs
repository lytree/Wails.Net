using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using TUnit.Core;
using Wails.Net.Application.Diagnostics;
using Wails.Net.Application.Hosting;
using Wails.Net.Application.Options;

namespace Wails.Net.Application.Tests.Hosting;

/// <summary>
/// <see cref="DesktopHostedService.ReportPanic"/> 与 <see cref="ApplicationOptions.PanicHandler"/> 的单元测试（TUnit）。
/// 对应 Wails v3 Go 版本 <c>v3/pkg/application/panic_handler.go</c> 的
/// <c>processPanic</c> / <c>defaultPanicHandler</c>。
/// </summary>
[NotInParallel]
public sealed class PanicHandlerTests
{
    /// <summary>
    /// 设置 <see cref="ApplicationOptions.PanicHandler"/> 后，回调收到完整载荷且不写默认错误日志。
    /// </summary>
    [Test]
    public async Task ReportPanic_WithHandler_InvokesHandlerOnce()
    {
        var logger = new CapturingLogger<DesktopHostedService>();
        var received = new List<PanicDetails>();
        var options = new ApplicationOptions
        {
            PanicHandler = details => received.Add(details)
        };
        var service = new DesktopHostedService(
            logger, new Application(options), Substitute.For<IHostApplicationLifetime>());
        var exception = new InvalidOperationException("boom");

        var reported = service.ReportPanic(exception, PanicOrigin.UnhandledException, isTerminating: true);

        await Assert.That(reported).IsTrue();
        await Assert.That(received.Count).IsEqualTo(1);
        await Assert.That(received[0].Error).IsSameReferenceAs(exception);
        await Assert.That(received[0].StackTrace.Contains("InvalidOperationException", StringComparison.Ordinal)).IsTrue();
        await Assert.That(received[0].FullStackTrace.Length).IsGreaterThan(0);
        await Assert.That(received[0].Time).IsNotEqualTo(default(DateTimeOffset));

        // 钩子接管后不再走默认日志（对应上游 processPanic 的 return）。
        await Assert.That(logger.Entries.Count).IsEqualTo(0);
    }

    /// <summary>
    /// 未设置钩子时保持改造前的日志行为与文案（<c>AppDomain.UnhandledException</c> 分支）。
    /// </summary>
    [Test]
    public async Task ReportPanic_WithoutHandler_LogsUnhandledException()
    {
        var logger = new CapturingLogger<DesktopHostedService>();
        var service = new DesktopHostedService(
            logger, new Application(new ApplicationOptions()), Substitute.For<IHostApplicationLifetime>());

        var reported = service.ReportPanic(
            new InvalidOperationException("boom"), PanicOrigin.UnhandledException, isTerminating: true);

        await Assert.That(reported).IsTrue();
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(logger.Entries[0].Message.Contains("全局未处理异常", StringComparison.Ordinal)).IsTrue();
        await Assert.That(logger.Entries[0].Exception).IsNotNull();
    }

    /// <summary>
    /// 未设置钩子时保持改造前的日志行为与文案（<c>TaskScheduler</c> 分支）。
    /// </summary>
    [Test]
    public async Task ReportPanic_WithoutHandler_LogsUnobservedTaskException()
    {
        var logger = new CapturingLogger<DesktopHostedService>();
        var service = new DesktopHostedService(
            logger, new Application(new ApplicationOptions()), Substitute.For<IHostApplicationLifetime>());

        var reported = service.ReportPanic(
            new InvalidOperationException("boom"), PanicOrigin.UnobservedTaskException, isTerminating: false);

        await Assert.That(reported).IsTrue();
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(logger.Entries[0].Message.Contains("未观察的 Task 异常", StringComparison.Ordinal)).IsTrue();
    }

    /// <summary>
    /// 钩子自身抛异常时不得外溢，并另记一条错误日志。
    /// </summary>
    [Test]
    public async Task ReportPanic_HandlerThrows_IsSwallowedAndLogged()
    {
        var logger = new CapturingLogger<DesktopHostedService>();
        var options = new ApplicationOptions
        {
            PanicHandler = _ => throw new InvalidOperationException("hook failure")
        };
        var service = new DesktopHostedService(
            logger, new Application(options), Substitute.For<IHostApplicationLifetime>());

        var reported = service.ReportPanic(
            new InvalidOperationException("boom"), PanicOrigin.UnhandledException, isTerminating: true);

        await Assert.That(reported).IsTrue();
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(logger.Entries[0].Message.Contains("PanicHandler", StringComparison.Ordinal)).IsTrue();
    }

    /// <summary>
    /// 同一异常实例被 AppDomain 与 TaskScheduler 先后上报时只上报一次。
    /// </summary>
    [Test]
    public async Task ReportPanic_SameExceptionTwice_ReportedOnce()
    {
        var handlerCalls = 0;
        var options = new ApplicationOptions
        {
            PanicHandler = _ => handlerCalls++
        };
        var service = new DesktopHostedService(
            new CapturingLogger<DesktopHostedService>(),
            new Application(options),
            Substitute.For<IHostApplicationLifetime>());
        var exception = new InvalidOperationException("boom");

        var first = service.ReportPanic(exception, PanicOrigin.UnobservedTaskException, isTerminating: false);
        var second = service.ReportPanic(exception, PanicOrigin.UnhandledException, isTerminating: true);

        await Assert.That(first).IsTrue();
        await Assert.That(second).IsFalse();
        await Assert.That(handlerCalls).IsEqualTo(1);
    }

    /// <summary>
    /// 非 <see cref="Exception"/> 的上报对象（AppDomain 允许抛出任意对象）不得导致异常，
    /// 只记一条错误日志。
    /// </summary>
    [Test]
    public async Task ReportPanic_NonExceptionObject_LogsWithoutThrowing()
    {
        var logger = new CapturingLogger<DesktopHostedService>();
        var service = new DesktopHostedService(
            logger, new Application(new ApplicationOptions()), Substitute.For<IHostApplicationLifetime>());

        var reported = service.ReportPanic(null, PanicOrigin.UnhandledException, isTerminating: true);

        await Assert.That(reported).IsFalse();
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Error);
    }

    /// <summary>
    /// 记录日志条目的简易 <see cref="ILogger{T}"/> 实现（TUnit 断言可读）。
    /// </summary>
    /// <typeparam name="T">日志分类类型。</typeparam>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        /// <summary>已记录的日志条目。</summary>
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, exception, formatter(state, exception)));
        }
    }
}
