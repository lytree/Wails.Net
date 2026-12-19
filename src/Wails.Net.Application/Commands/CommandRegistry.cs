using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Wails.Net.Application.Commands;

/// <summary>
/// 命令注册表，存储命令名到调用器的映射。
/// 作为 <see cref="Bindings.BindingManager"/> 的现代替代方案，
/// 提供类似 ASP.NET Core Minimal API 的命令注册方式。
/// <para>
/// 注册时直接接收 <see cref="CompiledCommandInvoker"/> 委托（由 <see cref="MapCommandExtensions"/>
/// 在编译期通过强类型泛型重载构建），运行时零反射调用，遵循 AGENTS.md §3.4 禁令。
/// </para>
/// </summary>
public sealed class CommandRegistry
{
    /// <summary>
    /// 命令名到条目的并发字典。
    /// </summary>
    private readonly ConcurrentDictionary<string, CommandEntry> _commands = new();

    /// <summary>
    /// 当前插件注册作用域。由 <see cref="Plugins.PluginManager"/> 在调用单个插件的
    /// <c>Configure</c> 前后设置/清空，使该插件注册的命令自动带上归属插件名，
    /// 供 <see cref="Manifests.ManifestGenerator.GeneratePluginsManifest"/> 按插件分组。
    /// <para>
    /// 注册是 Host 构建期的单线程顺序行为，故使用普通字段而非 <see cref="ThreadStaticAttribute"/>；
    /// 多插件共享同一 <see cref="CommandRegistry"/> 实例，作用域只影响注册瞬间。
    /// </para>
    /// </summary>
    internal string? CurrentPluginScope { get; set; }

    /// <summary>
    /// 已注册的命令数量。
    /// </summary>
    public int Count => _commands.Count;

    // 注册时保留泛型签名，生成清单时无需反射分析委托。
    internal CommandRegistry RegisterResult<TResult>(
        string name, CompiledCommandInvoker invoker, IReadOnlyList<Type>? parameterTypes = null,
        CommandSecurity? security = null, string[]? requiredCapabilities = null)
    {
        _commands[name] = new CommandEntry(name, null, invoker,
            security?.RequiredCapabilities ?? requiredCapabilities ?? [],
            parameterTypes ?? [], security, CurrentPluginScope)
        {
            ResultType = typeof(TResult)
        };
        return this;
    }

    /// <summary>
    /// 注册命令。
    /// </summary>
    /// <param name="name">命令名称。</param>
    /// <param name="invoker">编译期构建的强类型调用器委托（由 <see cref="MapCommandExtensions"/> 创建）。</param>
    /// <returns>当前注册表实例，用于链式调用。</returns>
    public CommandRegistry Register(string name, CompiledCommandInvoker invoker)
    {
        ArgumentNullException.ThrowIfNull(invoker);
        _commands[name] = new CommandEntry(name, Instance: null, invoker, RequiredCapabilities: [], ParameterTypes: [], PluginName: CurrentPluginScope);
        return this;
    }

    /// <summary>
    /// 注册命令并指定所需能力列表。
    /// 调度时 <see cref="CommandDispatcher"/> 会校验所有所需能力是否已授权。
    /// </summary>
    /// <param name="name">命令名称。</param>
    /// <param name="invoker">编译期构建的强类型调用器委托（由 <see cref="MapCommandExtensions"/> 创建）。</param>
    /// <param name="requiredCapabilities">所需能力标识列表（如 <c>fs:allow-read</c>）。</param>
    /// <returns>当前注册表实例，用于链式调用。</returns>
    public CommandRegistry Register(string name, CompiledCommandInvoker invoker, params string[] requiredCapabilities)
    {
        ArgumentNullException.ThrowIfNull(invoker);
        _commands[name] = new CommandEntry(name, Instance: null, invoker, requiredCapabilities, ParameterTypes: [], PluginName: CurrentPluginScope);
        return this;
    }

