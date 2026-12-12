using System.IO.Compression;
using System.Net;
using System.Text;
using TUnit.Core;
using Wails.Net.Application.Events;
using Wails.Net.Plugins.Updater.Services;
using Wails.Net.Application.Options;
using Wails.Net.Plugins.Updater;

namespace Wails.Net.Plugins.Updater.Tests;

/// <summary>
/// UpdaterService 的单元测试（TUnit）。
/// 测试更新检查、版本比较、下载、安装验证、生命周期方法。
/// </summary>
[NotInParallel]
public sealed class UpdaterServiceTests
{
    /// <summary>
    /// 模拟 HTTP 消息处理器，返回预设的响应内容。
    /// </summary>
    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly byte[] _responseBytes;
        private readonly HttpStatusCode _statusCode;

        public MockHttpHandler(string responseContent, HttpStatusCode statusCode = HttpStatusCode.OK)
        {
            _responseBytes = Encoding.UTF8.GetBytes(responseContent);
            _statusCode = statusCode;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(_statusCode)
            {
                Content = new ByteArrayContent(_responseBytes)
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return Task.FromResult(response);
        }
    }

    [Test]
    public async Task CheckForUpdates_NewerVersion_ReturnsUpdateAvailable()
    {
        // 安排
        var json = """{"version":"2.0.0","downloadUrl":"http://example.com/update","releaseNotes":"New features"}""";
        var handler = new MockHttpHandler(json);
        var service = new UpdaterService(new HttpClient(handler))
        {
            CurrentVersion = "1.0.0"
        };

        // 操作
        var info = await service.CheckForUpdates("http://example.com/check");

        // 断言
        await Assert.That(info.Version).IsEqualTo("2.0.0");
        await Assert.That(info.UpdateAvailable).IsTrue();
        await Assert.That(info.DownloadUrl).IsEqualTo("http://example.com/update");
        await Assert.That(info.ReleaseNotes).IsEqualTo("New features");
    }

