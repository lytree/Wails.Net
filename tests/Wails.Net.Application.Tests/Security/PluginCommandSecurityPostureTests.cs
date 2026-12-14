using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Core;
using Wails.Net.Application.Commands;
using Wails.Net.Application.Plugins;
using Wails.Net.Application.Security;

namespace Wails.Net.Application.Tests.Security;

/// <summary>
/// 内置插件命令的安全姿态 drift 测试（SEC-H-003 收尾，2026-11-14）。
/// <para>
/// 契约：每条内置插件命令要么声明所需 capability（<see cref="CommandSecurity.Require"/>），
/// 要么显式标记为公开命令（<see cref="CommandSecurity.Public"/>）。
/// 未声明者在 Strict + DenyByDefault 下会被运行时拒绝，且在
/// <see cref="Application.Manifests.ManifestGenerator.FindUncoveredCapabilities"/> 中报告未覆盖（B2 flip）。
/// </para>
/// <para>
/// 覆盖范围：<c>tests/Wails.Net.Application.Tests</c> 已引用的全部插件项目。
/// 未引用的插件（<c>Wails.Net.Plugins.Keychain</c> / <c>Wails.Net.Plugins.Updater</c>）由各自的
/// 插件测试项目与 <c>wails-net check</c> 覆盖，后续补引用时一并纳入本测试。
/// </para>
/// <para>
/// 说明：本测试直接调用 <see cref="IPlugin.Configure"/> 收集注册结果，不启动 Host，
/// 因此不依赖平台实现；插件内部的服务解析（如 Dialog/Tray 的原生句柄）只在运行时命令体内发生。
/// </para>
/// </summary>
[NotInParallel]
public sealed class PluginCommandSecurityPostureTests
{
    /// <summary>
    /// 构造全部已引用插件实例。使用显式列表而不用反射（AGENTS.md §3.4）。
    /// </summary>
    private static IPlugin[] CreatePlugins() =>
    [
        new Wails.Net.Plugins.AppInfo.AppInfoPlugin(),
        new Wails.Net.Plugins.Application.ApplicationPlugin(),
        new Wails.Net.Plugins.Autostart.AutostartPlugin(),
        new Wails.Net.Plugins.Cli.CliPlugin(),
        new Wails.Net.Plugins.Clipboard.ClipboardPlugin(),
        new Wails.Net.Plugins.Cookie.CookiePlugin(),
        new Wails.Net.Plugins.DeepLink.DeepLinkPlugin(["wails-test"]),
        new Wails.Net.Plugins.Dialog.DialogPlugin(),
        new Wails.Net.Plugins.DpiScale.DpiScalePlugin(),
        new Wails.Net.Plugins.FileAssociation.FileAssociationPlugin(["wailstest"]),
        new Wails.Net.Plugins.FileSystem.FileSystemPlugin(),
        new Wails.Net.Plugins.FsWatch.FsWatchPlugin(),
        new Wails.Net.Plugins.GlobalShortcut.GlobalShortcutPlugin(),
        new Wails.Net.Plugins.Http.HttpPlugin(),
        new Wails.Net.Plugins.Localhost.LocalhostPlugin(),
        new Wails.Net.Plugins.Localization.LocalizationPlugin(),
        new Wails.Net.Plugins.Log.LogPlugin(),
        new Wails.Net.Plugins.Menu.MenuPlugin(),
        new Wails.Net.Plugins.Mobile.BarcodeScannerPlugin(),
        new Wails.Net.Plugins.Mobile.BiometricPlugin(),
        new Wails.Net.Plugins.Mobile.CameraPlugin(),
        new Wails.Net.Plugins.Mobile.GeolocationPlugin(),
        new Wails.Net.Plugins.Mobile.HapticsPlugin(),
        new Wails.Net.Plugins.Mobile.NfcPlugin(),
        new Wails.Net.Plugins.Mobile.PermissionsPlugin(),
        new Wails.Net.Plugins.Notification.NotificationPlugin(),
        new Wails.Net.Plugins.Opener.OpenerPlugin(),
        new Wails.Net.Plugins.OsInfo.OsInfoPlugin(),
        new Wails.Net.Plugins.Path.PathPlugin(),
        new Wails.Net.Plugins.PersistedScope.PersistedScopePlugin(),
        new Wails.Net.Plugins.Positioner.PositionerPlugin(),
        new Wails.Net.Plugins.PowerManagement.PowerManagementPlugin(),
        new Wails.Net.Plugins.Process.ProcessPlugin(),
        new Wails.Net.Plugins.Screen.ScreenPlugin(),
        new Wails.Net.Plugins.Shell.ShellPlugin(),
        new Wails.Net.Plugins.Sql.SqlPlugin(),
        new Wails.Net.Plugins.Store.StorePlugin(),
        new Wails.Net.Plugins.Stronghold.StrongholdPlugin(),
        new Wails.Net.Plugins.Tray.TrayPlugin(),
        new Wails.Net.Plugins.Upload.UploadPlugin(),
        new Wails.Net.Plugins.WebSocket.WebSocketPlugin(),
        new Wails.Net.Plugins.Window.WindowPlugin(),
        new Wails.Net.Plugins.WindowState.WindowStatePlugin(),
        new Wails.Net.Plugins.Windows.WindowsPlugin(),
    ];