    /// <summary>
    /// 注册命令并指定业务参数类型与所需能力列表（P2-1 命令签名元数据）。
    /// <para>
    /// <paramref name="parameterTypes"/> 记录命令的业务参数类型（已排除
    /// <see cref="ICommandContext"/> / <see cref="CancellationToken"/> / <see cref="IServiceProvider"/>
    /// 等运行时注入的特殊参数），供 <see cref="Manifests.ManifestGenerator"/> 生成
    /// commands.manifest.json 时输出参数 TS 类型，驱动前端 TypeScript wrapper 生成。
    /// </para>
    /// </summary>
    /// <param name="name">命令名称。</param>
    /// <param name="invoker">编译期构建的强类型调用器委托（由 <see cref="MapCommandExtensions"/> 创建）。</param>
    /// <param name="parameterTypes">业务参数类型列表；无业务参数时传空数组。</param>
    /// <param name="requiredCapabilities">所需能力标识列表（如 <c>fs:allow-read</c>）。</param>
    /// <returns>当前注册表实例，用于链式调用。</returns>
    public CommandRegistry Register(
        string name,
        CompiledCommandInvoker invoker,
        IReadOnlyList<Type> parameterTypes,
        params string[] requiredCapabilities)
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentNullException.ThrowIfNull(parameterTypes);
        _commands[name] = new CommandEntry(name, Instance: null, invoker, requiredCapabilities, parameterTypes, PluginName: CurrentPluginScope);
        return this;
    }

    /// <summary>
    /// 注册命令并指定业务参数类型与命令安全声明（SEC-H-001 MapCommand 路径的 capability / scope 接线）。
    /// <para>
    /// <paramref name="security"/> 为 null 时与 <see cref="Register(string, CompiledCommandInvoker, IReadOnlyList{Type}, string[])"/>
    /// 等价，行为兼容。设置后 <see cref="CommandDispatcher"/> 会从 <c>security.RequiredCapabilities</c>
    /// 收集能力、从 <c>security.ScopeMappings</c> 提取 Scope 值，覆盖 SEC-H-001 阶段一所修复的"声明与执行两张皮"。
    /// </para>
    /// </summary>
    /// <param name="name">命令名称。</param>
    /// <param name="invoker">编译期构建的强类型调用器委托。</param>
    /// <param name="parameterTypes">业务参数类型列表；无业务参数时传空数组。</param>
    /// <param name="security">命令安全声明；为 null 时完全走旧路径。</param>
    /// <returns>当前注册表实例，用于链式调用。</returns>
    public CommandRegistry Register(
        string name,
        CompiledCommandInvoker invoker,
        IReadOnlyList<Type> parameterTypes,
        CommandSecurity? security)
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentNullException.ThrowIfNull(parameterTypes);
        var mergedCaps = security?.RequiredCapabilities ?? System.Array.Empty<string>();
        _commands[name] = new CommandEntry(
            name,
            Instance: null,
            invoker,
            mergedCaps,
            parameterTypes,
            security,
            PluginName: CurrentPluginScope);
        return this;
    }

    /// <summary>
    /// 注册命令容器（标记了 <see cref="DesktopCommandAttribute"/> 的类）。
    /// </summary>
    /// <param name="instance">命令容器实例。</param>
    /// <remarks>
    /// 此方法已弃用并禁止使用。原实现依赖运行时反射枚举类型方法（<c>Type.GetMethods</c>），
    /// 违反 AGENTS.md §3.4 "禁止使用反射获取对应方法" 的禁令。
    /// 请改用 <see cref="CommandAttribute"/> 配合 <c>Wails.Net.SourceGenerators.BindingSourceGenerator</c>，
    /// 在编译期通过 <c>[ModuleInitializer]</c> 调用
    /// <see cref="Bindings.GeneratedBindingRegistry.Register"/> 注册强类型调用器。
    /// </remarks>
    /// <exception cref="NotSupportedException">始终抛出。原反射实现已移除，遵循 AGENTS.md §3.4 禁令。</exception>
    [Obsolete("此方法已弃用并禁止使用。原反射实现已移除（遵循 AGENTS.md §3.4）。请使用 [Command] 特性配合源生成器在编译期注册。")]
    public void RegisterCommands(object instance)
    {
        throw new NotSupportedException(
            "RegisterCommands 已弃用并禁止使用。原反射实现已移除（遵循 AGENTS.md §3.4 禁令）。" +
            "请使用 [Command] 特性配合 Wails.Net.SourceGenerators.BindingSourceGenerator 在编译期注册调用器。");
    }

    /// <summary>
    /// 从程序集扫描并注册所有标记 <see cref="DesktopCommandAttribute"/> 的类。
    /// 实例通过 <see cref="ActivatorUtilities"/> 创建，支持构造函数依赖注入。
    /// </summary>
    /// <param name="assembly">已弃用参数，仅用于向后兼容签名。</param>
    /// <param name="services">DI 服务容器，用于创建实例。</param>
    /// <remarks>
    /// 此方法已弃用并禁止使用。原实现依赖运行时反射扫描程序集类型（<c>Assembly.GetTypes</c>），
    /// 违反 AGENTS.md §3.4 "禁止使用反射获取对应方法" 的禁令。
    /// 请改用 <see cref="CommandAttribute"/> 配合源生成器在编译期注册。
    /// </remarks>
    /// <exception cref="NotSupportedException">始终抛出。原反射实现已移除，遵循 AGENTS.md §3.4 禁令。</exception>
    [Obsolete("此方法已弃用并禁止使用。原反射实现已移除（遵循 AGENTS.md §3.4）。请使用 [Command] 特性配合源生成器在编译期注册。")]
    public void RegisterFromAssembly(object? assembly, IServiceProvider services)
    {
        throw new NotSupportedException(
            "RegisterFromAssembly 已弃用并禁止使用。原反射实现已移除（遵循 AGENTS.md §3.4 禁令）。" +
            "请使用 [Command] 特性配合 Wails.Net.SourceGenerators.BindingSourceGenerator 在编译期注册调用器。");
    }

    /// <summary>
    /// 查找命令。
    /// </summary>
    /// <param name="name">命令名称。</param>
    /// <returns>命令条目，若未找到则返回 null。</returns>
    public CommandEntry? Find(string name)
    {
        return _commands.TryGetValue(name, out var entry) ? entry : null;
    }

    /// <summary>
    /// 获取所有已注册的命令名。
    /// </summary>
    /// <returns>命令名集合。</returns>
    public IEnumerable<string> GetCommandNames() => _commands.Keys;

    /// <summary>列出严格模式下因缺少安全声明而无法调用的命令，供插件权限审计使用。</summary>
    public IReadOnlyList<string> GetCommandsWithoutSecurityDeclaration() =>
        _commands.Values.Where(entry => !entry.HasSecurityDeclaration)
            .Select(entry => entry.Name).Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// 命令条目，记录命令名、调用器委托、业务参数类型和所需能力列表。
    /// <see cref="Invoker"/> 为编译期构建的强类型委托（由 <see cref="MapCommandExtensions"/> 闭包捕获目标实例），
    /// 运行时零反射调用。
    /// <see cref="ParameterTypes"/> 记录业务参数类型（排除运行时注入的特殊参数），
    /// 供 manifest 生成与 TypeScript wrapper 生成使用（P2-1）。
    /// <see cref="RequiredCapabilities"/> 记录命令所需的能力标识列表，
    /// 调度时由 <see cref="CommandDispatcher"/> 校验是否已授权。
    /// </summary>
    /// <param name="Name">命令名称。</param>
    /// <param name="Instance">命令所属实例。为 null 表示委托已闭包捕获目标实例（默认场景）。</param>
    /// <param name="Invoker">编译期构建的强类型调用器委托。</param>
    /// <param name="RequiredCapabilities">所需能力标识列表（如 <c>fs:allow-read</c>），为空表示无特殊要求。</param>
    /// <param name="ParameterTypes">业务参数类型列表；为空表示无业务参数。</param>
    /// <param name="Security">命令安全声明（capability 与 Scope 映射）；为 null 表示未显式声明。</param>
    /// <param name="PluginName">注册该命令的插件名（插件注册作用域内自动填充）；非插件注册为 null。</param>
    public sealed record CommandEntry(
        string Name,
        object? Instance,
        CompiledCommandInvoker? Invoker,
        IReadOnlyList<string> RequiredCapabilities,
        IReadOnlyList<Type>? ParameterTypes = null,
        CommandSecurity? Security = null,
        string? PluginName = null)
    {
        internal Type? ResultType { get; init; }
        internal bool HasSecurityDeclaration => Security is not null || RequiredCapabilities.Count > 0;

        /// <summary>
        /// 业务参数类型列表；<see cref="ParameterTypes"/> 为 null 时返回空列表。
        /// </summary>
        public IReadOnlyList<Type> EffectiveParameterTypes => ParameterTypes ?? [];
    }
}
