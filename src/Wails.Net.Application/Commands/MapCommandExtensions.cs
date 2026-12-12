using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Wails.Net.Application.Commands;

/// <summary>
/// MapCommand 扩展方法，提供 Minimal API 风格的命令注册。
/// <para>
/// 所有重载通过强类型泛型签名在编译期构建 <see cref="CompiledCommandInvoker"/> 闭包，
/// 闭包统一返回 <see cref="Task{TResult}"/>（Result 类型为 <see cref="object"/>）。
/// 同步方法在闭包内用 <see cref="Task.FromResult{TResult}(TResult)"/> 包装结果，
/// 异步方法在闭包内 <c>await</c> 并提取 <c>Task&lt;T&gt;</c> 的 Result 装箱为 <see cref="object"/>。
/// 调用方仅需 <c>await</c> 委托返回值，无需运行时反射提取 <c>Task.Result</c>，遵循 AGENTS.md §3.4 禁令。
/// </para>
/// <para>
/// 参数解析约定：
/// <list type="bullet">
/// <item>无业务参数：忽略 <paramref name="parameters"/>；</item>
/// <item>单个业务参数：将 <paramref name="parameters"/> 整体反序列化为 T；</item>
/// <item>多个业务参数：将 <paramref name="parameters"/> 视为 JSON 数组，按位置反序列化各元素。</item>
/// </list>
/// 与 <see cref="Transport.MessageProcessor.TryDispatchCommandAsync"/> 的参数包装规则一致：
/// 单参数透传、多参数包装为数组、无参数为 default。
/// </para>
/// </summary>
public static class MapCommandExtensions
{
    /// <summary>
    /// 默认 JSON 反序列化选项（Web 风格：驼峰命名、不区分大小写）。
    /// 与 <see cref="CommandDispatcher"/> 的 _scopeJsonOptions 一致。
    /// <para>
    /// 额外注册 <see cref="JsonStringEnumConverter"/>（驼峰命名），使前端可用语义化字符串
    /// （如 <c>"copy"</c>、<c>"selectAll"</c>）传递枚举参数，而非依赖易错的枚举序号。
    /// 该转换器同时兼容数字形式，属于纯增量放宽，不破坏既有调用方。
    /// </para>
    /// <para>
    /// 注意：本选项**仅用于入参反序列化**（<c>Deserialize</c> / <c>ParseArgsN</c>），
    /// 命令返回值由 <see cref="Transport.MessageProcessor"/> 使用
    /// <see cref="Bindings.JsonOptions.DefaultSerializerOptions"/> 序列化，不受此处影响。
    /// </para>
    /// </summary>
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    // ============================================================
    // 同步重载：Action 系列
    // ============================================================

