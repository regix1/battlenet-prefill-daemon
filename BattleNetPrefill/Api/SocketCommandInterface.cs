#nullable enable

namespace BattleNetPrefill.Api;

/// <summary>
/// Command interface that uses Unix Domain Socket or TCP for IPC.
/// Handles all socket commands for the Battle.net prefill daemon.
///
/// Battle.net is anonymous (no account login). The daemon reports itself as ready/logged-in
/// immediately on connect; there is no login/logout/credential flow. The HMAC socket handshake
/// (PREFILL_SOCKET_SECRET) is handled by <see cref="SocketServer"/> and is unrelated to any
/// Battle.net account.
/// </summary>
public sealed class SocketCommandInterface : IAsyncDisposable
{
    // Above the 5 seconds a sent renewal may take and below the 7 seconds the manager waits when stopping.
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(6);
    private static readonly IReadOnlyList<string> StatusFeatures =
        PrefillProtocol.Features.Append("cacheStatusV2").Append("addressProbe").ToArray();

    private readonly SocketServer _socketServer;
    private readonly SocketProgress _progress;
    private readonly CancellationTokenSource _cts = new();
    private readonly OwnedOperationCoordinator _prefillOperation;
    private readonly PrefillProtocol _protocol;
    private readonly BattleNetPrefillApi _api;
    // Estimates and cache checks write request files into the cache folder, so clear-cache deletes it only while
    // none of them runs, and holds the lock across the delete so one that starts then waits for it to end.
    private readonly SemaphoreSlim _cacheFolderLock = new(1, 1);
    private int _cacheFolderUsers;
    private bool _disposed;

    public SocketCommandInterface(string socketPath, TimeProvider? clock = null)
    {
        _protocol = AppConfig.Protocol;
        _prefillOperation = new OwnedOperationCoordinator(_protocol.MaxConcurrentRuns);
        _progress = new SocketProgress();
        _socketServer = new SocketServer(socketPath, _progress);
        _api = new BattleNetPrefillApi(_progress, clock);
        _socketServer.OnCommand = HandleCommandAsync;

        _progress.SocketServer = _socketServer;
    }

    public SocketCommandInterface(int tcpPort, TimeProvider? clock = null)
        : this(tcpPort, AppConfig.Protocol, AppConfig.Capture(), clock)
    {
    }

    internal SocketCommandInterface(
        int tcpPort,
        PrefillProtocol protocol,
        PrefillSettings settings,
        TimeProvider? clock = null)
    {
        _protocol = protocol;
        _prefillOperation = new OwnedOperationCoordinator(protocol.MaxConcurrentRuns);
        _progress = new SocketProgress();
        _socketServer = new SocketServer(tcpPort, _progress);
        _api = new BattleNetPrefillApi(_progress, settings, clock);
        _socketServer.OnCommand = HandleCommandAsync;

        _progress.SocketServer = _socketServer;
    }

    internal int BoundTcpPort => _socketServer.BoundTcpPort;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        _progress.OnLog(LogLevel.Info, "Starting socket command interface...");

        await _socketServer.StartAsync(cancellationToken);

        // Battle.net is anonymous - the daemon is ready immediately, no login required.
        await _api.InitializeAsync(cancellationToken);
        await BroadcastStatusAsync("logged-in", "Battle.net prefill ready (anonymous - no login required)", _api.DisplayName);

