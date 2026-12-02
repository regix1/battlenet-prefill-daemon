using System.Collections.Concurrent;
using System.Net;
using BattleNetPrefill.Api;
using BattleNetPrefill.Structs;
using BattleNetPrefill.Structs.Enums;
using BattleNetPrefill.Web;
using LancachePrefill.Common;

namespace BattleNetPrefill.Test;

public sealed class FailedBatchAtHighRequestLimitTests
{
    private const int ProcessCeiling = 128;
    private const int RunLimit = 64;
    private const int QueueLength = 400;
    private const int ServedBeforeTheStretch = 100;
    // Fewer than two batches of the run's limit, and enough that the first request served after the stretch is sent
    // only once more than 50 of its failures have given their permits back.
    private const int FailedInARow = 2 * RunLimit - 8;

    /// <summary>
    /// A run whose request limit is 64 meets a cache that, on each CDN host, serves 100 requests, fails the next 120
    /// in a row and then serves again. Fewer than two batches of the run's limit failing in a row is not a source that
    /// stopped serving, so no pass may abandon the rest of its queue, and the retries serve what each stretch lost.
    /// </summary>
    [Fact]
    public async Task FailuresInARowBelowTwoBatchesKeepThePassGoingAtALimitAbove25()
    {
        var cache = new StretchFailingCache(ServedBeforeTheStretch, FailedInARow);
        using var budget = new RequestBudget(ProcessCeiling);
        var cacheDirectory = Path.Combine(Path.GetTempPath(), "battlenet-failed-batch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cacheDirectory);
        try
        {
            using var manager = new CdnRequestManager(
                new ApiConsoleAdapter(NullProgress.Instance),
                new PrefillSettings
                {
                    Budget = budget,
                    OperationId = "failed-batch",
                    MaxConcurrency = RunLimit,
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

            var succeeded = await manager.DownloadQueuedRequestsAsync(new PrefillSummaryResult());

            Assert.True(succeeded,
                $"the download was reported failed, though each CDN host failed fewer than two batches of {RunLimit} " +
                $"in a row and served the rest (requests sent: {string.Join(", ", cache.SentPerHost)})");
        }
        finally
        {
            Directory.Delete(cacheDirectory, recursive: true);
        }
    }

    /// <summary>
    /// A cache that, counting the requests sent for each CDN host on its own, serves a first stretch, fails the next
    /// stretch and serves every request after it.
    /// </summary>
    private sealed class StretchFailingCache(int servedFirst, int failedNext) : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _sent = new(StringComparer.Ordinal);

        public IEnumerable<string> SentPerHost => _sent.Select(host => $"{host.Value} to {host.Key}");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var number = _sent.AddOrUpdate(request.Headers.Host ?? string.Empty, 1, (_, count) => count + 1);
            var fails = number > servedFirst && number <= servedFirst + failedNext;
            return Task.FromResult(fails
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new ByteArrayContent(Array.Empty<byte>()) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4096]) });
        }
    }
}