    /// <summary>
    /// 注册无参数无返回值的命令。
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand(this CommandRegistry registry, string name, Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            handler();
            return Task.FromResult<object?>(null);
        });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 的无返回值命令。
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand(this CommandRegistry registry, string name, Action<ICommandContext> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            handler(ctx!);
            return Task.FromResult<object?>(null);
        });
    }

    /// <summary>
    /// 注册单参数无返回值命令。
    /// </summary>
    /// <typeparam name="T">参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T>(this CommandRegistry registry, string name, Action<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            handler(arg);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T) });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 与单参数的无返回值命令。
    /// </summary>
    /// <typeparam name="T">业务参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T>(this CommandRegistry registry, string name, Action<ICommandContext, T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            handler(ctx!, arg);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T) });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 与两个参数的无返回值命令。
    /// </summary>
    /// <typeparam name="T1">第一个参数类型。</typeparam>
    /// <typeparam name="T2">第二个参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T1, T2>(
        this CommandRegistry registry,
        string name,
        Action<ICommandContext, T1, T2> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            handler(ctx!, a1, a2);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(T2) });
    }

    /// <summary>
    /// 注册双参数无返回值命令。
    /// </summary>
    /// <typeparam name="T1">第一个参数类型。</typeparam>
    /// <typeparam name="T2">第二个参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T1, T2>(
        this CommandRegistry registry,
        string name,
        Action<T1, T2> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            handler(a1, a2);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(T2) });
    }

    /// <summary>
    /// 注册三参数无返回值命令（参数 2 为 bool）。
    /// 适配 <c>fs.rmdir</c> 等场景。
    /// </summary>
    /// <typeparam name="T1">第一个参数类型。</typeparam>
    /// <typeparam name="T2">第二个参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T1>(
        this CommandRegistry registry,
        string name,
        Action<T1, bool> handler)
        where T1 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, b2) = ParseArgs2<T1, bool>(parameters, options);
            handler(a1, b2);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(bool) });
    }

    // ============================================================
    // 同步重载：Func 系列
    // ============================================================

    /// <summary>
    /// 注册无参数有返回值命令。
    /// </summary>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<TResult>(this CommandRegistry registry, string name, Func<TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var result = handler();
            return Task.FromResult<object?>(result);
        });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 的有返回值命令。
    /// </summary>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var result = handler(ctx!);
            return Task.FromResult<object?>(result);
        });
    }

    /// <summary>
    /// 注册单参数有返回值命令。
    /// </summary>
    /// <typeparam name="T">参数类型。</typeparam>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            var result = handler(arg);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T) });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 与单参数的有返回值命令。
    /// </summary>
    /// <typeparam name="T">业务参数类型。</typeparam>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            var result = handler(ctx!, arg);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T) });
    }

    // ============================================================
    // 异步重载：Func<Task> 系列
    // 闭包内部 await Task<T> 并装箱 T 为 object?，调用方无需再处理 Task.Result
    // ============================================================

    /// <summary>
    /// 注册无参数无返回值的异步命令。
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync(this CommandRegistry registry, string name, Func<Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.Register(name, async (instance, parameters, ctx) =>
        {
            await handler().ConfigureAwait(false);
            return null;
        });
    }

    /// <summary>
    /// 注册带参数无返回值的异步命令。
    /// </summary>
    /// <typeparam name="T">参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<T>(this CommandRegistry registry, string name, Func<T, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, async (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            await handler(arg).ConfigureAwait(false);
            return null;
        }, new[] { typeof(T) });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 与单参数的无返回值异步命令。
    /// 适配 <c>updater.install</c> 等场景。
    /// </summary>
    /// <typeparam name="T">业务参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<T>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, async (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            await handler(ctx!, arg).ConfigureAwait(false);
            return null;
        }, new[] { typeof(T) });
    }

    /// <summary>
    /// 注册双参数无返回值的异步命令。
    /// 适配 <c>fs.writeAsync</c> 等场景。
    /// </summary>
    /// <typeparam name="T1">第一个参数类型。</typeparam>
    /// <typeparam name="T2">第二个参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<T1, T2>(
        this CommandRegistry registry,
        string name,
        Func<T1, T2, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            await handler(a1, a2).ConfigureAwait(false);
            return null;
        }, new[] { typeof(T1), typeof(T2) });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 双参数无返回值的异步命令。
    /// </summary>
    /// <typeparam name="T1">第一个参数类型。</typeparam>
    /// <typeparam name="T2">第二个参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<T1, T2>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            await handler(ctx!, a1, a2).ConfigureAwait(false);
            return null;
        }, new[] { typeof(T1), typeof(T2) });
    }

    /// <summary>
    /// 注册无参数有返回值的异步命令。
    /// </summary>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<TResult>(
        this CommandRegistry registry,
        string name,
        Func<Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var result = await handler().ConfigureAwait(false);
            return result;
        });
    }

    /// <summary>
    /// 注册带参数有返回值的异步命令。
    /// </summary>
    /// <typeparam name="T">参数类型。</typeparam>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<T, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            var result = await handler(arg).ConfigureAwait(false);
            return result;
        }, new[] { typeof(T) });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 无返回值的异步命令。
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.Register(name, async (instance, parameters, ctx) =>
        {
            await handler(ctx!).ConfigureAwait(false);
            return null;
        });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 带返回值的异步命令。
    /// </summary>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var result = await handler(ctx!).ConfigureAwait(false);
            return result;
        });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 与单参数的有返回值异步命令。
    /// </summary>
    /// <typeparam name="T">业务参数类型。</typeparam>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<T, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            var result = await handler(ctx!, arg).ConfigureAwait(false);
            return result;
        }, new[] { typeof(T) });
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 与两个参数的有返回值异步命令。
    /// </summary>
    /// <typeparam name="T1">第一个参数类型。</typeparam>
    /// <typeparam name="T2">第二个参数类型。</typeparam>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<T1, T2, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            var result = await handler(ctx!, a1, a2).ConfigureAwait(false);
            return result;
        }, new[] { typeof(T1), typeof(T2) });
    }

    /// <summary>
    /// 注册两个业务参数无 <see cref="ICommandContext"/> 的有返回值异步命令。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T1, T2, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            var result = await handler(a1, a2).ConfigureAwait(false);
            return result;
        }, new[] { typeof(T1), typeof(T2) });
    }

    /// <summary>
    /// 注册三个业务参数 + <see cref="ICommandContext"/> 的有返回值异步命令。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, T3, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, T3, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2, a3) = ParseArgs3<T1, T2, T3>(parameters, options);
            var result = await handler(ctx!, a1, a2, a3).ConfigureAwait(false);
            return result;
        }, new[] { typeof(T1), typeof(T2), typeof(T3) });
    }

    /// <summary>
    /// 注册四个业务参数 + <see cref="ICommandContext"/> 的有返回值异步命令。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, T3, T4, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, T3, T4, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2, a3, a4) = ParseArgs4<T1, T2, T3, T4>(parameters, options);
            var result = await handler(ctx!, a1, a2, a3, a4).ConfigureAwait(false);
            return result;
        }, new[] { typeof(T1), typeof(T2), typeof(T3), typeof(T4) });
    }

    /// <summary>
    /// 注册七个业务参数 + <see cref="ICommandContext"/> 的有返回值异步命令。
    /// 适配 <c>sqlite.select</c> 等多参数查询场景。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, T3, T4, T5, T6, T7, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, T3, T4, T5, T6, T7, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2, a3, a4, a5, a6, a7) = ParseArgs7<T1, T2, T3, T4, T5, T6, T7>(parameters, options);
            var result = await handler(ctx!, a1, a2, a3, a4, a5, a6, a7).ConfigureAwait(false);
            return result;
        }, new[] { typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6), typeof(T7) });
    }

    // ============================================================
    // 同步重载：扩展签名（覆盖插件场景）
    // ============================================================

    /// <summary>
    /// 注册三个业务参数 + <see cref="ICommandContext"/> 的无返回值命令。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, T3>(
        this CommandRegistry registry,
        string name,
        Action<ICommandContext, T1, T2, T3> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, a2, a3) = ParseArgs3<T1, T2, T3>(parameters, options);
            handler(ctx!, a1, a2, a3);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(T2), typeof(T3) });
    }

    /// <summary>
    /// 注册三个业务参数无 <see cref="ICommandContext"/> 的无返回值命令。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, T3>(
        this CommandRegistry registry,
        string name,
        Action<T1, T2, T3> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, a2, a3) = ParseArgs3<T1, T2, T3>(parameters, options);
            handler(a1, a2, a3);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(T2), typeof(T3) });
    }

    /// <summary>
    /// 注册两个业务参数 + <see cref="ICommandContext"/> 的有返回值同步命令。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            var result = handler(ctx!, a1, a2);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T1), typeof(T2) });
    }

    /// <summary>
    /// 注册三个业务参数 + <see cref="ICommandContext"/> 的有返回值同步命令。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, T3, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, T3, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var (a1, a2, a3) = ParseArgs3<T1, T2, T3>(parameters, options);
            var result = handler(ctx!, a1, a2, a3);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T1), typeof(T2), typeof(T3) });
    }

    /// <summary>
    /// 注册三个业务参数无 <see cref="ICommandContext"/> 的有返回值同步命令。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, T3, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T1, T2, T3, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var (a1, a2, a3) = ParseArgs3<T1, T2, T3>(parameters, options);
            var result = handler(a1, a2, a3);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T1), typeof(T2), typeof(T3) });
    }

    /// <summary>
    /// 注册两个业务参数无 <see cref="ICommandContext"/> 的有返回值同步命令。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T1, T2, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            var result = handler(a1, a2);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T1), typeof(T2) });
    }

    // ============================================================
    // 带能力声明的重载
    // ============================================================

    /// <summary>
    /// 注册无参数无返回值命令并指定所需能力列表。
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="requiredCapabilities">所需能力标识列表。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand(
        this CommandRegistry registry,
        string name,
        Action handler,
        params string[] requiredCapabilities)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            handler();
            return Task.FromResult<object?>(null);
        }, requiredCapabilities);
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 的无返回值命令并指定所需能力列表。
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="requiredCapabilities">所需能力标识列表。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand(
        this CommandRegistry registry,
        string name,
        Action<ICommandContext> handler,
        params string[] requiredCapabilities)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            handler(ctx!);
            return Task.FromResult<object?>(null);
        }, requiredCapabilities);
    }

    /// <summary>
    /// 注册单参数无返回值命令并指定所需能力列表。
    /// </summary>
    /// <typeparam name="T">参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="requiredCapabilities">所需能力标识列表。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T>(
        this CommandRegistry registry,
        string name,
        Action<T> handler,
        params string[] requiredCapabilities)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            handler(arg);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T) }, requiredCapabilities);
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 与单参数的无返回值命令并指定所需能力列表。
    /// </summary>
    /// <typeparam name="T">业务参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="requiredCapabilities">所需能力标识列表。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T>(
        this CommandRegistry registry,
        string name,
        Action<ICommandContext, T> handler,
        params string[] requiredCapabilities)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            handler(ctx!, arg);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T) }, requiredCapabilities);
    }

    /// <summary>
    /// 注册无参数有返回值命令并指定所需能力列表。
    /// </summary>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="requiredCapabilities">所需能力标识列表。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<TResult>(
        this CommandRegistry registry,
        string name,
        Func<TResult> handler,
        params string[] requiredCapabilities)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var result = handler();
            return Task.FromResult<object?>(result);
        }, requiredCapabilities: requiredCapabilities);
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 的有返回值命令并指定所需能力列表。
    /// </summary>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="requiredCapabilities">所需能力标识列表。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, TResult> handler,
        params string[] requiredCapabilities)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var result = handler(ctx!);
            return Task.FromResult<object?>(result);
        }, requiredCapabilities: requiredCapabilities);
    }

    // ============================================================
    // 内部参数解析辅助方法
    // ============================================================

    /// <summary>
    /// 反序列化单个参数。对 default JsonElement 返回 default(T)。
    /// </summary>
    /// <typeparam name="T">参数类型。</typeparam>
    /// <param name="parameters">前端传入的 JSON 元素。</param>
    /// <param name="options">JSON 序列化选项。</param>
    /// <returns>反序列化后的参数值；输入为 default 时返回 default(T)。</returns>
    private static T Deserialize<T>(JsonElement parameters, JsonSerializerOptions options)
    {
        if (parameters.ValueKind == JsonValueKind.Undefined || parameters.ValueKind == JsonValueKind.Null)
        {
            return default!;
        }

        return parameters.Deserialize<T>(options) ?? default!;
    }

    /// <summary>
    /// 解析两个参数。支持数组形式（多参数场景）或单元素 + 默认值。
    /// </summary>
    /// <typeparam name="T1">第一个参数类型。</typeparam>
    /// <typeparam name="T2">第二个参数类型。</typeparam>
    /// <param name="parameters">前端传入的 JSON 元素。</param>
    /// <param name="options">JSON 序列化选项。</param>
    /// <returns>解析后的二元组。</returns>
    private static (T1, T2) ParseArgs2<T1, T2>(JsonElement parameters, JsonSerializerOptions options)
    {
        if (parameters.ValueKind == JsonValueKind.Array && parameters.GetArrayLength() >= 2)
        {
            var a1 = parameters[0].Deserialize<T1>(options) ?? default!;
            var a2 = parameters[1].Deserialize<T2>(options) ?? default!;
            return (a1, a2);
        }

        // 降级：单参数场景下尝试整体反序列化为 T1，T2 用默认值
        if (parameters.ValueKind != JsonValueKind.Undefined && parameters.ValueKind != JsonValueKind.Null)
        {
            var a1 = parameters.Deserialize<T1>(options) ?? default!;
            return (a1, default!);
        }

        return default!;
    }

    /// <summary>
    /// 解析三个参数。要求参数以 JSON 数组形式提供。
    /// </summary>
    private static (T1, T2, T3) ParseArgs3<T1, T2, T3>(JsonElement parameters, JsonSerializerOptions options)
    {
        if (parameters.ValueKind == JsonValueKind.Array)
        {
            var length = parameters.GetArrayLength();
            var a1 = length > 0 ? parameters[0].Deserialize<T1>(options) ?? default! : default!;
            var a2 = length > 1 ? parameters[1].Deserialize<T2>(options) ?? default! : default!;
            var a3 = length > 2 ? parameters[2].Deserialize<T3>(options) ?? default! : default!;
            return (a1, a2, a3);
        }

        return default!;
    }

    /// <summary>
    /// 解析四个参数。要求参数以 JSON 数组形式提供。
    /// </summary>
    private static (T1, T2, T3, T4) ParseArgs4<T1, T2, T3, T4>(JsonElement parameters, JsonSerializerOptions options)
    {
        if (parameters.ValueKind == JsonValueKind.Array)
        {
            var length = parameters.GetArrayLength();
            var a1 = length > 0 ? parameters[0].Deserialize<T1>(options) ?? default! : default!;
            var a2 = length > 1 ? parameters[1].Deserialize<T2>(options) ?? default! : default!;
            var a3 = length > 2 ? parameters[2].Deserialize<T3>(options) ?? default! : default!;
            var a4 = length > 3 ? parameters[3].Deserialize<T4>(options) ?? default! : default!;
            return (a1, a2, a3, a4);
        }

        return default!;
    }

    /// <summary>
    /// 解析七个参数。要求参数以 JSON 数组形式提供。
    /// 适配 <c>sqlite.select</c> 等多参数查询场景。
    /// </summary>
    private static (T1, T2, T3, T4, T5, T6, T7) ParseArgs7<T1, T2, T3, T4, T5, T6, T7>(
        JsonElement parameters,
        JsonSerializerOptions options)
    {
        if (parameters.ValueKind == JsonValueKind.Array)
        {
            var length = parameters.GetArrayLength();
            var a1 = length > 0 ? parameters[0].Deserialize<T1>(options) ?? default! : default!;
            var a2 = length > 1 ? parameters[1].Deserialize<T2>(options) ?? default! : default!;
            var a3 = length > 2 ? parameters[2].Deserialize<T3>(options) ?? default! : default!;
            var a4 = length > 3 ? parameters[3].Deserialize<T4>(options) ?? default! : default!;
            var a5 = length > 4 ? parameters[4].Deserialize<T5>(options) ?? default! : default!;
            var a6 = length > 5 ? parameters[5].Deserialize<T6>(options) ?? default! : default!;
            var a7 = length > 6 ? parameters[6].Deserialize<T7>(options) ?? default! : default!;
            return (a1, a2, a3, a4, a5, a6, a7);
        }

        return default!;
    }

    // ============================================================
    // 带命令安全声明的重载（SEC-H-001：MapCommand 路径的 capability / scope 接线）
    // ============================================================

    /// <summary>
    /// 注册无参数无返回值命令并指定命令安全声明（capability / IsPublic）。
    /// <para>仅设置 <see cref="CommandSecurity.IsPublic"/> 等价于 <c>CommandSecurity.Public()</c>；
    /// 仅设置 <see cref="CommandSecurity.RequiredCapabilities"/> 等价于 <c>CommandSecurity.Require(...)</c>。</para>
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="security">命令安全声明；为 null 时不附加任何安全元数据，行为同无 security 重载。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand(
        this CommandRegistry registry,
        string name,
        Action handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            handler();
            return Task.FromResult<object?>(null);
        }, System.Array.Empty<Type>(), security);
    }

    /// <summary>
    /// 注册单参数有返回值的命令并指定命令安全声明。
    /// <para>对应 FileSystemPlugin 等"参数即 scope 路径"的命令：通过 <see cref="CommandSecurity.WithScope"/>
    /// 声明参数 → 权限映射后，<see cref="CommandDispatcher"/> 直接从 JSON 参数按名取值做 Scope 校验（零反射）。</para>
    /// </summary>
    /// <typeparam name="T">参数类型。</typeparam>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="security">命令安全声明；为 null 时不附加任何安全元数据。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T, TResult> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            var result = handler(arg);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T) }, security);
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 的有返回值命令并指定命令安全声明。
    /// <para><b>修复（P1 缺陷）</b>：本重载与上方
    /// <see cref="MapCommand{T, TResult}(CommandRegistry, string, Func{T, TResult}, CommandSecurity?)"/> 并存。
    /// 缺失时，<c>Func&lt;ICommandContext, TResult&gt;</c> + <see cref="CommandSecurity"/> 的调用会被错误绑定到
    /// <c>MapCommand&lt;T, TResult&gt;</c>（把 <see cref="ICommandContext"/> 当作业务参数反序列化），
    /// 使 <c>handler</c> 收到 <c>null</c> 上下文——凡命令内使用 <c>ctx.Services</c> 者运行期
    /// <see cref="NullReferenceException"/>（mobile/camera/geolocation 等插件）。</para>
    /// </summary>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托；参数为运行时 <see cref="ICommandContext"/>。</param>
    /// <param name="security">命令安全声明；为 null 时不附加任何安全元数据。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, TResult> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var result = handler(ctx!);
            return Task.FromResult<object?>(result);
        }, System.Array.Empty<Type>(), security);
    }

    /// <summary>
    /// 注册无参数有返回值的命令并指定命令安全声明。
    /// </summary>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="security">命令安全声明；为 null 时不附加任何安全元数据。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<TResult>(
        this CommandRegistry registry,
        string name,
        Func<TResult> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var result = handler();
            return Task.FromResult<object?>(result);
        }, System.Array.Empty<Type>(), security);
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 的无返回值命令并指定命令安全声明。
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="security">命令安全声明；为 null 时不附加任何安全元数据。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand(
        this CommandRegistry registry,
        string name,
        Action<ICommandContext> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            handler(ctx!);
            return Task.FromResult<object?>(null);
        }, System.Array.Empty<Type>(), security);
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 的单参数有返回值的命令并指定命令安全声明。
    /// <para>对应 StorePlugin 等"从 ctx 取服务"的命令模式。</para>
    /// </summary>
    /// <typeparam name="T">参数类型。</typeparam>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">命令处理委托。</param>
    /// <param name="security">命令安全声明；为 null 时不附加任何安全元数据。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommand<T, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T, TResult> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            var result = handler(ctx!, arg);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T) }, security);
    }

    /// <summary>
    /// 注册异步命令（无业务参数）并指定命令安全声明。
    /// </summary>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <param name="security">命令安全声明；为 null 时不附加任何安全元数据。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<TResult>(
        this CommandRegistry registry,
        string name,
        Func<Task<TResult>> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var result = await handler().ConfigureAwait(false);
            return (object?)result;
        }, System.Array.Empty<Type>(), security);
    }

    /// <summary>
    /// 注册注入 <see cref="ICommandContext"/> 的单参数异步命令并指定命令安全声明。
    /// </summary>
    /// <typeparam name="T">参数类型。</typeparam>
    /// <param name="registry">命令注册表。</param>
    /// <param name="name">命令名称。</param>
    /// <param name="handler">异步命令处理委托。</param>
    /// <param name="security">命令安全声明；为 null 时不附加任何安全元数据。</param>
    /// <returns>命令注册表，用于链式调用。</returns>
    public static CommandRegistry MapCommandAsync<T>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T, Task> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, async (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            await handler(ctx!, arg).ConfigureAwait(false);
            return (object?)null;
        }, new[] { typeof(T) }, security);
    }

    // ============================================================
    // 补充安全重载（SEC-H-002：覆盖带 [ScopeParameter]/[RequireCapability] 方法组的常见签名）
    // ============================================================

    /// <summary>
    /// 注册单参数无返回值命令并指定命令安全声明（SEC-H-002）。
    /// </summary>
    public static CommandRegistry MapCommand<T>(
        this CommandRegistry registry,
        string name,
        Action<T> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            handler(arg);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T) }, security);
    }

    /// <summary>
    /// 注册双参数无返回值命令并指定命令安全声明（SEC-H-002）。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2>(
        this CommandRegistry registry,
        string name,
        Action<T1, T2> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            handler(a1, a2);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(T2) }, security);
    }

    /// <summary>
    /// 注册双参数（第二参数为 bool）无返回值命令并指定命令安全声明（SEC-H-002）。
    /// 适配 <c>fs.rmdir</c> 等场景。
    /// </summary>
    public static CommandRegistry MapCommand<T1>(
        this CommandRegistry registry,
        string name,
        Action<T1, bool> handler,
        CommandSecurity? security)
        where T1 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, b2) = ParseArgs2<T1, bool>(parameters, options);
            handler(a1, b2);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(bool) }, security);
    }

    /// <summary>
    /// 注册双参数 + <see cref="ICommandContext"/> 的有返回值命令并指定命令安全声明（SEC-H-002）。
    /// 适配 <c>shell.execute</c> 等带 <c>[ScopeParameter]</c> 参数的多参命令。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T1, T2, TResult> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            var result = handler(a1, a2);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T1), typeof(T2) }, security);
    }

    /// <summary>
    /// 注册单参数有返回值的异步命令并指定命令安全声明（SEC-H-002）。
    /// 适配 <c>http.get</c> 等带 <c>[ScopeParameter]</c> 参数的单参异步命令。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T, Task<TResult>> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            var result = await handler(arg).ConfigureAwait(false);
            return (object?)result;
        }, new[] { typeof(T) }, security);
    }

    /// <summary>
    /// 注册双参数无返回值的异步命令并指定命令安全声明（SEC-H-002）。
    /// 适配 <c>fs.writeAsync</c> 等带 <c>[ScopeParameter]</c> 参数的双参异步命令。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2>(
        this CommandRegistry registry,
        string name,
        Func<T1, T2, Task> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            await handler(a1, a2).ConfigureAwait(false);
            return (object?)null;
        }, new[] { typeof(T1), typeof(T2) }, security);
    }

    /// <summary>
    /// 注册双参数有返回值的异步命令并指定命令安全声明（SEC-H-002）。
    /// 适配 <c>shell.executeAsync</c>、<c>http.post</c> 等带 <c>[ScopeParameter]</c> 参数的多参异步命令。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T1, T2, Task<TResult>> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            var result = await handler(a1, a2).ConfigureAwait(false);
            return (object?)result;
        }, new[] { typeof(T1), typeof(T2) }, security);
    }

    /// <summary>
    /// 注册三参数无返回值命令并指定命令安全声明（R3-B 落地补齐）。
    /// 适配 host / store / Localhost 等 3 参数 Action 的命令（无 security 重载会强制走 params string[] 而非 CommandSecurity）。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, T3>(
        this CommandRegistry registry,
        string name,
        Action<T1, T2, T3> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, a2, a3) = ParseArgs3<T1, T2, T3>(parameters, options);
            handler(a1, a2, a3);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(T2), typeof(T3) }, security);
    }

    /// <summary>
    /// 注册四参数无返回值命令并指定命令安全声明（R3-B 落地补齐）。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, T3, T4>(
        this CommandRegistry registry,
        string name,
        Action<T1, T2, T3, T4> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, a2, a3, a4) = ParseArgs4<T1, T2, T3, T4>(parameters, options);
            handler(a1, a2, a3, a4);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(T2), typeof(T3), typeof(T4) }, security);
    }


    /// <summary>
    /// 注册注入 ICommandContext 的单参数无返回值命令并指定命令安全声明（R3-B 落地补齐）。
    /// 适配 window-state 等 ctx+arg 命令。
    /// </summary>
    public static CommandRegistry MapCommand<T>(
        this CommandRegistry registry,
        string name,
        Action<ICommandContext, T> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            handler(ctx!, arg);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T) }, security);
    }

    /// <summary>
    /// 注册注入 ICommandContext 的双参数无返回值命令并指定命令安全声明（R3-B 落地补齐）。
    /// 适配 shell 等 ctx+arg1+arg2 命令。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2>(
        this CommandRegistry registry,
        string name,
        Action<ICommandContext, T1, T2> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            handler(ctx!, a1, a2);
            return Task.FromResult<object?>(null);
        }, new[] { typeof(T1), typeof(T2) }, security);
    }

    /// <summary>
    /// 注册三参数有返回值命令并指定命令安全声明（R3-B 落地补齐）。
    /// </summary>
    public static CommandRegistry MapCommand<T1, T2, T3, TResult>(
        this CommandRegistry registry,
        string name,
        Func<T1, T2, T3, TResult> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, (instance, parameters, ctx) =>
        {
            var (a1, a2, a3) = ParseArgs3<T1, T2, T3>(parameters, options);
            var result = handler(a1, a2, a3);
            return Task.FromResult<object?>(result);
        }, new[] { typeof(T1), typeof(T2), typeof(T3) }, security);
    }

    /// <summary>
    /// 注册三参数异步无返回值命令并指定命令安全声明（R3-B 落地补齐）。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, T3>(
        this CommandRegistry registry,
        string name,
        Func<T1, T2, T3, Task> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.Register(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2, a3) = ParseArgs3<T1, T2, T3>(parameters, options);
            await handler(a1, a2, a3).ConfigureAwait(false);
            return null;
        }, new[] { typeof(T1), typeof(T2), typeof(T3) }, security);
    }

    /// <summary>
    /// R3-B 补齐：ctx 异步返回值（适配 dialog.confirm 等）。
    /// </summary>
    public static CommandRegistry MapCommandAsync<TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, Task<TResult>> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var result = await handler(ctx!).ConfigureAwait(false);
            return (object?)result;
        }, System.Array.Empty<Type>(), security);
    }

    /// <summary>
    /// R3-B 补齐：ctx + 1 业务参数 异步返回值。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T, Task<TResult>> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var arg = Deserialize<T>(parameters, options);
            var result = await handler(ctx!, arg).ConfigureAwait(false);
            return (object?)result;
        }, new[] { typeof(T) }, security);
    }

    /// <summary>
    /// R3-B 补齐：ctx + 2 业务参数 异步返回值。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, Task<TResult>> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2) = ParseArgs2<T1, T2>(parameters, options);
            var result = await handler(ctx!, a1, a2).ConfigureAwait(false);
            return (object?)result;
        }, new[] { typeof(T1), typeof(T2) }, security);
    }

    /// <summary>
    /// R3-B 补齐：ctx + 3 业务参数 异步返回值（适配 dialog.openFile / sqlite.delete 等）。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, T3, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, T3, Task<TResult>> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2, a3) = ParseArgs3<T1, T2, T3>(parameters, options);
            var result = await handler(ctx!, a1, a2, a3).ConfigureAwait(false);
            return (object?)result;
        }, new[] { typeof(T1), typeof(T2), typeof(T3) }, security);
    }

    /// <summary>
    /// R3-B 补齐：ctx + 4 业务参数 异步返回值（适配 dialog.saveFile / sqlite.update 等）。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, T3, T4, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, T3, T4, Task<TResult>> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2, a3, a4) = ParseArgs4<T1, T2, T3, T4>(parameters, options);
            var result = await handler(ctx!, a1, a2, a3, a4).ConfigureAwait(false);
            return (object?)result;
        }, new[] { typeof(T1), typeof(T2), typeof(T3), typeof(T4) }, security);
    }

    /// <summary>
    /// R3-B 补齐：ctx + 7 业务参数 异步返回值（适配 sqlite.select）。
    /// </summary>
    public static CommandRegistry MapCommandAsync<T1, T2, T3, T4, T5, T6, T7, TResult>(
        this CommandRegistry registry,
        string name,
        Func<ICommandContext, T1, T2, T3, T4, T5, T6, T7, Task<TResult>> handler,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = _jsonOptions;
        return registry.RegisterResult<TResult>(name, async (instance, parameters, ctx) =>
        {
            var (a1, a2, a3, a4, a5, a6, a7) = ParseArgs7<T1, T2, T3, T4, T5, T6, T7>(parameters, options);
            var result = await handler(ctx!, a1, a2, a3, a4, a5, a6, a7).ConfigureAwait(false);
            return (object?)result;
        }, new[] { typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6), typeof(T7) }, security);
    }
}
