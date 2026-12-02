using System.Net;
using BattleNetPrefill.Api;
using BattleNetPrefill.Structs;
using BattleNetPrefill.Structs.Enums;
using BattleNetPrefill.Web;
using LancachePrefill.Common;

namespace BattleNetPrefill.Test;

public sealed class CdnRequestManagerBatchAbandonTests
{
    private const int ProcessCeiling = 128;
    private const int RunLimit = 12;
    private const int FailuresBeforeSourceIsDown = RunLimit * 2;

    /// <summary>
    /// A queue far longer than the abandon threshold, against a cache that answers nothing.  Without the check
    /// every request in the queue is attempted, so the cost grows with the queue rather than staying flat.
    /// </summary>
    [Fact]
    public async Task DownloadQueuedRequests_SourceReturningNothing_AbandonsQueueWithoutAttemptingEveryRequest()
    {
        var handler = new SwitchingStatusHandler(0, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable);
        using var budget = new RequestBudget(ProcessCeiling);
        using var manager = CreateManager(handler, budget);

        QueueRequests(manager, 400);

        var failure = await Assert.ThrowsAsync<TimeoutException>(
            () => manager.DownloadQueuedRequestsAsync(new PrefillSummaryResult()));

        Assert.Contains("not one byte arrived", failure.Message);
        Assert.Contains("127.0.0.1", failure.Message);

        // Three attempts walk three CDN hosts.  Each sends at least its two waves before it gives up, and at most one
        // more wave in flight plus the failures that race the verdict, so a threshold that ignores the run's limit
        // (a fixed 50 sends at least 150) fails the bound.
        Assert.InRange(handler.RequestCount, 3 * FailuresBeforeSourceIsDown, 3 * (FailuresBeforeSourceIsDown + 2 * RunLimit));
    }

    /// <summary>
    /// The over-fire guard.  A cache whose first wave fails and which then serves everything else must still
    /// finish.  This passes with and without the abandon check, because code that never abandons cannot fail an
    /// assertion that it did not abandon; it exists to catch a threshold set low enough to break real downloads.
    /// </summary>
    [Fact]
    public async Task DownloadQueuedRequests_SourceRecoveringAfterFirstWave_StillCompletes()
    {
        var handler = new SwitchingStatusHandler(20, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        using var budget = new RequestBudget(ProcessCeiling);
        using var manager = CreateManager(handler, budget);

        QueueRequests(manager, 200);

        var succeeded = await manager.DownloadQueuedRequestsAsync(new PrefillSummaryResult());

        Assert.True(succeeded);
    }

    /// <summary>
    /// A source that serves the first 60 requests and then fails every request.  Each pass must give up after
    /// its failures in a row instead of sending the whole rest of the queue again.
    /// </summary>
    [Fact]
    public async Task DownloadQueuedRequests_SourceStoppingPartway_GivesUpEachPassWithoutResendingQueue()
    {
        const int Served = 60;
        var handler = new SwitchingStatusHandler(Served, HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
        using var budget = new RequestBudget(ProcessCeiling);
        using var manager = CreateManager(handler, budget);

        QueueRequests(manager, 400);

        var succeeded = await manager.DownloadQueuedRequestsAsync(new PrefillSummaryResult());

        Assert.False(succeeded);
        // The requests served, plus the same range per pass as the test above.
        Assert.InRange(handler.RequestCount, Served + 3 * FailuresBeforeSourceIsDown, Served + 3 * (FailuresBeforeSourceIsDown + 2 * RunLimit));
    }

    private static void QueueRequests(CdnRequestManager manager, int count)
    {
        for (var i = 0; i < count; i++)
        {
            manager.QueueRequest(
                RootFolder.data,
                new MD5Hash((ulong)i + 1, (ulong)i + 2),
                startBytes: 0,
                endBytes: 4095);
        }
    }

    private static CdnRequestManager CreateManager(SwitchingStatusHandler handler, RequestBudget budget)
        => new(
            new ApiConsoleAdapter(NullProgress.Instance),
            new PrefillSettings
            {
                Budget = budget,
                OperationId = "abandon",
                MaxConcurrency = RunLimit,
                LancacheAddress = "127.0.0.1",
                CreateClient = () => new HttpClient(handler)
            },
            NullProgress.Instance,
            "test",
            "Test Product");

    private sealed class SwitchingStatusHandler(int switchAfter, HttpStatusCode first, HttpStatusCode later) : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _requestCount);
            var status = index <= switchAfter ? first : later;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new ByteArrayContent(status == HttpStatusCode.OK ? new byte[4096] : Array.Empty<byte>())
            });
        }
    }
}
