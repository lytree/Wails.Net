using WailsApplication = Wails.Net.Application.Application;
using Wails.Net.Application.Plugins;
using Wails.Net.Application.Managers;
using Microsoft.Extensions.DependencyInjection;
using Wails.Net.Application.Commands;

namespace Wails.Net.Plugins.Clipboard;

/// <summary>
/// 剪贴板插件，提供剪贴板读写命令。
/// 通过 <see cref="ICommandContext.Services"/> 从 DI 容器获取 <see cref="Application"/> 实例，
/// 再访问其 <see cref="Application.ClipboardManager"/> 属性。
/// </summary>
public class ClipboardPlugin : IPlugin
{
    /// <summary>读取剪贴板：read 或旧版统一的 write 授权均可。</summary>
    private static readonly CommandSecurity ClipboardReadSecurity =
        CommandSecurity.RequireAny("clipboard:allow-read", "clipboard:allow-write");

    /// <summary>写入或清空剪贴板。</summary>
    private static readonly CommandSecurity ClipboardWriteSecurity =
        CommandSecurity.Require("clipboard:allow-write");

    /// <summary>插件名称</summary>
    public string Name => "clipboard";

    /// <summary>
    /// 注册插件依赖的服务到 DI 容器。此插件无需注册额外服务。
    /// </summary>
    /// <param name="services">DI 服务集合。</param>
    public void ConfigureServices(IServiceCollection services)
    {
        // 无需注册额外服务
    }

    /// <summary>
    /// 配置插件，注册剪贴板相关命令。
    /// </summary>
    /// <param name="context">插件上下文。</param>
    public void Configure(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // default 保留读写能力；重复的同名声明由 PermissionManager 合并去重。
        context.Permissions.RegisterPermissionSet("clipboard:default", "剪贴板默认权限集",
            "clipboard:allow-read", "clipboard:allow-write");
        context.Permissions.DeclarePermission("clipboard:allow-read", "允许读取剪贴板内容");
        context.Permissions.DeclarePermission("clipboard:allow-write", "允许写入剪贴板内容");

        var commands = context.Commands;
        commands.MapCommandAsync<string>("clipboard.getText", ctx =>
            Read(ctx, m => m?.GetText() ?? string.Empty), ClipboardReadSecurity);
        commands.MapCommandAsync<string>("clipboard.setText", (ctx, text) =>
            Write(ctx, m => m.SetText(text)), ClipboardWriteSecurity);
        commands.MapCommandAsync<string>("clipboard.getHTML", ctx =>
            Read(ctx, m => m?.GetHTML() ?? string.Empty), ClipboardReadSecurity);
        commands.MapCommandAsync<string, string, object?>("clipboard.setHTML", (ctx, html, fallback) =>
            Write(ctx, m => m.SetHTML(html, fallback)), ClipboardWriteSecurity);
        commands.MapCommandAsync<byte[]?>("clipboard.getImage", ctx =>
            Read(ctx, m => m?.GetImage()), ClipboardReadSecurity);
        commands.MapCommandAsync<byte[]>("clipboard.setImage", (ctx, image) =>
            Write(ctx, m => m.SetImage(image)), ClipboardWriteSecurity);
        commands.MapCommandAsync<object?>("clipboard.clear", ctx =>
            Write(ctx, m => m.Clear()), ClipboardWriteSecurity);
    }

    private static Task<object?> Write(ICommandContext ctx, Action<IClipboardManager> action) =>
        Read<object?>(ctx, manager =>
        {
            if (manager is not null) action(manager);
            return null;
        });

    private static Task<T> Read<T>(ICommandContext ctx, Func<IClipboardManager?, T> action)
    {
        var app = ctx.Services.GetService<WailsApplication>();
        var manager = ctx.Services.GetService<IClipboardManager>() ?? app?.ClipboardManager;
        return app is null || manager is null
            ? Task.FromResult(action(manager))
            : app.InvokeOnMainThreadAsync(() => action(manager), ctx.CancellationToken);
    }
}