    [Test]
    public async Task CheckForUpdates_OlderVersion_ReturnsNoUpdate()
    {
        // 安排
        var json = """{"version":"0.9.0"}""";
        var handler = new MockHttpHandler(json);
        var service = new UpdaterService(new HttpClient(handler))
        {
            CurrentVersion = "1.0.0"
        };

        // 操作
        var info = await service.CheckForUpdates("http://example.com/check");

        // 断言
        await Assert.That(info.Version).IsEqualTo("0.9.0");
        await Assert.That(info.UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task CheckForUpdates_SameVersion_ReturnsNoUpdate()
    {
        // 安排
        var json = """{"version":"1.0.0"}""";
        var handler = new MockHttpHandler(json);
        var service = new UpdaterService(new HttpClient(handler))
        {
            CurrentVersion = "1.0.0"
        };

        // 操作
        var info = await service.CheckForUpdates("http://example.com/check");

        // 断言
        await Assert.That(info.UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task CheckForUpdates_MissingVersionField_DefaultsToZero()
    {
        // 安排
        var json = """{"downloadUrl":"http://example.com"}""";
        var handler = new MockHttpHandler(json);
        var service = new UpdaterService(new HttpClient(handler))
        {
            CurrentVersion = "1.0.0"
        };

        // 操作
        var info = await service.CheckForUpdates("http://example.com/check");

        // 断言
        await Assert.That(info.Version).IsEqualTo("0.0.0");
        await Assert.That(info.UpdateAvailable).IsFalse();
    }

    [Test]
    public async Task DownloadUpdate_SavesFileToDisk()
    {
        // 安排
        var content = "update-package-content";
        var handler = new MockHttpHandler(content);
        var downloadDir = Path.Combine(Path.GetTempPath(), $"updater_test_{Guid.NewGuid():N}");
        var service = new UpdaterService(new HttpClient(handler))
        {
            DownloadDirectory = downloadDir
        };

        try
        {
            // 操作
            var filePath = await service.DownloadUpdate("http://example.com/update.zip");

            // 断言
            await Assert.That(File.Exists(filePath)).IsTrue();
            var fileContent = await File.ReadAllTextAsync(filePath);
            await Assert.That(fileContent).IsEqualTo(content);
        }
        finally
        {
            if (Directory.Exists(downloadDir))
            {
                Directory.Delete(downloadDir, recursive: true);
            }
        }
    }

    [Test]
    public async Task InstallUpdate_NonExistentFile_ThrowsFileNotFoundException()
    {
        // 安排
        var service = new UpdaterService();

        // 操作与断言
        await Assert.That(() => service.InstallUpdate("nonexistent_update.zip"))
            .ThrowsExactly<FileNotFoundException>();
    }

    [Test]
    [Arguments("empty")]
    [Arguments("readme")]
    [Arguments("ambiguous")]
    [Arguments("corrupt")]
    public async Task InstallUpdate_InvalidArchive_ReportsOnlyOneFailure(string scenario)
    {
        var directory = Directory.CreateTempSubdirectory("updater-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "update.zip");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                if (scenario == "readme")
                {
                    zip.CreateEntry("README.md");
                }
                else if (scenario == "ambiguous")
                {
                    var name = OperatingSystem.IsWindows() ? "setup.exe" : Path.GetFileName(Environment.ProcessPath);
                    zip.CreateEntry($"one/{name}");
                    zip.CreateEntry($"two/{name}");
                }
            }

            if (scenario == "corrupt")
            {
                await File.WriteAllTextAsync(path, "invalid zip");
            }

            var events = new EventProcessor();
            var received = new List<string>();
            events.On("wails:updater:*", evt => received.Add(evt.Name));
            var service = new UpdaterService { DownloadDirectory = directory.FullName };
            service.SetEventProcessor(events);

            await Assert.That(() => service.InstallUpdate(path)).ThrowsExactly<InvalidDataException>();
            await Assert.That(received.Count).IsEqualTo(2);
            await Assert.That(received[0]).IsEqualTo(UpdateEvents.UpdaterEventInstallStarted);
            await Assert.That(received[1]).IsEqualTo(UpdateEvents.UpdaterEventInstallError);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task FindInstallableFile_SingleExecutable_RequiresExactlyOneFile()
    {
        var directory = Directory.CreateTempSubdirectory("updater-test-");
        try
        {
            var name = OperatingSystem.IsWindows() ? "release.exe" : Path.GetFileName(Environment.ProcessPath!);
            var path = Path.Combine(directory.FullName, name);
            await File.WriteAllTextAsync(path, "payload");
            var candidate = UpdaterService.FindInstallableFile(directory.FullName, UpdatePackageKind.SingleExecutable);
            await Assert.That(candidate).IsEqualTo(path);

            var assets = directory.CreateSubdirectory("assets");
            await File.WriteAllTextAsync(Path.Combine(assets.FullName, "README.md"), "extra");
            await Assert.That(() => UpdaterService.FindInstallableFile(directory.FullName, UpdatePackageKind.SingleExecutable))
                .ThrowsExactly<InvalidDataException>();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task InstallUpdateAsync_IncompatiblePackageKind_RejectsBeforeLaunch()
    {
        var directory = Directory.CreateTempSubdirectory("updater-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "setup.msi");
            await File.WriteAllTextAsync(path, "fixture");
            await Assert.That(() => UpdateExtractor.InstallUpdateAsync(path, UpdatePackageKind.SingleExecutable, CancellationToken.None))
                .ThrowsExactly<InvalidDataException>();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ServiceStartup_SetsCurrentVersionFromOptions()
    {
        // 安排
        var service = new UpdaterService();
        var options = new ApplicationOptions { Version = "3.5.2" };

        // 操作
        await service.ServiceStartup(options, CancellationToken.None);

        // 断言
        await Assert.That(service.CurrentVersion).IsEqualTo("3.5.2");
    }

    [Test]
    public async Task ServiceShutdown_DoesNotThrow()
    {
        // 安排
        var service = new UpdaterService();

        // 操作与断言
        await Assert.That(() => service.ServiceShutdown(CancellationToken.None)).ThrowsNothing();
    }
}
