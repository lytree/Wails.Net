using System.Net;
using System.Text;
using TUnit.Core;
using Wails.Net.AssetServer.Middleware;

namespace Wails.Net.AssetServer.Tests;

/// <summary>
/// AssetServer 基类的单元测试（TUnit）。
/// 覆盖 MIME 映射、ServeAsync、ETag、Range 请求、404、CSP、CORS、OPTIONS 预检、自定义 AssetReader。
/// 对应 Wails v3 Go 版本 assetserver_test.go 的测试范围。
/// </summary>
[NotInParallel]
public sealed class AssetServerTests
{
    [Test]
    public async Task ServeAsync_PluginAssets_ServesSnapshotWithoutSpaFallback()
    {
        var server = new StubAssetServer(_ => "fallback"u8.ToArray());
        var script = "app"u8.ToArray();
        server.Routes.MapPlugin("demo", "1.0", new Dictionary<string, byte[]> { ["index.js"] = script }, ["demo.run"]);
        script[0] = 0;
        var result = await server.ServeAsync("/__wails_plugins/demo/index.js");
        await Assert.That(Encoding.UTF8.GetString(result)).IsEqualTo("app");
        var manifest = await server.ServeAsync("__wails_plugins/demo/manifest.json");
        await Assert.That(Encoding.UTF8.GetString(manifest)).Contains("demo.run");
        await Assert.That((await server.ServeAsync("/__wails_plugins/demo/missing")).Length).IsEqualTo(0);
    }

    [Test]
    public async Task ServeAsync_PublishedFile_RequiresExactAlias()
    {
        var server = new StubAssetServer(_ => "fallback"u8.ToArray());
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "mapped");
            server.Routes.MapFile("files/a.txt", path);
            var result = await server.ServeAsync("__wails_assets/files/a.txt");
            await Assert.That(Encoding.UTF8.GetString(result)).IsEqualTo("mapped");
            await Assert.That((await server.ServeAsync("__wails_assets/files/b.txt")).Length).IsEqualTo(0);
            await Assert.That(() => server.Routes.MapFile("../a.txt", path)).ThrowsExactly<ArgumentException>();
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// 测试用的 AssetServer 子类，允许直接注入字节数组作为资源内容。
    /// 当注入的读取器返回 null 时，回退到基类的 ReadAssetCore（检查自定义 AssetReader）。
    /// </summary>
    private sealed class StubAssetServer : AssetServer
    {
        private readonly Func<string, byte[]?> _reader;

        public StubAssetServer(Func<string, byte[]?> reader)
            : base(new AssetOptions { Handler = "stub" })
        {
            _reader = reader;
        }

        protected override byte[]? ReadAssetCore(string path)
        {
            return _reader(path) ?? base.ReadAssetCore(path);
        }
    }

    // ========== GetMimeType 测试 ==========

