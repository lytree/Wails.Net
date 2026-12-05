using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wails.Net.Application.Commands;
using Wails.Net.Application.Plugins;
using Wails.Net.Application.Security;
using Wails.Net.Plugins.FileSystem;

namespace Wails.Net.Plugins.FileSystem.Tests;

public class FileSystemPluginTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Test]
    public async Task Plugin_Name_MatchesPluginId()
    {
        var plugin = new FileSystemPlugin();
        await Assert.That(plugin.Name).IsEqualTo("filesystem");
    }

    [Test]
    public async Task WriteTextFile_ThenReadTextFile_RoundTripsThroughCommands()
    {
        using var temp = new TempDirectory();
        var nestedDirectory = Path.Combine(temp.Path, "nested");
        Directory.CreateDirectory(nestedDirectory);
        var filePath = Path.Combine(nestedDirectory, "note.txt");
        var commands = CreateCommands(new FileSystemPlugin(temp.Path));
        var dispatcher = CreateDispatcher(commands);

        var write = await DispatchAsync(
            dispatcher,
            "fs.writeTextFile",
            filePath,
            "你好，FileSystem");
        var read = await DispatchAsync(dispatcher, "fs.readTextFile", filePath);

        await Assert.That(write.Success).IsTrue();
        await Assert.That(read.Success).IsTrue();
        await Assert.That(read.Result).IsEqualTo("你好，FileSystem");
        await Assert.That(File.ReadAllText(filePath)).IsEqualTo("你好，FileSystem");
    }

    [Test]
    public async Task Exists_ReturnsFalseForMissingAndTrueForExistingFile()
    {
        using var temp = new TempDirectory();
        var missingPath = Path.Combine(temp.Path, "missing.txt");
        var existingPath = Path.Combine(temp.Path, "existing.txt");
        File.WriteAllText(existingPath, "content");
        var dispatcher = CreateDispatcher(CreateCommands(new FileSystemPlugin(temp.Path)));

        var missing = await DispatchAsync(dispatcher, "fs.exists", missingPath);
        var existing = await DispatchAsync(dispatcher, "fs.exists", existingPath);

        await Assert.That(missing.Success).IsTrue();
        await Assert.That((bool)missing.Result!).IsFalse();
        await Assert.That(existing.Success).IsTrue();
        await Assert.That((bool)existing.Result!).IsTrue();
    }

    [Test]
    public async Task ReadTextFile_MissingFileAndEmptyPath_ReturnCommandFailure()
    {
        using var temp = new TempDirectory();
        var dispatcher = CreateDispatcher(CreateCommands(new FileSystemPlugin(temp.Path)));

        var missing = await DispatchAsync(
            dispatcher,
            "fs.readTextFile",
            Path.Combine(temp.Path, "missing.txt"));
        var emptyPath = await DispatchAsync(dispatcher, "fs.readTextFile", string.Empty);

        await Assert.That(missing.Success).IsFalse();
        await Assert.That(missing.Error).IsNotNull();
        await Assert.That(emptyPath.Success).IsFalse();
        await Assert.That(emptyPath.Error).Contains("路径不能为空");
    }

    [Test]
    public async Task Sandbox_RelativeTraversal_WriteAndReadAreDenied()
    {
        using var temp = new TempDirectory();
        var sandboxRoot = Path.Combine(temp.Path, "allowed");
        Directory.CreateDirectory(sandboxRoot);
        var outsidePath = Path.Combine(temp.Path, "outside.txt");
        var traversalPath = "../outside.txt";
        var dispatcher = CreateDispatcher(CreateCommands(new FileSystemPlugin(sandboxRoot)));

        var write = await DispatchAsync(
            dispatcher,
            "fs.writeTextFile",
            traversalPath,
            "must-not-escape");
        var read = await DispatchAsync(dispatcher, "fs.readTextFile", traversalPath);

        await Assert.That(write.Success).IsFalse();
        await Assert.That(write.Error).Contains("超出沙箱范围");
        await Assert.That(read.Success).IsFalse();
        await Assert.That(read.Error).Contains("超出沙箱范围");
        await Assert.That(File.Exists(outsidePath)).IsFalse();
    }

    private static CommandRegistry CreateCommands(FileSystemPlugin plugin)
    {
        var commands = new CommandRegistry();
        plugin.Configure(new SimplePluginContext(commands));
        return commands;
    }

    private static CommandDispatcher CreateDispatcher(CommandRegistry commands)
        => new(
            commands,
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<CommandDispatcher>.Instance);

    private static async Task<InvokeResponse> DispatchAsync(
        CommandDispatcher dispatcher,
        string name,
        params object?[] args)
    {
        var parameters = args.Length switch
        {
            0 => default,
            1 => JsonSerializer.SerializeToElement(args[0], JsonOptions),
            _ => JsonSerializer.SerializeToElement(args, JsonOptions)
        };
        return await dispatcher.DispatchAsync(new InvokeRequest(Guid.NewGuid(), name, parameters));
    }

    private sealed class SimplePluginContext(CommandRegistry commands) : IPluginContext
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
        public CommandRegistry Commands { get; } = commands;
        public IConfiguration Configuration { get; } = new ConfigurationBuilder().Build();
        public ILoggerFactory LoggerFactory { get; } = NullLoggerFactory.Instance;
        public IPermissionRegistrar Permissions { get; } = new NoopPermissionRegistrar();
    }

    private sealed class NoopPermissionRegistrar : IPermissionRegistrar
    {
        public void RegisterPermissionSet(
            string identifier,
            string description,
            params string[] permissions)
        {
        }

        public void DeclarePermission(string identifier, string description)
        {
        }

        public void BindScope(string permissionId, IScope scope)
        {
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wails-fs-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清理失败不应掩盖测试结果。
            }
            catch (UnauthorizedAccessException)
            {
                // 跨平台文件句柄延迟释放时允许系统临时目录最终清理。
            }
        }
    }
}
