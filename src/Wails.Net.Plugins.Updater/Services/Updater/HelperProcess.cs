using System.Diagnostics;
using WailsApplication = Wails.Net.Application.Application;

namespace Wails.Net.Plugins.Updater.Services;

/// <summary>
/// Helper 进程管理器，负责在更新安装时执行文件替换和进程重启。
/// 对应 Wails v3 Go 版本 helper.go 中的 HandleHelperMode 及相关函数。
/// <para>
/// Helper 模式协议：为避免发布单独的 helper 二进制文件，Updater 通过设置哨兵环境变量
/// 重新执行当前应用程序。helper 进程等待父进程（发起更新的应用）退出后，
/// 用下载的文件替换磁盘上的二进制，然后重新启动应用。
/// </para>
/// </summary>
public static class HelperProcess
{
    /// <summary>
    /// Helper 模式哨兵环境变量名，设为 "1" 时进入 helper 模式。
    /// </summary>
    private const string EnvHelperMode = "WAILS_UPDATER_HELPER";

    /// <summary>
    /// 更新包路径环境变量名。
    /// </summary>
    private const string EnvHelperArchive = "WAILS_UPDATER_ARCHIVE";

    /// <summary>
    /// 目标文件路径环境变量名（要被替换的当前可执行文件）。
    /// </summary>
    private const string EnvHelperTarget = "WAILS_UPDATER_TARGET";

    /// <summary>
    /// 主进程 PID 环境变量名，helper 等待该进程退出后再执行替换。
    /// </summary>
    private const string EnvHelperPid = "WAILS_UPDATER_PID";

    private const string EnvHelperCopyId = "WAILS_UPDATER_COPY_ID";
    private const string EnvStartupId = "WAILS_UPDATER_STARTUP_ID";

    /// <summary>
    /// 文件替换最大重试次数。
    /// </summary>
    private const int MaxRetries = 20;

    /// <summary>
    /// 每次重试之间的延迟（毫秒）。
    /// </summary>
    private const int RetryDelayMs = 500;

    /// <summary>
    /// 等待父进程退出的超时时间。
    /// </summary>
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 检查并处理 Helper 模式。
    /// 如果当前进程不是以 helper 模式启动，则立即返回。
    /// 如果是 helper 模式，则执行文件替换、重启应用并退出进程（永不返回）。
    /// 应在应用启动时（如 ServiceStartup）调用此方法。
    /// </summary>
    public static void HandleHelperMode()
    {
        if (Environment.GetEnvironmentVariable(EnvHelperMode) != "1")
        {
            if (OperatingSystem.IsWindows() && Environment.ProcessPath is { } path
                && Guid.TryParseExact(Environment.GetEnvironmentVariable(EnvHelperCopyId), "N", out var id))
            {
                Environment.SetEnvironmentVariable(EnvHelperCopyId, null);
                _ = CleanupHelperCopyAsync(GetHelperPath(path, id));
            }
            return;
        }

        var archive = Environment.GetEnvironmentVariable(EnvHelperArchive) ?? string.Empty;
        var target = Environment.GetEnvironmentVariable(EnvHelperTarget) ?? string.Empty;
        var pidStr = Environment.GetEnvironmentVariable(EnvHelperPid) ?? string.Empty;

        if (archive.Length == 0 || target.Length == 0)
        {
            Environment.Exit(2);
        }

        int pid = 0;
        if (pidStr.Length > 0 && int.TryParse(pidStr, out var parsedPid))
        {
            pid = parsedPid;
        }

        // 等待父进程退出，确保目标文件不再被锁定
        if (pid > 0 && !WaitForParentExit(pid, ParentExitTimeout))
        {
            Environment.Exit(17);
        }

        // 父进程已退出。在备份/替换之前清除 helper 模式，使新应用与（可能）恢复的原应用都能正常启动。
        // 对应 Go helper.go 中在 backup 之前调用的 `clearHelperEnv()`（beta.21 #6080）。
        ClearHelperEnv();

        // 同目录暂存、校验、备份、移动替换与回滚由可测试的安装事务完成。
        var installResult = SingleFileUpdateInstaller.Install(
            archive,
            target,
            retryCount: MaxRetries,
            retryDelayMilliseconds: RetryDelayMs,
            preserveBackupOnSuccess: true);

        if (installResult == SingleFileUpdateInstallResult.InvalidPayload)
        {
            TryLaunch(target);
            Environment.Exit(12);
        }

        if (installResult == SingleFileUpdateInstallResult.BackupFailed)
        {
            // 备份失败时目标尚未替换，直接重启原目标。
            TryLaunch(target);
            Environment.Exit(12);
        }

        if (installResult != SingleFileUpdateInstallResult.Success)
        {
            if (installResult == SingleFileUpdateInstallResult.ReplacedFailedAndRestored)
            {
                TryLaunch(target);
            }
            Environment.Exit(installResult == SingleFileUpdateInstallResult.FailedWithoutRestore ? 14 : 13);
        }

        // Unix 上恢复可执行权限
        SetExecutablePermissions(target);
        var startupId = Guid.NewGuid();
        var confirmation = GetConfirmationPath(target, startupId);
        Process launched;

        // 重启应用（helper 环境变量已在备份前清除，见上，避免重启的进程再次进入 helper 模式）
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.Environment[EnvStartupId] = startupId.ToString("N");
            launched = Process.Start(psi)
                ?? throw new InvalidOperationException("无法重启更新后的应用。");
        }
        catch (Exception)
        {
            // 新文件无法启动时恢复原可执行文件；保留备份供恢复失败时人工处理。
            if (SingleFileUpdateInstaller.RestoreAfterFailedLaunch(target))
            {
                TryLaunch(target);
            }
            Environment.Exit(15);
            return;
        }