    /// <summary>
    /// 全部内置插件命令必须显式声明安全姿态。
    /// </summary>
    [Test]
    public async Task AllBuiltinPluginCommands_DeclareExplicitSecurityPosture()
    {
        var registry = new CommandRegistry();
        var services = new ServiceCollection();
        var context = new PluginContext(
            services,
            registry,
            new ConfigurationBuilder().Build(),
            NullLoggerFactory.Instance);

        foreach (var plugin in CreatePlugins())
        {
            plugin.ConfigureServices(services);
            plugin.Configure(context);
        }

        var commandNames = registry.GetCommandNames().ToList();
        await Assert.That(commandNames).IsNotEmpty();

        var undeclared = new List<string>();
        foreach (var name in commandNames)
        {
            var entry = registry.Find(name);
            if (entry is null)
            {
                continue;
            }

            // 合格姿态：显式 Public，或声明了至少一个所需 capability。
            if (entry.Security is { IsPublic: true })
            {
                continue;
            }

            if (entry.RequiredCapabilities.Count > 0 ||
                entry.Security?.RequiredCapabilities.Count > 0 ||
                entry.Security?.AnyOfCapabilityGroups.Count > 0)
            {
                continue;
            }

            undeclared.Add(name);
        }

        await Assert.That(undeclared)
            .IsEmpty()
            .Because($"以下内置命令未显式声明安全姿态（{commandNames.Count} 条命令中）：{string.Join(", ", undeclared)}");
    }

