using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BattleNetPrefill.Test;

public sealed class StopSignalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sigterm_EndsDaemonWithExitCodeZero(bool sendTwice)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using DaemonProcess daemon = await DaemonProcess.StartAsync();

        string signalCommand = sendTwice
            ? $"kill -TERM {daemon.ProcessId}; kill -TERM {daemon.ProcessId}"
            : $"kill -TERM {daemon.ProcessId}";
        using var shell = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        shell.StartInfo.ArgumentList.Add("-c");
        shell.StartInfo.ArgumentList.Add(signalCommand);
        Assert.True(shell.Start());
        Task<string> shellOut = shell.StandardOutput.ReadToEndAsync();
        Task<string> shellErr = shell.StandardError.ReadToEndAsync();
        await Task.WhenAll(shellOut, shellErr, shell.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(5));

        await daemon.WaitForExitAsync(TimeSpan.FromSeconds(10));
        Assert.True(
            daemon.ExitCode == 0,
            $"Expected exit code 0 after SIGTERM (sendTwice={sendTwice}), got {daemon.ExitCode}. Output:\n{daemon.GetOutput()}");
    }

    internal sealed class DaemonProcess : IAsyncDisposable
    {
        private const string ReadyLine = "Daemon started. Waiting for connections...";

        private readonly string _rootDirectory;
        private readonly Process _process;
        private readonly StringBuilder _output = new();
        private readonly object _outputLock = new();
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _stdoutTask;
        private readonly Task _stderrTask;
        private bool _disposed;

        private DaemonProcess(string rootDirectory, string configDirectory, int tcpPort, Process process)
        {
            _rootDirectory = rootDirectory;
            ConfigDirectory = configDirectory;
            TcpPort = tcpPort;
            _process = process;
            _stdoutTask = Task.Run(() => ReadStreamAsync(process.StandardOutput, checkReady: true));
            _stderrTask = Task.Run(() => ReadStreamAsync(process.StandardError, checkReady: false));
        }

        public int ProcessId => _process.Id;
        public int TcpPort { get; }
        public string ConfigDirectory { get; }
        public int ExitCode => _process.ExitCode;

        public static async Task<DaemonProcess> StartAsync()
        {
            string rootDirectory = Path.Combine(Path.GetTempPath(), "battlenet-daemon-test-" + Guid.NewGuid().ToString("N"));
            string appDirectory = Path.Combine(rootDirectory, "app");
            string cacheDirectory = Path.Combine(rootDirectory, "cache");
            string configDirectory = Path.Combine(appDirectory, "Config");
            Directory.CreateDirectory(appDirectory);
            Directory.CreateDirectory(cacheDirectory);

            CopyDirectory(AppContext.BaseDirectory, appDirectory, skipTopLevelConfig: true);

            int tcpPort = ReserveFreeTcpPort();
            var daemonStart = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = appDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            daemonStart.ArgumentList.Add(Path.Combine(appDirectory, "BattleNetPrefill.dll"));
            daemonStart.Environment["PREFILL_TCP_PORT"] = tcpPort.ToString(CultureInfo.InvariantCulture);
            daemonStart.Environment["XDG_CACHE_HOME"] = cacheDirectory;
            daemonStart.Environment.Remove("PREFILL_SOCKET_SECRET");
            daemonStart.Environment.Remove("PREFILL_SOCKET_PATH");
            daemonStart.Environment.Remove("PREFILL_MAX_LIFETIME_SECONDS");

            var process = new Process { StartInfo = daemonStart };
            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException("Failed to start BattleNetPrefill daemon process.");
                }

                var daemon = new DaemonProcess(rootDirectory, configDirectory, tcpPort, process);
                try
                {
                    await daemon.WaitUntilReadyAsync(TimeSpan.FromSeconds(15));
                    return daemon;
                }
                catch
                {
                    await daemon.DisposeAsync();
                    throw;
                }
            }
            catch
            {
                process.Dispose();
                DeleteDirectorySafe(rootDirectory, configDirectory);
                throw;
            }
        }

        public async Task WaitForExitAsync(TimeSpan timeout)
        {
            await _process.WaitForExitAsync().WaitAsync(timeout);
            await Task.WhenAll(_stdoutTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(5));
        }

        public string GetOutput()
        {
            lock (_outputLock)
            {
                return _output.ToString();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            catch (InvalidOperationException)
            {
                // Process already exited before termination.
            }

            try
            {
                await Task.WhenAll(_stdoutTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
            }

            _process.Dispose();
            DeleteDirectorySafe(_rootDirectory, ConfigDirectory);
        }

        private async Task WaitUntilReadyAsync(TimeSpan timeout)
        {
            Task exited = _process.WaitForExitAsync();
            Task completed = await Task.WhenAny(_ready.Task, exited).WaitAsync(timeout);
            if (completed != _ready.Task)
            {
                await Task.WhenAll(_stdoutTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException($"Daemon exited with code {_process.ExitCode} before becoming ready. Output:\n{GetOutput()}");
            }

            await _ready.Task;
        }

        private async Task ReadStreamAsync(StreamReader reader, bool checkReady)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (_outputLock)
                {
                    _output.AppendLine(line);
                }

                if (checkReady && line.Contains(ReadyLine, StringComparison.Ordinal))
                {
                    _ready.TrySetResult();
                }
            }
        }

        private static int ReserveFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                listener.Start();
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        private static void CopyDirectory(string sourceDirectory, string destinationDirectory, bool skipTopLevelConfig)
        {
            foreach (string file in Directory.GetFiles(sourceDirectory))
            {
                File.Copy(file, Path.Combine(destinationDirectory, Path.GetFileName(file)), overwrite: true);
            }

            foreach (string subDirectory in Directory.GetDirectories(sourceDirectory))
            {
                string name = Path.GetFileName(subDirectory);
                if (skipTopLevelConfig && string.Equals(name, "Config", StringComparison.Ordinal))
                {
                    continue;
                }

                string target = Path.Combine(destinationDirectory, name);
                Directory.CreateDirectory(target);
                CopyDirectory(subDirectory, target, skipTopLevelConfig: false);
            }
        }

        private static void DeleteDirectorySafe(string rootDirectory, string configDirectory)
        {
            if (new DirectoryInfo(configDirectory).LinkTarget != null)
            {
                File.Delete(configDirectory);
            }

            if (Directory.Exists(rootDirectory))
            {
                Directory.Delete(rootDirectory, recursive: true);
            }
        }
    }
}
