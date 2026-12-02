using System.Text.Json;
using BattleNetPrefill.Api;

namespace BattleNetPrefill.Test;

public sealed class ClearCacheRefusedDuringAPrefillTests
{
    // Clearing the temporary cache is refused while a prefill runs. Without a typed code on the refusal, the Prefill
    // page can only say the request failed, not that a prefill is running, which the Steam daemon's refusal says.
    [Fact]
    public async Task ClearCacheDuringAPrefill_IsRefusedWithThePrefillActiveCode()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        await using var commands = new SocketCommandInterface(0, fixture.Protocol, fixture.Settings);
        await commands.StartAsync();
        await using var client = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
        try
        {
            var id = Guid.NewGuid().ToString("D");
            await client.SendAsync(fixture.Start(id, "d3"));
            Assert.True((await ConcurrentPrefillTests.ReadResponseAsync(client, id)).GetProperty("success").GetBoolean());
            await fixture.Body("d3").Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await client.SendAsync(new CommandRequest { Id = "clear", Type = "clear-cache" });
            var reply = await ConcurrentPrefillTests.ReadResponseAsync(client, "clear");

            Assert.False(reply.GetProperty("success").GetBoolean());
            Assert.True(
                reply.TryGetProperty("errorCode", out var errorCode)
                    && errorCode.ValueKind == JsonValueKind.String
                    && errorCode.GetString() == "prefill-active",
                $"the refusal carried no prefill-active code: {reply.GetRawText()}");
        }
        finally
        {
            fixture.Body("d3").Release.TrySetResult();
            await commands.StopAsync();
        }
    }
}
