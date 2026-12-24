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

    private sealed class UnavailableProductHandler(HttpMessageHandler inner, string product) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri!.AbsolutePath.Split('/').Contains(product)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                : base.SendAsync(request, cancellationToken);
    }
}
