using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Wails.Net.Application.Windows;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;
using WinHDrop = Windows.Win32.UI.Shell.HDROP;

namespace Wails.Net.Application.Clipboard;

/// <summary>
/// Windows 剪贴板实现，直接基于 CsWin32 调用 Win32 剪贴板与全局内存 API（CF_UNICODETEXT、CF_HTML、CF_DIB/PNG、CF_HDROP）。
/// 不依赖 System.Windows.Forms 或 System.Drawing，无需 Windows Desktop 运行时。
/// 对应 Go 版 clipboard_windows.go。
/// </summary>
public sealed class WindowsClipboard : IClipboardImpl, Managers.IClipboardManager
{
    private const uint CfUnicodeText = 0x000D;
    private const uint CfDib = 0x0008;
    private const uint CfHdrop = 0x000F;

    private const string HtmlFormatName = "HTML Format";
    private const string PngFormatName = "PNG";

    /// <summary>剪贴板被其他进程短暂占用时的最大尝试次数。</summary>
    private const int MaxAttempts = 6;

    /// <summary>首次重试前的延迟；后续按倍数退避，总等待约 775ms。</summary>
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(25);

    /// <inheritdoc />
    public void SetText(string text)
    {
        RetryOnBusy(() => WithClipboard(() =>
        {
            PInvoke.EmptyClipboard();
            SetUnicodeText(text ?? string.Empty);
            return 0;
        }));
    }

    /// <inheritdoc />
    public string GetText()
    {
        return RetryOnBusy(() => WithClipboard(() =>
        {
            if (!PInvoke.IsClipboardFormatAvailable(CfUnicodeText))
            {
                return string.Empty;
            }

            return ReadUnicodeText() ?? string.Empty;
        }));
    }

    /// <inheritdoc />
    public void SetHTML(string html, string fallbackText)
    {
        RetryOnBusy(() => WithClipboard(() =>
        {
            PInvoke.EmptyClipboard();
            SetUnicodeText(fallbackText ?? string.Empty);
            var htmlBytes = BuildCfHtmlBytes(html ?? string.Empty);
            WriteClipboardFormat(RegisterFormat(HtmlFormatName), htmlBytes);
            return 0;
        }));
    }

    /// <inheritdoc />
    public string GetHTML()
    {
        return RetryOnBusy(() => WithClipboard(() =>
        {
            var format = RegisterFormat(HtmlFormatName);
            if (format == 0 || !PInvoke.IsClipboardFormatAvailable(format))
            {
                return string.Empty;
            }

            var bytes = ReadClipboardBytes(format);
            if (bytes.Length == 0)
            {
                return string.Empty;
            }

            var nullIndex = Array.IndexOf(bytes, (byte)0);
            var length = nullIndex >= 0 ? nullIndex : bytes.Length;
            return Encoding.UTF8.GetString(bytes, 0, length);
        }));
    }

    /// <inheritdoc />
    public void SetImage(byte[] imageData)
    {
        if (imageData is null || imageData.Length == 0)
        {
            return;
        }

        if (!Win32BitmapHelper.TryDecodeToBgra(imageData, out var width, out var height, out var bgra))
        {
            return;
        }

        var dibBytes = BuildDibFromBgra(bgra, width, height);
        var pngBytes = Win32BitmapHelper.EncodeBgraToPng(bgra, width, height);

        RetryOnBusy(() => WithClipboard(() =>
        {
            PInvoke.EmptyClipboard();
            WriteClipboardFormat(CfDib, dibBytes);

            // 同时提供 PNG 格式供 Chromium / Office 等现代应用直接读取（失败不影响 CF_DIB 已写入的数据）。
            try
            {
                var pngFormat = RegisterFormat(PngFormatName);
                if (pngFormat != 0)
                {
                    WriteClipboardFormat(pngFormat, pngBytes);
                }
            }
            catch
            {
                // PNG 附加格式写入失败时忽略。
            }

            return 0;
        }));
    }

    /// <inheritdoc />
    public byte[]? GetImage()
    {
        return RetryOnBusy(() => WithClipboard<byte[]?>(() =>
        {
            // 优先读取原始 PNG 剪贴板格式，避免 DIB 重编码损失。
            var pngFormat = RegisterFormat(PngFormatName);
            if (pngFormat != 0 && PInvoke.IsClipboardFormatAvailable(pngFormat))
            {
                var pngBytes = ReadClipboardBytes(pngFormat);
                if (pngBytes.Length > 0)
                {
                    return pngBytes;
                }
            }

            if (!PInvoke.IsClipboardFormatAvailable(CfDib))
            {
                return null;
            }

            var dib = ReadClipboardBytes(CfDib);
            return TryEncodeDibToPng(dib, out var encoded) ? encoded : null;
        }));
    }

