using BattleNetPrefill.Api;
using LancachePrefill.Common;

namespace BattleNetPrefill.Test;

// The daemon writes its log into the cache folder, but the log is not cache.
public sealed class CacheLogFileTests
{
    [Fact]
    public void CacheHoldingOnlyTheLog_ReadsEmpty()
    {
        string? previousLogFile = FileLogger.LogFilePath;
        string logFile = Path.Combine(AppConfig.CacheDir, "app.log");
        FileLogger.LogFilePath = logFile;
        try
        {
            System.IO.Directory.Delete(AppConfig.CacheDir, recursive: true);
            System.IO.Directory.CreateDirectory(AppConfig.CacheDir);
            File.WriteAllText(logFile, "a logged line\n");

            ClearCacheResult info = BattleNetPrefillApi.GetCacheInfo();
            ClearCacheResult cleared = BattleNetPrefillApi.ClearCache();

            Assert.Equal(0, info.FileCount);
            Assert.Equal(0, info.BytesCleared);
            Assert.Equal(0, cleared.FileCount);
        }
        finally
        {
            FileLogger.LogFilePath = previousLogFile;
        }
    }

    [Fact]
    public void LineLoggedWhileTheFolderIsDeleted_DoesNotFailTheClear()
    {
        string? previousLogFile = FileLogger.LogFilePath;
        string logFile = Path.Combine(AppConfig.CacheDir, "app.log");
        FileLogger.LogFilePath = logFile;
        try
        {
            System.IO.Directory.Delete(AppConfig.CacheDir, recursive: true);
            System.IO.Directory.CreateDirectory(AppConfig.CacheDir);
            File.WriteAllText(logFile, "a logged line\n");
            File.WriteAllBytes(Path.Combine(AppConfig.CacheDir, "index.bin"), new byte[] { 1, 2, 3 });
            // The log line puts the log back after the files are gone, so removing the folder itself fails.
            BattleNetPrefillApi.DeleteDirectory = (path, recursive) =>
            {
                System.IO.Directory.Delete(path, recursive);
                System.IO.Directory.CreateDirectory(path);
                File.WriteAllText(logFile, "a logged line\n");
                throw new IOException("Directory not empty");
            };

            ClearCacheResult cleared = BattleNetPrefillApi.ClearCache();

            Assert.True(cleared.Success, cleared.Message);
            Assert.Equal(1, cleared.FileCount);
            Assert.Equal(3, cleared.BytesCleared);
        }
        finally
        {
            BattleNetPrefillApi.DeleteDirectory = System.IO.Directory.Delete;
            FileLogger.LogFilePath = previousLogFile;
        }
    }
}
