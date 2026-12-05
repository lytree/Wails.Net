using System.Security.Cryptography;

namespace Wails.Net.Plugins.Updater.Services;

/// <summary>
/// 单文件可执行更新的替换结果。
/// </summary>
public enum SingleFileUpdateInstallResult
{
    /// <summary>替换成功，本次备份与临时文件已清理。</summary>
    Success,

    /// <summary>更新源无效或校验失败，目标文件未改动。</summary>
    InvalidPayload,

    /// <summary>备份创建失败，目标文件未改动，旧备份已保留。</summary>
    BackupFailed,

    /// <summary>替换或安装后校验失败，已从备份恢复原文件。</summary>
    ReplacedFailedAndRestored,

    /// <summary>替换或回滚失败，需要人工介入；备份仍保留在磁盘上。</summary>
    FailedWithoutRestore
}

/// <summary>
/// 单文件更新安装事务：同目录暂存、源/暂存/安装后 SHA256 一致性校验、
/// 备份、同卷移动替换和失败回滚。不支持多文件发布目录的整体更新。
/// </summary>
public static class SingleFileUpdateInstaller
{
    /// <summary>
    /// 将 <paramref name="sourceFile"/> 安装为 <paramref name="targetFile"/>。
    /// </summary>
    /// <param name="sourceFile">已解压并验证的新可执行文件。</param>
    /// <param name="targetFile">当前正在运行、父进程退出后可替换的目标文件。</param>
    /// <param name="expectedSha256">
    /// 可选的预期 SHA256（十六进制，可带 <c>sha256:</c> 前缀）。
    /// 为空时仍比较源文件、暂存副本与安装结果的实际哈希。
    /// </param>
    /// <param name="retryCount">目标被系统短暂占用时的额外重试次数。</param>
    /// <param name="retryDelayMilliseconds">每次重试间隔（毫秒）。</param>
    /// <param name="preserveBackupOnSuccess">
    /// 为 true 时成功后保留 <c>.bak</c>，供调用方在重启失败后回滚；确认启动成功后应删除。
    /// </param>
    /// <returns>安装结果；失败通过枚举返回，调用方据此选择 helper 退出码。</returns>
    public static SingleFileUpdateInstallResult Install(
        string sourceFile,
        string targetFile,
        string? expectedSha256 = null,
        int retryCount = 0,
        int retryDelayMilliseconds = 250,
        bool preserveBackupOnSuccess = false)
    {
        if (string.IsNullOrWhiteSpace(sourceFile) || string.IsNullOrWhiteSpace(targetFile))
        {
            return SingleFileUpdateInstallResult.InvalidPayload;
        }

        sourceFile = Path.GetFullPath(sourceFile);
        targetFile = Path.GetFullPath(targetFile);
        var targetDirectory = Path.GetDirectoryName(targetFile);
        if (string.IsNullOrEmpty(targetDirectory) || !File.Exists(sourceFile) || !File.Exists(targetFile))
        {
            return SingleFileUpdateInstallResult.InvalidPayload;
        }

        var sourceInfo = new FileInfo(sourceFile);
        if (sourceInfo.Length == 0)
        {
            return SingleFileUpdateInstallResult.InvalidPayload;
        }

        var sourceHash = ComputeSha256(sourceFile);
        if (sourceHash is null
            || (!string.IsNullOrWhiteSpace(expectedSha256)
                && !string.Equals(sourceHash, NormalizeHash(expectedSha256), StringComparison.OrdinalIgnoreCase)))
        {
            return SingleFileUpdateInstallResult.InvalidPayload;
        }

        var operationId = Guid.NewGuid().ToString("N");
        var staging = targetFile + $".wails-new-{operationId}";
        var backup = targetFile + ".bak";
        var previousBackup = targetFile + $".wails-old-{operationId}";
        string? targetHash = null;
        var backupReady = false;

        try
        {
            // 同目录复制保证后续移动位于同一卷，避免跨卷复制留下半个目标文件。
            File.Copy(sourceFile, staging, overwrite: false);
            if (new FileInfo(staging).Length != sourceInfo.Length
                || !string.Equals(ComputeSha256(staging), sourceHash, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(staging);
                return SingleFileUpdateInstallResult.InvalidPayload;
            }

            // 旧 .bak 可能是上次失败的唯一回滚副本，先保留而不是直接覆盖。
            if (File.Exists(backup))
            {
                File.Move(backup, previousBackup, overwrite: true);
            }

            targetHash = ComputeSha256(targetFile);
            File.Copy(targetFile, backup, overwrite: false);
            if (targetHash is null
                || !string.Equals(ComputeSha256(backup), targetHash, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(backup);
                RestorePreviousBackup(previousBackup, backup);
                TryDelete(staging);
                return SingleFileUpdateInstallResult.BackupFailed;
            }

            backupReady = true;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    // 同卷 rename/replace 不会在目标路径暴露复制到一半的新文件。
                    File.Move(staging, targetFile, overwrite: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= Math.Max(0, retryCount))
                    {
                        throw;
                    }

                    Thread.Sleep(Math.Max(0, retryDelayMilliseconds));
                }
            }

            if (!string.Equals(ComputeSha256(targetFile), sourceHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("安装后的可执行文件 SHA256 与更新载荷不一致。");
            }

            TryDelete(previousBackup);
            if (!preserveBackupOnSuccess)
            {
                TryDelete(backup);
            }

            TryDelete(staging);
            return SingleFileUpdateInstallResult.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            TryDelete(staging);

            if (!backupReady)
            {
                TryDelete(backup);
                RestorePreviousBackup(previousBackup, backup);
                return SingleFileUpdateInstallResult.BackupFailed;
            }

            var targetUnchanged = targetHash is not null
                && string.Equals(ComputeSha256(targetFile), targetHash, StringComparison.OrdinalIgnoreCase);
            if (targetUnchanged)
            {
                // 已确认目标仍是原文件，无需回滚覆盖；恢复上一次备份名称即可。
                RestorePreviousBackup(previousBackup, backup);
                return SingleFileUpdateInstallResult.ReplacedFailedAndRestored;
            }

            var restored = TryRestore(backup, targetFile);
            if (restored)
            {
                RestorePreviousBackup(previousBackup, backup);
            }

            return restored
                ? SingleFileUpdateInstallResult.ReplacedFailedAndRestored
                : SingleFileUpdateInstallResult.FailedWithoutRestore;
        }
    }

    /// <summary>规范化可选 SHA256 文本。</summary>
    private static string NormalizeHash(string value) =>
        value.Trim().Replace("sha256:", string.Empty, StringComparison.OrdinalIgnoreCase);

    /// <summary>计算文件 SHA256；文件不可读时返回 null，由调用方按无效载荷处理。</summary>
    private static string? ComputeSha256(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 应用重启失败后从 <c>.bak</c> 恢复目标；仅供 Helper 在成功替换后调用。
    /// </summary>
    /// <param name="targetFile">已更新的目标文件。</param>
    /// <returns>恢复成功返回 true；备份不存在或恢复失败返回 false。</returns>
    public static bool RestoreAfterFailedLaunch(string targetFile)
    {
        if (string.IsNullOrWhiteSpace(targetFile))
        {
            return false;
        }

        targetFile = Path.GetFullPath(targetFile);
        return TryRestore(targetFile + ".bak", targetFile);
    }

    /// <summary>删除成功启动后不再需要的 <c>.bak</c>；失败不影响应用运行。</summary>
    /// <param name="targetFile">已更新的目标文件。</param>
    public static void CleanupBackup(string targetFile)
    {
        if (!string.IsNullOrWhiteSpace(targetFile))
        {
            TryDelete(Path.GetFullPath(targetFile) + ".bak");
        }
    }

    /// <summary>从备份恢复目标；先复制到同目录临时文件再替换，避免恢复出半文件。</summary>
    private static bool TryRestore(string backup, string target)
    {
        if (!File.Exists(backup))
        {
            return false;
        }

        var restoreTemp = target + $".wails-restore-{Guid.NewGuid():N}";
        try
        {
            File.Copy(backup, restoreTemp, overwrite: false);
            File.Move(restoreTemp, target, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(restoreTemp);
            return false;
        }
    }

    /// <summary>恢复上一次遗留备份名称，避免本次失败后丢失更早的回滚副本。</summary>
    private static void RestorePreviousBackup(string previousBackup, string backup)
    {
        if (!File.Exists(previousBackup))
        {
            return;
        }

        try
        {
            TryDelete(backup);
            File.Move(previousBackup, backup, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 旧备份仍保留在 previousBackup，未丢失。
        }
    }

    /// <summary>尽力删除临时文件；删除失败不影响已提交的更新。</summary>
    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败可由下次安装或系统磁盘清理处理。
        }
    }
}
