using System;
using System.IO;
using LinkStudio.Core.Services;
using Xunit;

namespace LinkStudio.Core.Tests
{
    public sealed class LogRetentionCleanerTests : IDisposable
    {
        private readonly string _tempDir;

        public LogRetentionCleanerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "LinkStudio_LogRetentionTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // 忽略临时目录清理异常。
            }
        }

        [Fact]
        public void CleanupExpiredAppLogs_DeletesOnlyExpiredAppLogs()
        {
            var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
            var expiredAppLog = CreateFileWithAge("app-20261210.log", now.AddDays(-10));
            var recentAppLog = CreateFileWithAge("app-20261220.log", now.AddDays(-2));
            var serialLog = CreateFileWithAge("COM3_20261201.log", now.AddDays(-20));
            var unrelated = CreateFileWithAge("readme.txt", now.AddDays(-30));

            var subDir = Path.Combine(_tempDir, "archive");
            Directory.CreateDirectory(subDir);
            var nestedAppLog = Path.Combine(subDir, "app-20260101.log");
            File.WriteAllText(nestedAppLog, "nested");
            File.SetLastWriteTimeUtc(nestedAppLog, now.AddDays(-90).UtcDateTime);

            var deleted = LogRetentionCleaner.CleanupExpiredAppLogs(_tempDir, retentionDays: 7, nowUtc: now);

            Assert.Equal(1, deleted);
            Assert.False(File.Exists(expiredAppLog));
            Assert.True(File.Exists(recentAppLog));
            Assert.True(File.Exists(serialLog));
            Assert.True(File.Exists(unrelated));
            Assert.True(File.Exists(nestedAppLog));
        }

        [Fact]
        public void CleanupExpiredSerialLogs_DeletesExpiredSerialLogsAndSkipsActiveAndAppLogs()
        {
            var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
            var expiredLog = CreateFileWithAge("COM5_20261210.log", now.AddDays(-12));
            var expiredBin = CreateFileWithAge("COM5_20261211.bin", now.AddDays(-11));
            var activeLog = CreateFileWithAge("COM5_active.log", now.AddDays(-15));
            var recentLog = CreateFileWithAge("COM5_20261221.log", now.AddDays(-1));
            var appLogInSameFolder = CreateFileWithAge("app-20261201.log", now.AddDays(-21));
            var otherFile = CreateFileWithAge("config.json", now.AddDays(-30));

            var deleted = LogRetentionCleaner.CleanupExpiredSerialLogs(
                _tempDir,
                retentionDays: 7,
                activeFilePath: activeLog,
                nowUtc: now);

            Assert.Equal(2, deleted);
            Assert.False(File.Exists(expiredLog));
            Assert.False(File.Exists(expiredBin));
            Assert.True(File.Exists(activeLog));
            Assert.True(File.Exists(recentLog));
            Assert.True(File.Exists(appLogInSameFolder));
            Assert.True(File.Exists(otherFile));
        }

        private string CreateFileWithAge(string fileName, DateTimeOffset lastWriteUtc)
        {
            var path = Path.Combine(_tempDir, fileName);
            File.WriteAllText(path, "test");
            File.SetLastWriteTimeUtc(path, lastWriteUtc.UtcDateTime);
            return path;
        }
    }
}
