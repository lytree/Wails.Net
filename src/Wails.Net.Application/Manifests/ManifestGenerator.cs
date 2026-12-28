using System.Text.Json;
using Wails.Net.Application.Commands;
using Wails.Net.Application.Plugins;
using Wails.Net.Application.Security;

namespace Wails.Net.Application.Manifests;

/// <summary>
/// 命令清单条目，记录单个命令的元数据。
/// 对应审计 P1-2：以命令 manifest 为机器可读的单一来源，统一驱动前端 TypeScript
/// wrapper 生成、插件文档命令表与 capability 默认权限清单，消除前后端 API 漂移。
/// </summary>
/// <param name="Name">命令名称（前端调用名，如 <c>fs.readFile</c>）。</param>
/// <param name="RequiredCapabilities">命令所需能力标识列表；空表示无权限要求（匿名命令）。</param>
/// <param name="Anonymous">是否为匿名命令（无需 capability 覆盖）。<see cref="RequiredCapabilities"/> 为空时为 true。</param>
/// <param name="Parameters">业务参数类型声明列表（TypeScript 类型，如 <c>path: string</c>）；无业务参数时为空。</param>
public sealed record CommandManifestEntry(
    string Name,
    IReadOnlyList<string> RequiredCapabilities,
    bool Anonymous,
    IReadOnlyList<string> Parameters)
{
    /// <summary>命令注册时的插件名称。应用直接注册的命令为空。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginName { get; init; }

    /// <summary>可从命令泛型签名确定的 TypeScript 返回类型，旧清单缺省时使用 unknown。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReturnType { get; init; }
}

/// <summary>
/// 能力清单条目，记录单个 capability 声明的元数据。
/// </summary>
/// <param name="Identifier">能力标识符（如 <c>main-capability</c>）。</param>
/// <param name="Permissions">能力包含的权限标识列表（含可能的 <c>!</c> 前缀显式拒绝）。</param>
/// <param name="Windows">应用此能力的窗口名称列表。</param>
/// <param name="Remote">远程来源 URL 模式列表。</param>
/// <param name="Platforms">平台过滤列表。</param>
public sealed record CapabilityManifestEntry(
    string Identifier,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Windows,
    IReadOnlyList<string> Remote,
    IReadOnlyList<string> Platforms);

/// <summary>
/// 命令清单（commands.manifest.json）。
/// </summary>
/// <param name="Version">清单版本号。</param>
/// <param name="GeneratedAt">生成时间（UTC）。</param>
/// <param name="Commands">命令条目列表。</param>
public sealed record CommandsManifest(
    string Version,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<CommandManifestEntry> Commands)
{
    /// <summary>编译期收集的 Wails v3 KnownEvents 事件名，兼容不带事件的旧清单。</summary>
    public IReadOnlyList<string> Events { get; init; } = [];
}

/// <summary>
/// 能力清单（capabilities.manifest.json）。
/// </summary>
/// <param name="Version">清单版本号。</param>
/// <param name="GeneratedAt">生成时间（UTC）。</param>
/// <param name="Capabilities">能力条目列表。</param>
public sealed record CapabilitiesManifest(
    string Version,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<CapabilityManifestEntry> Capabilities);

/// <summary>
/// 插件清单条目，记录单个插件包的元数据。
/// </summary>
/// <param name="Name">插件名称（如 <c>Wails.Net.Plugins.Fs</c> 对应 <c>fs</c>）。</param>
/// <param name="TypeName">插件类型全名（如 <c>Wails.Net.Plugins.Fs.FsPlugin</c>）。</param>
/// <param name="Commands">该插件注册的命令名列表。</param>
/// <param name="PermissionSets">该插件声明的权限集标识列表。</param>
public sealed record PluginManifestEntry(
    string Name,
    string TypeName,
    IReadOnlyList<string> Commands,
    IReadOnlyList<string> PermissionSets);

