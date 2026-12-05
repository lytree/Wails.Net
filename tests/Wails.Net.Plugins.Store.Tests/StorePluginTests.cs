using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wails.Net.Application.Commands;
using Wails.Net.Application.Options;
using Wails.Net.Application.Plugins;
using Wails.Net.Application.Security;
using Wails.Net.Plugins.Store;
using Wails.Net.Plugins.Store.Services;

namespace Wails.Net.Plugins.Store.Tests;

public class StorePluginTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Test]
    public async Task Plugin_Name_MatchesCommandPrefix()
    {
        var plugin = new StorePlugin();
        await Assert.That(plugin.Name).IsEqualTo("store");
    }

    [Test]
    public async Task Set_Get_Delete_BehaveThroughCommandContract()
    {
        using var temp = new TempDirectory();
        var service = new KvStoreService(Path.Combine(temp.Path, "store.json"));
        var dispatcher = CreateDispatcher(service);

        var set = await DispatchAsync(dispatcher, "store.set", "color", "blue");
        var get = await DispatchAsync(dispatcher, "store.get", "color");
        var deleted = await DispatchAsync(dispatcher, "store.delete", "color");
        var missing = await DispatchAsync(dispatcher, "store.get", "color");
        var deleteAgain = await DispatchAsync(dispatcher, "store.delete", "color");

        await Assert.That(set.Success).IsTrue();
        await Assert.That(get.Success).IsTrue();
        await Assert.That(get.Result).IsEqualTo("\"blue\"");
        await Assert.That(deleted.Success).IsTrue();
        await Assert.That((bool)deleted.Result!).IsTrue();
        await Assert.That(missing.Result).IsNull();
        await Assert.That((bool)deleteAgain.Result!).IsFalse();
    }

    [Test]
    public async Task PersistedValue_ReloadsThroughNewServiceAndCommands()
    {
        using var temp = new TempDirectory();
        var filePath = Path.Combine(temp.Path, "persisted.json");
        var first = new KvStoreService(filePath);
        await first.ServiceStartup(new ApplicationOptions(), CancellationToken.None);
        var firstDispatcher = CreateDispatcher(first);

        var set = await DispatchAsync(firstDispatcher, "store.set", "loaded", "after-restart");
        await Assert.That(set.Success).IsTrue();
        await first.ServiceShutdown(CancellationToken.None);

        var second = new KvStoreService(filePath);
        await second.ServiceStartup(new ApplicationOptions(), CancellationToken.None);
        var secondDispatcher = CreateDispatcher(second);
        var get = await DispatchAsync(secondDispatcher, "store.get", "loaded");

        await Assert.That(get.Success).IsTrue();
        await Assert.That(get.Result).IsEqualTo("\"after-restart\"");
        await second.ServiceShutdown(CancellationToken.None);
    }

    [Test]
    public async Task ServiceStartup_CorruptJson_IsIgnoredAndStoreRemainsUsable()
    {
        using var temp = new TempDirectory();
        var filePath = Path.Combine(temp.Path, "corrupt.json");
        await File.WriteAllTextAsync(filePath, "{ this is not valid json");
        var service = new KvStoreService(filePath);

        await Assert.That(async () =>
                await service.ServiceStartup(new ApplicationOptions(), CancellationToken.None))
            .ThrowsNothing();
        await Assert.That(service.Get("any")).IsNull();
        await Assert.That(service.Keys().Length).IsEqualTo(0);

        service.Set("recovered", true);
        await Assert.That(service.Get("recovered")).IsEqualTo("true");
    }

    private static CommandDispatcher CreateDispatcher(KvStoreService service)
    {
        var services = new ServiceCollection();
        services.AddSingleton(service);
        var provider = services.BuildServiceProvider();
        var commands = new CommandRegistry();
        new StorePlugin().Configure(new SimplePluginContext(commands));
        return new CommandDispatcher(
            commands,
            provider,
            NullLogger<CommandDispatcher>.Instance);
    }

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
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wails-store-tests", Guid.NewGuid().ToString("N"));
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
