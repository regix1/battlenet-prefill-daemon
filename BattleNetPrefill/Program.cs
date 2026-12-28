#nullable enable annotations

using System.Runtime.InteropServices;

namespace BattleNetPrefill
{
    public static class Program
    {
        // Held for the process lifetime so SIGTERM stays handled while the runtime exits.
        private static PosixSignalRegistration? _stopSignal;

        public static async Task<int> Main()
        {
            try
            {
                FileLogger.LogFilePath = Path.Combine(AppConfig.CacheDir, "app.log");
                ParseHiddenFlags();

                AnsiConsole.WriteLine($"BattleNetPrefill daemon v{ThisAssembly.Info.InformationalVersion}");

                var tcpPortEnv = Environment.GetEnvironmentVariable("PREFILL_TCP_PORT");
                var useTcp = int.TryParse(tcpPortEnv, out var tcpPort) && tcpPort > 0;

                if (!useTcp)
                {
                    AnsiConsole.WriteLine("Using Unix domain socket transport.");
                }

                var responsesDir = Environment.GetEnvironmentVariable("PREFILL_RESPONSES_DIR") ?? "/responses";
                var socketPath = Environment.GetEnvironmentVariable("PREFILL_SOCKET_PATH") ??
                                Path.Combine(responsesDir, "daemon.sock");

                using var cts = new CancellationTokenSource();

                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    AnsiConsole.WriteLine("\nShutdown signal received...");
                    try
                    {
#pragma warning disable AsyncFixer02 // Console signal callbacks cannot await asynchronous cancellation.
#pragma warning disable CA1849
#pragma warning disable VSTHRD103
                        cts.Cancel();
#pragma warning restore VSTHRD103
#pragma warning restore CA1849
#pragma warning restore AsyncFixer02
                    }
                    catch (ObjectDisposedException) { /* already shutting down */ }
                };

                // Docker stops a container with this signal. Without a handler the process ends at once.
                Interlocked.Exchange(ref _stopSignal, PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
                {
                    context.Cancel = true;
                    try
                    {
#pragma warning disable AsyncFixer02 // Signal callbacks cannot await asynchronous cancellation.
#pragma warning disable CA1849
#pragma warning disable VSTHRD103
                        cts.Cancel();
#pragma warning restore VSTHRD103
#pragma warning restore CA1849
#pragma warning restore AsyncFixer02
                    }
                    catch (ObjectDisposedException) { /* already shutting down */ }
                }))?.Dispose();

                using var maxLifetimeTimer = StartMaxLifetimeTimer(cts);

                if (useTcp)
                {
                    await DaemonMode.RunTcpAsync(tcpPort, cts.Token);
                }
                else
                {
                    await DaemonMode.RunAsync(socketPath, cts.Token);
                }

                return 0;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (Exception e)
            {
                AnsiConsole.WriteLine($"Fatal error: {e.Message}");
                // Not AppConfig: when its static constructor is what failed, reading it here throws again.
                if (AnsiConsoleExtensions.WriteVerboseLogs)
                {
                    AnsiConsole.WriteLine(e.StackTrace ?? string.Empty);
                }
                return 1;
            }
        }

        private static System.Threading.Timer? StartMaxLifetimeTimer(CancellationTokenSource cts)
        {
            var maxLifetimeEnv = Environment.GetEnvironmentVariable("PREFILL_MAX_LIFETIME_SECONDS");
            if (!int.TryParse(maxLifetimeEnv, out var maxLifetimeSeconds) || maxLifetimeSeconds <= 0)
            {
                return null;
            }

            AnsiConsole.WriteLine($"Max lifetime set to {maxLifetimeSeconds} seconds. Daemon will self-shutdown after this period.");

            return new System.Threading.Timer(
                _ =>
                {
                    AnsiConsole.WriteLine($"\nMax lifetime of {maxLifetimeSeconds} seconds reached. Shutting down daemon...");
                    try
                    {
#pragma warning disable AsyncFixer02 // Timer callbacks cannot await asynchronous cancellation.
#pragma warning disable CA1849
#pragma warning disable VSTHRD103
                        cts.Cancel();
#pragma warning restore VSTHRD103
#pragma warning restore CA1849
#pragma warning restore AsyncFixer02
                    }
                    catch (ObjectDisposedException) { /* already shutting down */ }
                },
                state: null,
                dueTime: TimeSpan.FromSeconds(maxLifetimeSeconds),
                period: Timeout.InfiniteTimeSpan);
        }

        private static void ParseHiddenFlags()
        {
            var args = Environment.GetCommandLineArgs().Skip(1).ToList();

            if (args.Any(e => e.Contains("--debug")) || args.Any(e => e.Contains("--verbose")))
            {
                AnsiConsole.WriteLine($"Using verbose logging flag. Displaying verbose logging...");
                AppConfig.VerboseLogs = true;
            }

            if (args.Any(e => e.Contains("--no-download")))
            {
                AnsiConsole.WriteLine($"Using --no-download flag. Will skip downloading chunks...");
                AppConfig.SkipDownloads = true;
            }

            if (args.Any(e => e.Contains("--nocache")) || args.Any(e => e.Contains("--no-cache")))
            {
                AnsiConsole.WriteLine($"Using --nocache flag. Will always re-download indexes...");
                AppConfig.NoLocalCache = true;
            }

            if (AppConfig.VerboseLogs || AppConfig.SkipDownloads || AppConfig.NoLocalCache)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.WriteLine(new string('─', 60));
            }
        }
    }
}

#nullable restore annotations
