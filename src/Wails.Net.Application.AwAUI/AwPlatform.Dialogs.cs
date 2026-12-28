using AwAUI;
using Wails.Net.Application.Platform;
using AwAUI.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wails.Net.Application.Dialogs;

namespace Wails.Net.Application.AwAUI;

internal sealed partial class AwPlatform
{
    private readonly CancellationTokenSource _closed = new();

    // 后端 IPC 可以来自工作线程；原生对话框必须在所属 STA 打开。退出后所有等待均解除。
    private async Task<T> WithDialogOwner<T>(Func<global::AwAUI.UI.Window, CancellationToken, Task<T>> action, T cancelled)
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
            try { completion.TrySetResult(await action(owner, _closed.Token)); }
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
        var index = await WithDialogOwner(async (owner, ct) =>
        {
            var platform = owner.Platform;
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

#if WINDOWS
    private Task<T?> WithFileOwner<T>(Func<nint, T?> pick) where T : class =>
        WithDialogOwner<T?>((owner, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var hwnd = owner.TryGetPlatformHandle()?.Handle ?? 0;
            return Task.FromResult(hwnd == 0 ? null : pick(hwnd));
        }, null);

    public Task<string?> OpenFileDialog(OpenFileDialogOptions options) =>
        WithFileOwner(hwnd => WindowsPlatformApp.PickFiles(options, false, hwnd)?.FirstOrDefault());

    public Task<string?> SaveFileDialog(SaveFileDialogOptions options) =>
        WithFileOwner(hwnd => WindowsPlatformApp.PickSavePath(options, hwnd));

    public Task<string[]?> OpenMultipleFilesDialog(OpenFileDialogOptions options) =>
        WithFileOwner(hwnd => WindowsPlatformApp.PickFiles(options, true, hwnd));
#else
    public Task<string?> OpenFileDialog(OpenFileDialogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return WithDialogOwner<string?>(async (owner, ct) =>
        {
            var files = owner.Platform.Files;
            if (!files.IsSupported) return null;
            if (!options.AllowFiles && options.AllowDirectories)
            {
                var folder = await files.OpenFolderAsync(BuildFileOptions(options.Title, null, null)).ConfigureAwait(false);
                return folder?.Path is { Length: > 0 } p ? p : null;
            }
            var pickerOpts = ApplyMultiple(BuildFileOptions(options.Title, null, options.Filters), options.CanChooseMultiple);
            var list = await files.OpenFilesAsync(pickerOpts).ConfigureAwait(false);
            return list.FirstOrDefault(f => !string.IsNullOrEmpty(f.Path))?.Path;
        }, null);
    }

    public Task<string?> SaveFileDialog(SaveFileDialogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return WithDialogOwner<string?>(async (owner, ct) =>
        {
            var files = owner.Platform.Files;
            if (!files.IsSupported) return null;
            var picker = BuildFileOptions(options.Title, options.Filename, options.Filters);
            var saved = await files.SaveFileAsync(picker).ConfigureAwait(false);
            return saved?.Path is { Length: > 0 } p ? p : null;
        }, null);
    }

    public Task<string[]?> OpenMultipleFilesDialog(OpenFileDialogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return WithDialogOwner<string[]?>(async (owner, ct) =>
        {
            var files = owner.Platform.Files;
            if (!files.IsSupported) return null;
            var picker = ApplyMultiple(BuildFileOptions(options.Title, null, options.Filters), true);
            var list = await files.OpenFilesAsync(picker).ConfigureAwait(false);
            var paths = list.Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToArray();
            return paths.Length > 0 ? paths : null;
        }, null);
    }

    private static FilePickerOptions ApplyMultiple(FilePickerOptions options, bool allowMultiple)
    {
        options.AllowMultiple = allowMultiple;
        return options;
    }

    private static FilePickerOptions BuildFileOptions(string? title, string? fileName, string[]? filters)
    {
        var options = new FilePickerOptions { Title = title, SuggestedFileName = fileName };
        if (filters is null) return options;
        foreach (var filter in filters)
        {
            if (string.IsNullOrWhiteSpace(filter)) continue;
            var patterns = new List<string>();
            foreach (var part in filter.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int start = part.IndexOf('*');
                string pattern = start >= 0 ? part[start..].Trim() : part.Trim();
                if (pattern.StartsWith("*.", StringComparison.Ordinal)) patterns.Add(pattern);
            }
            if (patterns.Count == 0) continue;
            var type = new FilePickerFileType(filter.Trim());
            foreach (var p in patterns) type.Patterns.Add(p);
            options.FileTypes.Add(type);
        }
        return options;
    }
#endif
}