        _progress.OnLog(LogLevel.Info, "Socket command interface started - ready for commands");
    }

    public async Task StopAsync()
    {
        Task cancel = _cts.CancelAsync();
        try
        {
            await Task.WhenAll(
                cancel,
                _prefillOperation.CancelAllAndWaitAsync(),
                _socketServer.StopAsync()).WaitAsync(StopTimeout);
        }
        catch (TimeoutException)
        {
            _progress.OnLog(LogLevel.Warning, "Socket command interface did not stop before its deadline");
            // The process ends now and the held work still uses these objects.
            _disposed = true;
            return;
        }
        _progress.OnLog(LogLevel.Info, "Socket command interface stopped");
    }

    private async Task<CommandResponse> HandleCommandAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        _progress.OnLog(LogLevel.Info, $"Processing command: {request.Type} (ID: {request.Id})");

        try
        {
            if (request.Type.Equals("shutdown", StringComparison.OrdinalIgnoreCase))
            {
                await _cts.CancelAsync();
                await _prefillOperation.CancelAllAndWaitAsync(CancellationToken.None);
            }
            return request.Type.ToLowerInvariant() switch
            {
                "cancel-prefill" => await HandleCancelPrefillAsync(request, cancellationToken),
                "change-concurrency" => await HandleChangeConcurrencyAsync(request, cancellationToken),
                "status" => HandleStatus(request),
                "get-operation" => HandleGetOperation(request),
                "get-owned-games" => await HandleGetOwnedGamesAsync(request, cancellationToken),
                "get-selected-apps" => HandleGetSelectedApps(request),
                "set-selected-apps" => HandleSetSelectedApps(request),
                "get-selected-apps-status" => await HandleGetSelectedAppsStatusAsync(request, cancellationToken),
                "prefill" => await HandlePrefillAsync(request, cancellationToken),
                "clear-cache" => HandleClearCache(request),
                "get-cache-info" => HandleGetCacheInfo(request),
                "check-cache-status" => await HandleCheckCacheStatusAsync(request, cancellationToken),
                "shutdown" => HandleShutdown(request),
                _ => new CommandResponse
                {
                    Id = request.Id,
                    Success = false,
                    Error = $"Unknown command type: {request.Type}",
                    CompletedAt = DateTime.UtcNow
                }
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _progress.OnLog(LogLevel.Error, $"Error handling command {request.Type}: {ex.Message}");
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = ex.Message,
                ErrorCode = ex.Message is "instance-changed" or "ambiguous-operation" ? ex.Message : null,
                CompletedAt = DateTime.UtcNow
            };
        }
    }

    private Task<CommandResponse> HandleCancelPrefillAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        var operationId = request.Parameters?.GetValueOrDefault("operationId")
            ?? throw new ArgumentException("operationId is required.");
        var instance = request.Parameters.GetValueOrDefault("daemonInstanceId") ?? string.Empty;
        _protocol.ValidateInstance(instance);
        var operation = Cancel(operationId);
        return Task.FromResult(new CommandResponse
        {
            Id = request.Id,
            Success = operation != null,
            Data = operation,
            Error = operation == null ? "operation-not-found" : null,
            ErrorCode = operation == null ? "operation-not-found" : null
        });
    }

    private Task<CommandResponse> HandleChangeConcurrencyAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        var operationId = request.Parameters?.GetValueOrDefault("operationId")
            ?? throw new ArgumentException("operationId is required.");
        var instance = request.Parameters.GetValueOrDefault("daemonInstanceId") ?? string.Empty;
        _protocol.ValidateInstance(instance);
        var limit = PrefillProtocol.ParseRequestLimit(request.Parameters.GetValueOrDefault("maxConcurrency"));
        var operation = _prefillOperation.ChangeConcurrency(operationId, _protocol.DaemonInstanceId, limit, _api.Budget);
        return Task.FromResult(new CommandResponse
        {
            Id = request.Id,
            Success = operation != null,
            Data = operation,
            Error = operation == null ? "operation-not-found" : null,
            ErrorCode = operation == null ? "operation-not-found" : null
        });
    }

    private CommandResponse HandleStatus(CommandRequest request)
    {
        // Anonymous - always ready.
        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = new StatusData
            {
                IsLoggedIn = true,
                IsInitialized = _api.IsInitialized,
                DaemonInstanceId = _protocol.DaemonInstanceId,
                MaxConcurrentRuns = _protocol.MaxConcurrentRuns,
                MaxConcurrentRequests = _protocol.MaxConcurrentRequests,
                Features = StatusFeatures,
                ActiveOperations = _prefillOperation.GetActiveOperations(),
                RecentOperations = _prefillOperation.GetRecentOperations()
            },
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleGetOperation(CommandRequest request)
    {
        var parameters = request.Parameters ?? throw new ArgumentException("Operation parameters are required.");
        _protocol.ValidateInstance(parameters.GetValueOrDefault("daemonInstanceId") ?? string.Empty);
        var id = parameters.GetValueOrDefault("operationId") ?? throw new ArgumentException("operationId is required.");
        var offset = parameters.TryGetValue("offset", out var offsetText) ? int.Parse(offsetText, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var limit = parameters.TryGetValue("limit", out var limitText) ? int.Parse(limitText, System.Globalization.CultureInfo.InvariantCulture) : 100;
        var page = _prefillOperation.GetOperation(id, offset, limit);
        return new CommandResponse
        {
            Id = request.Id,
            Success = page != null,
            Data = page,
            Error = page == null ? "operation-not-found" : null,
            ErrorCode = page == null ? "operation-not-found" : null
        };
    }

    private Task PublishAsync(RunSnapshot snapshot, CancellationToken cancellationToken)
    {
        var item = snapshot.CurrentItem;
        var terminal = snapshot.State is "completed" or "failed" or "canceled";
        var update = new PrefillProgressUpdate
        {
            OperationId = snapshot.OperationId,
            DaemonInstanceId = snapshot.DaemonInstanceId,
            Sequence = snapshot.Sequence,
            Operation = snapshot,
            State = terminal || snapshot.State == "canceling" ? snapshot.State
                : item?.Result != null ? "app_completed" : item?.State ?? "preparing",
            CurrentAppId = item?.AppId,
            CurrentAppName = item?.Name,
            Result = item?.Result,
            Reason = terminal ? snapshot.Reason : item?.Reason,
            BytesDownloaded = item?.BytesTransferred ?? 0,
            TotalBytes = item?.TotalBytes ?? 0,
            CacheRevision = item?.CacheRevision,
            TotalBytesTransferred = snapshot.BytesTransferred,
            TotalApps = snapshot.TotalApps,
            UpdatedApps = snapshot.CompletedApps,
            AlreadyUpToDate = snapshot.CachedApps,
            FailedApps = snapshot.FailedApps,
            SkippedApps = snapshot.SkippedApps,
            CanceledApps = snapshot.CanceledApps,
            UpdatedAt = snapshot.UpdatedAt.UtcDateTime,
            TotalTime = snapshot.UpdatedAt - snapshot.StartedAt
        };
        return _socketServer.BroadcastProgressAsync(new ProgressEvent(update), cancellationToken);
    }

    private async Task<CommandResponse> HandleGetOwnedGamesAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        var games = await _api.GetOwnedGamesAsync(cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = games,
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleGetSelectedApps(CommandRequest request)
    {
        var selected = _api.GetSelectedApps();

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = selected,
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleSetSelectedApps(CommandRequest request)
    {
        var appIdsJson = request.Parameters?.GetValueOrDefault("appIds");
        if (string.IsNullOrEmpty(appIdsJson))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "appIds parameter required",
                CompletedAt = DateTime.UtcNow
            };
        }

        var appIds = JsonSerializer.Deserialize(appIdsJson, DaemonSerializationContext.Default.ListString);
        if (appIds == null)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "appIds must be a JSON array",
                CompletedAt = DateTime.UtcNow
            };
        }

        // An empty array is a valid request: it clears the current selection.
        _api.SetSelectedApps(appIds);
        _progress.OnLog(LogLevel.Info, $"Set {appIds.Count} selected apps");

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Apps selected",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleGetSelectedAppsStatusAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        var cachedApps = ParseCachedApps(request);
        var status = await UseCacheFolderAsync(
            () => _api.GetSelectedAppsStatusAsync(cachedApps, cancellationToken), cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = status,
            Message = status.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandlePrefillAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Parameters?.GetValueOrDefault("protocolVersion") != "2") return new CommandResponse { Id = request.Id, Success = false, ErrorCode = "daemon-outdated", Error = "This daemon only accepts protocol version 2.", CompletedAt = DateTime.UtcNow };
        _protocol.ValidateInstance(request.Parameters.GetValueOrDefault("daemonInstanceId") ?? string.Empty);
        if (!_api.IsInitialized) { throw new InvalidOperationException("Daemon is not ready."); }
        if (!Guid.TryParse(request.Id, out _)) { throw new ArgumentException("operationId must be a GUID."); }
        var selection = request.Parameters.GetValueOrDefault("selection") ?? "selected";
        if (bool.TryParse(request.Parameters.GetValueOrDefault("all"), out var all) && all) { selection = "all"; }
        if (selection is not ("selected" or "all")) { throw new ArgumentException("Unsupported selection preset."); }
        IReadOnlyList<string>? ids = null;
        if (request.Parameters.TryGetValue("appIds", out var json))
        {
            var requested = JsonSerializer.Deserialize(json, DaemonSerializationContext.Default.ListString)
                ?? throw new ArgumentException("appIds must be a JSON array.");
            ids = requested.Select(id => BattleNetPrefillApi.ResolveProduct(id)?.ProductCode
                ?? throw new ArgumentException("Unknown Battle.net product.")).ToArray();
        }
        var cachedApps = ParseCachedApps(request) ?? [];
        var maximum = _protocol.MaxConcurrentRequests;
        if (request.Parameters.TryGetValue("maxConcurrency", out var maximumText))
        {
            try { maximum = PrefillProtocol.ParseRequestLimit(maximumText); }
            catch (ArgumentException ex) { return new CommandResponse { Id = request.Id, Success = false, Error = ex.Message, ErrorCode = "invalid-concurrency", CompletedAt = DateTime.UtcNow }; }
        }
        var force = false;
        if (request.Parameters.TryGetValue("force", out var forceText) && !bool.TryParse(forceText, out force))
            throw new ArgumentException("Invalid force.");
        var captured = _protocol.Capture(new RunOptions
        {
            AppIds = ids,
            Selection = selection,
            Force = force,
            CachedApps = cachedApps,
            MaxConcurrency = maximum
        });
        var run = new PrefillRun(request.Id, _protocol, captured, _progress, PublishAsync);
        cancellationToken.ThrowIfCancellationRequested();
        var admission = await _prefillOperation.StartAsync(request.Id, PrefillProtocol.Fingerprint(captured),
            run.Progress, token => run.ExecuteAsync(_api, token), _cts.Token);
        return new CommandResponse
        {
            Id = request.Id,
            Success = admission.Accepted,
            Error = admission.Error,
            ErrorCode = admission.Error,
            Data = admission.Accepted
                ? new PrefillStart(true, request.Id, _protocol.DaemonInstanceId,
                    admission.Replayed ? admission.Operation!.State : "running")
                : null
        };
    }

    private CommandResponse HandleClearCache(CommandRequest request)
    {
        if (_prefillOperation.IsRunning) return new CommandResponse { Id = request.Id, Success = false, Error = "Active operations must drain before clearing cache.", ErrorCode = "prefill-active" };
        var locked = _cacheFolderLock.Wait(0);
        try
        {
            if (!locked || Volatile.Read(ref _cacheFolderUsers) > 0) return new CommandResponse { Id = request.Id, Success = false, Error = "Estimates and cache checks must finish before clearing cache.", ErrorCode = "cache-in-use" };
            var result = BattleNetPrefillApi.ClearCache();

            return new CommandResponse
            {
                Id = request.Id,
                Success = result.Success,
                ErrorCode = result.Success ? null : "clear-failed",
                Data = result,
                Message = result.Message,
                CompletedAt = DateTime.UtcNow
            };
        }
        finally
        {
            if (locked) _cacheFolderLock.Release();
        }
    }

    // Raises the count clear-cache checks for the whole of the work. The lock is taken only to raise it, so work that
    // starts while a clear deletes the folder waits for the delete to end.
    private async Task<T> UseCacheFolderAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        await _cacheFolderLock.WaitAsync(cancellationToken);
        Interlocked.Increment(ref _cacheFolderUsers);
        _cacheFolderLock.Release();
        try
        {
            return await work();
        }
        finally
        {
            Interlocked.Decrement(ref _cacheFolderUsers);
        }
    }

    private CommandResponse HandleGetCacheInfo(CommandRequest request)
    {
        var info = BattleNetPrefillApi.GetCacheInfo();

        return new CommandResponse
        {
            Id = request.Id,
            Success = info.Success,
            Data = info,
            Message = info.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleCheckCacheStatusAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        var cacheStatusVersion = default(int?);
        if (request.Parameters?.TryGetValue("cacheStatusVersion", out var versionText) == true)
        {
            if (!int.TryParse(versionText, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var version)
                || version != 2)
            {
                throw new ArgumentException("cacheStatusVersion must be 2.");
            }
            cacheStatusVersion = version;
        }

        var expiresAtUtc = default(DateTimeOffset?);
        if (request.Parameters?.TryGetValue("expiresAtUtc", out var expiryText) == true)
        {
            if (!DateTimeOffset.TryParseExact(
                    expiryText,
                    "O",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var expiry)
                || expiry.Offset != TimeSpan.Zero)
            {
                throw new ArgumentException("expiresAtUtc must be a UTC round-trip timestamp.");
            }
            expiresAtUtc = expiry;
        }
        else if (cacheStatusVersion == 2)
        {
            throw new ArgumentException("expiresAtUtc is required for cacheStatusVersion 2.");
        }

        var cachedApps = ParseCachedApps(request);
        if (cachedApps == null && cacheStatusVersion == 2)
        {
            throw new ArgumentException("cachedApps is required for cacheStatusVersion 2.");
        }

        var status = await UseCacheFolderAsync(
            () => _api.CheckCacheStatusAsync(
                cachedApps ?? [],
                cancellationToken,
                expiresAtUtc,
                cacheStatusVersion),
            cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = status,
            Message = status.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    // Null when the request carries no list; an older manager sends none.
    private static List<CachedAppInput>? ParseCachedApps(CommandRequest request)
    {
        var cachedAppsJson = request.Parameters?.GetValueOrDefault("cachedApps");
        if (string.IsNullOrEmpty(cachedAppsJson))
        {
            return null;
        }
        using var cachedAppsDocument = JsonDocument.Parse(cachedAppsJson);
        if (cachedAppsDocument.RootElement.ValueKind != JsonValueKind.Array
            || cachedAppsDocument.RootElement.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Object))
        {
            throw new ArgumentException("cachedApps must be an array of objects.");
        }
        return JsonSerializer.Deserialize(cachedAppsJson, DaemonSerializationContext.Default.ListCachedAppInput)
            ?? throw new ArgumentException("cachedApps must be a JSON array.");
    }

    private CommandResponse HandleShutdown(CommandRequest request)
    {
        _api.Shutdown();

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Shutdown complete",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task BroadcastStatusAsync(string status, string message, string? displayName = null)
    {
        var statusEvent = new AuthStateEvent(status, message, displayName);
        await _socketServer.BroadcastAuthStateAsync(statusEvent);
    }

    private RunSnapshot? Cancel(string operationId)
        => _prefillOperation.Cancel(operationId, _protocol.DaemonInstanceId);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        await _cts.CancelAsync();
        await _prefillOperation.DisposeAsync().AsTask();
        _cts.Dispose();
        _api.Dispose();
        await _socketServer.DisposeAsync();
        _cacheFolderLock.Dispose();
        _disposed = true;

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Progress implementation that broadcasts updates via socket.
    /// </summary>
    internal sealed class SocketProgress : IPrefillProgress
    {
        private readonly DaemonLogSink _logSink;
        public SocketServer? SocketServer { get; set; }
        private DateTime _lastProgressBroadcast = DateTime.MinValue;
        private static readonly TimeSpan BroadcastThrottle = TimeSpan.FromMilliseconds(250);

        internal SocketProgress(
            Action<string>? writeLine = null,
            DaemonLogLevel? minimumLevel = null)
        {
            _logSink = new DaemonLogSink(
                writeLine ?? (static message => AnsiConsole.WriteLine(message)),
                minimumLevel ?? (AppConfig.VerboseLogs ? DaemonLogLevel.Debug : DaemonLogLevel.Info));
        }

        public void OnLog(LogLevel level, string message)
        {
            var daemonLevel = level switch
            {
                LogLevel.Debug => DaemonLogLevel.Debug,
                LogLevel.Info => DaemonLogLevel.Info,
                LogLevel.Warning => DaemonLogLevel.Warning,
                LogLevel.Error => DaemonLogLevel.Error,
                _ => throw new ArgumentOutOfRangeException(nameof(level), level, null)
            };
            var prefix = level == LogLevel.Warning ? "[WARN]" : $"[{level.ToString().ToUpperInvariant()}]";
            _logSink.Write(daemonLevel, $"{DateTime.UtcNow:HH:mm:ss} {prefix} {message}");
        }

        public void OnOperationStarted(string operationName)
            => OnLog(LogLevel.Info, $"Starting: {operationName}");

        public void OnOperationCompleted(string operationName, TimeSpan elapsed)
            => OnLog(LogLevel.Info, $"Completed: {operationName} ({elapsed.TotalSeconds:F2}s)");

        public void OnAppStarted(AppDownloadInfo app)
        {
            OnLog(LogLevel.Info, $"Downloading: {app.Name} ({app.AppId})");
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "downloading",
                CurrentAppId = app.AppId,
                CurrentAppName = app.Name,
                TotalBytes = app.TotalBytes,
                BytesDownloaded = 0,
                PercentComplete = 0,
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnDownloadProgress(DownloadProgressInfo progress)
        {
            var now = DateTime.UtcNow;

            // "preparing" is a single, low-frequency state-transition emit (one per product, before the
            // transfer loop) carrying the up-front total — never throttle it away, or the UI would miss the
            // "0 B / <total>" hand-off. Only the high-frequency "downloading" byte stream is throttled.
            var isDownloading = progress.State == "downloading";
            if (isDownloading)
            {
                if (now - _lastProgressBroadcast < BroadcastThrottle)
                    return;
                _lastProgressBroadcast = now;
            }

            var downloadedStr = FormatBytes(progress.BytesDownloaded);
            var totalStr = FormatBytes(progress.TotalBytes);
            var speedStr = FormatBytes((long)progress.BytesPerSecond) + "/s";
            OnLog(LogLevel.Info, $"{progress.AppName}: {progress.State} - {progress.PercentComplete:F1}% - {speedStr} - {downloadedStr} / {totalStr}");

            BroadcastProgress(new PrefillProgressUpdate
            {
                State = progress.State,
                CurrentAppId = progress.AppId,
                CurrentAppName = progress.AppName,
                TotalBytes = progress.TotalBytes,
                BytesDownloaded = progress.BytesDownloaded,
                PercentComplete = progress.PercentComplete,
                BytesPerSecond = progress.BytesPerSecond,
                Elapsed = progress.Elapsed,
                UpdatedAt = DateTime.UtcNow
            });
        }

        private static string FormatBytes(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }
            return $"{size:F2} {sizes[order]}";
        }

        public void OnAppCompleted(AppDownloadInfo app, AppDownloadResult result)
        {
            OnLog(LogLevel.Info, $"Completed: {app.Name} - {result}");
            var bytesDownloaded = result == AppDownloadResult.Success ? app.TotalBytes : 0;
            var state = result == AppDownloadResult.AlreadyUpToDate ? "already_cached" : "app_completed";

            BroadcastProgress(new PrefillProgressUpdate
            {
                State = state,
                CurrentAppId = app.AppId,
                CurrentAppName = app.Name,
                TotalBytes = app.TotalBytes,
                BytesDownloaded = bytesDownloaded,
                Result = result.ToString(),
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnPrefillCompleted(PrefillSummary summary)
        {
            OnLog(LogLevel.Info, $"Prefill complete: {summary.UpdatedApps} updated, {summary.AlreadyUpToDate} up-to-date, {summary.FailedApps} failed");
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = summary.FailedApps > 0 ? "failed" : "completed",
                TotalApps = summary.TotalApps,
                UpdatedApps = summary.UpdatedApps,
                AlreadyUpToDate = summary.AlreadyUpToDate,
                FailedApps = summary.FailedApps,
                TotalBytesTransferred = summary.TotalBytesTransferred,
                TotalTime = summary.TotalTime,
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnError(string message, Exception? exception = null)
        {
            OnLog(LogLevel.Error, message);
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "failed",
                ErrorMessage = message,
                UpdatedAt = DateTime.UtcNow
            });
        }

        private void BroadcastProgress(PrefillProgressUpdate update)
        {
            if (SocketServer == null) return;

            var progressEvent = new ProgressEvent(update);
            _ = SocketServer.BroadcastProgressAsync(progressEvent);
        }
    }
}
