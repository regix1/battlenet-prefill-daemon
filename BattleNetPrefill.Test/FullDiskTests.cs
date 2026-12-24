using System.Net;
using BattleNetPrefill.Api;
using BattleNetPrefill.Structs;
using BattleNetPrefill.Structs.Enums;
using BattleNetPrefill.Web;
using LancachePrefill.Common;

namespace BattleNetPrefill.Test;

/// <summary>
/// The disk with the cache folder is full. The log and the saved answers are only copies, so none of them may end the
/// work that wanted to write them.
/// </summary>
public sealed class FullDiskTests
{
    // A file in the place of the log's folder fails the write on every system, as a full disk does.
    [Fact]
    public void ALogThatCannotBeWrittenEndsNothing()
    {
        string? previousLogFile = FileLogger.LogFilePath;
        FileLogger.LogFilePath = Path.Combine(typeof(FullDiskTests).Assembly.Location, "app.log");
        try
        {
            Exception? failure = Record.Exception(() => FileLogger.LogException("Command=prefill", new InvalidOperationException("refused")));

            Assert.True(failure is null, $"a log line that could not be written ended the command that wrote it: {failure?.GetType().Name}: {failure?.Message}");
        }
        finally
        {
            FileLogger.LogFilePath = previousLogFile;
        }
    }

    [Theory]
    [InlineData("a game file from the cache")]
    [InlineData("the version list from the patch service")]
    public async Task AnAnswerThatCannotBeSavedIsStillUsedAsync(string kind)
    {
        using var fixture = new ConcurrentPrefillTests.TactFixture();
        PrefillSettings settings = fixture.Settings with
        {
            CommitFile = (_, _) => throw new IOException("No space left on device"),
            CreateClient = () => new HttpClient(new CacheCommitTests.Reply(_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("answer") })))
        };
        using var requests = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), settings, NullProgress.Instance);

        string? answer = null;
        Exception? failure = await Record.ExceptionAsync(async () => answer = kind == "a game file from the cache"
            ? System.Text.Encoding.UTF8.GetString(
                await requests.GetRequestAsBytesAsync(RootFolder.config, new MD5Hash(1, 2)).WaitAsync(TimeSpan.FromSeconds(20)))
            : await requests.MakePatchRequestAsync(TactProduct.Diablo3, PatchRequest.versions).WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.True(failure is null && answer == "answer",
            $"{kind} arrived, but its copy could not be saved and the prefill failed: {failure?.GetType().Name}: {failure?.Message}");
    }
}
