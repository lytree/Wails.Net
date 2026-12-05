using System.Security.Cryptography;
using System.Text;
using TUnit.Core;
using Wails.Net.Plugins.Updater.Services;

namespace Wails.Net.Plugins.Updater.Tests;

/// <summary>
/// <see cref="SingleFileUpdateInstaller"/> 的文件事务测试。
/// </summary>
[NotInParallel]
public sealed class SingleFileUpdateInstallerTests
{
    [Test]
    public async Task Install_ValidPayload_ReplacesTargetAndRemovesTemporaryFiles()
    {
        using var fixture = new TempDirectory();
        var target = fixture.CreateFile("app.exe", "old-version");
        var source = fixture.CreateFile("new.exe", "new-version");
        var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("new-version")));

        var result = SingleFileUpdateInstaller.Install(source, target, expectedHash);

        await Assert.That(result).IsEqualTo(SingleFileUpdateInstallResult.Success);
        await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("new-version");
        await Assert.That(File.Exists(target + ".bak")).IsFalse();
        await Assert.That(Directory.GetFiles(fixture.Path, "*.wails-*")).IsEmpty();
    }

    [Test]
    public async Task Install_EmptyOrMismatchedPayload_LeavesTargetUntouched()
    {
        using var fixture = new TempDirectory();
        var target = fixture.CreateFile("app.exe", "old-version");
        var empty = fixture.CreateFile("empty.exe", string.Empty);
        var mismatch = fixture.CreateFile("wrong.exe", "tampered");

        var emptyResult = SingleFileUpdateInstaller.Install(empty, target);
        var hashResult = SingleFileUpdateInstaller.Install(
            mismatch,
            target,
            Convert.ToHexString(SHA256.HashData("expected"u8.ToArray())));

        await Assert.That(emptyResult).IsEqualTo(SingleFileUpdateInstallResult.InvalidPayload);
        await Assert.That(hashResult).IsEqualTo(SingleFileUpdateInstallResult.InvalidPayload);
        await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("old-version");
    }

    [Test]
    public async Task Install_ExistingBackup_IsPreservedUntilNewInstallSucceeds()
    {
        using var fixture = new TempDirectory();
        var target = fixture.CreateFile("app.exe", "current");
        var source = fixture.CreateFile("new.exe", "next");
        File.WriteAllText(target + ".bak", "previous");

        var result = SingleFileUpdateInstaller.Install(source, target, preserveBackupOnSuccess: true);

        await Assert.That(result).IsEqualTo(SingleFileUpdateInstallResult.Success);
        await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("next");
        await Assert.That(await File.ReadAllTextAsync(target + ".bak")).IsEqualTo("current");
        SingleFileUpdateInstaller.CleanupBackup(target);
        await Assert.That(File.Exists(target + ".bak")).IsFalse();
    }

    [Test]
    public async Task RestoreAfterFailedLaunch_RestoresVerifiedBackup()
    {
        using var fixture = new TempDirectory();
        var target = fixture.CreateFile("app.exe", "current");
        var source = fixture.CreateFile("new.exe", "broken-release");

        var install = SingleFileUpdateInstaller.Install(source, target, preserveBackupOnSuccess: true);
        var restored = SingleFileUpdateInstaller.RestoreAfterFailedLaunch(target);

        await Assert.That(install).IsEqualTo(SingleFileUpdateInstallResult.Success);
        await Assert.That(restored).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("current");
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wails-updater-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string CreateFile(string name, string content)
        {
            var path = System.IO.Path.Combine(Path, name);
            File.WriteAllText(path, content);
            return path;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // 测试清理失败不应掩盖断言结果；临时目录位于系统临时目录。
            }
            catch (UnauthorizedAccessException)
            {
                // 同上。
            }
        }
    }
}
