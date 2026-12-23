using System;
using System.IO;

namespace LinkStudio.Core.Services
{
    /// <summary>
    /// 过期日志文件后台安全清理工具：分别清理应用运行日志（app-*.log）与串口数据日志（*.log / *.bin），
    /// 绝不递归子目录，绝不误删非日志或正在写入中的活动文件。
    /// </summary>
    public static class LogRetentionCleaner
    {
        public const int DefaultRetentionDays = 7;

        public static int CleanupExpiredAppLogs(
            string? directory,
            int retentionDays,
            DateTimeOffset? nowUtc = null)
        {
            if (string.IsNullOrWhiteSpace(directory) || retentionDays < 1 || !Directory.Exists(directory))
            {
                return 0;
            }

            var cutoffUtc = (nowUtc ?? DateTimeOffset.UtcNow).UtcDateTime.AddDays(-retentionDays);
            var deleted = 0;

            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "app-*.log", SearchOption.TopDirectoryOnly))
                {
                    if (TryDeleteIfExpired(file, cutoffUtc, excludedFullPath: null))
                    {
                        deleted++;
                    }
                }
            }
            catch
            {
                // 目录不可访问时静默忽略，避免影响主流程。
            }

            return deleted;
        }

        public static int CleanupExpiredSerialLogs(
            string? directory,
            int retentionDays,
            string? activeFilePath = null,
            DateTimeOffset? nowUtc = null)
        {
            if (string.IsNullOrWhiteSpace(directory) || retentionDays < 1 || !Directory.Exists(directory))
            {
                return 0;
            }

            var cutoffUtc = (nowUtc ?? DateTimeOffset.UtcNow).UtcDateTime.AddDays(-retentionDays);
            string? normalizedActive = null;
            if (!string.IsNullOrWhiteSpace(activeFilePath))
            {
                try
                {
                    normalizedActive = Path.GetFullPath(activeFilePath);
                }
                catch
                {
                    normalizedActive = activeFilePath;
                }
            }

            var deleted = 0;
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    var ext = Path.GetExtension(file);
                    if (!string.Equals(ext, ".log", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ext, ".bin", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // 防止用户将串口日志与应用日志指向同一目录时误删应用日志。
                    var fileName = Path.GetFileName(file);
                    if (fileName.StartsWith("app-", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(ext, ".log", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (TryDeleteIfExpired(file, cutoffUtc, normalizedActive))
                    {
                        deleted++;
                    }
                }
            }
            catch
            {
                // 目录不可访问时静默忽略。
            }

            return deleted;
        }

        private static bool TryDeleteIfExpired(string filePath, DateTime cutoffUtc, string? excludedFullPath)
        {
            try
            {
                if (excludedFullPath is not null)
                {
                    var full = Path.GetFullPath(filePath);
                    if (string.Equals(full, excludedFullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                var lastWriteUtc = File.GetLastWriteTimeUtc(filePath);
                if (lastWriteUtc >= cutoffUtc)
                {
                    return false;
                }

                File.Delete(filePath);
                return true;
            }
            catch
            {
                // 文件正被占用或无权限时跳过，不影响其他文件清理。
                return false;
            }
        }
    }
}
