using System.Net;
using System.Text;
using BattleNetPrefill.Api;
using BattleNetPrefill.Structs;
using BattleNetPrefill.Structs.Enums;
using BattleNetPrefill.Web;
using LancachePrefill.Common;

namespace BattleNetPrefill.Test;

public sealed class CacheCommitTests
{
    [Fact]
    public async Task FailedMarkerReplacementKeepsPreviousVersionAndFailsRun()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        var path = Path.Combine(fixture.Directory, "prefilledVersion-d3.txt");
        await File.WriteAllTextAsync(path, "previous-version");
        var settings = fixture.Settings with
        {
            CommitFile = (temporary, target) =>
            {
                if (Path.GetFullPath(target) == Path.GetFullPath(path)) { throw new IOException("Injected replacement failure."); }
                File.Move(temporary, target, overwrite: true);
            }
        };
        fixture.Body("d3").Release.TrySetResult();
        using var api = new BattleNetPrefillApi(NullProgress.Instance, settings);
        await api.InitializeAsync();
        var run = PrefillRunTests.CreateRun(fixture, "d3");
        await run.ExecuteAsync(api, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("failed", run.Progress.Snapshot.State);
        Assert.Equal(1, run.Progress.Snapshot.FailedApps);
        Assert.Equal(0, run.Progress.Snapshot.CompletedApps);
        Assert.Equal("failed", Assert.Single(run.Progress.GetPage(0, 100).Items).Result);
        Assert.Equal("previous-version", await File.ReadAllTextAsync(path));
        Assert.Equal(8, run.Progress.Snapshot.BytesTransferred);
        Assert.Empty(System.IO.Directory.GetFiles(fixture.Directory, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SameUrlReadersShareOneCompleteCacheTransaction()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var settings = fixture.Settings with
        {
            CreateClient = () => new HttpClient(new Reply(async token =>
            {
                Interlocked.Increment(ref requests);
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("complete-cache")) };
            }))
        };
        using var first = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), settings, NullProgress.Instance);
        using var second = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance),
            settings with { OperationId = Guid.NewGuid().ToString("D") }, NullProgress.Instance);
        var hash = new MD5Hash(1, 2);
        var a = first.GetRequestAsBytesAsync(RootFolder.config, hash);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var b = second.GetRequestAsBytesAsync(RootFolder.config, hash);
        Assert.Equal(1, Volatile.Read(ref requests));
        release.TrySetResult();
        Assert.Equal(Encoding.UTF8.GetBytes("complete-cache"), await a.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(await a, await b.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FailedCacheReplacePreservesOldBytesAndDisjointCommitsRemain()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        var a = Path.Combine(fixture.Directory, "a");
        var b = Path.Combine(fixture.Directory, "b");
        await File.WriteAllTextAsync(a, "old");
        await Assert.ThrowsAsync<IOException>(() => CdnRequestManager.CommitAsync(a, Encoding.UTF8.GetBytes("new"),
            (_, _) => throw new IOException("Injected replacement failure."), CancellationToken.None));
        Assert.Equal("old", await File.ReadAllTextAsync(a));
        await Task.WhenAll(
            CdnRequestManager.CommitAsync(a, Encoding.UTF8.GetBytes("first"), null, CancellationToken.None),
            CdnRequestManager.CommitAsync(b, Encoding.UTF8.GetBytes("second"), null, CancellationToken.None));
        Assert.Equal("first", await File.ReadAllTextAsync(a));
        Assert.Equal("second", await File.ReadAllTextAsync(b));
    }

    // A folder in the place of the mark refuses the read on every system.
    [Fact]
    public async Task AMarkThatCannotBeReadCostsOnlyItsGameAndIsLoggedOnce()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        var log = new CacheStatusTests.RecordingProgress();
        using var api = new BattleNetPrefillApi(log, fixture.Settings);
        await api.InitializeAsync();
        string[] games = ["d3", "s1", "fenris"];
        api.SetSelectedApps(games);
        string Mark(string game) => Path.Combine(fixture.Directory, $"prefilledVersion-{game}.txt");
        int LoggedLines() => log.Lines.Count(line => line.Contains("prefilledVersion-", StringComparison.Ordinal));
        async Task<string> CheckAsync()
        {
            CacheStatusResult answer = await api.CheckCacheStatusAsync(
                games.Select(game => new CachedAppInput { AppId = game }).ToList(),
                expiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(1), cacheStatusVersion: 2);
            return string.Join("; ", answer.Apps.Select(app => $"{app.AppId} {app.Outcome} {app.Reason}"));
        }
        async Task<string> StatusAsync(List<CachedAppInput>? cachedApps)
        {
            SelectedAppsStatus answer = await api.GetSelectedAppsStatusAsync(cachedApps);
            return string.Join("; ", answer.Apps.Select(app =>
                $"{app.AppId} {(app.IsUpToDate ? "current" : app.UnavailableReasonCode ?? "sized")}"));
        }
        await File.WriteAllTextAsync(Mark("d3"), "fixture-version");
        System.IO.Directory.CreateDirectory(Mark("s1"));

        Assert.Equal("d3 Current ; s1 Unknown InspectionFailed; fenris Unknown NoCacheEvidence", await CheckAsync());
        Assert.Equal(1, LoggedLines());
        Assert.Equal("d3 current; s1 size-failed; fenris sized", await StatusAsync(null));
        Assert.Equal(2, LoggedLines());
        Assert.Equal("d3 sized; s1 sized; fenris sized", await StatusAsync([]));
        Assert.Equal(2, LoggedLines());

        File.Delete(Mark("d3"));
        System.IO.Directory.CreateDirectory(Mark("d3"));
        System.IO.Directory.CreateDirectory(Mark("fenris"));
        log.Lines.Clear();

        Assert.Equal("d3 Unknown InspectionFailed; s1 Unknown InspectionFailed; fenris Unknown InspectionFailed", await CheckAsync());
        Assert.Equal(1, LoggedLines());
        Assert.Equal("d3 size-failed; s1 size-failed; fenris size-failed", await StatusAsync(null));
        Assert.Equal(2, LoggedLines());
    }

    // The versions answer cannot be read, so the mark would name the size; a refused one names it "none".
    [Fact]
    public async Task ASizeWithoutAVersionAndWithARefusedMarkIsStillCounted()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        var log = new CacheStatusTests.RecordingProgress();
        int versions = 0;
        using var api = new BattleNetPrefillApi(log, fixture.Settings with
        {
            CreateClient = () => new HttpClient(new FirstVersionsAnswerFails(new ConcurrentPrefillTests.TactFixture.TactHttp(fixture),
                () => Interlocked.Increment(ref versions) == 1))
        });
        await api.InitializeAsync();
        api.SetSelectedApps(["d3"]);
        System.IO.Directory.CreateDirectory(Path.Combine(fixture.Directory, "prefilledVersion-d3.txt"));

        SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync([]);

        Assert.True(Assert.Single(status.Apps).DownloadSize > 0, string.Join(Environment.NewLine, log.Lines));
        Assert.Single(log.Lines, line => line.Contains("prefilledVersion-d3.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void AVersionFileThatCannotBeReadIsNotAGameThatWasNeverPrefilled()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        var handler = new TactProductHandler(new ApiConsoleAdapter(NullProgress.Instance), false, NullProgress.Instance, fixture.Settings);
        string mark = Path.Combine(fixture.Directory, "prefilledVersion-d3.txt");

        Assert.Null(handler.IsProductUpToDate(TactProduct.Diablo3, "fixture-version"));
        System.IO.Directory.CreateDirectory(mark);

        Exception refused = Assert.ThrowsAny<Exception>(() => handler.IsProductUpToDate(TactProduct.Diablo3, "fixture-version"));
        Assert.Contains(mark, refused.Message, StringComparison.Ordinal);
    }

    private sealed class FirstVersionsAnswerFails(HttpMessageHandler inner, Func<bool> fails) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri!.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal) && fails()
                ? throw new HttpRequestException("Versions unavailable.")
                : base.SendAsync(request, cancellationToken);
    }

    internal sealed class Reply(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(cancellationToken);
    }
}
