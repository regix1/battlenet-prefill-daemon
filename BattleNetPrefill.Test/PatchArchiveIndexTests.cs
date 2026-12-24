using System.Collections.Concurrent;
using System.Net;
using System.Text;
using BattleNetPrefill.Api;
using BattleNetPrefill.Extensions;
using BattleNetPrefill.Handlers;
using BattleNetPrefill.Parsers;
using BattleNetPrefill.Structs;
using BattleNetPrefill.Web;
using LancachePrefill.Common;
using Spectre.Console;

namespace BattleNetPrefill.Test;

public sealed class PatchArchiveIndexTests
{
    private const string ConfigHash = "c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0";
    private const string ShortIndex = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string LongIndex = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";

    // The listed sizes are in a different order from patch-archives, as on the live CDN for Overwatch.
    private const string CdnConfig =
        "archives = d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3\n" +
        $"patch-archives = {ShortIndex} {LongIndex}\n" +
        "patch-archives-index-size = 300 100\n";

    [Fact]
    public async Task PatchIndexesDownloadWholeWhenTheListedSizesAreOutOfOrder()
    {
        PatchIndexCdn cdn = new();
        bool previousNoLocalCache = AppConfig.NoLocalCache;
        AppConfig.NoLocalCache = true;
        try
        {
            using var httpClient = new HttpClient(cdn);
            using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), httpClient, "127.0.0.1", "tpr/pro");
            CDNConfigFile cdnConfig = await new ConfigFileHandler(manager).GetCdnConfigAsync(new VersionsEntry { cdnConfig = ConfigHash.ToMD5() });
            await new PatchLoader(manager).HandlePatchesAsync(new BuildConfigFile(), TactProduct.Overwatch, cdnConfig);

            Assert.True(await manager.DownloadQueuedRequestsAsync(new PrefillSummaryResult()));
            Assert.Equal(2, cdn.IndexRequests.Count);
            Assert.All(cdn.IndexRequests, ranged => Assert.False(ranged));
        }
        finally
        {
            AppConfig.NoLocalCache = previousNoLocalCache;
        }
    }

    [Fact]
    public async Task PatchArchiveIndexSizeIsNotReportedAsUnknown()
    {
        IAnsiConsole previousConsole = AnsiConsole.Console;
        bool previousNoLocalCache = AppConfig.NoLocalCache;
        using var output = new StringWriter();
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(output) });
        AppConfig.NoLocalCache = true;
        try
        {
            using var httpClient = new HttpClient(new PatchIndexCdn());
            using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), httpClient, "127.0.0.1", "tpr/pro");
            await new ConfigFileHandler(manager).GetCdnConfigAsync(new VersionsEntry { cdnConfig = ConfigHash.ToMD5() });

            Assert.DoesNotContain("Unknown CdnConfig variable", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            AnsiConsole.Console = previousConsole;
            AppConfig.NoLocalCache = previousNoLocalCache;
        }
    }

    // Each file is read by its own parser, and each must pass over a key it does not know.
    [Theory]
    [InlineData("cdn-config")]
    [InlineData("build-config")]
    [InlineData("cdns")]
    public async Task AnUnknownKeyWithASquareBracketIsPassedOver(string file)
    {
        bool previousNoLocalCache = AppConfig.NoLocalCache;
        AppConfig.NoLocalCache = true;
        try
        {
            using var httpClient = new HttpClient(new BracketedKeyCdn());
            using var manager = new CdnRequestManager(new ApiConsoleAdapter(NullProgress.Instance), httpClient, "127.0.0.1", "tpr/pro");
            VersionsEntry version = new() { cdnConfig = ConfigHash.ToMD5(), buildConfig = ConfigHash.ToMD5() };
            string read = file switch
            {
                "cdn-config" => $"{(await new ConfigFileHandler(manager).GetCdnConfigAsync(version)).archives.Length} archive",
                "build-config" => (await BuildConfigParser.GetBuildConfigAsync(version, manager)).buildName,
                _ => (await CdnsFileParser.ParseCdnsFileAsync(manager, TactProduct.Overwatch)).Single().path
            };

            Assert.Equal(file switch { "cdn-config" => "1 archive", "build-config" => "Test build", _ => "tpr/test" }, read);
        }
        finally
        {
            AppConfig.NoLocalCache = previousNoLocalCache;
        }
    }

    // Answers every request with a file that holds one unknown key with a bracket and the keys its parser needs.
    private sealed class BracketedKeyCdn : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string content = request.RequestUri!.AbsolutePath.EndsWith("/cdns", StringComparison.Ordinal)
                ? "new[key!STRING:0|Name!STRING:0|Path!STRING:0|Hosts!STRING:0\n1|us|tpr/test|cdn.example.test\n"
                : "# Build Configuration\nnew[key = 1\nbuild-name = Test build\n" +
                  $"archives = {ShortIndex}\n" +
                  $"size = {ShortIndex} {LongIndex}\nsize-size = 10 10\n" +
                  $"encoding = {ShortIndex} {LongIndex}\nencoding-size = 10 10\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8) });
        }
    }

    /// <summary>
    /// Serves the CDN config and two patch indexes of 100 and 300 bytes. A ranged request that runs past the end of
    /// an index gets the bytes that exist, as a cache does.
    /// </summary>
    private sealed class PatchIndexCdn : HttpMessageHandler
    {
        private static readonly Dictionary<string, int> IndexLengths = new(StringComparer.Ordinal)
        {
            [ShortIndex + ".index"] = 100,
            [LongIndex + ".index"] = 300
        };

        public ConcurrentQueue<bool> IndexRequests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string last = request.RequestUri!.AbsolutePath.Split('/')[^1];
            if (last == ConfigHash)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(CdnConfig, Encoding.UTF8) });
            }

            int length = IndexLengths[last];
            IndexRequests.Enqueue(request.Headers.Range != null);
            if (request.Headers.Range == null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[length]) });
            }

            System.Net.Http.Headers.RangeItemHeaderValue range = request.Headers.Range.Ranges.Single();
            long end = Math.Min(range.To!.Value, length - 1);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[end - range.From!.Value + 1])
            });
        }
    }
}
