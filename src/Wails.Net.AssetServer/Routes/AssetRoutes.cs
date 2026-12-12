using System.Collections.Concurrent;
using System.Text.Json;

namespace Wails.Net.AssetServer.Routes;

/// <summary>对应 Wails v3 assetserver.go 的资源路由。仅匹配宿主发布的别名和插件资源。</summary>
public sealed class AssetRoutes
{
    private const string PluginPrefix = "__wails_plugins/";
    private const string LocalPrefix = "__wails_assets/";
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, byte[]>> _plugins = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _files = new(StringComparer.Ordinal);

    /// <summary>判断请求是否属于资源路由，避免交给开发代理或 SPA 回退。</summary>
    public static bool IsReserved(string path) =>
        IsLocal(path) || path.TrimStart('/').StartsWith(PluginPrefix, StringComparison.Ordinal);

    /// <summary>判断请求是否属于宿主显式发布的本地文件。</summary>
    public static bool IsLocal(string path) => path.TrimStart('/').StartsWith(LocalPrefix, StringComparison.Ordinal);

    /// <summary>将本地文件发布到当前应用的所有窗口。前端只能使用别名，不能提交磁盘路径。</summary>
    public void MapFile(string alias, string filePath)
    {
        ValidatePath(alias);
        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("发布的资源文件不存在。", fullPath);
        }
        if (!_files.TryAdd(alias, fullPath))
        {
            throw new InvalidOperationException($"资源别名已登记：{alias}");
        }
    }

    /// <summary>注册插件前端资源快照，并生成 manifest.json，供前端按需加载。</summary>
    public void MapPlugin(string name, string version, IReadOnlyDictionary<string, byte[]> files,
        IEnumerable<string> commands)
    {
        ValidatePath(name);
        if (name.Contains('/'))
        {
            throw new ArgumentException("插件名称必须是单个路径段。", nameof(name));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        var snapshot = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in files)
        {
            ValidatePath(path);
            if (path == "manifest.json" || bytes.Length == 0)
            {
                throw new ArgumentException($"无效的插件资源：{path}", nameof(files));
            }
            snapshot.Add(path, bytes.ToArray());
        }

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("name", name);
            json.WriteString("version", version);
            json.WriteStartArray("files");
            foreach (var path in snapshot.Keys)
            {
                json.WriteStringValue(path);
            }
            json.WriteEndArray();
            json.WriteStartArray("commands");
            foreach (var command in commands.Order(StringComparer.Ordinal))
            {
                json.WriteStringValue(command);
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        snapshot.Add("manifest.json", buffer.ToArray());
        if (!_plugins.TryAdd(name, snapshot))
        {
            throw new InvalidOperationException($"插件资源已登记：{name}");
        }
    }

    internal async Task<byte[]?> ReadAsync(string path)
    {
        var key = path.TrimStart('/');
        if (!IsReserved(key))
        {
            return null;
        }
        if (IsLocal(key))
        {
            return _files.TryGetValue(key[LocalPrefix.Length..], out var file) && File.Exists(file)
                ? await File.ReadAllBytesAsync(file).ConfigureAwait(false) : null;
        }

        var parts = key[PluginPrefix.Length..].Split('/', 2);
        return parts.Length == 2 && _plugins.TryGetValue(parts[0], out var files)
            && files.TryGetValue(parts[1], out var bytes) ? bytes.ToArray() : null;
    }

    private static void ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Split('/').Any(segment => segment is "" or "." or ".."
            || segment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
        {
            throw new ArgumentException("资源路径只接受英文、数字、点、下划线、短横线及目录分隔符。", nameof(path));
        }
    }
}
