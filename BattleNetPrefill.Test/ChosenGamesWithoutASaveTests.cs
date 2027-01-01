using System.Text.Json;
using BattleNetPrefill.Api;

namespace BattleNetPrefill.Test;

/// <summary>
/// A Config folder that refuses the list of chosen games must not refuse the choice itself: the daemon holds it in memory,
/// and the newest choice counts, also when it is empty.
/// </summary>
public sealed class ChosenGamesWithoutASaveTests : IDisposable
{
    private static readonly string Folder = Path.GetDirectoryName(AppConfig.UserSelectedAppsPath)!;
    private static readonly string OriginalFolder = Folder + ".original";

    public ChosenGamesWithoutASaveTests()
    {
        Directory.Move(Folder, OriginalFolder);
        Directory.CreateDirectory(Folder);
    }

    public void Dispose()
    {
        if (new DirectoryInfo(Folder).LinkTarget != null)
        {
            File.Delete(Folder);
        }
        else
        {
            Directory.Delete(Folder, recursive: true);
        }
        Directory.Move(OriginalFolder, Folder);
    }

    // The whole folder is refused, or only the save is, and then the older list can still be read.
    [Theory]
    [InlineData(true, typeof(IOException))]
    [InlineData(false, typeof(UnauthorizedAccessException))]
    public async Task AChoiceThatCannotBeSavedIsAcceptedAndReadBackAsync(bool wholeFolder, Type refusal)
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var fixture = new ConcurrentPrefillTests.TactFixture();
        await using var commands = new SocketCommandInterface(0, fixture.Protocol, fixture.Settings);
        await commands.StartAsync();
        await using SocketAdapterTests.FramedClient client = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
        Assert.Equal("accepted, read back: d3", await ChooseAsync(client, "d3"));
        // A save writes this file first. A folder in its place refuses only the save.
        string newList = AppConfig.UserSelectedAppsPath + ".tmp";
        if (wholeFolder)
        {
            // A folder linked to itself refuses every read and write below it.
            Directory.Delete(Folder, recursive: true);
            Directory.CreateSymbolicLink(Folder, Folder);
        }
        else
        {
            Directory.CreateDirectory(newList);
        }
        Assert.IsAssignableFrom(refusal, Record.Exception(() => File.WriteAllText(newList, "[]")));

        string[] answers =
        [
            await ChooseAsync(client, "pro", "s2"),
            await ChooseAsync(client),
            await ChooseAsync(client, "w3")
        ];

        string[] expected = ["accepted, read back: pro,s2", "accepted, read back: ", "accepted, read back: w3"];
        Assert.True(expected.SequenceEqual(answers), "two games, no games and one game were chosen, and the daemon answered:\n" + string.Join("\n", answers));
        await commands.StopAsync();
    }

    // Sends the choice as the manager does, then asks for the chosen games.
    private static async Task<string> ChooseAsync(SocketAdapterTests.FramedClient client, params string[] games)
    {
        await client.SendAsync(new CommandRequest
        {
            Id = "choose",
            Type = "set-selected-apps",
            Parameters = new Dictionary<string, string> { ["appIds"] = JsonSerializer.Serialize(games) }
        });
        JsonElement chosen = await ConcurrentPrefillTests.ReadResponseAsync(client, "choose");
        await client.SendAsync(new CommandRequest { Id = "read", Type = "get-selected-apps" });
        JsonElement read = await ConcurrentPrefillTests.ReadResponseAsync(client, "read");
        string list = read.GetProperty("success").GetBoolean()
            ? string.Join(",", read.GetProperty("data").EnumerateArray().Select(game => game.GetString()))
            : $"refused, {read.GetProperty("error").GetString()}";
        string answer = chosen.GetProperty("success").GetBoolean() ? "accepted" : $"refused, {chosen.GetProperty("error").GetString()}";
        return $"{answer}, read back: {list}";
    }
}
