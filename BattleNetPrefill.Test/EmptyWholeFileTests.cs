using System.Net;
using BattleNetPrefill.Api;
using BattleNetPrefill.Structs;
using BattleNetPrefill.Structs.Enums;
using BattleNetPrefill.Web;
using LancachePrefill.Common;

namespace BattleNetPrefill.Test;

/// <summary>
/// Some files are asked for whole, because nothing says how long they are. An answer without any bytes is still no file.
/// </summary>
public sealed class EmptyWholeFileTests
{
    private const string KeyRing = "9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f";

    [Theory]
    [InlineData(0, 0, "failed", 3)]
    [InlineData(0, 10, "completed", 2)]
    [InlineData(10, 10, "completed", 1)]
    public async Task AProductIsCompletedOnlyWhenItsKeyRingArrived(int firstAnswer, int laterAnswers, string result, int asked)
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        fixture.Body("d3").Release.TrySetResult();
        int requests = 0;
        PrefillSettings settings = fixture.Settings with
        {
            CreateClient = () => new HttpClient(new KeyRingCdn(new ConcurrentPrefillTests.TactFixture.TactHttp(fixture),
                () => Interlocked.Increment(ref requests) == 1 ? firstAnswer : laterAnswers))
        };
        var products = new TactProductHandler(new ApiConsoleAdapter(NullProgress.Instance), false, NullProgress.Instance, settings);

        await products.ProcessProductAsync(TactProduct.Diablo3).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(result, products.Summary.FailedApps > 0 ? "failed" : "completed");
        Assert.Equal(result == "completed", File.Exists(Path.Combine(fixture.Directory, "prefilledVersion-d3.txt")));
        Assert.Equal(asked, requests);
    }

    [Fact]
    public async Task AFileReadWithNoBytesIsAskedForAgainAndNotSaved()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        int requests = 0;
        PrefillSettings settings = fixture.Settings with
        {
            CreateClient = () => new HttpClient(new CacheCommitTests.Reply(_ =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) });
            }))
        };
        using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), settings, NullProgress.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => manager.GetRequestAsBytesAsync(RootFolder.patch, new MD5Hash(1, 2)));

        Assert.Equal(3, requests);
        Assert.Empty(Directory.GetFiles(fixture.Directory, "*", SearchOption.AllDirectories));
    }

    // Names a key ring in the versions file, answers it with the asked number of bytes, and passes every other request on.
    private sealed class KeyRingCdn(HttpMessageHandler inner, Func<int> keyRingBytes) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string last = request.RequestUri!.Segments[^1];
            if (last == KeyRing)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[keyRingBytes()]) };
            }
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (last == "versions")
            {
                string versions = await response.Content.ReadAsStringAsync(cancellationToken);
                response.Content = new StringContent(versions
                    .Replace("|VersionsName", "|KeyRing!HEX:16|VersionsName", StringComparison.Ordinal)
                    .Replace("|fixture-version", $"|{KeyRing}|fixture-version", StringComparison.Ordinal));
            }
            return response;
        }
    }
}
