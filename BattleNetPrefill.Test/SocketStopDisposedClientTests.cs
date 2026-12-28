using System.Net;
using System.Net.Sockets;
using BattleNetPrefill.Api;

namespace BattleNetPrefill.Test;

public sealed class SocketStopDisposedClientTests
{
    private const string SocketSecretVariable = "PREFILL_SOCKET_SECRET";

    [Fact]
    public async Task StopAsyncSucceedsAfterBroadcastClosesClientSocketAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        string? originalSecret = Environment.GetEnvironmentVariable(SocketSecretVariable);
        Environment.SetEnvironmentVariable(SocketSecretVariable, null);
        var progress = new ClientErrorProgress();
        await using var server = new SocketServer(0, progress, IPAddress.Loopback);
        try
        {
            await server.StartAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.BoundTcpPort);
            await progress.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Place unread bytes in the client buffer so closing with linger zero sends TCP RST.
            await server.BroadcastProgressAsync(new ProgressEvent(new PrefillProgressUpdate()));
            Assert.True(client.Client.Poll(5_000_000, SelectMode.SelectRead), "Client never received the initial event.");
            client.LingerState = new LingerOption(true, 0);
            client.Client.Close();
            try
            {
                await progress.ClientErrorEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"Client error handler did not run. Logs: {progress.DumpLogs()}", ex);
            }

            using var canceled = new CancellationTokenSource();
            await canceled.CancelAsync();
            await server.BroadcastProgressAsync(new ProgressEvent(new PrefillProgressUpdate()), canceled.Token);
            await progress.SendFailed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Exception? stopError = await Record.ExceptionAsync(() => server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(stopError is null, $"StopAsync threw {stopError?.GetType().Name}: {stopError?.Message}");
        }
        finally
        {
            progress.ReleaseClientError();
            Environment.SetEnvironmentVariable(SocketSecretVariable, originalSecret);
        }
    }

    // Re-declares IPrefillProgress because NullProgress.OnLog is not virtual.
    private sealed class ClientErrorProgress : NullProgress, IPrefillProgress
    {
        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ClientErrorEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SendFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _logs = new();
        private readonly TaskCompletionSource _releaseClientError = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseClientError() => _releaseClientError.TrySetResult();

        public string DumpLogs() => string.Join(" | ", _logs);

        public new void OnLog(LogLevel level, string message)
        {
            _logs.Enqueue($"[{level}] {message}");
            if (message.StartsWith("Client connected:", StringComparison.Ordinal))
            {
                Connected.TrySetResult();
            }
            else if (message.StartsWith("Failed to send event to ", StringComparison.Ordinal))
            {
                SendFailed.TrySetResult();
            }
            else if (message.StartsWith("Client ", StringComparison.Ordinal) && message.Contains(" error:", StringComparison.Ordinal))
            {
                ClientErrorEntered.TrySetResult();
                _releaseClientError.Task.Wait(TimeSpan.FromSeconds(10));
            }
        }
    }
}