    /// <inheritdoc />
    public void SetFiles(string[] files)
    {
        if (files is null || files.Length == 0)
        {
            return;
        }

        RetryOnBusy(() => WithClipboard(() =>
        {
            PInvoke.EmptyClipboard();
            WriteClipboardFormat(CfHdrop, BuildHDropBytes(files));
            return 0;
        }));
    }

    /// <inheritdoc />
    public string[] GetFiles()
    {
        return RetryOnBusy(() => WithClipboard(() =>
        {
            if (!PInvoke.IsClipboardFormatAvailable(CfHdrop))
            {
                return Array.Empty<string>();
            }

            var handle = PInvoke.GetClipboardData(CfHdrop);
            var hdropPtr = (IntPtr)handle;
            if (hdropPtr == IntPtr.Zero)
            {
                return Array.Empty<string>();
            }

            // 剪贴板拥有的 HDROP 句柄不得调用 DragFinish / GlobalFree。
            var hdrop = new WinHDrop(hdropPtr);
            var count = PInvoke.DragQueryFile(hdrop, 0xFFFFFFFFu, Span<char>.Empty);
            var files = new List<string>((int)count);
            for (var i = 0u; i < count; i++)
            {
                var length = PInvoke.DragQueryFile(hdrop, i, Span<char>.Empty);
                if (length == 0)
                {
                    continue;
                }

                var buffer = new char[length];
                var copied = PInvoke.DragQueryFile(hdrop, i, buffer.AsSpan());
                files.Add(new string(buffer, 0, (int)Math.Min(copied, length)));
            }

            return files.ToArray();
        }));
    }

    /// <inheritdoc />
    public void Clear()
    {
        RetryOnBusy(() => WithClipboard(() =>
        {
            PInvoke.EmptyClipboard();
            return 0;
        }));
    }

