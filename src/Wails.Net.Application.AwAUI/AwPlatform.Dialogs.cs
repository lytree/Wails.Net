using AwAUI.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wails.Net.Application.Dialogs;

namespace Wails.Net.Application.AwAUI;

internal sealed partial class AwPlatform
{
    private readonly CancellationTokenSource _closed = new();

    // 后端 IPC 可以来自工作线程；原生对话框必须在所属 STA 打开。退出后所有等待均解除。
    private async Task<T> WithDialogOwner<T>(Func<PlatformServices, CancellationToken, Task<T>> action, T cancelled)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || _stopping || _closed.IsCancellationRequested) return cancelled;
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        async void Invoke()
        {
            if (_stopping || _closed.IsCancellationRequested)
            {
                completion.TrySetResult(cancelled);
                return;
            }
            var owner = _desktop?.ActiveWindow ?? _desktop?.MainWindow;
            if (owner?.Host is null || owner.IsClosed)
            {
                completion.TrySetResult(cancelled);
                return;
            }
            try { completion.TrySetResult(await action(owner.Platform, _closed.Token)); }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested) { completion.TrySetResult(cancelled); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }
        if (dispatcher.CheckAccess()) Invoke();
        else dispatcher.Post(Invoke);
        try { return await completion.Task.WaitAsync(_closed.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { return cancelled; }
    }

    public Task<int> ShowMessageDialog(string title, string message, DialogStyle style, string[] buttons)
        => ShowMessageDialog(new MessageDialogOptions
        {
            Title = title, Message = message, Style = style,
            Buttons = buttons.Select((label, index) => new MessageDialogButton
            {
                Label = label, IsCancel = buttons.Length > 1 && index == buttons.Length - 1
            }).ToArray()
        });

    public async Task<int> ShowMessageDialog(MessageDialogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // AwAUI 的原生 MessageBox 仅支持系统按钮组合。不能将额外自定义按钮冒充为确认。
        var nativeButtons = ResolveButtonSet(options);
        var index = await WithDialogOwner(async (platform, ct) =>
        {
            if (!platform.Dialogs.IsSupported) return -1;
            var result = await platform.Dialogs.ShowAsync(new MessageBoxOptions
            {
                Owner = platform.Owner, Title = options.Title, Message = options.Message,
                Kind = options.Style switch
                {
                    DialogStyle.Warning => MessageBoxKind.Warning,
                    DialogStyle.Error => MessageBoxKind.Error,
                    DialogStyle.Question => MessageBoxKind.Question,
                    _ => MessageBoxKind.Info
                },
                Buttons = nativeButtons,
                ConfirmText = options.Buttons.Count > 0 ? options.Buttons[0].Label : null,
                CancelText = options.Buttons.Count > 1 ? options.Buttons[^1].Label : null
            }, ct);
            return result switch
            {
                MessageBoxResult.Ok or MessageBoxResult.Yes => 0,
                MessageBoxResult.No when options.Buttons.Count > 1 => 1,
                MessageBoxResult.Cancel => CancelIndex(options),
                _ => -1
            };
        }, -1);
        options.InvokeButtonCallback(index);
        return index;
    }

    private static MessageBoxButtons ResolveButtonSet(MessageDialogOptions options)
    {
        // 当前 Windows 后端显示系统本地化标签，而不是任意自定义标签。
        // 拒绝无法表达的语义，例如把“删除”和“保留”显示成确定/取消，或把取消映射到确认操作。
        var buttons = options.Buttons;
        if (buttons.Count == 0) return MessageBoxButtons.Ok;
        if (buttons.Count > 3 || buttons.Skip(1).Any(b => b.IsDefault) ||
            buttons.Take(buttons.Count - 1).Any(b => b.IsCancel) ||
            buttons.Count == 1 && buttons[0].IsCancel)
            throw new NotSupportedException("当前 AwAUI 原生消息框不支持该自定义默认/取消按钮组合。");
        static bool Is(string label, params string[] names) =>
            string.IsNullOrWhiteSpace(label) || names.Contains(label.Trim(), StringComparer.OrdinalIgnoreCase);
        if (buttons.Count == 1 && Is(buttons[0].Label, "OK", "确定", "确认"))
            return MessageBoxButtons.Ok;
        if (buttons.Count == 2)
        {
            if (Is(buttons[0].Label, "OK", "确定", "确认") && Is(buttons[1].Label, "Cancel", "取消"))
                return MessageBoxButtons.OkCancel;
            if (Is(buttons[0].Label, "Yes", "是") && Is(buttons[1].Label, "No", "否"))
                return MessageBoxButtons.YesNo;
        }
        if (buttons.Count == 3 && Is(buttons[0].Label, "Yes", "是") &&
            Is(buttons[1].Label, "No", "否") && Is(buttons[2].Label, "Cancel", "取消"))
            return MessageBoxButtons.YesNoCancel;
        throw new NotSupportedException("当前 AwAUI 原生消息框只支持系统确定/取消、是/否组合；不支持任意按钮标签。");
    }

    private static int CancelIndex(MessageDialogOptions options)
    {
        for (var i = 0; i < options.Buttons.Count; i++)
            if (options.Buttons[i].IsCancel) return i;
        return -1;
    }

    public void ShowAboutDialog(string name, string description, byte[]? icon)
        => _ = LogAboutAsync(name, description);

    private async Task LogAboutAsync(string name, string description)
    {
        try { await ShowMessageDialog(name, description, DialogStyle.Info, []); }
        catch (Exception ex) { services.GetRequiredService<ILogger<AwPlatform>>().LogError(ex, "显示关于对话框失败"); }
    }

    private static FilePickerOptions FileOptions(PlatformServices platform, string? title, string[]? filters, bool multiple, string? filename = null)
    {
        var result = new FilePickerOptions { Title = title, Owner = platform.Owner, AllowMultiple = multiple, SuggestedFileName = filename };
        foreach (var filter in filters ?? [])
        {
            if (string.IsNullOrWhiteSpace(filter)) continue;
            var pair = filter.Split('|', 2);
            var type = new FilePickerFileType(pair[0]);
            foreach (var pattern in pair[^1].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                type.Patterns.Add(pattern);
            if (type.Patterns.Count > 0) result.FileTypes.Add(type);
        }
        return result;
    }

    public Task<string?> OpenFileDialog(OpenFileDialogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return WithDialogOwner<string?>(async (platform, ct) =>
        {
            if (!platform.Files.IsSupported) return null;
            var picker = FileOptions(platform, options.Title, options.Filters, false);
            if (options.AllowDirectories && !options.AllowFiles)
            {
                var folder = await platform.Files.PickFolderAsync(picker, ct);
                if (folder.Error is { } error) throw error;
                return folder.IsOk ? folder.Value?.Path : null;
            }
            var result = await platform.Files.PickFilesAsync(picker, ct);
            if (result.Error is { } ex) throw ex;
            return result.IsOk ? result.Value?.FirstOrDefault()?.Path : null;
        }, null);
    }

    public Task<string?> SaveFileDialog(SaveFileDialogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return WithDialogOwner<string?>(async (platform, ct) =>
        {
            if (!platform.Files.IsSupported) return null;
            var picker = FileOptions(platform, options.Title, options.Filters, false, options.Filename);
            var result = await platform.Files.PickSaveFileAsync(picker, ct);
            if (result.Error is { } ex) throw ex;
            return result.IsOk ? result.Value?.Path : null;
        }, null);
    }

    public Task<string[]?> OpenMultipleFilesDialog(OpenFileDialogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return WithDialogOwner<string[]?>(async (platform, ct) =>
        {
            if (!platform.Files.IsSupported) return null;
            var picker = FileOptions(platform, options.Title, options.Filters, true);
            if (options.AllowDirectories && !options.AllowFiles)
            {
                var folder = await platform.Files.PickFolderAsync(picker, ct);
                if (folder.Error is { } error) throw error;
                return folder.IsOk && folder.Value?.Path is { } path ? [path] : null;
            }
            var result = await platform.Files.PickFilesAsync(picker, ct);
            if (result.Error is { } ex) throw ex;
            return result.IsOk ? result.Value?.Select(f => f.Path).OfType<string>().ToArray() : null;
        }, null);
    }
}
