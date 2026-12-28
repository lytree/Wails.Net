using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wails.Net.Application.Platform;

/// <summary>Windows 原生和自绘宿主共享的单实例锁与参数转交，对应 Wails v3 application_single_instance.go。</summary>
public sealed class WindowsSingleInstance : IDisposable
{
    private const int MaxBytes = 512 * 1024;
    private readonly CancellationTokenSource _closed = new();
    private Mutex? _mutex;
    private string? _pipeName;
    private int _disposed;

    /// <summary>保留原有全局锁名。只有首实例持有句柄，参数通过当前用户专用管道传输。</summary>
    public bool Acquire(string uniqueId)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (string.IsNullOrEmpty(uniqueId)) return true;
        _pipeName = "Wails.Net." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uniqueId)));
        var mutex = new Mutex(false, @"Global\" + uniqueId, out var created);
        if (created) _mutex = mutex;
        else mutex.Dispose();
        return created;
    }

    /// <summary>调度器就绪后开始监听，避免首个窗口尚未创建时丢失参数。</summary>
    public void Start(IPlatformApp platform)
    {
        if (_mutex is null || _pipeName is null || _disposed != 0) return;
        _ = ListenAsync(platform, _pipeName, _closed.Token);
    }

    private static async Task ListenAsync(IPlatformApp platform, string name, CancellationToken stopped)
    {
        try
        {
            using var server = new NamedPipeServerStream(name, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            while (!stopped.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(stopped).ConfigureAwait(false);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopped);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    var header = new byte[sizeof(int)];
                    await server.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
                    var length = BitConverter.ToInt32(header);
                    if (length is <= 0 or > MaxBytes) continue;
                    var payload = new byte[length];
                    await server.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
                    if (JsonSerializer.Deserialize(payload, InstanceJson.Default.StringArray) is not { } args
                        || args.Any(static arg => arg is null)) continue;
                    platform.DispatchOnMainThread(() =>
                    {
                        if (!stopped.IsCancellationRequested) Application.Get()?.RaiseSecondInstanceLaunched(args);
                    });
                }
                catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException)
                {
                    // 客户端断开或超时不应终止后续实例的参数接收。
                }
                finally { server.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        catch (Exception ex) { Application.Get()?.Error(ex); }
    }

    /// <summary>向首实例写入长度受限的参数。首实例退出时不阻塞次实例退出。</summary>
    public void Notify(string[] args)
    {
        if (_pipeName is null) return;
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(args, InstanceJson.Default.StringArray);
            if (payload.Length > MaxBytes) throw new InvalidDataException("单实例参数超过 512 KiB。");
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            client.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
            client.WriteAsync(BitConverter.GetBytes(payload.Length), timeout.Token).GetAwaiter().GetResult();
            client.WriteAsync(payload, timeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            Application.Get()?.Error(ex);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closed.Cancel();
        Interlocked.Exchange(ref _mutex, null)?.Dispose();
    }
}

[JsonSerializable(typeof(string[]))]
internal partial class InstanceJson : JsonSerializerContext;