    /// <summary>在同一个同步调用栈内打开并关闭剪贴板，绝不跨 await。</summary>
    private static T WithClipboard<T>(Func<T> action)
    {
        if (!PInvoke.OpenClipboard(default))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            return action();
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    private static uint RegisterFormat(string name)
        => PInvoke.RegisterClipboardFormat(name);

    private static void SetUnicodeText(string text)
    {
        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        WriteClipboardFormat(CfUnicodeText, bytes);
    }

    private static string? ReadUnicodeText()
    {
        var handle = PInvoke.GetClipboardData(CfUnicodeText);
        var ptrValue = (IntPtr)handle;
        if (ptrValue == IntPtr.Zero)
        {
            return null;
        }

        return ReadGlobalString(ptrValue);
    }

    private static unsafe string? ReadGlobalString(IntPtr hGlobal)
    {
        var hg = (HGLOBAL)hGlobal;
        var ptr = (nint)PInvoke.GlobalLock(hg);
        if (ptr == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(ptr);
        }
        finally
        {
            PInvoke.GlobalUnlock(hg);
        }
    }

    private static byte[] ReadClipboardBytes(uint format)
    {
        var handle = PInvoke.GetClipboardData(format);
        var hGlobal = (HGLOBAL)(IntPtr)handle;
        if ((IntPtr)hGlobal == IntPtr.Zero)
        {
            return [];
        }

        return CopyGlobalBytes(hGlobal);
    }

    private static unsafe byte[] CopyGlobalBytes(HGLOBAL hGlobal)
    {
        var size = PInvoke.GlobalSize(hGlobal);
        if (size == 0 || size > 512u * 1024u * 1024u)
        {
            return [];
        }

        var ptr = PInvoke.GlobalLock(hGlobal);
        if (ptr == null)
        {
            return [];
        }

        try
        {
            var result = new byte[(int)size];
            new ReadOnlySpan<byte>(ptr, result.Length).CopyTo(result);
            return result;
        }
        finally
        {
            PInvoke.GlobalUnlock(hGlobal);
        }
    }

    private static unsafe void WriteClipboardFormat(uint format, byte[] data)
    {
        var hg = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, (nuint)Math.Max(1, data.Length));
        if ((IntPtr)hg == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        var ownershipTransferred = false;
        try
        {
            var ptr = PInvoke.GlobalLock(hg);
            if (ptr == null)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                data.AsSpan().CopyTo(new Span<byte>(ptr, data.Length));
            }
            finally
            {
                PInvoke.GlobalUnlock(hg);
            }

            // 传入原始 HANDLE 选择非 SafeHandle 重载，成功后系统接管 HGLOBAL 所有权。
            var result = PInvoke.SetClipboardData(format, (HANDLE)(IntPtr)hg);
            if ((IntPtr)result == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            ownershipTransferred = true;
        }
        finally
        {
            if (!ownershipTransferred)
            {
                PInvoke.GlobalFree(hg);
            }
        }
    }

    /// <summary>按 CF_HTML 规范构造带 10 位定宽偏移头的 UTF-8 负载（偏移按字节计算）。</summary>
    private static byte[] BuildCfHtmlBytes(string html)
    {
        const string headerTemplate =
            "Version:0.9\r\nStartHTML:{0,10:D10}\r\nEndHTML:{1,10:D10}\r\nStartFragment:{2,10:D10}\r\nEndFragment:{3,10:D10}\r\n";
        const string prefix = "<html><body><!--StartFragment-->";
        const string suffix = "<!--EndFragment--></body></html>";

        // 先用定宽占位计算头部长度（回填后长度不变）。
        var headerLength = string.Format(headerTemplate, 0, 0, 0, 0).Length;
        var prefixBytes = Encoding.UTF8.GetBytes(prefix);
        var htmlBytes = Encoding.UTF8.GetBytes(html);
        var suffixBytes = Encoding.UTF8.GetBytes(suffix);

        var startHtml = headerLength;
        var startFragment = startHtml + prefixBytes.Length;
        var endFragment = startFragment + htmlBytes.Length;
        var endHtml = endFragment + suffixBytes.Length;

        var header = string.Format(headerTemplate, startHtml, endHtml, startFragment, endFragment);
        using var ms = new MemoryStream();
        var headerBytes = Encoding.ASCII.GetBytes(header);
        ms.Write(headerBytes, 0, headerBytes.Length);
        ms.Write(prefixBytes, 0, prefixBytes.Length);
        ms.Write(htmlBytes, 0, htmlBytes.Length);
        ms.Write(suffixBytes, 0, suffixBytes.Length);
        ms.WriteByte(0);
        return ms.ToArray();
    }

    /// <summary>构造 DROPFILES（20 字节固定头）+ 双 NUL 结尾的 UTF-16 路径列表。</summary>
    private static byte[] BuildHDropBytes(string[] files)
    {
        const int headerSize = 20; // pFiles(4) + POINT(8) + fNC(4) + fWide(4)
        var pathBytes = Encoding.Unicode.GetBytes(string.Join("\0", files) + "\0\0");
        var result = new byte[headerSize + pathBytes.Length];
        BitConverter.GetBytes((uint)headerSize).CopyTo(result, 0); // pFiles
        BitConverter.GetBytes(1).CopyTo(result, 16); // fWide = TRUE
        Buffer.BlockCopy(pathBytes, 0, result, headerSize, pathBytes.Length);
        return result;
    }

    private static byte[] BuildDibFromBgra(byte[] bgra, int width, int height)
    {
        const int headerSize = 40; // BITMAPINFOHEADER
        var stride = width * 4;
        var dib = new byte[headerSize + (stride * height)];
        BitConverter.GetBytes(headerSize).CopyTo(dib, 0); // biSize
        BitConverter.GetBytes(width).CopyTo(dib, 4); // biWidth
        BitConverter.GetBytes(height).CopyTo(dib, 8); // biHeight 正高度 = bottom-up
        BitConverter.GetBytes((ushort)1).CopyTo(dib, 12); // biPlanes
        BitConverter.GetBytes((ushort)32).CopyTo(dib, 14); // biBitCount
        BitConverter.GetBytes(0u).CopyTo(dib, 16); // biCompression = BI_RGB
        BitConverter.GetBytes(stride * height).CopyTo(dib, 20); // biSizeImage

        for (var row = 0; row < height; row++)
        {
            Buffer.BlockCopy(bgra, row * stride, dib, headerSize + ((height - 1 - row) * stride), stride);
        }

        return dib;
    }

    private static bool TryEncodeDibToPng(byte[] dib, out byte[] png)
    {
        png = [];
        if (dib.Length < 40)
        {
            return false;
        }

        var headerSize = BitConverter.ToInt32(dib, 0);
        var width = BitConverter.ToInt32(dib, 4);
        var rawHeight = BitConverter.ToInt32(dib, 8);
        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToUInt32(dib, 16);

        if (headerSize < 40 || width <= 0 || rawHeight == 0 || compression != 0 || (bitCount != 32 && bitCount != 24))
        {
            return false;
        }

        var height = Math.Abs(rawHeight);
        var sourceStride = ((width * bitCount + 31) / 32) * 4;
        if (headerSize > dib.Length - (long)sourceStride * height)
        {
            return false;
        }

        var bgra = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
        {
            var sourceRow = rawHeight > 0 ? height - 1 - row : row;
            var srcOffset = headerSize + (sourceRow * sourceStride);
            for (var col = 0; col < width; col++)
            {
                var s = srcOffset + (col * (bitCount / 8));
                var d = ((row * width) + col) * 4;
                bgra[d] = dib[s];         // B
                bgra[d + 1] = dib[s + 1]; // G
                bgra[d + 2] = dib[s + 2]; // R
                bgra[d + 3] = bitCount == 32 ? dib[s + 3] : (byte)255; // A
            }
        }

        png = Win32BitmapHelper.EncodeBgraToPng(bgra, width, height);
        return true;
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
