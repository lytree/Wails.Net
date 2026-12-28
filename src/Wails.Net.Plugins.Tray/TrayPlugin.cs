using WailsApplication = Wails.Net.Application.Application;
using Wails.Net.Application.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Wails.Net.Application.Commands;
using Wails.Net.Application.Managers;
using Wails.Net.Application.Menus;
using Wails.Net.Application.SystemTray;

namespace Wails.Net.Plugins.Tray;

/// <summary>
/// 系统托盘插件，将 <see cref="ISystemTrayManager"/> 的原生操作以插件命令形式注册。
/// 借鉴 Tauri v2 的 "核心即插件" 哲学：系统托盘是核心能力，
/// 但通过插件命令路径暴露给前端。
/// 对应 Wails v3 前端的 <c>window.wails.tray.*</c> API。
/// <para>
/// 托盘采用单实例模型：前端调用 <c>tray.setIcon</c> 等命令时，
/// 操作的是当前活动的托盘实例（由 <see cref="TrayHolder"/> 持有）。
/// 若未创建托盘实例，命令抛出 <see cref="InvalidOperationException"/> 由调度器捕获。
/// </para>
/// </summary>
public class TrayPlugin : IPlugin
{
    /// <summary>插件名称</summary>
    public string Name => "tray";

    /// <summary>
    /// 注册插件依赖的服务到 DI 容器。
    /// 注册 <see cref="TrayHolder"/> 单例用于持有活动托盘实例。
    /// </summary>
    /// <param name="services">DI 服务集合。</param>
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<TrayHolder>();
    }

    /// <summary>
    /// 配置插件，注册所有托盘操作命令。
    /// 命令名采用 <c>tray.&lt;action&gt;</c> 格式，与前端 <c>wails.tray.&lt;action&gt;</c> API 一致。
    /// </summary>
    /// <param name="context">插件上下文。</param>
    public void Configure(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // R3-B 权限声明：所有 tray 命令显式声明 capability。
        context.Permissions.RegisterPermissionSet("tray:default", "tray 默认权限集",
            "tray:allow-set");
        context.Permissions.DeclarePermission("tray:allow-set", "允许调用 tray 插件命令");

        var commands = context.Commands;

        var permission = CommandSecurity.Require("tray:allow-set");
        commands.MapCommandAsync<TrayIconOptions>("tray.create", (ctx, opts) =>
            Dispatch(ctx, (manager, holder) =>
            {
                if (opts?.IconData is not { Length: > 0 }) throw new ArgumentException("托盘图标不能为空。");
                if (holder.ActiveTray is not null) throw new InvalidOperationException("托盘已创建。");
                var tray = manager.CreateSystemTray(opts.IconData);
                holder.ActiveTray = tray;
                if (ctx.WindowId is { } id && (ctx.Services.GetService<WailsApplication>() ?? WailsApplication.Get()) is { } app)
                {
                    // 定向回送创建者，同窗其他网页不应收到托盘操作。
                    void Send(string name)
                    {
                        if (ReferenceEquals(holder.ActiveTray, tray)) app.EmitTo(id, "tray:" + name);
                    }
                    tray.OnTrayClick += () => Send("click");
                    tray.OnTrayRightClick += () => Send("rightClick");
                    tray.OnTrayDoubleClick += () => Send("doubleClick");
                    tray.OnTrayRightDoubleClick += () => Send("rightDoubleClick");
                    tray.OnTrayMouseEnter += () => Send("mouseEnter");
                    tray.OnTrayMouseLeave += () => Send("mouseLeave");
                }
            }), permission);

        commands.MapCommandAsync<TrayIconOptions>("tray.setIcon", (ctx, opts) =>
            Dispatch(ctx, (m, h) => m.SetIcon(h.Required, opts.IconData)), permission);
        commands.MapCommandAsync<TrayLabelOptions>("tray.setLabel", (ctx, opts) =>
            Dispatch(ctx, (m, h) => m.SetLabel(h.Required, opts.Label)), permission);
        commands.MapCommandAsync<TrayMenuOptions>("tray.setMenu", (ctx, opts) =>
            Dispatch(ctx, (m, h) => m.SetMenu(h.Required, opts.Menu)), permission);
        commands.MapCommandAsync<TrayTooltipOptions>("tray.setTooltip", (ctx, opts) =>
            Dispatch(ctx, (m, h) => m.SetTooltip(h.Required, opts.Tooltip)), permission);
        commands.MapCommandAsync<object?>("tray.destroy", ctx =>
            Dispatch(ctx, (m, h) =>
            {
                m.DestroySystemTray(h.Required);
                h.ActiveTray = null;
            }), permission);
        commands.MapCommandAsync<object?>("tray.show", ctx =>
            Dispatch(ctx, (m, h) => m.Show(h.Required)), permission);
        commands.MapCommandAsync<object?>("tray.hide", ctx =>
            Dispatch(ctx, (m, h) => m.Hide(h.Required)), permission);
        commands.MapCommandAsync<bool>("tray.isVisible", ctx =>
            OnUiThread(ctx, (m, h) => m.IsVisible(h.Required)), permission);
    }

    private static Task<object?> Dispatch(ICommandContext ctx, Action<ISystemTrayManager, TrayHolder> action) =>
        OnUiThread<object?>(ctx, (manager, holder) =>
        {
            action(manager, holder);
            return null;
        });

    private static async Task<T> OnUiThread<T>(ICommandContext ctx, Func<ISystemTrayManager, TrayHolder, T> action)
    {
        var app = ctx.Services.GetService<WailsApplication>() ?? WailsApplication.Get();
        var manager = ctx.Services.GetService<ISystemTrayManager>() ?? app?.SystemTrayManager
            ?? throw new InvalidOperationException("系统托盘管理器未注入，无法执行托盘命令");
        var holder = ctx.Services.GetRequiredService<TrayHolder>();
        var token = ctx.CancellationToken;
        token.ThrowIfCancellationRequested();
        if (app is null) return action(manager, holder);
        return await app.InvokeOnMainThreadAsync(() => action(manager, holder), token).ConfigureAwait(false);
    }
}

/// <summary>
/// 活动托盘实例持有者（DI 单例）。
/// 由创建托盘的代码（如 Application 启动流程或自定义初始化）写入，
/// 由 <see cref="TrayPlugin"/> 命令读取。
/// </summary>
public sealed class TrayHolder
{
    internal ISystemTrayImpl Required => ActiveTray ?? throw new InvalidOperationException("请先调用 tray.create 创建托盘。");

    /// <summary>当前活动的系统托盘实例，可为 null。</summary>
    public ISystemTrayImpl? ActiveTray { get; set; }
}

/// <summary>tray.setIcon 命令参数。</summary>
public sealed class TrayIconOptions
{
    /// <summary>图标二进制数据。</summary>
    public byte[]? IconData { get; set; }
}

/// <summary>tray.setLabel 命令参数。</summary>
public sealed class TrayLabelOptions
{
    /// <summary>标签文本。</summary>
    public string Label { get; set; } = string.Empty;
}

/// <summary>tray.setMenu 命令参数。</summary>
public sealed class TrayMenuOptions
{
    /// <summary>菜单实例，可为 null。</summary>
    public Menu? Menu { get; set; }
}

/// <summary>tray.setTooltip 命令参数。</summary>
public sealed class TrayTooltipOptions
{
    /// <summary>提示文本。</summary>
    public string Tooltip { get; set; } = string.Empty;
}
