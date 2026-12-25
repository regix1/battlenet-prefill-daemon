using System.Net;
using System.Text.Json;
using BattleNetPrefill.Api;

namespace BattleNetPrefill.Test;

/// <summary>
/// The size the panel shows for each selected game. A game whose size cannot be read must say so, since a bare 0 reads
/// as "nothing to download".
/// </summary>
public sealed class GameSizeReadTests
{
    [Fact]
    public async Task AGameWhoseSizeCannotBeReadSaysSoBesideOneThatIsSized()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        using var api = new BattleNetPrefillApi(NullProgress.Instance, fixture.Settings with
        {
            CreateClient = () => new HttpClient(new UnavailableProductHandler(new ConcurrentPrefillTests.TactFixture.TactHttp(fixture), "d3"))
        });
        await api.InitializeAsync();
        api.SetSelectedApps(["d3", "s1", "zzz"]);

        SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync([]);

        // Read from the reply the manager gets, which decides from unavailableReasonCode.
        using JsonDocument reply = JsonDocument.Parse(
            JsonSerializer.Serialize(status, DaemonSerializationContext.Default.SelectedAppsStatus));
        IEnumerable<string> rows = reply.RootElement.GetProperty("apps").EnumerateArray().Select(app =>
            app.GetProperty("appId").GetString()
            + (app.GetProperty("downloadSize").GetInt64() > 0 ? " sized " : " 0 ")
            + (app.TryGetProperty("unavailableReasonCode", out JsonElement code) ? code.GetString() : "no reason"));
        Assert.Equal("d3 0 size-failed; s1 sized no reason; zzz 0 size-failed", string.Join("; ", rows));
    }

    [Fact]
    public async Task AGameIsSizedAgainOnlyAfterANewVersionIsPublished()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        string version = "fixture-version";
        int sizePasses = 0;
        using var api = new BattleNetPrefillApi(NullProgress.Instance, fixture.Settings with
        {
            CreateClient = () => new HttpClient(new PublishedVersionHandler(new ConcurrentPrefillTests.TactFixture.TactHttp(fixture),
                () => version, () => Interlocked.Increment(ref sizePasses)))
        });
        await api.InitializeAsync();
        api.SetSelectedApps(["d3"]);

        await api.GetSelectedAppsStatusAsync([]);
        Assert.Equal(1, sizePasses);

        ForgetPatchAnswers(fixture);
        await api.GetSelectedAppsStatusAsync([]);
        Assert.Equal(1, sizePasses);

        version = "next-version";
        ForgetPatchAnswers(fixture);
        await api.GetSelectedAppsStatusAsync([]);
        Assert.Equal(2, sizePasses);
    }

    // Both answers are kept in files for 30 minutes, which would hide a new version and a second size pass.
    private static void ForgetPatchAnswers(ConcurrentPrefillTests.TactFixture fixture)
    {
        File.Delete(Path.Combine(fixture.Directory, "versions-d3.txt"));
        File.Delete(Path.Combine(fixture.Directory, "cdns-d3.txt"));
    }

    // Names the published version in the versions answer, and counts the cdns requests: only a size pass sends one.
    private sealed class PublishedVersionHandler(HttpMessageHandler inner, Func<string> version, Action sizePassStarted)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string last = request.RequestUri!.Segments[^1];
            if (last == "cdns")
            {
                sizePassStarted();
            }
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (last == "versions")
            {
                string versions = await response.Content.ReadAsStringAsync(cancellationToken);
                response.Content = new StringContent(versions.Replace("fixture-version", version(), StringComparison.Ordinal));
            }
            return response;
        }
    }

    private sealed class UnavailableProductHandler(HttpMessageHandler inner, string product) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri!.AbsolutePath.Split('/').Contains(product)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                : base.SendAsync(request, cancellationToken);
    }
}