    /// <summary>
    /// Window 默认集必须保持只读：查询命令通过，普通修改和高危命令不被默认授权。
    /// 同时验证旧 create 总括授权仍可用于查询，避免已有 capability 因细化而失效。
    /// </summary>
    [Test]
    public async Task WindowDefaultPermissionSet_AllowsOnlyReadCommands()
    {
        var (registry, manager) = ConfigurePlugin(new Wails.Net.Plugins.Window.WindowPlugin());
        manager.Grant("window:default");

        var readCommands = registry.GetCommandNames()
            .Where(name => name.StartsWith("window.get", StringComparison.Ordinal) ||
                           name.StartsWith("window.is", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        await Assert.That(readCommands.Length).IsGreaterThanOrEqualTo(10);

        foreach (var name in readCommands)
        {
            await AssertCommandAllowed(registry, manager, name);
        }

        var readCommandSet = readCommands.ToHashSet(StringComparer.Ordinal);
        var mutationCommands = registry.GetCommandNames()
            .Where(name => name.StartsWith("window.", StringComparison.Ordinal) && !readCommandSet.Contains(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        await Assert.That(mutationCommands.Length).IsGreaterThan(readCommands.Length);
        foreach (var name in mutationCommands)
        {
            await AssertCommandDenied(registry, manager, name);
        }

        var legacyManager = CreateStrictManager("window:allow-create");
        foreach (var name in readCommands)
        {
            await AssertCommandAllowed(registry, legacyManager, name);
        }
    }

    /// <summary>
    /// capability JSON 中的 window:default 经加载器展开后，应真实覆盖只读命令权限。
    /// 这是模板授权路径的回归测试，而不是直接调用 Grant("window:default")。
    /// </summary>
    [Test]
    public async Task WindowCapabilityFile_DefaultSet_ExpandsToReadCommandPermissions()
    {
        var (registry, manager) = ConfigurePlugin(new Wails.Net.Plugins.Window.WindowPlugin());
        var capability = new Capability
        {
            Identifier = "window-default-test",
            Permissions = ["window:default"],
        };

        CapabilityFileLoader.RegisterToManager(manager, [capability]);

        await AssertCommandAllowed(registry, manager, "window.getSize");
        await AssertCommandAllowed(registry, manager, "window.getURL");
        await AssertCommandDenied(registry, manager, "window.setTitle");
    }

    /// <summary>
    /// Clipboard 默认集包含读写；单独 read 只能读取，不能写入。
    /// </summary>
    [Test]
    public async Task ClipboardPermissions_SeparateReadAndWrite()
    {
        var (registry, manager) = ConfigurePlugin(new Wails.Net.Plugins.Clipboard.ClipboardPlugin());
        manager.Grant("clipboard:default");
        await AssertCommandAllowed(registry, manager, "clipboard.getText");
        await AssertCommandAllowed(registry, manager, "clipboard.setText");

        var readOnly = CreateStrictManager("clipboard:allow-read");
        await AssertCommandAllowed(registry, readOnly, "clipboard.getText");
        await AssertCommandAllowed(registry, readOnly, "clipboard.getHTML");
        await AssertCommandDenied(registry, readOnly, "clipboard.setText");
        await AssertCommandDenied(registry, readOnly, "clipboard.clear");

        var legacyWrite = CreateStrictManager("clipboard:allow-write");
        await AssertCommandAllowed(registry, legacyWrite, "clipboard.getText");
    }

    /// <summary>
    /// Store 默认集覆盖 get/set/delete；单独 get 不允许写入或删除，旧 allow-default 仍兼容全部操作。
    /// </summary>
    [Test]
    public async Task StorePermissions_DefaultAndLegacyGrantsCoverCommands()
    {
        var (registry, manager) = ConfigurePlugin(new Wails.Net.Plugins.Store.StorePlugin());
        manager.Grant("store:default");
        await AssertCommandAllowed(registry, manager, "store.get");
        await AssertCommandAllowed(registry, manager, "store.set");
        await AssertCommandAllowed(registry, manager, "store.delete");
        await AssertCommandAllowed(registry, manager, "store.clear");

        var readOnly = CreateStrictManager("store:allow-get");
        await AssertCommandAllowed(registry, readOnly, "store.get");
        await AssertCommandAllowed(registry, readOnly, "store.keys");
        await AssertCommandDenied(registry, readOnly, "store.set");
        await AssertCommandDenied(registry, readOnly, "store.delete");

        var legacy = CreateStrictManager("store:allow-default");
        await AssertCommandAllowed(registry, legacy, "store.get");
        await AssertCommandAllowed(registry, legacy, "store.set");
        await AssertCommandAllowed(registry, legacy, "store.delete");
    }

    /// <summary>
    /// 每个移动子插件的 default 权限集必须覆盖自己的全部命令；
    /// 授权一个子插件不能因为共享 mobile 门禁而开放其他子插件。
    /// </summary>
    [Test]
    public async Task MobilePluginDefaultPermissionSets_AreScopedToOwnCommands()
    {
        IPlugin[] plugins =
        [
            new Wails.Net.Plugins.Mobile.BarcodeScannerPlugin(),
            new Wails.Net.Plugins.Mobile.BiometricPlugin(),
            new Wails.Net.Plugins.Mobile.CameraPlugin(),
            new Wails.Net.Plugins.Mobile.GeolocationPlugin(),
            new Wails.Net.Plugins.Mobile.HapticsPlugin(),
            new Wails.Net.Plugins.Mobile.NfcPlugin(),
            new Wails.Net.Plugins.Mobile.PermissionsPlugin(),
        ];
        var cases = new (string DefaultSet, string[] Commands, string OtherCommand)[]
        {
            ("barcode-scanner:default", ["barcode-scanner.scan", "barcode-scanner.cancel"], "camera.capture"),
            ("biometric:default", ["biometric.checkAvailability", "biometric.authenticate"], "camera.capture"),
            ("camera:default", ["camera.checkAvailability", "camera.capture", "camera.cancel"], "nfc.read"),
            ("geolocation:default", ["geolocation.checkAvailability", "geolocation.getCurrentPosition", "geolocation.watchPosition", "geolocation.clearWatch"], "camera.capture"),
            ("haptics:default", ["haptics.vibrate", "haptics.cancel", "haptics.notification"], "nfc.read"),
            ("nfc:default", ["nfc.read", "nfc.write", "nfc.cancel"], "camera.capture"),
            ("permissions:default", ["permissions.check", "permissions.request"], "camera.capture"),
        };

        foreach (var item in cases)
        {
            var (registry, manager) = ConfigurePlugins(plugins);
            manager.Grant(item.DefaultSet);

            foreach (var command in item.Commands)
            {
                await AssertCommandAllowed(registry, manager, command);
            }

            await AssertCommandDenied(registry, manager, item.OtherCommand);
        }
    }

    /// <summary>
    /// 旧 mobile:allow-default 仍是显式的跨子插件总授权，兼容已有 capability。
    /// </summary>
    [Test]
    public async Task MobileLegacyGate_AllowsSubpluginCommands()
    {
        var (registry, manager) = ConfigurePlugin(new Wails.Net.Plugins.Mobile.CameraPlugin());
        var (geolocationRegistry, _) = ConfigurePlugin(new Wails.Net.Plugins.Mobile.GeolocationPlugin());
        manager.Grant("mobile:allow-default");

        await AssertCommandAllowed(registry, manager, "camera.capture");
        await Assert.That(geolocationRegistry.Find("geolocation.getCurrentPosition")).IsNotNull();
    }

    private static (CommandRegistry Registry, PermissionManager Permissions) ConfigurePlugin(IPlugin plugin)
        => ConfigurePlugins([plugin]);

    private static (CommandRegistry Registry, PermissionManager Permissions) ConfigurePlugins(IEnumerable<IPlugin> plugins)
    {
        var registry = new CommandRegistry();
        var services = new ServiceCollection();
        var manager = CreateStrictManager();
        var context = new PluginContext(
            services,
            registry,
            new ConfigurationBuilder().Build(),
            NullLoggerFactory.Instance,
            manager);
        foreach (var plugin in plugins)
        {
            plugin.ConfigureServices(services);
            plugin.Configure(context);
        }

        return (registry, manager);
    }

    private static PermissionManager CreateStrictManager(params string[] permissions)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new PermissionOptions
        {
            Mode = PermissionMode.Strict,
            Enabled = true,
            DenyByDefault = true,
            Permissions = permissions.ToList(),
        });
        return new PermissionManager(options, NullLogger<PermissionManager>.Instance);
    }

    private static async Task AssertCommandAllowed(
        CommandRegistry registry,
        PermissionManager manager,
        string commandName)
    {
        var entry = registry.Find(commandName);
        await Assert.That(entry).IsNotNull();
        var security = entry!.Security;
        await Assert.That(security).IsNotNull();

        foreach (var permission in entry.RequiredCapabilities
                     .Concat(security!.RequiredCapabilities)
                     .Distinct(StringComparer.Ordinal))
        {
            await Assert.That(manager.IsGranted(permission))
                .IsTrue()
                .Because($"命令 {commandName} 需要 {permission}");
        }

        foreach (var group in security.AnyOfCapabilityGroups)
        {
            await Assert.That(group.Any(manager.IsGranted))
                .IsTrue()
                .Because($"命令 {commandName} 需要候选权限之一：{string.Join(" / ", group)}");
        }
    }

    private static async Task AssertCommandDenied(
        CommandRegistry registry,
        PermissionManager manager,
        string commandName)
    {
        var entry = registry.Find(commandName);
        await Assert.That(entry).IsNotNull();
        var security = entry!.Security;
        await Assert.That(security).IsNotNull();

        var requiredDenied = entry.RequiredCapabilities
            .Concat(security!.RequiredCapabilities)
            .Any(p => !manager.IsGranted(p));
        var anyDenied = security.AnyOfCapabilityGroups
            .Any(group => !group.Any(manager.IsGranted));

        await Assert.That(requiredDenied || anyDenied)
            .IsTrue()
            .Because($"命令 {commandName} 不应被当前权限集放行");
    }

    /// <summary>
    /// B2 flip 交叉验证：在空 capability 清单下，未声明的命令必须被
    /// <see cref="Application.Manifests.ManifestGenerator.FindUncoveredCapabilities"/> 报告为未覆盖，
    /// 而不是因为"未声明"被静默跳过。
    /// </summary>
    [Test]
    public async Task AllBuiltinPluginCommands_AreNotSilentlyExemptedFromCoverageCheck()
    {
        var registry = new CommandRegistry();
        var services = new ServiceCollection();
        var context = new PluginContext(
            services,
            registry,
            new ConfigurationBuilder().Build(),
            NullLoggerFactory.Instance);

        foreach (var plugin in CreatePlugins())
        {
            plugin.ConfigureServices(services);
            plugin.Configure(context);
        }

        var uncovered = global::Wails.Net.Application.Manifests.ManifestGenerator.FindUncoveredCapabilities(registry, []);
        var undeclared = uncovered
            .Where(m => m.Contains("未显式声明安全姿态", StringComparison.Ordinal))
            .ToList();

        await Assert.That(undeclared)
            .IsEmpty()
            .Because($"存在未显式声明安全姿态的命令：{string.Join(" | ", undeclared)}");
    }
}
