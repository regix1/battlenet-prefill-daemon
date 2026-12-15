using LancachePrefill.Common.SelectAppsTui;
using Spectre.Console;

namespace BattleNetPrefill.Test;

public sealed class SelectedAppsFileTests
{
    // The socket server answers clients at the same time, so a status read can meet a save of the selection.
    [Fact]
    public async Task ConcurrentSavesAndReads_NeverSeeAPartialList()
    {
        string path = AppConfig.UserSelectedAppsPath;
        string? previous = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        List<TuiAppInfo> first = Enumerable.Repeat("pro", 2000).Select(code => new TuiAppInfo(code, code) { IsSelected = true }).ToList();
        List<TuiAppInfo> second = Enumerable.Repeat("wow", 3000).Select(code => new TuiAppInfo(code, code) { IsSelected = true }).ToList();
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(TextWriter.Null) });
        new TactProductHandler(console).SetAppsAsSelected(first);
        try
        {
            Task[] workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                var handler = new TactProductHandler(console);
                for (int round = 0; round < 200; round++)
                {
                    if (worker % 2 == 0)
                    {
                        handler.SetAppsAsSelected(round % 2 == 0 ? second : first);
                        continue;
                    }

                    List<string> read = TactProductHandler.LoadPreviouslySelectedApps().Select(product => product.ProductCode).ToList();
                    Assert.True(read.SequenceEqual(first.Select(app => app.AppId)) || read.SequenceEqual(second.Select(app => app.AppId)),
                        $"A read returned {read.Count} products, which matches neither saved list.");
                }
            })).ToArray();

            await Task.WhenAll(workers);
        }
        finally
        {
            if (previous == null)
            {
                File.Delete(path);
            }
            else
            {
                await File.WriteAllTextAsync(path, previous);
            }
        }
    }

    [Fact]
    public async Task FailedSave_LeavesNoTempFile()
    {
        string path = AppConfig.UserSelectedAppsPath;
        string? previous = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        File.Delete(path);
        // A folder in the file's place fails the rename without touching file permissions.
        Directory.CreateDirectory(path);
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(TextWriter.Null) });
        try
        {
            Assert.ThrowsAny<IOException>(() => new TactProductHandler(console).SetAppsAsSelected(new List<TuiAppInfo> { new TuiAppInfo("pro", "pro") { IsSelected = true } }));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(path);
            if (previous != null)
            {
                await File.WriteAllTextAsync(path, previous);
            }
        }
    }
}