/// <summary>
/// 插件清单（plugins.manifest.json）。
/// </summary>
/// <param name="Version">清单版本号。</param>
/// <param name="GeneratedAt">生成时间（UTC）。</param>
/// <param name="Plugins">插件条目列表。</param>
public sealed record PluginsManifest(
    string Version,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<PluginManifestEntry> Plugins);

/// <summary>
/// 清单生成器（审计 P1-2 落地）。
/// <para>
/// 从 <see cref="CommandRegistry"/>（命令注册结果）与 capability 声明生成机器可读清单，
/// 并支持"敏感命令必须被 capability 覆盖"的一致性校验，供测试、文档与前端 API
/// 生成统一消费。纯数据序列化，零反射（遵循 AGENTS.md §3.4）。
/// </para>
/// </summary>
public static class ManifestGenerator
{
    /// <summary>清单版本号。</summary>
    public const string ManifestVersion = "1";

    /// <summary>
    /// 命令清单 JSON 文件名（<c>commands.manifest.json</c>）。
    /// 应用侧导出与 CLI 生成统一使用此文件名（P2-1 收尾）。
    /// </summary>
    public const string ManifestFileName = "commands.manifest.json";

    /// <summary>
    /// 插件清单 JSON 文件名（<c>plugins.manifest.json</c>，C-1 审计项）。
    /// 应用侧导出与 CLI 消费统一使用此文件名。
    /// </summary>
    public const string PluginsManifestFileName = "plugins.manifest.json";

    /// <summary>
    /// 从命令注册表生成命令清单。
    /// 命令按名称序排列；<see cref="CommandManifestEntry.Anonymous"/> 由
    /// <see cref="CommandRegistry.CommandEntry.RequiredCapabilities"/> 是否为空推导；
    /// <see cref="CommandManifestEntry.Parameters"/> 由命令的业务参数类型（P2-1 签名元数据）映射为
    /// TypeScript 类型声明（如 <c>path: string</c>）。
    /// </summary>
    /// <param name="registry">命令注册表（已由插件填充）。</param>
    /// <returns>命令清单。</returns>
    public static CommandsManifest GenerateCommandsManifest(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        var entries = registry.GetCommandNames()
            .OrderBy(name => name, StringComparer.Ordinal)
            .Select(name =>
            {
                var entry = registry.Find(name);
                var required = entry?.RequiredCapabilities ?? [];
                var parameters = (entry?.EffectiveParameterTypes ?? [])
                    .Select((type, index) => $"{ToParameterName(index)}: {TypeToTypeScript(type)}")
                    .ToArray();
                return new CommandManifestEntry(name, required, Anonymous: required.Count == 0, parameters)
                {
                    PluginName = entry?.PluginName,
                    ReturnType = ResolveResultType(entry?.ResultType)
                };
            })
            .ToArray();

        return new CommandsManifest(ManifestVersion, DateTimeOffset.UtcNow, entries)
        {
            Events = Wails.Net.Events.GeneratedEventsMetadata.KnownEvents.Select(field => field.Value)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
        };
    }

    private static string? ResolveResultType(Type? type)
    {
        if (type is null)
        {
            return null;
        }

        var value = Nullable.GetUnderlyingType(type) ?? type;
        var mapped = MapType(value, true);
        return mapped == "object" ? null : value == type ? mapped : $"{mapped} | null";
    }

    /// <summary>
    /// 将 .NET 类型映射为 TypeScript 类型（P2-1）。
    /// 基础映射：字符串/字符→string、整数/浮点/十进制→number、布尔→boolean、
    /// 枚举输入允许字符串和数值，Guid/DateTime/TimeSpan 与字节数组映射为 string。
    /// 集合和字典递归映射，DTO 优先使用命令源生成器提供的结构。
    /// </summary>
    /// <param name="type">.NET 类型。</param>
    /// <returns>TypeScript 类型字符串。</returns>
    public static string TypeToTypeScript(Type type) => MapType(type, false);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, (string Input, string Output)> Shapes = new();

