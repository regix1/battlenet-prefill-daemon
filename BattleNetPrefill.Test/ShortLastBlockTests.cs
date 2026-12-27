using System.Net;
using System.Net.Http.Headers;
using BattleNetPrefill.Api;
using BattleNetPrefill.Structs;
using BattleNetPrefill.Structs.Enums;
using BattleNetPrefill.Web;
using LancachePrefill.Common;

namespace BattleNetPrefill.Test;

/// <summary>
/// Requests are rounded up to 4096 bytes, so the last block of a file can be shorter than the asked range. That answer is
/// complete. An answer that was cut off, or that is empty, is refused and never saved.
/// </summary>
public sealed class ShortLastBlockTests
{
    [Theory]
    [InlineData(2000, 2000L, true)]
    [InlineData(1000, 2000L, false)]
    [InlineData(4096, null, true)]
    [InlineData(8192, null, false)]
    [InlineData(8192, 8192L, false)]
    [InlineData(1000, null, false)]
    public async Task ABlockIsCompleteWhenEveryByteTheFileHasArrived(int sentBytes, long? fileBytes, bool complete)
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        PrefillSettings settings = fixture.Settings with
        {
            CreateClient = () => new HttpClient(new CacheCommitTests.Reply(_ => Task.FromResult(Block(sentBytes, fileBytes))))
        };
        using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), settings, NullProgress.Instance);
        manager.QueueRequest(RootFolder.data, new MD5Hash(1, 2), startBytes: 0, endBytes: 4095);

        bool succeeded = await manager.DownloadQueuedRequestsAsync(new PrefillSummaryResult()).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(complete, succeeded);
    }

    [Fact]
    public async Task AnEmptyVersionAnswerIsRefusedAndTheNextCallAsksAgain()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        int requests = 0;
        PrefillSettings settings = fixture.Settings with
        {
            CreateClient = () => new HttpClient(new CacheCommitTests.Reply(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Interlocked.Increment(ref requests) == 1 ? string.Empty : "answer")
                })))
        };
        using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), settings, NullProgress.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => manager.MakePatchRequestAsync(TactProduct.Diablo3, PatchRequest.versions));

        Assert.Empty(Directory.GetFiles(fixture.Directory, "*", SearchOption.AllDirectories));
        Assert.Equal("answer", await manager.MakePatchRequestAsync(TactProduct.Diablo3, PatchRequest.versions));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task ACutOffFileReadIsAskedForAgainAndNotSaved()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        int requests = 0;
        PrefillSettings settings = fixture.Settings with
        {
            CreateClient = () => new HttpClient(new CacheCommitTests.Reply(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(Block(1000, 2000));
            }))
        };
        using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), settings, NullProgress.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => manager.GetRequestAsBytesAsync(
            RootFolder.data, new MD5Hash(1, 2), startBytes: 0, endBytes: 4095));

        Assert.Equal(3, requests);
        Assert.Empty(Directory.GetFiles(fixture.Directory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AnOversizedRangeAnswerIsAskedForAgainAndNotSaved()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        int requests = 0;
        PrefillSettings settings = fixture.Settings with
        {
            CreateClient = () => new HttpClient(new CacheCommitTests.Reply(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(Block(8192, null));
            }))
        };
        using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), settings, NullProgress.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => manager.GetRequestAsBytesAsync(
            RootFolder.data, new MD5Hash(1, 2), startBytes: 0, endBytes: 4095));

        Assert.Equal(3, requests);
        Assert.Empty(Directory.GetFiles(fixture.Directory, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(2000L)]
    [InlineData(4096L)]
    public async Task ARangeAnswerWhoseContentRangeTotalDoesNotReachTheStartIsRefusedAndNotSaved(long fileBytes)
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        int requests = 0;
        PrefillSettings settings = fixture.Settings with
        {
            CreateClient = () => new HttpClient(new CacheCommitTests.Reply(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(Block(100, fileBytes));
            }))
        };
        using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), settings, NullProgress.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => manager.GetRequestAsBytesAsync(
            RootFolder.data, new MD5Hash(1, 2), startBytes: 4096, endBytes: 8191));

        Assert.Equal(3, requests);
        Assert.Empty(Directory.GetFiles(fixture.Directory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AFileReadShorterThanTheAskedRangeIsReturnedAndSaved()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        int requests = 0;
        PrefillSettings settings = fixture.Settings with
        {
            CreateClient = () => new HttpClient(new CacheCommitTests.Reply(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(Block(2000, 2000));
            }))
        };
        using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), settings, NullProgress.Instance);

        byte[] bytes = await manager.GetRequestAsBytesAsync(RootFolder.data, new MD5Hash(1, 2), startBytes: 0, endBytes: 4095);

        Assert.Equal(2000, bytes.Length);
        Assert.Equal(1, requests);
        Assert.Single(Directory.GetFiles(fixture.Directory, "*", SearchOption.AllDirectories));
    }

    // With a file length it answers a range from byte 0, as a cache does; without one it sends the bytes as a whole file.
    private static HttpResponseMessage Block(int sentBytes, long? fileBytes)
    {
        var response = new HttpResponseMessage(fileBytes == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(new byte[sentBytes])
        };
        if (fileBytes is long length)
        {
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, length - 1, length);
        }
        return response;
    }
}
