using System.Net;
using BattleNetPrefill.Api;
using BattleNetPrefill.Structs;
using BattleNetPrefill.Structs.Enums;
using BattleNetPrefill.Web;
using LancachePrefill.Common;

namespace BattleNetPrefill.Test;

public sealed class DeadCacheWaitingRequestsTests
{
    private const int ProcessCeiling = 128;
    private const int QueueLength = 400;
    // CdnRequestManager.cs judges the cache down once two waves of the run's limit fail in a row, and this run's limit is 1.
    private const int FailuresThatJudgeTheCacheDown = 2;
    // The first attempt and two retries, each against the next CDN host and each judging the cache down again.
    private const int Attempts = 3;
    // Runs sharing one budget, enough to keep the thread pool busy so that a waiting request takes a permit returned
    // before the count within a single test run (a lone run almost never loses that race).
    private const int SharingRuns = 24;

    /// <summary>
    /// A run whose request limit (1) is far below the process ceiling (128) meets a cache that refuses every
    /// request. Once an attempt has judged the cache down, the requests already waiting for the run's permit must
    /// not go out one after another, each costing its own request timeout on a real dead cache.
    /// </summary>
    [Fact]
    public async Task ARunBelowTheCeilingSendsNoWaitingRequestsOnceTheCacheIsJudgedDown()
    {
        using var budget = new RequestBudget(ProcessCeiling);
        var refused = await CountRequestsSentToARefusingCacheAsync(budget, "dead-cache");

        var judgedDownAfter = Attempts * FailuresThatJudgeTheCacheDown;
        var sentAfterTheVerdict = refused - judgedDownAfter;
        Assert.True(sentAfterTheVerdict <= Attempts * 8,
            $"{sentAfterTheVerdict} requests went out one at a time after the run judged the cache down " +
            $"({refused} in all over {Attempts} attempts, each attempt's verdict came after {FailuresThatJudgeTheCacheDown})");
    }

    /// <summary>
    /// A request gives its permit back only after its failure is counted and the verdict is written, so at a limit
    /// of 1 the request that takes the permit next is never sent once the cache is judged down: each attempt sends
    /// exactly the requests that judge it down. Runs that share the process budget keep the thread pool busy, which
    /// is when a waiting request takes a permit returned before the verdict is written.
    /// </summary>
    [Fact]
    public async Task NoRequestThatTakesThePermitAfterTheVerdictIsSent()
    {
        using var budget = new RequestBudget(ProcessCeiling);
        var sentPerRun = await Task.WhenAll(Enumerable.Range(0, SharingRuns)
            .Select(run => Task.Run(() => CountRequestsSentToARefusingCacheAsync(budget, "dead-cache-" + run))));

        var judgedDownAfter = Attempts * FailuresThatJudgeTheCacheDown;
        Assert.True(sentPerRun.All(sent => sent == judgedDownAfter),
            $"requests sent per run: {string.Join(", ", sentPerRun)}; each run's {Attempts} attempts are judged down " +
            $"after {FailuresThatJudgeTheCacheDown} failures each, so every run sends {judgedDownAfter}");
    }

    private static async Task<int> CountRequestsSentToARefusingCacheAsync(RequestBudget budget, string operationId)
    {
        var cache = new RefusingCache();
        var cacheDirectory = Path.Combine(Path.GetTempPath(), "battlenet-dead-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cacheDirectory);
        try
        {
            using var manager = new CdnRequestManager(
                new ApiConsoleAdapter(NullProgress.Instance),
                new PrefillSettings
                {
                    Budget = budget,
                    OperationId = operationId,
                    MaxConcurrency = 1,
                    CacheDirectory = cacheDirectory,
                    NoLocalCache = true,
                    LancacheAddress = "127.0.0.1",
                    CreateClient = () => new HttpClient(cache)
                },
                NullProgress.Instance);
            for (var i = 0; i < QueueLength; i++)
            {
                manager.QueueRequest(RootFolder.data, new MD5Hash((ulong)i + 1, (ulong)i + 2), startBytes: 0, endBytes: 4095);
            }

            await Assert.ThrowsAsync<TimeoutException>(() => manager.DownloadQueuedRequestsAsync(new PrefillSummaryResult()));
            return cache.Refused;
        }
        finally
        {
            Directory.Delete(cacheDirectory, recursive: true);
        }
    }

    /// <summary>A cache that refuses every request, and counts them.</summary>
    private sealed class RefusingCache : HttpMessageHandler
    {
        private int _refused;

        public int Refused => Volatile.Read(ref _refused);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _refused);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
            });
        }
    }
}