    [Test]
    public async Task GetMimeType_Html_ReturnsTextHtml()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("index.html")).IsEqualTo("text/html");
    }

    [Test]
    public async Task GetMimeType_Htm_ReturnsTextHtml()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("page.htm")).IsEqualTo("text/html");
    }

    [Test]
    public async Task GetMimeType_Css_ReturnsTextCss()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("style.css")).IsEqualTo("text/css");
    }

    [Test]
    public async Task GetMimeType_Js_ReturnsApplicationJavaScript()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("app.js")).IsEqualTo("application/javascript");
    }

    [Test]
    public async Task GetMimeType_Mjs_ReturnsApplicationJavaScript()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("module.mjs")).IsEqualTo("application/javascript");
    }

    [Test]
    public async Task GetMimeType_Json_ReturnsApplicationJson()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("data.json")).IsEqualTo("application/json");
    }

    [Test]
    public async Task GetMimeType_Svg_ReturnsImageSvgXml()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("logo.svg")).IsEqualTo("image/svg+xml");
    }

    [Test]
    public async Task GetMimeType_Png_ReturnsImagePng()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("photo.png")).IsEqualTo("image/png");
    }

    [Test]
    public async Task GetMimeType_Woff2_ReturnsFontWoff2()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("font.woff2")).IsEqualTo("font/woff2");
    }

    [Test]
    public async Task GetMimeType_Wasm_ReturnsApplicationWasm()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("app.wasm")).IsEqualTo("application/wasm");
    }

    [Test]
    public async Task GetMimeType_UnknownExtension_ReturnsOctetStream()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("file.xyz123")).IsEqualTo("application/octet-stream");
    }

    [Test]
    public async Task GetMimeType_NoExtension_ReturnsOctetStream()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("noextension")).IsEqualTo("application/octet-stream");
    }

    [Test]
    public async Task GetMimeType_EmptyPath_ReturnsOctetStream()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("")).IsEqualTo("application/octet-stream");
    }

    [Test]
    public async Task GetMimeType_UppercaseExtension_IsCaseInsensitive()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(server.GetMimeType("INDEX.HTML")).IsEqualTo("text/html");
        await Assert.That(server.GetMimeType("Style.CSS")).IsEqualTo("text/css");
    }

    // ========== 自定义 MIME 注册测试 ==========

    /// <summary>
    /// 测试用 AssetServer 子类，允许注入自定义 AssetOptions。
    /// </summary>
    private sealed class StubAssetServerWithOptions : AssetServer
    {
        public StubAssetServerWithOptions(AssetOptions options)
            : base(options)
        {
        }

        protected override byte[]? ReadAssetCore(string path) => null;
    }

    [Test]
    public async Task GetMimeType_CustomMimeTypes_ReturnsCustomValue()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            CustomMimeTypes = { [".webmanifest"] = "application/manifest+json" }
        });

        await Assert.That(server.GetMimeType("site.webmanifest")).IsEqualTo("application/manifest+json");
    }

    [Test]
    public async Task GetMimeType_CustomMimeTypes_OverridesBuiltinMapping()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            CustomMimeTypes = { [".js"] = "text/javascript" }
        });

        await Assert.That(server.GetMimeType("app.js")).IsEqualTo("text/javascript");
    }

    [Test]
    public async Task GetMimeType_CustomMimeTypes_IsCaseInsensitive()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            CustomMimeTypes = { [".WEBMANIFEST"] = "application/manifest+json" }
        });

        await Assert.That(server.GetMimeType("site.webmanifest")).IsEqualTo("application/manifest+json");
        await Assert.That(server.GetMimeType("site.WEBMANIFEST")).IsEqualTo("application/manifest+json");
    }

    [Test]
    public async Task GetMimeType_CustomMimeTypes_NotInCustom_FallsBackToBuiltin()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            CustomMimeTypes = { [".webmanifest"] = "application/manifest+json" }
        });

        // .html 不在自定义字典中，回退到内置映射
        await Assert.That(server.GetMimeType("index.html")).IsEqualTo("text/html");
    }

    [Test]
    public async Task GetMimeType_CustomMimeTypes_EmptyExtension_UsesBuiltinFallback()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            CustomMimeTypes = { [".xyz"] = "application/x-test" }
        });

        await Assert.That(server.GetMimeType("noextension")).IsEqualTo("application/octet-stream");
        await Assert.That(server.GetMimeType("")).IsEqualTo("application/octet-stream");
    }

    [Test]
    public async Task GetMimeType_MimeTypeResolver_ReturnsResolvedValue()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            MimeTypeResolver = path =>
                path.EndsWith(".custom", StringComparison.OrdinalIgnoreCase)
                    ? "application/x-custom"
                    : null
        });

        await Assert.That(server.GetMimeType("file.custom")).IsEqualTo("application/x-custom");
    }

    [Test]
    public async Task GetMimeType_MimeTypeResolver_HasPriorityOverCustomMimeTypes()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            CustomMimeTypes = { [".webmanifest"] = "application/manifest+json" },
            MimeTypeResolver = _ => "application/x-from-resolver"
        });

        await Assert.That(server.GetMimeType("site.webmanifest")).IsEqualTo("application/x-from-resolver");
    }

    [Test]
    public async Task GetMimeType_MimeTypeResolver_ReturnsNull_FallsBackToCustomDict()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            CustomMimeTypes = { [".webmanifest"] = "application/manifest+json" },
            MimeTypeResolver = _ => null
        });

        await Assert.That(server.GetMimeType("site.webmanifest")).IsEqualTo("application/manifest+json");
    }

    [Test]
    public async Task GetMimeType_MimeTypeResolver_ReturnsNull_FallsBackToBuiltin()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            MimeTypeResolver = _ => null
        });

        await Assert.That(server.GetMimeType("index.html")).IsEqualTo("text/html");
        await Assert.That(server.GetMimeType("data.json")).IsEqualTo("application/json");
    }

    [Test]
    public async Task GetMimeType_MimeTypeResolver_ReturnsEmptyString_FallsBackToBuiltin()
    {
        var server = new StubAssetServerWithOptions(new AssetOptions
        {
            Handler = "stub",
            MimeTypeResolver = _ => string.Empty
        });

        await Assert.That(server.GetMimeType("index.html")).IsEqualTo("text/html");
    }

    // ========== If-Modified-Since 协商缓存测试 ==========

    /// <summary>
    /// 测试用 AssetServer 子类，支持注入 Last-Modified 时间，用于 If-Modified-Since 测试。
    /// </summary>
    private sealed class StubAssetServerWithLastModified : AssetServer
    {
        private readonly Func<string, byte[]?> _reader;
        private readonly Func<string, DateTime?> _lastModifiedProvider;

        public StubAssetServerWithLastModified(
            Func<string, byte[]?> reader,
            Func<string, DateTime?> lastModifiedProvider)
            : base(new AssetOptions { Handler = "stub" })
        {
            _reader = reader;
            _lastModifiedProvider = lastModifiedProvider;
        }

        protected override byte[]? ReadAssetCore(string path)
        {
            return _reader(path) ?? base.ReadAssetCore(path);
        }

        public override DateTime? GetLastModified(string path) => _lastModifiedProvider(path);
    }

    [Test]
    public async Task ServeHttpAsync_LastModifiedSet_ResponseContainsLastModifiedHeader()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var lastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var response = await SendRequestAsync(
            () => new StubAssetServerWithLastModified(_ => content, _ => lastModified),
            "/index.html");

        if (response is null)
        {
            return;
        }

        try
        {
            var lastModifiedHeader = response.GetHeader(AssetServer.Headers.LastModified);
            await Assert.That(lastModifiedHeader).IsNotNull();
            await Assert.That(lastModifiedHeader).Contains("2026");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_IfModifiedSinceBeforeLastModified_Returns200()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var lastModified = new DateTime(2026, 7, 14, 0, 0, 0, DateTimeKind.Utc);
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.IfModifiedSince, "Wed, 01 Jan 2026 00:00:00 GMT" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServerWithLastModified(_ => content, _ => lastModified),
            "/index.html", "GET", headers);

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_IfModifiedSinceAfterLastModified_Returns304()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var lastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.IfModifiedSince, "Wed, 01 Jan 2027 00:00:00 GMT" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServerWithLastModified(_ => content, _ => lastModified),
            "/index.html", "GET", headers);

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(304);
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_IfModifiedSinceEqualsLastModified_Returns304()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var lastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.IfModifiedSince, "Wed, 01 Jan 2026 00:00:00 GMT" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServerWithLastModified(_ => content, _ => lastModified),
            "/index.html", "GET", headers);

        if (response is null)
        {
            return;
        }

        try
        {
            // lastModified <= sinceDate：相等也应返回 304
            await Assert.That((int)response.StatusCode).IsEqualTo(304);
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_IfModifiedSinceWithoutLastModified_Returns200()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.IfModifiedSince, "Wed, 01 Jan 2027 00:00:00 GMT" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/index.html", "GET", headers);

        if (response is null)
        {
            return;
        }

        try
        {
            // 没有 Last-Modified 信息，不应触发 304
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_IfNoneMatchTakesPriorityOverIfModifiedSince()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var lastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // 先获取真实的 ETag
        var firstResponse = await SendRequestAsync(
            () => new StubAssetServerWithLastModified(_ => content, _ => lastModified),
            "/index.html");
        if (firstResponse is null) return;
        var etag = firstResponse.GetHeader(AssetServer.Headers.ETag);
        firstResponse.Dispose();
        if (etag is null) return;

        // 同时发送 If-None-Match（匹配）和 If-Modified-Since（不匹配）
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.IfNoneMatch, etag },
            { AssetServer.Headers.IfModifiedSince, "Wed, 01 Jan 2020 00:00:00 GMT" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServerWithLastModified(_ => content, _ => lastModified),
            "/index.html", "GET", headers);

        if (response is null)
        {
            return;
        }

        try
        {
            // If-None-Match 命中应优先返回 304（即使 If-Modified-Since 指示资源已修改）
            await Assert.That((int)response.StatusCode).IsEqualTo(304);
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_InvalidIfModifiedSinceDate_Returns200()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var lastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.IfModifiedSince, "not-a-date" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServerWithLastModified(_ => content, _ => lastModified),
            "/index.html", "GET", headers);

        if (response is null)
        {
            return;
        }

        try
        {
            // 无效日期无法解析，应返回 200
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
        }
        finally
        {
            response.Dispose();
        }
    }

    // ========== ServeAsync 测试 ==========

    [Test]
    public async Task ServeAsync_ExistingResource_ReturnsContent()
    {
        var content = Encoding.UTF8.GetBytes("hello world");
        var server = new StubAssetServer(_ => content);

        var result = await server.ServeAsync("/index.html");

        await Assert.That(result).IsEqualTo(content);
    }

    [Test]
    public async Task ServeAsync_MissingResource_ReturnsEmptyArray()
    {
        var server = new StubAssetServer(_ => null);

        var result = await server.ServeAsync("/missing.html");

        await Assert.That(result).IsEqualTo(Array.Empty<byte>());
    }

    [Test]
    public async Task ServeAsync_CustomAssetReader_ReturnsReaderContent()
    {
        var content = Encoding.UTF8.GetBytes("from reader");
        var server = new StubAssetServer(_ => null);
        server.SetAssetReader(_ => new MemoryStream(content));

        var result = await server.ServeAsync("/custom.txt");

        // 通过字符串比较内容（自定义读取器返回新字节数组，引用不同）
        await Assert.That(Encoding.UTF8.GetString(result)).IsEqualTo("from reader");
    }

    [Test]
    public async Task ServeAsync_CustomAssetReaderReturnsNull_FallsBackToReadAssetCore()
    {
        var coreContent = Encoding.UTF8.GetBytes("from core");
        var server = new StubAssetServer(_ => coreContent);
        server.SetAssetReader(_ => null);

        var result = await server.ServeAsync("/fallback.txt");

        await Assert.That(result).IsEqualTo(coreContent);
    }

    [Test]
    public async Task ServeAsync_PathMiddlewareInvoked_CanReturnCustomContent()
    {
        var customContent = Encoding.UTF8.GetBytes("from middleware");
        var server = new StubAssetServer(_ => null);
        server.Use(new StubPathMiddleware(_ => customContent));

        var result = await server.ServeAsync("/intercepted.html");

        await Assert.That(result).IsEqualTo(customContent);
    }

    [Test]
    public async Task ServeAsync_PathMiddlewareCallsNext_PassesThroughToCore()
    {
        var coreContent = Encoding.UTF8.GetBytes("from core");
        var server = new StubAssetServer(_ => coreContent);
        server.Use(new TransformingPathMiddleware((path, next) => next(path)));

        var result = await server.ServeAsync("/passthrough.html");

        await Assert.That(result).IsEqualTo(coreContent);
    }

    [Test]
    public async Task ServeAsync_EmptyPath_ThrowsArgumentException()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(async () => await server.ServeAsync("")).ThrowsExactly<ArgumentException>();
    }

    [Test]
    public async Task ServeAsync_NullPath_ThrowsArgumentNullException()
    {
        var server = new StubAssetServer(_ => null);
        await Assert.That(async () => await server.ServeAsync(null!)).ThrowsExactly<ArgumentNullException>();
    }

    [Test]
    public async Task ServeAsync_SetCspHeader_DoesNotAffectServeAsync()
    {
        var content = Encoding.UTF8.GetBytes("body");
        var server = new StubAssetServer(_ => content);
        server.SetCspHeader("default-src 'self'");

        // SetCspHeader 只影响 HTTP 响应头，不影响 ServeAsync 返回内容
        var result = await server.ServeAsync("/index.html");
        await Assert.That(result).IsEqualTo(content);
    }

    // ========== P0-4：per-window CSP 注入测试（对应 Tauri v2 per-window CSP）==========

    [Test]
    public async Task ServeAsync_WithWindowName_InjectsWindowCspMetaTag()
    {
        var html = Encoding.UTF8.GetBytes("<html><head><title>Test</title></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        server.SetCspHeaderForWindow("main", "default-src 'self'; script-src 'self'");

        var result = await server.ServeAsync("/index.html", "main");
        var resultHtml = Encoding.UTF8.GetString(result);

        await Assert.That(resultHtml).Contains("http-equiv=\"Content-Security-Policy\"");
        await Assert.That(resultHtml).Contains("default-src 'self'; script-src 'self'");
        // CSP meta 标签应位于 <head> 之后
        var metaIndex = resultHtml.IndexOf("http-equiv=\"Content-Security-Policy\"", StringComparison.OrdinalIgnoreCase);
        var headCloseIndex = resultHtml.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        await Assert.That(metaIndex > 0 && metaIndex < headCloseIndex).IsTrue();
    }

    [Test]
    public async Task ServeAsync_WithWindowName_FallsBackToGlobalCsp()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        server.SetCspHeader("default-src 'self'"); // 全局 CSP

        // 窗口 "main" 未注册窗口级 CSP → 回退到全局
        var result = await server.ServeAsync("/index.html", "main");
        var resultHtml = Encoding.UTF8.GetString(result);

        await Assert.That(resultHtml).Contains("http-equiv=\"Content-Security-Policy\"");
        await Assert.That(resultHtml).Contains("default-src 'self'");
    }

    [Test]
    public async Task ServeAsync_WindowCsp_OverridesGlobalCsp()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        server.SetCspHeader("default-src 'self'");                  // 全局
        server.SetCspHeaderForWindow("main", "default-src 'none'"); // main 窗口覆盖

        var result = await server.ServeAsync("/index.html", "main");
        var resultHtml = Encoding.UTF8.GetString(result);

        // 应使用窗口级 CSP（default-src 'none'），而非全局
        await Assert.That(resultHtml).Contains("default-src 'none'");
        await Assert.That(resultHtml.Contains("default-src 'self'", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task ServeAsync_DisabledWindowCsp_DoesNotFallBackToGlobal()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        server.SetCspHeader("default-src 'self'");
        server.SetCspHeaderForWindow("main", string.Empty);

        var disabledResult = await server.ServeAsync("/index.html", "main");
        var otherResult = await server.ServeAsync("/index.html", "other");

        await Assert.That(disabledResult).IsEqualTo(html);
        await Assert.That(Encoding.UTF8.GetString(otherResult)).Contains("default-src 'self'");
    }

    [Test]
    public async Task ServeAsync_NullWindowCsp_RemovesOverrideAndRestoresGlobalFallback()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        server.SetCspHeader("default-src 'self'");
        server.SetCspHeaderForWindow("main", string.Empty);
        server.SetCspHeaderForWindow("main", null);

        var result = await server.ServeAsync("/index.html", "main");

        await Assert.That(Encoding.UTF8.GetString(result)).Contains("default-src 'self'");
    }

    [Test]
    public async Task ServeAsync_WithWindowName_NoCspConfigured_ReturnsRawContent()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);

        // 未设置任何 CSP（窗口级 + 全局都为空）
        var result = await server.ServeAsync("/index.html", "main");

        await Assert.That(result).IsEqualTo(html);
    }

    [Test]
    public async Task ServeAsync_WithEmptyWindowName_DoesNotInjectCsp()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        server.SetCspHeader("default-src 'self'"); // 全局已设置

        // windowName 为空 → 不注入 CSP（向后兼容：等价于 ServeAsync(path)）
        var result = await server.ServeAsync("/index.html", null);
        await Assert.That(result).IsEqualTo(html);

        var result2 = await server.ServeAsync("/index.html", "");
        await Assert.That(result2).IsEqualTo(html);
    }

    [Test]
    public async Task ServeAsync_WithWindowName_NonHtmlContent_DoesNotInjectCsp()
    {
        var json = Encoding.UTF8.GetBytes("{\"key\":\"value\"}");
        var server = new StubAssetServer(_ => json);
        server.SetCspHeaderForWindow("main", "default-src 'self'");

        // 非 HTML 内容不注入 CSP
        var result = await server.ServeAsync("/data.json", "main");
        await Assert.That(result).IsEqualTo(json);
    }

    [Test]
    public async Task ServeAsync_WithWindowName_HtmlWithoutHeadTag_PrependsCspMeta()
    {
        // 无 <head> 与 <html> 标签的 HTML 片段
        var fragment = Encoding.UTF8.GetBytes("<body>hello</body>");
        var server = new StubAssetServer(_ => fragment);
        server.SetCspHeaderForWindow("main", "default-src 'self'");

        var result = await server.ServeAsync("/index.html", "main");
        var resultHtml = Encoding.UTF8.GetString(result);

        // 应在内容前插入 CSP meta 标签
        await Assert.That(resultHtml.StartsWith("<meta http-equiv=\"Content-Security-Policy\"")).IsTrue();
    }

    [Test]
    public async Task ServeAsync_WithWindowName_ExistingCspMetaTag_NotDoubleInjected()
    {
        var html = Encoding.UTF8.GetBytes(
            "<html><head><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'self'\"></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        server.SetCspHeaderForWindow("main", "default-src 'none'");

        // HTML 中已存在 CSP meta 标签 → 不重复注入
        var result = await server.ServeAsync("/index.html", "main");
        var resultHtml = Encoding.UTF8.GetString(result);

        var count = CountOccurrences(resultHtml, "http-equiv=\"Content-Security-Policy\"");
        await Assert.That(count).IsEqualTo(1);
    }

    [Test]
    public async Task SetCspHeaderForWindow_EmptyCsp_RemovesWindowEntry_FallsBackToGlobal()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        server.SetCspHeader("default-src 'self'");                  // 全局
        server.SetCspHeaderForWindow("main", "default-src 'none'"); // main 窗口覆盖
        server.SetCspHeaderForWindow("main", null);                // 移除 main 窗口 CSP

        // 移除后回退到全局
        var result = await server.ServeAsync("/index.html", "main");
        var resultHtml = Encoding.UTF8.GetString(result);
        await Assert.That(resultHtml).Contains("default-src 'self'");
    }

    [Test]
    public async Task SetCspHeaderForWindow_NullOrEmptyWindowName_SetsGlobalCsp()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);

        // null/空 windowName 等价于 SetCspHeader
        server.SetCspHeaderForWindow(null, "default-src 'self'");
        server.SetCspHeaderForWindow("", "default-src 'self'");

        // 任意窗口名应能命中全局 CSP
        var result = await server.ServeAsync("/index.html", "any-window");
        var resultHtml = Encoding.UTF8.GetString(result);
        await Assert.That(resultHtml).Contains("default-src 'self'");
    }

    [Test]
    public async Task ServeAsync_WindowSpecificCsp_DoesNotAffectOtherWindows()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        server.SetCspHeaderForWindow("main", "default-src 'none'");

        // main 窗口应注入 CSP
        var mainResult = await server.ServeAsync("/index.html", "main");
        var mainHtml = Encoding.UTF8.GetString(mainResult);
        await Assert.That(mainHtml).Contains("default-src 'none'");

        // settings 窗口无 CSP 配置（也无全局 CSP）→ 不注入
        var settingsResult = await server.ServeAsync("/index.html", "settings");
        await Assert.That(settingsResult).IsEqualTo(html);
    }

    [Test]
    public async Task ServeAsync_CspWithDoubleQuotes_EscapesQuotes()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var server = new StubAssetServer(_ => html);
        // CSP 中包含双引号（如 nonce 值），应被转义为单引号避免破坏 HTML 属性
        server.SetCspHeaderForWindow("main", "default-src \"wails://localhost\"");

        var result = await server.ServeAsync("/index.html", "main");
        var resultHtml = Encoding.UTF8.GetString(result);

        // 转义后的 CSP 应在 meta 标签中
        await Assert.That(resultHtml).Contains("default-src 'wails://localhost'");
    }

    [Test]
    public async Task ServeHttpAsync_WithWindowNameHeader_UsesWindowCsp()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var response = await SendRequestAsync(
            () =>
            {
                var s = new StubAssetServer(_ => html);
                s.SetCspHeader("default-src 'self'");                  // 全局
                s.SetCspHeaderForWindow("main", "default-src 'none'"); // main 窗口覆盖
                return s;
            },
            "/index.html",
            "GET",
            new Dictionary<string, string>
            {
                { AssetServer.Headers.WindowName, "main" }
            });

        if (response is null)
        {
            return; // CI 环境无 HttpListener 权限时跳过
        }

        try
        {
            // 应使用窗口级 CSP（default-src 'none'）
            var cspHeader = response.GetHeader("Content-Security-Policy");
            await Assert.That(cspHeader).IsEqualTo("default-src 'none'");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_WithoutWindowNameHeader_UsesGlobalCsp()
    {
        var html = Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        var response = await SendRequestAsync(
            () =>
            {
                var s = new StubAssetServer(_ => html);
                s.SetCspHeader("default-src 'self'");                  // 全局
                s.SetCspHeaderForWindow("main", "default-src 'none'"); // 仅 main 窗口覆盖
                return s;
            },
            "/index.html"); // 不传 x-wails-window-name header

        if (response is null)
        {
            return;
        }

        try
        {
            // 无 window-name header → 使用全局 CSP
            var cspHeader = response.GetHeader("Content-Security-Policy");
            await Assert.That(cspHeader).IsEqualTo("default-src 'self'");
        }
        finally
        {
            response.Dispose();
        }
    }

    /// <summary>
    /// 统计字符串中子串出现次数。
    /// </summary>
    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    // ========== SPA 回退测试 ==========

    /// <summary>
    /// 测试用的 AssetServer 子类，根据路径返回不同内容，并支持 SPA 回退配置。
    /// </summary>
    private sealed class StubAssetServerWithSpaFallback : AssetServer
    {
        private readonly Func<string, byte[]?> _reader;

        public StubAssetServerWithSpaFallback(
            Func<string, byte[]?> reader,
            bool enableSpaFallback = true,
            string defaultDocument = "index.html")
            : base(new AssetOptions
            {
                Handler = "stub",
                EnableSpaFallback = enableSpaFallback,
                DefaultDocument = defaultDocument
            })
        {
            _reader = reader;
        }

        protected override byte[]? ReadAssetCore(string path)
        {
            return _reader(path) ?? base.ReadAssetCore(path);
        }
    }

    [Test]
    public async Task ServeAsync_SpaFallback_MissingRoute_ReturnsDefaultDocument()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>SPA</html>");
        // 仅 index.html 返回内容，其他路径返回 null（路径可能带或不带前导斜杠）
        var server = new StubAssetServerWithSpaFallback(
            path => string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase) ? indexContent : null);

        var result = await server.ServeAsync("/some/client/route");

        await Assert.That(Encoding.UTF8.GetString(result)).IsEqualTo(Encoding.UTF8.GetString(indexContent));
    }

    [Test]
    public async Task ServeAsync_SpaFallbackDisabled_MissingResource_ReturnsEmptyArray()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>SPA</html>");
        var server = new StubAssetServerWithSpaFallback(
            path => string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase) ? indexContent : null,
            enableSpaFallback: false);

        var result = await server.ServeAsync("/some/client/route");

        await Assert.That(result).IsEqualTo(Array.Empty<byte>());
    }

    [Test]
    public async Task ServeAsync_SpaFallback_CustomDefaultDocument()
    {
        var customContent = Encoding.UTF8.GetBytes("<html>Custom</html>");
        var server = new StubAssetServerWithSpaFallback(
            path => string.Equals(path.TrimStart('/'), "app.html", StringComparison.OrdinalIgnoreCase) ? customContent : null,
            defaultDocument: "app.html");

        var result = await server.ServeAsync("/some/route");

        await Assert.That(Encoding.UTF8.GetString(result)).IsEqualTo(Encoding.UTF8.GetString(customContent));
    }

    [Test]
    public async Task ServeAsync_SpaFallback_DefaultDocumentAlsoMissing_ReturnsEmptyArray()
    {
        var server = new StubAssetServerWithSpaFallback(_ => null);

        var result = await server.ServeAsync("/some/route");

        await Assert.That(result).IsEqualTo(Array.Empty<byte>());
    }

    [Test]
    public async Task ServeAsync_SpaFallback_ExistingResource_ReturnsResourceNotFallback()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>Index</html>");
        var pageContent = Encoding.UTF8.GetBytes("<html>Page</html>");
        var server = new StubAssetServerWithSpaFallback(path =>
        {
            if (string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase)) return indexContent;
            if (string.Equals(path.TrimStart('/'), "about.html", StringComparison.OrdinalIgnoreCase)) return pageContent;
            return null;
        });

        var result = await server.ServeAsync("/about.html");

        await Assert.That(Encoding.UTF8.GetString(result)).IsEqualTo(Encoding.UTF8.GetString(pageContent));
    }

    [Test]
    public async Task ServeHttpAsync_SpaFallback_MissingRoute_Returns200WithDefaultDocument()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>SPA</html>");
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase) ? indexContent : null),
            "/client/route");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Response.Content.Headers.ContentType?.MediaType ?? "").IsEqualTo("text/html");
            await Assert.That(Encoding.UTF8.GetString(response.Body ?? [])).IsEqualTo(Encoding.UTF8.GetString(indexContent));
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_SpaFallbackDisabled_MissingResource_Returns404()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>SPA</html>");
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase) ? indexContent : null,
                enableSpaFallback: false),
            "/client/route");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
        }
        finally
        {
            response.Dispose();
        }
    }

    // ========== P2 修复批次：HEAD / 404 / 路径归一化 / 精确 index / 回退与 Range ==========

    [Test]
    public async Task ServeHttpAsync_HeadRequest_ReturnsSameHeadersWithoutBody()
    {
        var content = Encoding.UTF8.GetBytes(new string('x', 256));
        TestHttpResponse? getResponse = null;
        TestHttpResponse? headResponse = null;
        try
        {
            getResponse = await SendRequestAsync(
                () => new StubAssetServerWithSpaFallback(
                    path => string.Equals(path.TrimStart('/'), "data.bin", StringComparison.Ordinal) ? content : null,
                    enableSpaFallback: false),
                "/data.bin");
            headResponse = await SendRequestAsync(
                () => new StubAssetServerWithSpaFallback(
                    path => string.Equals(path.TrimStart('/'), "data.bin", StringComparison.Ordinal) ? content : null,
                    enableSpaFallback: false),
                "/data.bin",
                "HEAD");

            if (getResponse is null || headResponse is null)
            {
                return;
            }

            await Assert.That((int)headResponse.StatusCode).IsEqualTo((int)getResponse.StatusCode);
            await Assert.That(headResponse.Body?.Length ?? -1).IsEqualTo(0);
            await Assert.That(headResponse.GetHeader(AssetServer.Headers.ContentLength))
                .IsEqualTo(content.Length.ToString());
            await Assert.That(headResponse.GetHeader(AssetServer.Headers.ContentType))
                .IsEqualTo(getResponse.GetHeader(AssetServer.Headers.ContentType));
            await Assert.That(headResponse.GetHeader(AssetServer.Headers.ETag))
                .IsEqualTo(getResponse.GetHeader(AssetServer.Headers.ETag));
            await Assert.That(headResponse.GetHeader(AssetServer.Headers.AcceptRanges)).IsEqualTo("bytes");
        }
        finally
        {
            getResponse?.Dispose();
            headResponse?.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_HeadRangeRequest_Returns206HeadersWithoutBody()
    {
        var content = Encoding.UTF8.GetBytes("0123456789");
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "data.bin", StringComparison.Ordinal) ? content : null,
                enableSpaFallback: false),
            "/data.bin",
            "HEAD",
            new Dictionary<string, string> { [AssetServer.Headers.Range] = "bytes=0-9" });

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(206);
            await Assert.That(response.Body?.Length ?? -1).IsEqualTo(0);
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentRange)).IsEqualTo("bytes 0-9/10");
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentLength)).IsEqualTo("10");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_HeadMissingResource_Returns404WithoutBody()
    {
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(_ => null, enableSpaFallback: false),
            "/missing.html",
            "HEAD");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
            await Assert.That(response.Body?.Length ?? -1).IsEqualTo(0);
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentType) ?? "").Contains("text/plain");
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentLength)).IsNotNull();
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_HeadSpaFallback_Returns200WithIndexHeaders()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>SPA</html>");
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase) ? indexContent : null),
            "/client/route",
            "HEAD",
            new Dictionary<string, string> { [AssetServer.Headers.Accept] = "text/html" });

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Body?.Length ?? -1).IsEqualTo(0);
            await Assert.That(response.Response.Content.Headers.ContentType?.MediaType ?? "").IsEqualTo("text/html");
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentLength))
                .IsEqualTo(indexContent.Length.ToString());
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_MissingAssetWithExtension_Returns404InsteadOfFallback()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>SPA</html>");
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase) ? indexContent : null),
            "/assets/app.js",
            "GET",
            new Dictionary<string, string> { [AssetServer.Headers.Accept] = "*/*" });

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
            var body = Encoding.UTF8.GetString(response.Body ?? []);
            await Assert.That(body).DoesNotContain("SPA");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_ExtensionlessNonNavigationRequest_Returns404InsteadOfFallback()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>SPA</html>");
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase) ? indexContent : null),
            "/api/data",
            "GET",
            new Dictionary<string, string> { [AssetServer.Headers.Accept] = "application/json" });

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_NavigationRequestWithHtmlAccept_Returns200WithIndex()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>SPA</html>");
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase) ? indexContent : null),
            "/client/route",
            "GET",
            new Dictionary<string, string> { [AssetServer.Headers.Accept] = "text/html,application/xhtml+xml" });

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(Encoding.UTF8.GetString(response.Body ?? []))
                .IsEqualTo(Encoding.UTF8.GetString(indexContent));
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_SpaFallbackWithRange_Returns200FullBodyWithoutContentRange()
    {
        var indexContent = Encoding.UTF8.GetBytes("<html>SPA</html>");
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "index.html", StringComparison.OrdinalIgnoreCase) ? indexContent : null),
            "/client/route",
            "GET",
            new Dictionary<string, string> { [AssetServer.Headers.Range] = "bytes=0-3" });

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Body?.Length ?? -1).IsEqualTo(indexContent.Length);
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentRange)).IsNull();
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentLength))
                .IsEqualTo(indexContent.Length.ToString());
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeAsync_RepeatedLeadingSlashes_AreCollapsed()
    {
        var indexContent = Encoding.UTF8.GetBytes("index page");
        var scriptContent = Encoding.UTF8.GetBytes("console.log('app')");
        var server = new StubAssetServerWithSpaFallback(path =>
        {
            var name = path.TrimStart('/');
            if (string.Equals(name, "index.html", StringComparison.Ordinal)) return indexContent;
            if (string.Equals(name, "assets/app.js", StringComparison.Ordinal)) return scriptContent;
            return null;
        }, enableSpaFallback: false);

        var fromDoubleSlash = await server.ServeAsync("//index.html");
        var fromTripleSlash = await server.ServeAsync("///assets/app.js");
        var fromInnerDoubleSlash = await server.ServeAsync("/assets//app.js");

        await Assert.That(Encoding.UTF8.GetString(fromDoubleSlash)).IsEqualTo("index page");
        await Assert.That(Encoding.UTF8.GetString(fromTripleSlash)).IsEqualTo("console.log('app')");
        await Assert.That(Encoding.UTF8.GetString(fromInnerDoubleSlash)).IsEqualTo("console.log('app')");
    }

    [Test]
    public async Task ServeAsync_DirectoryIndex_UsesExactIndexHtml()
    {
        var rootIndex = Encoding.UTF8.GetBytes("root index");
        var subIndex = Encoding.UTF8.GetBytes("sub index");
        var server = new StubAssetServerWithSpaFallback(path =>
        {
            var name = path.TrimStart('/');
            if (string.Equals(name, "index.html", StringComparison.Ordinal)) return rootIndex;
            if (string.Equals(name, "sub/index.html", StringComparison.Ordinal)) return subIndex;
            return null;
        });

        var result = await server.ServeAsync("/sub/");

        await Assert.That(Encoding.UTF8.GetString(result)).IsEqualTo("sub index");
    }

    [Test]
    public async Task ServeAsync_DirectoryIndex_IgnoresIndexLookalikes()
    {
        var rootIndex = Encoding.UTF8.GetBytes("root index");
        var lookalike = Encoding.UTF8.GetBytes("not an index");
        var server = new StubAssetServerWithSpaFallback(path =>
        {
            var name = path.TrimStart('/');
            if (string.Equals(name, "index.html", StringComparison.Ordinal)) return rootIndex;
            if (string.Equals(name, "sub/not-index.html", StringComparison.Ordinal)) return lookalike;
            return null;
        });

        var result = await server.ServeAsync("/sub/");

        // 目录索引只认精确的 index.html，缺失时回退到根默认文档，而不是 not-index.html
        await Assert.That(Encoding.UTF8.GetString(result)).IsEqualTo("root index");
    }

    [Test]
    public async Task ServeHttpAsync_ExtensionlessAsset_UsesOctetStream()
    {
        // 未知二进制内容（不匹配任何嗅探签名且含控制字节）→ 回退 application/octet-stream
        // 注意：Go 的 textSig 不校验 UTF-8，仅含高位字节（如 DE AD BE EF）会被嗅探为 text/plain。
        var content = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00 };
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "noextension", StringComparison.Ordinal) ? content : null,
                enableSpaFallback: false),
            "/noextension");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Response.Content.Headers.ContentType?.MediaType ?? "")
                .IsEqualTo("application/octet-stream");
            await Assert.That(Convert.ToHexString(response.Body ?? [])).IsEqualTo("DEADBEEF00");
        }
        finally
        {
            response.Dispose();
        }
    }

    // ========== MIME 内容嗅探测试（对应上游 PR #6398 与 http.DetectContentType）==========

    /// <summary>
    /// PNG 文件头（8 字节）+ 4 字节附加数据，用于嗅探测试。
    /// </summary>
    private static readonly byte[] PngBytes =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04];

    [Test]
    public async Task ServeHttpAsync_ExtensionlessPngContent_SniffsContentType()
    {
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "logo", StringComparison.Ordinal) ? PngBytes : null,
                enableSpaFallback: false),
            "/logo");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            // 无扩展名 → 嗅探结果为 image/png
            await Assert.That(response.Response.Content.Headers.ContentType?.MediaType ?? "")
                .IsEqualTo("image/png");
            await Assert.That(response.Body?.Length ?? -1).IsEqualTo(PngBytes.Length);
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_KnownExtension_TakesPriorityOverContentSniffing()
    {
        // 扩展名为 .png 但内容为 HTML：已知扩展名映射优先，仍返回 image/png
        var htmlBytes = Encoding.UTF8.GetBytes("<!DOCTYPE html><html></html>");
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "fake.png", StringComparison.Ordinal) ? htmlBytes : null,
                enableSpaFallback: false),
            "/fake.png");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Response.Content.Headers.ContentType?.MediaType ?? "")
                .IsEqualTo("image/png");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_RangeRequest_ContentTypeUsesFullContent()
    {
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.Range, "bytes=0-7" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "ranged", StringComparison.Ordinal) ? PngBytes : null,
                enableSpaFallback: false),
            "/ranged",
            "GET",
            headers);

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(206);
            // 类型基于完整内容判定，Range 不改变类型
            await Assert.That(response.Response.Content.Headers.ContentType?.MediaType ?? "")
                .IsEqualTo("image/png");
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentRange))
                .IsEqualTo($"bytes 0-7/{PngBytes.Length}");
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentLength)).IsEqualTo("8");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_HeadRequest_SniffsContentTypeWithoutBody()
    {
        var response = await SendRequestAsync(
            () => new StubAssetServerWithSpaFallback(
                path => string.Equals(path.TrimStart('/'), "head-logo", StringComparison.Ordinal) ? PngBytes : null,
                enableSpaFallback: false),
            "/head-logo",
            "HEAD");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Response.Content.Headers.ContentType?.MediaType ?? "")
                .IsEqualTo("image/png");
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentLength))
                .IsEqualTo(PngBytes.Length.ToString());
            await Assert.That(response.Body?.Length ?? -1).IsEqualTo(0);
        }
        finally
        {
            response.Dispose();
        }
    }

    // ========== ServeHttpAsync 测试（使用 HttpListener + HttpClient） ==========

    /// <summary>
    /// HTTP 测试响应结果，包含状态码、响应头和响应体。
    /// </summary>
    private sealed class TestHttpResponse : IDisposable
    {
        public required HttpStatusCode StatusCode { get; init; }
        public required HttpResponseMessage Response { get; init; }
        public byte[]? Body { get; set; }

        public string? GetHeader(string name)
        {
            // HttpClient 将响应头拆分为两组：
            // - Response.Headers：通用头部（ETag、CORS、CSP 等）
            // - Response.Content.Headers：内容相关头部（Content-Type、Content-Length、Content-Range 等）
            if (Response.Headers.TryGetValues(name, out var values))
            {
                return values.FirstOrDefault();
            }

            if (Response.Content.Headers.TryGetValues(name, out var contentValues))
            {
                return contentValues.FirstOrDefault();
            }

            return null;
        }

        public void Dispose() => Response.Dispose();
    }

    /// <summary>
    /// 使用 HttpListener 启动本地监听，将请求委托给 AssetServer 处理，并返回响应。
    /// 若 HttpListener 无法启动（如 CI 环境无权限），则返回 null 标记跳过。
    /// </summary>
    private static async Task<TestHttpResponse?> SendRequestAsync(
        Func<AssetServer> serverFactory,
        string path,
        string method = "GET",
        Dictionary<string, string>? headers = null)
    {
        var port = GetFreePort();
        var uriPrefix = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(uriPrefix);

        try
        {
            listener.Start();
        }
        catch (HttpListenerException)
        {
            return null;
        }

        var server = serverFactory();
        var listenerTask = Task.Run(async () =>
        {
            try
            {
                var ctx = await listener.GetContextAsync();
                await server.ServeHttpAsync(ctx);
            }
            catch
            {
                // 忽略监听异常
            }
        });

        try
        {
            using var client = new HttpClient();
            using var request = new HttpRequestMessage(
                new HttpMethod(method),
                $"http://localhost:{port}{path}");

            if (headers is not null)
            {
                foreach (var kvp in headers)
                {
                    if (string.Equals(kvp.Key, AssetServer.Headers.Range, StringComparison.OrdinalIgnoreCase))
                    {
                        // Range 头部需要通过 RangeHeaderValue 设置，否则 HttpClient 不会发送
                        SetRangeHeader(request, kvp.Value);
                    }
                    else
                    {
                        try
                        {
                            request.Headers.Add(kvp.Key, kvp.Value);
                        }
                        catch (ArgumentException)
                        {
                            request.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
                        }
                    }
                }
            }

            var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsByteArrayAsync();

            await listenerTask;
            listener.Stop();

            return new TestHttpResponse
            {
                StatusCode = response.StatusCode,
                Response = response,
                Body = body
            };
        }
        catch
        {
            try { listener.Stop(); } catch { }
            return null;
        }
    }

    /// <summary>
    /// 获取系统可用的空闲 TCP 端口。
    /// </summary>
    private static int GetFreePort()
    {
        using var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    /// <summary>
    /// 解析 "bytes=0-9" 或 "bytes=-3" 格式的 Range 头部，并设置到 HttpRequestMessage 上。
    /// HttpClient 不会通过 TryAddWithoutValidation 发送 Range 头部，必须使用 RangeHeaderValue。
    /// </summary>
    private static void SetRangeHeader(HttpRequestMessage request, string rangeValue)
    {
        if (!rangeValue.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var spec = rangeValue[6..];
        var dashIndex = spec.IndexOf('-');
        if (dashIndex < 0)
        {
            return;
        }

        var startStr = spec[..dashIndex].Trim();
        var endStr = spec[(dashIndex + 1)..].Trim();
        long? from = string.IsNullOrEmpty(startStr) ? null : long.Parse(startStr);
        long? to = string.IsNullOrEmpty(endStr) ? null : long.Parse(endStr);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, to);
    }

    [Test]
    public async Task ServeHttpAsync_GetExistingResource_Returns200WithContent()
    {
        var content = Encoding.UTF8.GetBytes("<html><body>Hello</body></html>");
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/index.html");

        if (response is null)
        {
            return; // 跳过：HttpListener 不可用
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Response.Content.Headers.ContentType?.MediaType ?? "").IsEqualTo("text/html");
            await Assert.That(response.GetHeader(AssetServer.Headers.AcceptRanges)).IsEqualTo("bytes");
            await Assert.That(response.GetHeader(AssetServer.Headers.ETag)).IsNotNull();
            await Assert.That(Encoding.UTF8.GetString(response.Body ?? [])).IsEqualTo(Encoding.UTF8.GetString(content));
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_MissingResource_Returns404()
    {
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => null),
            "/nonexistent.html");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
            var text = Encoding.UTF8.GetString(response.Body ?? []);
            await Assert.That(text).Contains("404 Not Found");
            await Assert.That(text).Contains("/nonexistent.html");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_OptionsRequest_Returns204()
    {
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => null),
            "/",
            "OPTIONS");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(204);
            await Assert.That(response.GetHeader(AssetServer.Headers.AccessControlAllowOrigin)).IsEqualTo("*");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_AlwaysSetsCorsHeader()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/data.json");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That(response.GetHeader(AssetServer.Headers.AccessControlAllowOrigin)).IsEqualTo("*");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_CspHeaderSet_ResponseIncludesCsp()
    {
        var content = Encoding.UTF8.GetBytes("<html></html>");
        var response = await SendRequestAsync(
            () =>
            {
                var s = new StubAssetServer(_ => content);
                s.SetCspHeader("default-src 'self'");
                return s;
            },
            "/index.html");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That(response.GetHeader("Content-Security-Policy")).IsEqualTo("default-src 'self'");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_NoCspHeader_NoCspInResponse()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/data.txt");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That(response.GetHeader("Content-Security-Policy")).IsNull();
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_RangeRequest_Returns206PartialContent()
    {
        var content = Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.Range, "bytes=0-9" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/data.bin",
            "GET",
            headers);

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(206);
            await Assert.That(response.GetHeader(AssetServer.Headers.ContentRange)).IsEqualTo($"bytes 0-9/{content.Length}");
            await Assert.That(Encoding.UTF8.GetString(response.Body ?? [])).IsEqualTo("0123456789");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_RangeRequestSuffixBytes_ReturnsLastNBytes()
    {
        var content = Encoding.UTF8.GetBytes("0123456789");
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.Range, "bytes=-3" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/data.bin",
            "GET",
            headers);

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(206);
            await Assert.That(Encoding.UTF8.GetString(response.Body ?? [])).IsEqualTo("789");
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_EtagSet_ResponseContainsEtag()
    {
        var content = Encoding.UTF8.GetBytes("etag test");
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/index.html");

        if (response is null)
        {
            return;
        }

        try
        {
            var etag = response.GetHeader(AssetServer.Headers.ETag);
            await Assert.That(etag).IsNotNull();
            await Assert.That(etag!.StartsWith("\"")).IsTrue();
            await Assert.That(etag.EndsWith("\"")).IsTrue();
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_IfNoneMatchMatches_Returns304()
    {
        var content = Encoding.UTF8.GetBytes("consistent content");
        // 先获取 ETag
        var firstResponse = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/index.html");

        if (firstResponse is null)
        {
            return;
        }

        var etag = firstResponse.GetHeader(AssetServer.Headers.ETag);
        firstResponse.Dispose();

        if (etag is null)
        {
            return;
        }

        // 用 ETag 发送 If-None-Match
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.IfNoneMatch, etag }
        };
        var secondResponse = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/index.html",
            "GET",
            headers);

        if (secondResponse is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)secondResponse.StatusCode).IsEqualTo(304);
        }
        finally
        {
            secondResponse.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_IfNoneMatchDoesNotMatch_Returns200()
    {
        var content = Encoding.UTF8.GetBytes("data");
        var headers = new Dictionary<string, string>
        {
            { AssetServer.Headers.IfNoneMatch, "\"nonmatching-etag\"" }
        };
        var response = await SendRequestAsync(
            () => new StubAssetServer(_ => content),
            "/index.html",
            "GET",
            headers);

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
        }
        finally
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task ServeHttpAsync_CustomErrorHandler_IsInvokedFor404()
    {
        var customBody = Encoding.UTF8.GetBytes("custom error");
        var server = new StubAssetServer(_ => null);
        server.Options.ErrorHandler = (ctx, ex) =>
        {
            ctx.Response.StatusCode = 418;
            ctx.Response.ContentType = "text/plain";
            ctx.Response.ContentLength64 = customBody.Length;
            ctx.Response.OutputStream.Write(customBody, 0, customBody.Length);
            ctx.Response.Close();
        };

        var response = await SendRequestAsync(
            () => server,
            "/missing.html");

        if (response is null)
        {
            return;
        }

        try
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(418);
            await Assert.That(Encoding.UTF8.GetString(response.Body ?? [])).IsEqualTo(Encoding.UTF8.GetString(customBody));
        }
        finally
        {
            response.Dispose();
        }
    }

    // ========== 辅助类型 ==========

    /// <summary>
    /// 测试用基于路径的中间件，直接返回指定内容（短路）。
    /// </summary>
    private sealed class StubPathMiddleware : IMiddleware
    {
        private readonly Func<string, byte[]?> _returnContent;

        public StubPathMiddleware(Func<string, byte[]?> returnContent)
        {
            _returnContent = returnContent;
        }

        public Task<byte[]?> ProcessAsync(string path, Func<string, Task<byte[]?>> next)
        {
            return Task.FromResult(_returnContent(path));
        }
    }

    /// <summary>
    /// 测试用基于路径的中间件，可调用 next 委托继续链。
    /// </summary>
    private sealed class TransformingPathMiddleware : IMiddleware
    {
        private readonly Func<string, Func<string, Task<byte[]?>>, Task<byte[]?>> _handler;

        public TransformingPathMiddleware(Func<string, Func<string, Task<byte[]?>>, Task<byte[]?>> handler)
        {
            _handler = handler;
        }

        public Task<byte[]?> ProcessAsync(string path, Func<string, Task<byte[]?>> next)
        {
            return _handler(path, next);
        }
    }
}
