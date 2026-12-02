using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using BattleNetPrefill.Api;

namespace BattleNetPrefill.Test;

public sealed class RequestLimitForceAndClearGuardTests
{
    private const string NoCacheQuery = "?nocache=1";

    // The build config the TACT fixture serves queues its encoding and size files as the run's chunk downloads; every
    // other request, the ranged install file read included, is a metadata read.
    private static readonly string[] ChunkFiles = [new string('5', 32), new string('6', 32)];

    // A container started without PREFILL_MAX_REQUESTS lets a run use the protocol's full range.
    [Fact]
    public void RequestLimitDefaultsTo128WhenTheEnvironmentSetsNone()
    {
        Assert.Null(Environment.GetEnvironmentVariable("PREFILL_MAX_REQUESTS"));
        Assert.Equal(128, AppConfig.Protocol.MaxConcurrentRequests);
    }

    // A request limit outside 1 through 128 is refused with a typed code, as Riot refuses it.
    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("129")]
    public async Task PrefillWithABadRequestLimit_IsRefusedWithTheInvalidConcurrencyCode(string maxConcurrency)
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        await using var commands = new SocketCommandInterface(0, fixture.Protocol, fixture.Settings);
        await commands.StartAsync();
        await using var client = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
        try
        {
            var id = Guid.NewGuid().ToString("D");
            var start = fixture.Start(id, "d3");
            start.Parameters!["maxConcurrency"] = maxConcurrency;

            await client.SendAsync(start);
            var reply = await ConcurrentPrefillTests.ReadResponseAsync(client, id);

            Assert.False(reply.GetProperty("success").GetBoolean());
            AssertErrorCode(reply, "invalid-concurrency");
        }
        finally
        {
            await commands.StopAsync();
        }
    }

    // A cancel sent to a daemon that restarted names the restart, so the manager says the service restarted.
    [Fact]
    public async Task CancelForAnotherDaemonInstance_AnswersTheInstanceChangedCode()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        await using var commands = new SocketCommandInterface(0, fixture.Protocol, fixture.Settings);
        await commands.StartAsync();
        await using var client = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
        try
        {
            await client.SendAsync(fixture.Control(
                "wrong", "cancel-prefill", Guid.NewGuid().ToString("D"), "wrong-instance"));
            var reply = await ConcurrentPrefillTests.ReadResponseAsync(client, "wrong");

            Assert.False(reply.GetProperty("success").GetBoolean());
            AssertErrorCode(reply, "instance-changed");
        }
        finally
        {
            await commands.StopAsync();
        }
    }

    // Force Download asks the cache to fetch every chunk again; the product metadata reads stay as they are.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForceMarksEveryChunkRequestAndANormalRunMarksNone(bool force)
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        fixture.Body("d3").Release.TrySetResult();
        using var cdn = new FixtureCdn(fixture);
        var handler = new TactProductHandler(new ApiConsoleAdapter(NullProgress.Instance), force,
            NullProgress.Instance, fixture.Settings with { CreateClient = cdn.CreateClient });

        await handler.ProcessProductAsync(TactProduct.Diablo3).WaitAsync(TimeSpan.FromSeconds(30));

        var chunks = cdn.Sent.Where(sent => sent.Chunk).ToArray();
        Assert.NotEmpty(chunks);
        Assert.All(chunks, chunk => Assert.Equal(force ? NoCacheQuery : string.Empty, chunk.Uri.Query));
        Assert.All(cdn.Sent.Where(sent => !sent.Chunk), read => Assert.Equal(string.Empty, read.Uri.Query));
    }

    // The retry of a failed chunk keeps the run's Force choice.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARetriedChunkCarriesTheForceMarkOnlyOnAForceRun(bool force)
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        fixture.Body("d3").Release.TrySetResult();
        using var cdn = new FixtureCdn(fixture) { FailFirstChunk = true };
        var handler = new TactProductHandler(new ApiConsoleAdapter(NullProgress.Instance), force,
            NullProgress.Instance, fixture.Settings with { CreateClient = cdn.CreateClient });

        await handler.ProcessProductAsync(TactProduct.Diablo3).WaitAsync(TimeSpan.FromSeconds(30));

        var failed = Assert.IsType<Uri>(cdn.FailedChunk).AbsolutePath;
        var tries = cdn.Sent.Where(sent => sent.Chunk && sent.Uri.AbsolutePath == failed).ToArray();
        Assert.Equal(2, tries.Length);
        Assert.All(tries, attempt => Assert.Equal(force ? NoCacheQuery : string.Empty, attempt.Uri.Query));
    }

    // An estimate or cache check writes request files into the cache folder, so a clear must not delete it underneath.
    [Theory]
    [InlineData("check-cache-status")]
    [InlineData("get-selected-apps-status")]
    public async Task ClearCacheWhileAnEstimateReadsTheCache_IsRefusedAndDeletesNothing(string estimate)
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        using var cdn = new FixtureCdn(fixture) { HoldVersions = true };
        await using var commands = new SocketCommandInterface(0, fixture.Protocol,
            fixture.Settings with { CreateClient = cdn.CreateClient });
        await commands.StartAsync();
        await using var client = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
        var cacheFile = CacheFileToClear();
        try
        {
            await client.SendAsync(new CommandRequest
            {
                Id = "select",
                Type = "set-selected-apps",
                Parameters = new Dictionary<string, string> { ["appIds"] = "[\"d3\"]" }
            });
            Assert.True((await ConcurrentPrefillTests.ReadResponseAsync(client, "select")).GetProperty("success").GetBoolean());
            await client.SendAsync(Estimate(estimate));
            await cdn.VersionsRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await client.SendAsync(new CommandRequest { Id = "clear", Type = "clear-cache" });
            var reply = await ConcurrentPrefillTests.ReadResponseAsync(client, "clear");

            Assert.False(reply.GetProperty("success").GetBoolean());
            AssertErrorCode(reply, "cache-in-use");
            Assert.True(File.Exists(cacheFile));
        }
        finally
        {
            cdn.ReleaseVersions.TrySetResult();
            File.Delete(cacheFile);
            await commands.StopAsync();
        }
    }

    [Fact]
    public async Task AnEstimateSentDuringAClearsDelete_StartsOnlyAfterTheDeleteEnds()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        using var cdn = new FixtureCdn(fixture);
        await using var commands = new SocketCommandInterface(0, fixture.Protocol,
            fixture.Settings with { CreateClient = cdn.CreateClient });
        await commands.StartAsync();
        await using var clearClient = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
        await using var estimateClient = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
        var cacheFile = CacheFileToClear();
        var deleteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var endDelete = new ManualResetEventSlim();
        var estimateStartedDuringDelete = false;
        try
        {
            BattleNetPrefillApi.DeleteDirectory = (path, recursive) =>
            {
                deleteEntered.TrySetResult();
                endDelete.Wait();
                estimateStartedDuringDelete = cdn.VersionsRequested.Task.IsCompleted;
                Directory.Delete(path, recursive);
            };

            await clearClient.SendAsync(new CommandRequest { Id = "clear", Type = "clear-cache" });
            await deleteEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await estimateClient.SendAsync(Estimate("check-cache-status"));
            // Long enough for an estimate that does not wait for the delete to reach the cache.
            await Task.WhenAny(cdn.VersionsRequested.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            endDelete.Set();

            Assert.True((await ConcurrentPrefillTests.ReadResponseAsync(clearClient, "clear")).GetProperty("success").GetBoolean());
            Assert.True((await ConcurrentPrefillTests.ReadResponseAsync(estimateClient, "estimate")).GetProperty("success").GetBoolean());
            Assert.False(estimateStartedDuringDelete, "the estimate read the cache while the clear was deleting it");
            Assert.True(cdn.VersionsRequested.Task.IsCompleted);
        }
        finally
        {
            BattleNetPrefillApi.DeleteDirectory = Directory.Delete;
            endDelete.Set();
            File.Delete(cacheFile);
            await commands.StopAsync();
        }
    }

    [Fact]
    public async Task ClearCacheAfterAHeldEstimateIsCanceled_Clears()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        using var cdn = new FixtureCdn(fixture) { HoldVersions = true };
        await using var commands = new SocketCommandInterface(0, fixture.Protocol,
            fixture.Settings with { CreateClient = cdn.CreateClient });
        await commands.StartAsync();
        await using var clearClient = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
        var cacheFile = CacheFileToClear();
        try
        {
            var estimateClient = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
            await estimateClient.SendAsync(Estimate("check-cache-status"));
            await cdn.VersionsRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Disconnecting cancels the commands that client sent.
            await estimateClient.DisposeAsync();

            // The canceled estimate ends on the daemon's schedule, and until it has a clear is refused.
            var reply = default(JsonElement);
            for (var attempt = 0; attempt < 100; attempt++)
            {
                await clearClient.SendAsync(new CommandRequest { Id = "clear", Type = "clear-cache" });
                reply = await ConcurrentPrefillTests.ReadResponseAsync(clearClient, "clear");
                if (reply.GetProperty("success").GetBoolean()) { break; }
                await Task.Delay(100);
            }

            Assert.True(reply.GetProperty("success").GetBoolean(), $"the clear never went through: {reply.GetRawText()}");
            Assert.False(File.Exists(cacheFile));
        }
        finally
        {
            cdn.ReleaseVersions.TrySetResult();
            File.Delete(cacheFile);
            await commands.StopAsync();
        }
    }

    private static void AssertErrorCode(JsonElement reply, string code)
        => Assert.True(
            reply.TryGetProperty("errorCode", out var errorCode)
                && errorCode.ValueKind == JsonValueKind.String
                && errorCode.GetString() == code,
            $"the reply carried no {code} code: {reply.GetRawText()}");

    private static CommandRequest Estimate(string type) => new()
    {
        Id = "estimate",
        Type = type,
        Parameters = new Dictionary<string, string> { ["cachedApps"] = "[{\"appId\":\"d3\"}]" }
    };

    // A file in the daemon's fixed cache folder, so a clear has something to delete.
    private static string CacheFileToClear()
    {
        Directory.CreateDirectory(AppConfig.CacheDir);
        var path = Path.Combine(AppConfig.CacheDir, "held-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(path, new byte[] { 1 });
        return path;
    }

    private sealed record SentRequest(Uri Uri, bool Chunk);

    /// <summary>
    /// Hands every request on to the TACT fixture and records it. It can fail the first chunk request, and it can
    /// hold the patch service's versions read until released.
    /// </summary>
    private sealed class FixtureCdn : HttpMessageHandler
    {
        private readonly HttpClient _fixture;
        private int _chunks;

        internal FixtureCdn(ConcurrentPrefillTests.TactFixture fixture)
        {
            _fixture = fixture.Settings.CreateClient!();
        }

        internal bool FailFirstChunk { get; init; }
        internal bool HoldVersions { get; init; }
        internal ConcurrentQueue<SentRequest> Sent { get; } = new();
        internal Uri? FailedChunk { get; private set; }
        internal TaskCompletionSource VersionsRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseVersions { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Every manager disposes its client; the handler outlives them.
        internal HttpClient CreateClient() => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var chunk = ChunkFiles.Contains(uri.Segments[^1]);
            Sent.Enqueue(new SentRequest(uri, chunk));
            if (uri.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal))
            {
                VersionsRequested.TrySetResult();
                if (HoldVersions) { await ReleaseVersions.Task.WaitAsync(cancellationToken); }
            }
            if (chunk && FailFirstChunk && Interlocked.Increment(ref _chunks) == 1)
            {
                FailedChunk = uri;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new ByteArrayContent(Array.Empty<byte>())
                };
            }
            using var forwarded = new HttpRequestMessage(request.Method, uri);
            forwarded.Headers.Range = request.Headers.Range;
            return await _fixture.SendAsync(forwarded, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _fixture.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
