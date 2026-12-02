using System.Text.Json;
using BattleNetPrefill.Api;

namespace BattleNetPrefill.Test;

public sealed class ClearCacheDeleteFailureTests
{
    // A delete that fails answers with its own code, so the Prefill page says the temporary cache was not deleted
    // instead of that the request failed.
    [Fact]
    public async Task ClearCache_ThatCannotDeleteTheFolder_AnswersClearFailed()
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        await using var commands = new SocketCommandInterface(0, fixture.Protocol, fixture.Settings);
        await commands.StartAsync();
        await using var client = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
        Directory.CreateDirectory(AppConfig.CacheDir);
        var marker = Path.Combine(AppConfig.CacheDir, "held-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(marker, new byte[] { 1 });
        try
        {
            BattleNetPrefillApi.DeleteDirectory = (_, _) => throw new IOException("Injected delete failure.");

            await client.SendAsync(new CommandRequest { Id = "clear", Type = "clear-cache" });
            var reply = await ConcurrentPrefillTests.ReadResponseAsync(client, "clear");

            Assert.False(reply.GetProperty("success").GetBoolean());
            Assert.True(
                reply.TryGetProperty("errorCode", out var errorCode)
                    && errorCode.ValueKind == JsonValueKind.String
                    && errorCode.GetString() == "clear-failed",
                $"the failed delete carried no clear-failed code: {reply.GetRawText()}");
            Assert.True(File.Exists(marker));
        }
        finally
        {
            BattleNetPrefillApi.DeleteDirectory = Directory.Delete;
            File.Delete(marker);
            await commands.StopAsync();
        }
    }
}
