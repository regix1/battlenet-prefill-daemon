using BattleNetPrefill.Api;
using LancachePrefill.Common;

namespace BattleNetPrefill.Test;

public sealed class StorageLayoutTests
{
    [Fact]
    public async Task CompletedProductWritesItsMarkerToTheConfigFolder()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        string configDirectory = Path.Combine(fixture.Directory, "Config");
        System.IO.Directory.CreateDirectory(configDirectory);
        fixture.Body("d3").Release.TrySetResult();
        using var api = new BattleNetPrefillApi(NullProgress.Instance, fixture.Settings with { ConfigDirectory = configDirectory });
        await api.InitializeAsync();
        PrefillRun run = PrefillRunTests.CreateRun(fixture, "d3");
        await run.ExecuteAsync(api, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("completed", run.Progress.Snapshot.State);
        Assert.Equal("fixture-version", await File.ReadAllTextAsync(Path.Combine(configDirectory, "prefilledVersion-d3.txt")));
        Assert.False(File.Exists(Path.Combine(fixture.Directory, "prefilledVersion-d3.txt")));
    }

    [Fact]
    public void CacheFolderIsVersionedLikeTheOtherDaemons()
    {
        Assert.EndsWith(Path.Combine("BattlenetPrefill", "v1"), AppConfig.CacheDir);
    }

    [Fact]
    public async Task StartupLogsToAFileInTheCacheFolder()
    {
        string? previousLogFile = FileLogger.LogFilePath;
        string socketDirectory = Path.Combine(Path.GetTempPath(), "battlenet-startup-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(socketDirectory);
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_PATH", Path.Combine(socketDirectory, "daemon.sock"));
        Environment.SetEnvironmentVariable("PREFILL_MAX_LIFETIME_SECONDS", "1");
        try
        {
            Assert.Equal(0, await Program.Main().WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(Path.Combine(AppConfig.CacheDir, "app.log"), FileLogger.LogFilePath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_PATH", null);
            Environment.SetEnvironmentVariable("PREFILL_MAX_LIFETIME_SECONDS", null);
            FileLogger.LogFilePath = previousLogFile;
            System.IO.Directory.Delete(socketDirectory, recursive: true);
        }
    }
}
