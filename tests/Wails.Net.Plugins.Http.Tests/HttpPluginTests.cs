using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Wails.Net.Application.Commands;
using Wails.Net.Application.Plugins;
using Wails.Net.Application.Security;
using Wails.Net.Plugins.Http;

namespace Wails.Net.Plugins.Http.Tests;

public class HttpPluginTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Test]
    public async Task Plugin_Name_MatchesCommandPrefix()
    {
        var plugin = new HttpPlugin();
        await Assert.That(plugin.Name).IsEqualTo("http");
    }

    [Test]
    public async Task Get_ReturnsSuccessStatusBodyAndContentType()
    {
        await using var server = LoopbackHttpServer.Create(_ => new HttpResponseData(
            200, "text/plain", "hello from loopback"));
        var commands = CreateCommands();

        var result = await InvokeAsync(commands, "http.get", [server.Url + "/ok"]);

        await Assert.That(result.StatusCode).IsEqualTo(200);
        await Assert.That(result.Ok).IsTrue();
        await Assert.That(result.Body).IsEqualTo("hello from loopback");
        await Assert.That(result.ContentType).IsEqualTo("text/plain");
        await Assert.That(server.RequestCount).IsEqualTo(1);
    }

    [Test]
    public async Task Post_SendsRequestBodyThroughCommandContract()
    {
        const string requestBody = """{"name":"wails"}""";
        await using var server = LoopbackHttpServer.Create(request =>
            new HttpResponseData(200, "text/plain", $"{request.Method}:{request.Body}"));
        var commands = CreateCommands();

        var result = await InvokeAsync(commands, "http.post", [server.Url + "/echo", requestBody]);

        await Assert.That(result.StatusCode).IsEqualTo(200);
        await Assert.That(result.Body).IsEqualTo($"POST:{requestBody}");
        await Assert.That(server.LastRequestBody).IsEqualTo(requestBody);
    }

    [Test]
    public async Task Get_ErrorStatus_ReturnsResponseInsteadOfThrowing()
    {
        await using var server = LoopbackHttpServer.Create(_ => new HttpResponseData(
            404, "text/plain", "missing"));
        var commands = CreateCommands();

        var result = await InvokeAsync(commands, "http.get", [server.Url + "/missing"]);

        await Assert.That(result.StatusCode).IsEqualTo(404);
        await Assert.That(result.Ok).IsFalse();
        await Assert.That(result.Body).IsEqualTo("missing");
    }

    [Test]
    public async Task Fetch_UrlScope_RejectsOutsideAndAllowsMatchingUrl()
    {
        await using var server = LoopbackHttpServer.Create(request => new HttpResponseData(
            200, "text/plain", request.Path));
        var commands = CreateCommands();
        var manager = CreatePermissionManager("http:allow-fetch");
        var scope = new UrlScope();
        scope.AddPattern(server.Url + "/allowed*");
        manager.SetScope("http:allow-fetch", scope);
        var dispatcher = CreateDispatcher(commands, manager);

        var denied = await DispatchAsync(dispatcher, "http.fetch", new
        {
            url = server.Url + "/denied",
            method = "GET"
        });

        await Assert.That(denied.Success).IsFalse();
        await Assert.That(denied.Error).Contains("Scope denied");
        await Assert.That(server.RequestCount).IsEqualTo(0);

        var allowed = await DispatchAsync(dispatcher, "http.fetch", new
        {
            url = server.Url + "/allowed",
            method = "GET"
        });

        await Assert.That(allowed.Success).IsTrue();
        var result = (HttpResponseResult)allowed.Result!;
        await Assert.That(result.Body).IsEqualTo("/allowed");
        await Assert.That(server.RequestCount).IsEqualTo(1);
    }

    private static CommandRegistry CreateCommands()
    {
        var commands = new CommandRegistry();
        new HttpPlugin().Configure(new SimplePluginContext(commands));
        return commands;
    }

    private static async Task<HttpResponseResult> InvokeAsync(
        CommandRegistry commands,
        string name,
        object?[] args)
    {
        var dispatcher = CreateDispatcher(commands, permissionManager: null);
        var response = await DispatchAsync(dispatcher, name, args);
        await Assert.That(response.Success).IsTrue();
        return (HttpResponseResult)response.Result!;
    }

    private static CommandDispatcher CreateDispatcher(
        CommandRegistry commands,
        PermissionManager? permissionManager)
        => new(
            commands,
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<CommandDispatcher>.Instance,
            permissionManager);

    private static PermissionManager CreatePermissionManager(string permission)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new PermissionOptions
        {
            Mode = PermissionMode.Compatibility,
            Enabled = true,
            DenyByDefault = true,
            Permissions = [permission]
        });
        return new PermissionManager(options, NullLogger<PermissionManager>.Instance);
    }

    private static Task<InvokeResponse> DispatchAsync(
        CommandDispatcher dispatcher,
        string name,
        object? argument)
        => DispatchAsync(dispatcher, name, [argument]);

    private static async Task<InvokeResponse> DispatchAsync(
        CommandDispatcher dispatcher,
        string name,
        object?[] args)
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
        public Microsoft.Extensions.Configuration.IConfiguration Configuration { get; } =
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        public Microsoft.Extensions.Logging.ILoggerFactory LoggerFactory { get; } =
            NullLoggerFactory.Instance;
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

    private sealed record HttpRequestData(string Method, string Path, string Body);

    private sealed record HttpResponseData(int StatusCode, string ContentType, string Body);

    /// <summary>
    /// 仅绑定动态 loopback 端口的极简 HTTP 服务，避免外网依赖和固定端口冲突。
    /// </summary>
    private sealed class LoopbackHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<HttpRequestData, HttpResponseData> _handler;
        private readonly Task _acceptTask;
        private readonly List<Task> _clientTasks = [];
        private readonly Lock _clientTasksLock = new();
        private int _requestCount;
        private string? _lastRequestBody;

        private LoopbackHttpServer(
            TcpListener listener,
            Func<HttpRequestData, HttpResponseData> handler)
        {
            _listener = listener;
            _handler = handler;
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _acceptTask = AcceptClientsAsync();
        }

        public string Url { get; }

        public int RequestCount => Volatile.Read(ref _requestCount);

        public string? LastRequestBody => Volatile.Read(ref _lastRequestBody);

        public static LoopbackHttpServer Create(Func<HttpRequestData, HttpResponseData> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            return new LoopbackHttpServer(listener, handler);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();

            try
            {
                await _acceptTask;
            }
            catch (OperationCanceledException)
            {
            }

            Task[] clients;
            lock (_clientTasksLock)
            {
                clients = [.. _clientTasks];
            }

            try
            {
                await Task.WhenAll(clients).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                // 测试请求均为短响应；清理阶段不允许单个异常连接阻止其余临时资源释放。
            }

            _cts.Dispose();
        }

        private async Task AcceptClientsAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException) when (_cts.IsCancellationRequested)
                {
                    break;
                }

                var clientTask = HandleClientAsync(client);
                lock (_clientTasksLock)
                {
                    _clientTasks.Add(clientTask);
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    var headerText = await ReadHeadersAsync(stream, _cts.Token);
                    var lines = headerText.Split("\r\n", StringSplitOptions.None);
                    var requestLine = lines[0].Split(' ');
                    var method = requestLine[0];
                    var path = requestLine[1];
                    var contentLength = 0;

                    foreach (var line in lines.Skip(1))
                    {
                        var separator = line.IndexOf(':', StringComparison.Ordinal);
                        if (separator > 0 &&
                            line[..separator].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            contentLength = int.Parse(line[(separator + 1)..].Trim());
                        }
                    }

                    if (contentLength > 64 * 1024)
                    {
                        throw new InvalidOperationException("测试请求体超过 64 KiB 限制。");
                    }

                    var bodyBytes = new byte[contentLength];
                    if (contentLength > 0)
                    {
                        await stream.ReadExactlyAsync(bodyBytes, _cts.Token);
                    }

                    var body = Encoding.UTF8.GetString(bodyBytes);
                    Volatile.Write(ref _lastRequestBody, body);
                    Interlocked.Increment(ref _requestCount);

                    var response = _handler(new HttpRequestData(method, path, body));
                    var responseBytes = Encoding.UTF8.GetBytes(response.Body);
                    var statusText = response.StatusCode == 404 ? "Not Found" : "OK";
                    var headerBytes = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {response.StatusCode} {statusText}\r\n" +
                        $"Content-Type: {response.ContentType}; charset=utf-8\r\n" +
                        $"Content-Length: {responseBytes.Length}\r\n" +
                        "Connection: close\r\n\r\n");

                    await stream.WriteAsync(headerBytes, _cts.Token);
                    await stream.WriteAsync(responseBytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                    // 客户端断开或测试清理取消连接时无需让接受循环失败。
                }
            }
        }

        private static async Task<string> ReadHeadersAsync(
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            var headers = new StringBuilder();
            var oneByte = new byte[1];

            while (headers.Length < 16 * 1024)
            {
                var read = await stream.ReadAsync(oneByte, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                headers.Append((char)oneByte[0]);
                if (headers.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    return headers.ToString();
                }
            }

            throw new IOException("未能读取完整的 loopback HTTP 请求头。");
        }
    }
}
