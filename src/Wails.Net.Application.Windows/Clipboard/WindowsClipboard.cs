using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Wails.Net.Application.Clipboard;
using WinFormsClipboard = System.Windows.Forms.Clipboard;

namespace Wails.Net.Application.Clipboard;

/// <summary>
/// Windows 剪贴板实现，基于 System.Windows.Forms.Clipboard（Win32 剪贴板 API 的托管封装）。
/// 对应 Go 版 clipboard_windows.go。
/// </summary>
public sealed class WindowsClipboard : IClipboardImpl
{
    /// <summary>剪贴板被其他进程短暂占用时的最大尝试次数。</summary>
    private const int MaxAttempts = 6;

    /// <summary>首次重试前的延迟；后续按倍数退避，总等待约 775ms。</summary>
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(25);

    /// <inheritdoc />
    public void SetText(string text)
    {
        RetryOnBusy(() => WinFormsClipboard.SetText(text));
    }

    /// <inheritdoc />
    public string GetText()
    {
        return RetryOnBusy(() => WinFormsClipboard.ContainsText() ? WinFormsClipboard.GetText() : string.Empty);
    }

    /// <inheritdoc />
    public void SetHTML(string html, string fallbackText)
    {
        // 使用 DataObject 同时设置 HTML 和回退文本，确保两种格式均可用。
        var data = new DataObject();
        data.SetText(html, TextDataFormat.Html);
        data.SetText(fallbackText, TextDataFormat.Text);
        RetryOnBusy(() => WinFormsClipboard.SetDataObject(data, true));
    }

    /// <inheritdoc />
    public string GetHTML()
    {
        return RetryOnBusy(() => WinFormsClipboard.ContainsText(TextDataFormat.Html)
            ? WinFormsClipboard.GetText(TextDataFormat.Html)
            : string.Empty);
    }

    /// <inheritdoc />
    public void SetImage(byte[] imageData)
    {
        if (imageData is null || imageData.Length == 0)
        {
            return;
        }

        using var stream = new MemoryStream(imageData);
        using var image = Image.FromStream(stream);
        RetryOnBusy(() => WinFormsClipboard.SetImage(image));
    }

    /// <inheritdoc />
    public byte[]? GetImage()
    {
        return RetryOnBusy(GetImageCore);
    }

    /// <summary>读取并编码剪贴板图像；供忙碌重试包装。</summary>
    private static byte[]? GetImageCore()
    {
        if (!WinFormsClipboard.ContainsImage())
        {
            return null;
        }

        using var image = WinFormsClipboard.GetImage();
        if (image is null)
        {
            return null;
        }

        using var stream = new MemoryStream();
        image.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    /// <inheritdoc />
    public void SetFiles(string[] files)
    {
        if (files is null || files.Length == 0)
        {
            return;
        }

        // WinForms Clipboard.SetFileDropList 要求 StringCollection。
        // 内部通过 CF_HDROP 格式写入剪贴板。
        var collection = new System.Collections.Specialized.StringCollection();
        collection.AddRange(files);
        RetryOnBusy(() => WinFormsClipboard.SetFileDropList(collection));
    }

    /// <inheritdoc />
    public string[] GetFiles()
    {
        return RetryOnBusy(() => WinFormsClipboard.ContainsFileDropList()
            ? WinFormsClipboard.GetFileDropList().OfType<string>().ToArray()
            : []);
    }

    /// <inheritdoc />
    public void Clear()
    {
        RetryOnBusy(WinFormsClipboard.Clear);
    }

    /// <summary>
    /// 仅在剪贴板被其他进程短暂独占（<c>CLIPBRD_E_BUSY</c> 等）时退避重试。
    /// 不吞掉最终异常，也不对参数错误、无效数据等确定性异常重试。
    /// </summary>
    private static void RetryOnBusy(Action action)
    {
        RetryOnBusy(() =>
        {
            action();
            return true;
        });
    }

    /// <summary>执行带返回值的剪贴板操作，并在短暂占用时重试。</summary>
    private static T RetryOnBusy<T>(Func<T> action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (ExternalException ex) when (attempt < MaxAttempts - 1 && IsBusyError(ex))
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(InitialRetryDelay.TotalMilliseconds * (1 << attempt)));
            }
        }
    }

    /// <summary>识别 Win32 剪贴板忙错误；错误码低 16 位对应 <c>ERROR_ACCESS_DENIED</c> 之外的常见忙状态。</summary>
    private static bool IsBusyError(ExternalException exception)
    {
        const int ClipboardEBusy = unchecked((int)0x800401D0);
        const int ClipboardEOpened = unchecked((int)0x800401D1);
        const int ClipboardEFail = unchecked((int)0x800401D2);
        const int RpcSServerUnavailable = unchecked((int)0x800706BA);
        const int RpcSServerTooBusy = unchecked((int)0x800706BB);

        // CLIPBRD_E_CANT_OPEN 常见于其他窗口短暂持有剪贴板；最终仍失败时原样抛出。
        return exception.HResult is ClipboardEBusy or ClipboardEOpened or ClipboardEFail
            or RpcSServerUnavailable or RpcSServerTooBusy
            || exception is Win32Exception { NativeErrorCode: 5 or 1418 };
    }
}