        StartupResult startup;
        using (launched)
        {
            var clock = Stopwatch.StartNew();
            startup = WaitForStartup(() => File.Exists(confirmation),
                () => launched.WaitForExit(100), () => clock.Elapsed >= ParentExitTimeout);
        }
        if (startup == StartupResult.Exited)
        {
            if (SingleFileUpdateInstaller.RestoreAfterFailedLaunch(target))
            {
                TryLaunch(target);
            }
            Environment.Exit(15);
        }
        if (startup == StartupResult.TimedOut)
        {
            // 慢启动时保留备份，不强制关闭仍在运行的应用。
            Environment.Exit(16);
        }

        try
        {
            File.Delete(confirmation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"更新确认文件清理失败：{ex.Message}");
        }
        SingleFileUpdateInstaller.CleanupBackup(target);

        // 清理暂存目录
        CleanupStagingDirectory(archive);

        Environment.Exit(0);
    }

    /// <summary>
    /// 以 helper 模式重新启动当前进程。
    /// 设置环境变量后启动自身作为 helper 进程，然后退出当前进程。
    /// </summary>
    /// <param name="archivePath">更新包文件路径。</param>
    /// <param name="targetPath">要替换的目标文件路径（当前可执行文件）。</param>
    /// <exception cref="InvalidOperationException">无法确定当前进程路径。</exception>
    public static void RelaunchAsHelper(string archivePath, string targetPath)
    {
        var exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定当前进程可执行文件路径。");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // 仅让子进程继承 helper 标记，启动失败时当前应用仍可正常运行。
        psi.Environment[EnvHelperMode] = "1";
        psi.Environment[EnvHelperArchive] = Path.GetFullPath(archivePath);
        psi.Environment[EnvHelperTarget] = Path.GetFullPath(targetPath);
        psi.Environment[EnvHelperPid] = Environment.ProcessId.ToString();

        // Windows 会锁定正在运行的映像。副本保留应用基目录，重启后由新进程清理。
        if (OperatingSystem.IsWindows())
        {
            var id = Guid.NewGuid();
            psi.FileName = GetHelperPath(exePath, id);
            psi.Environment[EnvHelperCopyId] = id.ToString("N");
            File.Copy(exePath, psi.FileName, overwrite: false);
        }

        try
        {
            using var helper = Process.Start(psi)
                ?? throw new InvalidOperationException("无法启动更新辅助进程。");
        }
        catch
        {
            if (OperatingSystem.IsWindows())
            {
                _ = CleanupHelperCopyAsync(psi.FileName);
            }
            throw;
        }
        Environment.Exit(0);
    }

    private static string GetHelperPath(string path, Guid id) => $"{path}.wails-helper-{id:N}.exe";

    private static string GetConfirmationPath(string target, Guid id) => $"{target}.wails-started-{id:N}";

    internal enum StartupResult { Confirmed, Exited, TimedOut }

    internal static StartupResult WaitForStartup(Func<bool> confirmed, Func<bool> waitForExit, Func<bool> timedOut)
    {
        while (!confirmed())
        {
            var exited = waitForExit();
            if (exited || timedOut())
            {
                // 最后一次等待期间可能已经写入确认文件，应优先采纳确认。
                if (confirmed())
                {
                    return StartupResult.Confirmed;
                }
                return exited ? StartupResult.Exited : StartupResult.TimedOut;
            }
        }
        return StartupResult.Confirmed;
    }

    internal static void ConfirmWhenStarted()
    {
        if (!Guid.TryParseExact(Environment.GetEnvironmentVariable(EnvStartupId), "N", out var id)
            || Environment.ProcessPath is not { } target || WailsApplication.Get() is not { } app)
        {
            return;
        }

        Environment.SetEnvironmentVariable(EnvStartupId, null);
        _ = ConfirmAsync(app, GetConfirmationPath(target, id));
    }

    private static async Task ConfirmAsync(WailsApplication app, string path)
    {
        try
        {
            if (await app.WaitUntilPlatformStartedAsync(ParentExitTimeout).ConfigureAwait(false))
            {
                using var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"更新启动确认失败，保留备份：{ex.Message}");
        }
    }

    private static async Task CleanupHelperCopyAsync(string path)
    {
        // helper 最多等待新进程就绪 30 秒，副本清理需覆盖整个确认窗口。
        var maxAttempts = (int)(ParentExitTimeout.TotalMilliseconds / RetryDelayMs) + MaxRetries;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 新进程启动时 helper 可能仍在清理备份。
                await Task.Delay(RetryDelayMs).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 重启应用程序。启动新的进程后退出当前进程。
    /// </summary>
    /// <param name="executablePath">要启动的可执行文件路径。</param>
    /// <param name="args">传递给新进程的命令行参数。</param>
    public static void RelaunchApplication(string executablePath, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (args is not null)
        {
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        Process.Start(psi);
        Environment.Exit(0);
    }

    /// <summary>
    /// 等待指定 PID 的进程退出。
    /// </summary>
    /// <param name="pid">要等待的进程 ID。</param>
    /// <param name="timeout">等待超时时间。</param>
    /// <returns>进程在超时前退出返回 true，否则返回 false。</returns>
    private static bool WaitForParentExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit((int)timeout.TotalMilliseconds);
        }
        catch (ArgumentException)
        {
            // 进程已退出
            return true;
        }
        catch (InvalidOperationException)
        {
            // 进程不可访问，视为已退出
            return true;
        }
    }

    /// <summary>
    /// 尽力启动指定路径的进程（失败时忽略，不抛出）。
    /// 用于备份失败后重启原目标，对应 Go helper.go 中的 <c>l.launch(target)</c>。
    /// </summary>
    /// <param name="executablePath">要启动的可执行文件路径。</param>
    private static void TryLaunch(string executablePath)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Exception)
        {
            // 启动失败非致命：helper 仍以既有退出码结束。
        }
    }

    /// <summary>
    /// 在 Unix 上设置文件可执行权限（chmod +x）。
    /// </summary>
    /// <param name="path">文件路径。</param>
    private static void SetExecutablePermissions(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "chmod",
                Arguments = $"+x \"{path}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            var proc = Process.Start(psi);
            proc?.WaitForExit();
            proc?.Dispose();
        }
        catch (Exception) { /* chmod 失败非致命 */ }
    }

    /// <summary>
    /// 清除所有 helper 模式环境变量。
    /// </summary>
    private static void ClearHelperEnv()
    {
        Environment.SetEnvironmentVariable(EnvHelperMode, null);
        Environment.SetEnvironmentVariable(EnvHelperArchive, null);
        Environment.SetEnvironmentVariable(EnvHelperTarget, null);
        Environment.SetEnvironmentVariable(EnvHelperPid, null);
    }

    /// <summary>
    /// 清理更新包所在的暂存目录。
    /// 仅删除以 "wails-update-" 为前缀的目录，避免误删用户提供的路径。
    /// </summary>
    /// <param name="archivePath">更新包文件路径。</param>
    private static void CleanupStagingDirectory(string archivePath)
    {
        try
        {
            var stagingDir = Path.GetDirectoryName(archivePath);
            if (stagingDir is not null &&
                Path.GetFileName(stagingDir).StartsWith("wails-update-", StringComparison.Ordinal))
            {
                Directory.Delete(stagingDir, recursive: true);
            }
        }
        catch (IOException) { /* 清理失败非致命 */ }
    }
}