    /// <summary>供命令源生成器注册 DTO 的输入和输出 JSON 结构，避免运行时枚举成员。</summary>
    public static void RegisterCommandType(Type type, string input, string output) =>
        Shapes.TryAdd(type, (input, output));

    private static string MapType(Type type, bool result, int depth = 0)
    {
        ArgumentNullException.ThrowIfNull(type);
        // 自定义集合可能实现 IEnumerable<Self>，避免递归展开无穷类型。
        if (depth >= 8) return "unknown";
        if (Shapes.TryGetValue(type, out var shape)) return result ? shape.Output : shape.Input;

        // 可空值类型剥壳：Nullable<T> → T
        var underlying = Nullable.GetUnderlyingType(type);
        if (underlying is not null)
        {
            return MapType(underlying, result, depth + 1) + " | null";
        }

        if (type == typeof(string) || type == typeof(char))
        {
            return "string";
        }

        if (type == typeof(bool))
        {
            return "boolean";
        }

        if (type == typeof(byte) || type == typeof(sbyte) ||
            type == typeof(short) || type == typeof(ushort) ||
            type == typeof(int) || type == typeof(uint) ||
            type == typeof(long) || type == typeof(ulong) ||
            type == typeof(float) || type == typeof(double) ||
            type == typeof(decimal))
        {
            return "number";
        }

        if (type == typeof(Guid) || type == typeof(DateTime) || type == typeof(DateTimeOffset) ||
            type == typeof(TimeSpan))
        {
            return "string";
        }

        if (type.IsEnum)
        {
            return result ? "number" : "string | number";
        }

        if (type.IsArray)
        {
            if (type == typeof(byte[])) return "string";
            return ArrayType(MapType(type.GetElementType()!, result, depth + 1));
        }

        // 常见集合类型 → 数组（IEnumerable<T>、List<T>、IReadOnlyList<T> 等）
        var contracts = type.GetInterfaces().Prepend(type).Where(t => t.IsGenericType).ToArray();
        var map = contracts.FirstOrDefault(t => t.GetGenericTypeDefinition() == typeof(IDictionary<,>)
            || t.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));
        if (map is not null) return $"Record<string, {MapType(map.GetGenericArguments()[1], result, depth + 1)}>";
        var sequence = contracts.FirstOrDefault(t => t.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        if (sequence is not null)
        {
            return ArrayType(MapType(sequence.GetGenericArguments()[0], result, depth + 1));
        }

        return "object";
    }

    private static string ArrayType(string element) => element.Contains('|') ? $"({element})[]" : $"{element}[]";

    /// <summary>
    /// 生成业务参数的 TypeScript 参数名（arg0/arg1…，与前端按位置传参的语义一致）。
    /// </summary>
    /// <param name="index">参数位置。</param>
    /// <returns>参数名。</returns>
    private static string ToParameterName(int index) => $"arg{index}";

    /// <summary>
    /// 从 capability 声明列表生成能力清单。
    /// 能力按标识符序排列。
    /// </summary>
    /// <param name="capabilities">能力声明列表（可来自 <see cref="CapabilityFileLoader.LoadFromDirectory"/>）。</param>
    /// <returns>能力清单。</returns>
    public static CapabilitiesManifest GenerateCapabilitiesManifest(IEnumerable<Capability> capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);

        var entries = capabilities
            .OrderBy(c => c.Identifier, StringComparer.Ordinal)
            .Select(c => new CapabilityManifestEntry(
                c.Identifier,
                c.Permissions.ToArray(),
                c.Windows.ToArray(),
                c.Remote.ToArray(),
                c.Platforms.ToArray()))
            .ToArray();

