using System.Text;
using TUnit.Core;
using Wails.Net.Application.Options;
using Wails.Net.Application.Security;
using Wails.Net.AssetServer;

namespace Wails.Net.Application.Tests.Security;

/// <summary>
/// <see cref="NavigationUrlPolicy"/> 的主框架导航策略测试。
/// </summary>
public sealed class NavigationUrlPolicyTests
{
    [Test]
    public async Task IsAllowed_EmptyWhitelist_PreservesExistingBehavior()
    {
        var policy = new NavigationUrlPolicy(new UrlWhitelist());

        await Assert.That(policy.HasWhitelist).IsFalse();
        await Assert.That(policy.IsAllowed("https://evil.example/path")).IsTrue();
        await Assert.That(policy.IsAllowed("custom-protocol://open")).IsTrue();
    }

    [Test]
    public async Task IsAllowed_ConfiguredWhitelist_AllowsOnlyMatchingExternalUrls()
    {
        var whitelist = new UrlWhitelist();
        whitelist.Add("https://allowed.example.com/app");
        var policy = new NavigationUrlPolicy(whitelist);

        await Assert.That(policy.IsAllowed("https://allowed.example.com/app")).IsTrue();
        await Assert.That(policy.IsAllowed("https://allowed.example.com/app/settings")).IsTrue();
        await Assert.That(policy.IsAllowed("https://allowed.example.com/application")).IsFalse();
        await Assert.That(policy.IsAllowed("https://evil.example.com/")).IsFalse();
        await Assert.That(policy.IsAllowed("not a valid url")).IsFalse();
        await Assert.That(policy.IsAllowed("https://allowed.example.com\\@evil.test/")).IsFalse();
        await Assert.That(policy.IsAllowed("https://allowed.example.com@evil.test/")).IsFalse();
    }

    [Test]
    public async Task IsAllowed_InternalOriginsAndSchemes_AlwaysAllowed()
    {
        var whitelist = new UrlWhitelist();
        whitelist.Add("https://allowed.example.com");
        var policy = new NavigationUrlPolicy(whitelist, "http://localhost:5173");

        await Assert.That(policy.IsAllowed("http://wails.localhost/")).IsTrue();
        await Assert.That(policy.IsAllowed("https://wails.localhost/assets/app.js")).IsTrue();
        await Assert.That(policy.IsAllowed("http://127.0.0.1:34115/ipc")).IsTrue();
        await Assert.That(policy.IsAllowed("http://localhost:5173/")).IsTrue();
        await Assert.That(policy.IsAllowed("wails://localhost/")).IsTrue();
        await Assert.That(policy.IsAllowed("about:blank")).IsTrue();
        await Assert.That(policy.IsAllowed("data:text/html,test")).IsTrue();
        await Assert.That(policy.IsAllowed("/relative/route")).IsTrue();
        await Assert.That(policy.IsAllowed("//evil.example/path")).IsFalse();
    }

    [Test]
    public async Task IsAllowed_NonHttpScheme_RejectedWhenWhitelistEnabled()
    {
        var whitelist = new UrlWhitelist();
        whitelist.Add("https://allowed.example.com");
        var policy = new NavigationUrlPolicy(whitelist);

        await Assert.That(policy.IsAllowed("mailto:user@example.com")).IsFalse();
        await Assert.That(policy.IsAllowed("file:///etc/passwd")).IsFalse();
    }

    [Test]
    public async Task RegisterWindowCsp_BeforeAssetServer_IsReplayedOnAttachment()
    {
        var app = new Application(new ApplicationOptions
        {
            Csp = new CspOptions { RawHeader = "default-src 'self'" },
        });
        var windowCsp = new CspOptions { RawHeader = "default-src 'none'" };
        app.RegisterWindowCsp("main", windowCsp);

        var server = new TestAssetServer();
        app.AssetServer = server;

        var globalHtml = Encoding.UTF8.GetString(await server.ServeAsync("/index.html", "other"));
        var windowHtml = Encoding.UTF8.GetString(await server.ServeAsync("/index.html", "main"));
        await Assert.That(globalHtml).Contains("default-src 'self'");
        await Assert.That(windowHtml).Contains("default-src 'none'");
    }

    [Test]
    public async Task RegisterWindowCsp_DisabledWindow_DoesNotFallBackToGlobal()
    {
        var app = new Application(new ApplicationOptions
        {
            Csp = new CspOptions { RawHeader = "default-src 'self'" },
        });
        app.RegisterWindowCsp("main", new CspOptions { Enabled = false });

        var server = new TestAssetServer();
        app.AssetServer = server;

        var windowHtml = Encoding.UTF8.GetString(await server.ServeAsync("/index.html", "main"));
        var otherHtml = Encoding.UTF8.GetString(await server.ServeAsync("/index.html", "other"));
        await Assert.That(windowHtml).DoesNotContain("Content-Security-Policy");
        await Assert.That(windowHtml).DoesNotContain("default-src");
        await Assert.That(otherHtml).Contains("default-src 'self'");
    }

    [Test]
    public async Task AssetServer_Replacement_ReplaysLatestCsp()
    {
        var app = new Application(new ApplicationOptions
        {
            Csp = new CspOptions { RawHeader = "default-src 'self'" },
        });
        app.RegisterWindowCsp("main", new CspOptions { RawHeader = "script-src 'self'" });
        app.AssetServer = new TestAssetServer();

        var replacement = new TestAssetServer();
        app.AssetServer = replacement;

        var windowHtml = Encoding.UTF8.GetString(await replacement.ServeAsync("/index.html", "main"));
        await Assert.That(windowHtml).Contains("script-src 'self'");
    }

    private sealed class TestAssetServer : AssetServer.AssetServer
    {
        public TestAssetServer() : base(new Wails.Net.AssetServer.AssetOptions())
        {
        }

        protected override byte[]? ReadAssetCore(string path)
        {
            return Encoding.UTF8.GetBytes("<html><head></head><body></body></html>");
        }
    }
}