        return new CapabilitiesManifest(ManifestVersion, DateTimeOffset.UtcNow, entries);
    }

    /// <summary>
    /// 生成命令清单 JSON（commands.manifest.json 格式）。
    /// 使用源生成序列化器（NativeAOT 兼容，P2-4）。
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <returns>缩进格式的 JSON 字符串。</returns>
    public static string GenerateCommandsManifestJson(CommandRegistry registry)
        => JsonSerializer.Serialize(GenerateCommandsManifest(registry), ManifestsJsonSerializerContext.Default.CommandsManifest);

    /// <summary>
    /// 序列化已生成的命令清单为 JSON（commands.manifest.json 格式，P2-1 收尾）。
    /// 与 <see cref="GenerateCommandsManifestJson(CommandRegistry)"/> 的序列化格式一致，
    /// 用于应用侧导出已构建的清单（如 <see cref="Hosting.DesktopApplication.WriteCommandsManifestToDirectory"/>）。
    /// 使用源生成序列化器（NativeAOT 兼容，P2-4）。
    /// </summary>
    /// <param name="manifest">已生成的命令清单。</param>
    /// <returns>缩进格式的 JSON 字符串。</returns>
    public static string GenerateCommandsManifestJson(CommandsManifest manifest)
        => JsonSerializer.Serialize(manifest, ManifestsJsonSerializerContext.Default.CommandsManifest);

    /// <summary>
    /// 生成能力清单 JSON（capabilities.manifest.json 格式）。
    /// 使用源生成序列化器（NativeAOT 兼容，P2-4）。
    /// </summary>
    /// <param name="capabilities">能力声明列表。</param>
    /// <returns>缩进格式的 JSON 字符串。</returns>
    public static string GenerateCapabilitiesManifestJson(IEnumerable<Capability> capabilities)
        => JsonSerializer.Serialize(GenerateCapabilitiesManifest(capabilities), ManifestsJsonSerializerContext.Default.CapabilitiesManifest);

    /// <summary>
    /// 从已注册插件列表生成插件清单。
    /// 插件按名称序排列；记录插件名称、类型全名、该插件注册的命令与声明的权限集
    /// （C-1 审计项：插件包元数据机器可读化；SEC-H-003：插件级安全清单）。
    /// <para>
    /// 命令与权限集的归属由注册作用域记录（<see cref="CommandRegistry.CommandEntry.PluginName"/> /
    /// <see cref="PermissionSet.OwnerPlugin"/>），不使用命令名前缀推导——插件名与命令/权限前缀
    /// 不总一致（如 <c>filesystem</c> 插件注册 <c>fs.*</c> 命令与 <c>fs:default</c> 权限集）。
    /// </para>
    /// <para>
    /// 未传 <paramref name="commandRegistry"/> / <paramref name="permissionSets"/> 时，
    /// 对应列表为空数组，行为与旧签名一致（向后兼容）。
    /// </para>
    /// </summary>
    /// <param name="plugins">已注册的插件实例列表（可由 <see cref="PluginManager.Plugins"/> 提供）。</param>
    /// <param name="commandRegistry">命令注册表；提供时按插件分组输出 <c>Commands</c>。</param>
    /// <param name="permissionSets">已注册权限集；提供时按插件分组输出 <c>PermissionSets</c>。</param>
    /// <returns>插件清单。</returns>
    public static PluginsManifest GeneratePluginsManifest(
        IEnumerable<IPlugin> plugins,
        CommandRegistry? commandRegistry = null,
        IReadOnlyCollection<PermissionSet>? permissionSets = null)
    {
        ArgumentNullException.ThrowIfNull(plugins);

        var commandsByPlugin = GroupCommandsByPlugin(commandRegistry);
        var permissionSetsByPlugin = GroupPermissionSetsByPlugin(permissionSets);

        var entries = plugins
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new PluginManifestEntry(
                p.Name,
                p.GetType().FullName ?? p.GetType().Name,
                Commands: commandsByPlugin.TryGetValue(p.Name, out var commands) ? commands : [],
                PermissionSets: permissionSetsByPlugin.TryGetValue(p.Name, out var sets) ? sets : []))
            .ToArray();

        return new PluginsManifest(ManifestVersion, DateTimeOffset.UtcNow, entries);
    }

    /// <summary>
    /// 按归属插件分组命令名（插件名 → 排序后的命令名列表）。
    /// 未记录归属的命令（应用自身注册）不进入任何插件分组。
    /// </summary>
    private static Dictionary<string, IReadOnlyList<string>> GroupCommandsByPlugin(CommandRegistry? registry)
    {
        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (registry is null)
        {
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        foreach (var name in registry.GetCommandNames())
        {
            if (registry.Find(name) is not { PluginName: { Length: > 0 } owner })
            {
                continue;
            }

            if (!grouped.TryGetValue(owner, out var list))
            {
                list = [];
                grouped[owner] = list;
            }

            list.Add(name);
        }

        return grouped.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value.OrderBy(n => n, StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal);
    }

    /// <summary>
    /// 按归属插件分组权限集标识（插件名 → 排序后的权限集标识列表）。
    /// 未记录归属的权限集（应用自身声明）不进入任何插件分组。
    /// </summary>
    private static Dictionary<string, IReadOnlyList<string>> GroupPermissionSetsByPlugin(
        IReadOnlyCollection<PermissionSet>? permissionSets)
    {
        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (permissionSets is null)
        {
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        foreach (var set in permissionSets)
        {
            if (set.OwnerPlugin is not { Length: > 0 } owner)
            {
                continue;
            }

            if (!grouped.TryGetValue(owner, out var list))
            {
                list = [];
                grouped[owner] = list;
            }

            list.Add(set.Identifier);
        }

        return grouped.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value.OrderBy(n => n, StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal);
    }

    /// <summary>
    /// 生成插件清单 JSON（plugins.manifest.json 格式）。
    /// 使用源生成序列化器（NativeAOT 兼容，P2-4）。
    /// </summary>
    /// <param name="plugins">已注册的插件实例列表。</param>
    /// <param name="commandRegistry">命令注册表；提供时按插件分组输出 <c>Commands</c>。</param>
    /// <param name="permissionSets">已注册权限集；提供时按插件分组输出 <c>PermissionSets</c>。</param>
    /// <returns>缩进格式的 JSON 字符串。</returns>
    public static string GeneratePluginsManifestJson(
        IEnumerable<IPlugin> plugins,
        CommandRegistry? commandRegistry = null,
        IReadOnlyCollection<PermissionSet>? permissionSets = null)
        => JsonSerializer.Serialize(
            GeneratePluginsManifest(plugins, commandRegistry, permissionSets),
            ManifestsJsonSerializerContext.Default.PluginsManifest);

    /// <summary>
    /// 序列化已生成的插件清单为 JSON（plugins.manifest.json 格式，C-1 收尾）。
    /// 与 <see cref="GeneratePluginsManifestJson(IEnumerable{IPlugin})"/> 的序列化格式一致，
    /// 用于应用侧导出已构建的清单（如 <see cref="Hosting.DesktopApplication.WritePluginsManifestToDirectory"/>）。
    /// 使用源生成序列化器（NativeAOT 兼容，P2-4）。
    /// </summary>
    /// <param name="manifest">已生成的插件清单。</param>
    /// <returns>缩进格式的 JSON 字符串。</returns>
    public static string GeneratePluginsManifestJson(PluginsManifest manifest)
        => JsonSerializer.Serialize(manifest, ManifestsJsonSerializerContext.Default.PluginsManifest);

    /// <summary>
    /// 校验命令所需能力是否被 capability 声明覆盖（P1-2 一致性检查）。
    /// <para>
    /// 规则：
    /// <list type="bullet">
    /// <item>所有注册命令的 <see cref="CommandRegistry.CommandEntry.RequiredCapabilities"/>
    /// 必须出现在至少一个 capability 的 permissions 集合中；</item>
    /// <item>带 <c>!</c> 前缀的权限是显式拒绝，<b>不计入</b>覆盖集合；</item>
    /// <item>显式公开命令不参与校验；普通 RequiredCapabilities 必须全部覆盖，每个候选权限组至少覆盖一项。</item>
    /// </list>
    /// 注意：permission set（如 <c>fs:default</c>）的字面展开由
    /// <see cref="PermissionManager"/> 在运行时处理，本校验只做字面匹配；
    /// 需要集合展开时由调用方在生成前先解析。
    /// </para>
    /// </summary>
    /// <param name="registry">命令注册表。</param>
    /// <param name="capabilities">能力声明列表。</param>
    /// <returns>未覆盖的命令与缺失能力描述列表；全部覆盖时返回空列表。</returns>
    public static IReadOnlyList<string> FindUncoveredCapabilities(
        CommandRegistry registry, IEnumerable<Capability> capabilities)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(capabilities);

        var granted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var capability in capabilities)
        {
            foreach (var permission in capability.Permissions)
            {
                // 显式拒绝（"!" 前缀）不计入覆盖集合——拒绝不是授权，
                // 需要该权限的命令仍视为未覆盖（与 deny 优先语义一致）。
                if (permission.Length > 0 && permission[0] == '!')
                {
                    continue;
                }

                granted.Add(permission);
            }
        }

        var uncovered = new List<string>();
        foreach (var name in registry.GetCommandNames().OrderBy(n => n, StringComparer.Ordinal))
        {
            var entry = registry.Find(name);
            if (entry is null)
            {
                continue;
            }
            // SEC-H-001 阶段一对"声明与执行两张皮"的修复（与 CommandDispatcher.CollectRequiredCapabilities 三来源合并一致）：
            //   1) Security.IsPublic=true  → 显式公开命令，跳过覆盖检查；
            //   2) Security 已声明但 RequiredCapabilities.Count==0 且 !IsPublic → 报告未覆盖（fail-closed for new paths）；
            //   3) Security 为 null 且 entry.RequiredCapabilities.Count==0 → 已 flip 为报告未覆盖（B2，2026-11-14）：
            //      内置插件 302 条命令已全部显式声明（301 条 CommandSecurity + http.fetch 补齐），
            //      存量豁免不再需要；任何未声明安全姿态的命令都应被显式标记 Public() 或 Require(...)。
            if (entry.Security is { IsPublic: true })
            {
                continue;
            }
            var required = entry.RequiredCapabilities
                .Concat(entry.Security?.RequiredCapabilities ?? [])
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var anyOfGroups = entry.Security?.AnyOfCapabilityGroups ?? [];
            if (required.Length == 0 && anyOfGroups.Count == 0)
            {
                // Security 已声明但未声明能力且非公开 → 未覆盖（SEC-H-001 阶段一 守门）
                if (entry.Security is not null)
                {
                    uncovered.Add($"命令 '{name}' 设置了命令安全声明但未声明所需 capability，请补充 Require(...) 或显式标记 Public()");
                }
                else
                {
                    // B2 flip（2026-11-14）：未传 CommandSecurity 且无 RequiredCapabilities 的注册不再豁免。
                    // 迁移方式：CommandSecurity.Require("xxx:cap") 或 CommandSecurity.Public()。
                    uncovered.Add($"命令 '{name}' 未显式声明安全姿态，请补充 CommandSecurity.Require(...) 或 CommandSecurity.Public()");
                }
                continue;
            }

            foreach (var capabilityId in required)
            {
                if (!granted.Contains(capabilityId))
                {
                    uncovered.Add($"命令 '{name}' 需要能力 '{capabilityId}'，但未被任何 capability 覆盖");
                }
            }

            foreach (var group in anyOfGroups)
            {
                if (!group.Any(granted.Contains))
                {
                    uncovered.Add($"命令 '{name}' 需要以下任一能力 '{string.Join("' / '", group)}'，但未被任何 capability 覆盖");
                }
            }
        }

        return uncovered;
    }
}
