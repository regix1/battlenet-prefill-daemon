#nullable enable

namespace BattleNetPrefill.Api;

/// <summary>
/// High-level programmatic API for Battle.net Prefill operations.
///
/// Battle.net content is served anonymously from Blizzard's public CDN — there is NO
/// account login, no credentials, and no concept of an "owned" library. "Owned games"
/// is therefore the fixed catalog of TACT products the upstream tool knows how to prefill.
///
/// This wraps the upstream <see cref="TactProductHandler"/> / <see cref="CdnRequestManager"/>
/// in-process and routes their Spectre console output to <see cref="IPrefillProgress"/> via
/// <see cref="ApiConsoleAdapter"/>.
/// </summary>
public sealed class BattleNetPrefillApi : IDisposable
{
    private static readonly TimeSpan CacheStatusResponseReserve = TimeSpan.FromSeconds(2);

    private readonly IPrefillProgress _progress;
    private readonly IAnsiConsole _console;
    private readonly TimeProvider _clock;

    private List<string>? _selectedAppsCache;
    private bool _isInitialized;
    private bool _isDisposed;

    private readonly ItemClaims _claims = new();
    private readonly PrefillSettings _settings;

    internal RequestBudget Budget => _settings.Budget;

    // Size estimates share their own result cache.
    private readonly SemaphoreSlim _sizePassLock = new SemaphoreSlim(1, 1);

    /// <summary>
    /// Per-product cached download-size estimate, keyed by product code + the CDN/marker version it was
    /// computed for. Lets repeated status polls return the byte total without re-running the CDN metadata
    /// round-trip. Invalidated implicitly: a different version produces a different key, so a stale entry is
    /// simply never read.
    /// </summary>
    private readonly ConcurrentDictionary<string, long> _downloadSizeCache = new ConcurrentDictionary<string, long>();

    public BattleNetPrefillApi(IPrefillProgress? progress = null, TimeProvider? clock = null)
        : this(progress ?? NullProgress.Instance, AppConfig.Capture(), clock)
    {
    }

    internal BattleNetPrefillApi(
        IPrefillProgress progress,
        PrefillSettings settings,
        TimeProvider? clock = null)
    {
        _progress = progress ?? NullProgress.Instance;
        _console = new ApiConsoleAdapter(_progress);
        _settings = settings;
        _clock = clock ?? TimeProvider.System;
    }

    public bool IsInitialized => _isInitialized;

    public string? DisplayName => "Battle.net";

    /// <summary>
    /// Initializes the API. Battle.net is anonymous, so there is no login step — this only
    /// marks the API as ready. Kept async to mirror the daemon contract used by the manager.
    /// </summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_isInitialized)
            return Task.CompletedTask;

        _progress.OnOperationStarted("Initializing Battle.net prefill");
        _isInitialized = true;
        _progress.OnOperationCompleted("Initializing Battle.net prefill", TimeSpan.Zero);
        _progress.OnLog(LogLevel.Info, "Battle.net prefill ready (anonymous - no login required)");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Returns the fixed TACT product catalog. Battle.net has no per-account library, so this
    /// is every product the prefill tool supports: { AppId = TACT product code, Name = display name }.
    /// </summary>
    public Task<List<OwnedGame>> GetOwnedGamesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        var result = TactProduct.AllEnumValues
            .Select(p => new OwnedGame { AppId = p.ProductCode, Name = p.DisplayName })
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _progress.OnLog(LogLevel.Info, $"Returning {result.Count} Battle.net products");
        return Task.FromResult(result);
    }

    public List<string> GetSelectedApps()
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        if (_selectedAppsCache != null)
        {
            _progress.OnLog(LogLevel.Info, $"GetSelectedApps: Returning {_selectedAppsCache.Count} cached apps");
            return _selectedAppsCache.ToList();
        }

        var fileApps = TactProductHandler.LoadPreviouslySelectedApps()
            .Select(p => p.ProductCode)
            .ToList();
        _progress.OnLog(LogLevel.Info, $"GetSelectedApps: Loaded {fileApps.Count} apps from file");
        return fileApps;
    }

    public void SetSelectedApps(IEnumerable<string> appIds)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        var appIdList = appIds.ToList();
        _selectedAppsCache = appIdList;

        var tuiApps = appIdList.Select(id =>
        {
            var product = ResolveProduct(id);
            return new TuiAppInfo(id, product?.DisplayName ?? id) { IsSelected = true };
        }).ToList();

        var handler = new TactProductHandler(_console);
        try
        {
            handler.SetAppsAsSelected(tuiApps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The choice is already in memory, so a Config folder that cannot be written must not refuse it.
            _progress.OnLog(LogLevel.Warning, $"Failed to save the selected apps, so they are kept in memory only: {ex.Message}");
        }
        _progress.OnLog(LogLevel.Info, $"Set {tuiApps.Count} apps for prefill");
    }

    /// <summary>
    /// Reports cache status by comparing the Manager's stored revision with the current live
    /// TACT revision for each requested product.
    /// </summary>
#pragma warning disable CA1068 // The existing cancellation-token position is part of the public compatibility contract.
    public async Task<CacheStatusResult> CheckCacheStatusAsync(
        List<CachedAppInput> cachedApps,
        CancellationToken cancellationToken = default,
        DateTimeOffset? expiresAtUtc = null,
        int? cacheStatusVersion = null)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (cacheStatusVersion is not null and not 2)
        {
            throw new ArgumentException("cacheStatusVersion must be 2.", nameof(cacheStatusVersion));
        }

        if (cacheStatusVersion == 2)
        {
            if (!expiresAtUtc.HasValue)
            {
                throw new ArgumentException("expiresAtUtc is required for cacheStatusVersion 2.", nameof(expiresAtUtc));
            }
            if (cachedApps.Any(app => string.IsNullOrWhiteSpace(app.AppId)))
            {
                throw new ArgumentException("Every cached app must have a nonempty appId.", nameof(cachedApps));
            }
            if (cachedApps.Select(app => app.AppId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != cachedApps.Count)
            {
                throw new ArgumentException("cachedApps appId values must be unique.", nameof(cachedApps));
            }
        }

        if (cachedApps.Count == 0)
        {
            return new CacheStatusResult
            {
                Apps = new List<AppCacheStatus>(),
                Message = cacheStatusVersion == 2 ? null : "No app IDs provided",
                Version = cacheStatusVersion
            };
        }

        var requestedApps = cacheStatusVersion == 2
            ? cachedApps
            : cachedApps.DistinctBy(app => app.AppId, StringComparer.OrdinalIgnoreCase).ToList();
        var apps = new List<AppCacheStatus>();

        bool DeadlineReached()
            => expiresAtUtc.HasValue
                && expiresAtUtc.Value - _clock.GetUtcNow() <= CacheStatusResponseReserve;

        AppCacheStatus UnknownStatus(CachedAppInput cachedApp, CacheReason reason, TactProduct? product = null)
            => new()
            {
                AppId = cachedApp.AppId,
                Name = product?.DisplayName ?? cachedApp.AppId,
                IsUpToDate = false,
                Outcome = CacheOutcome.Unknown,
                Reason = reason
            };

        if (DeadlineReached())
        {
            if (cacheStatusVersion == 2)
            {
                apps.AddRange(requestedApps.Select(app => UnknownStatus(app, CacheReason.DeadlineReached)));
            }
            return new CacheStatusResult
            {
                Apps = apps,
                Message = cacheStatusVersion == 2 ? null : $"Checked {apps.Count} apps",
                Version = cacheStatusVersion
            };
        }

        using var inspectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var deadlineTimer = expiresAtUtc.HasValue
            ? _clock.CreateTimer(
                static state => _ = ((CancellationTokenSource)state!).CancelAsync(),
                inspectionCancellation,
                expiresAtUtc.Value - _clock.GetUtcNow() - CacheStatusResponseReserve,
                Timeout.InfiniteTimeSpan)
            : null;

        bool markerErrorLogged = false;
        var deadlineIndex = requestedApps.Count;
        for (var index = 0; index < requestedApps.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DeadlineReached())
            {
                deadlineIndex = index;
                break;
            }

            var cachedApp = requestedApps[index];
            var product = ResolveProduct(cachedApp.AppId);
            if (product == null)
            {
                if (cacheStatusVersion == 2)
                {
                    apps.Add(UnknownStatus(cachedApp, CacheReason.MissingApp));
                }
                continue;
            }

            try
            {
                var handler = new TactProductHandler(_console, false, NullProgress.Instance,
                    _settings with { OperationId = "cache-status", SkipDownloads = true });
                var currentRevision = await handler.GetProductRevisionAsync(product, inspectionCancellation.Token);
                cancellationToken.ThrowIfCancellationRequested();
                if (DeadlineReached() || inspectionCancellation.IsCancellationRequested)
                {
                    deadlineIndex = index;
                    break;
                }
                if (string.IsNullOrWhiteSpace(currentRevision))
                {
                    if (cacheStatusVersion == 2)
                    {
                        apps.Add(UnknownStatus(cachedApp, CacheReason.ManifestUnavailable, product));
                    }
                    continue;
                }

                bool? isUpToDate;
                if (string.IsNullOrWhiteSpace(cachedApp.Revision))
                {
                    try
                    {
                        isUpToDate = handler.IsProductUpToDate(product, currentRevision);
                    }
                    catch (Exception exception)
                    {
                        // One line for the whole answer: a folder that cannot be read refuses every mark in it.
                        if (!markerErrorLogged)
                        {
                            _progress.OnLog(LogLevel.Warning, $"The mark of a finished game could not be read: {exception.Message}");
                        }
                        markerErrorLogged = true;
                        if (cacheStatusVersion == 2)
                        {
                            apps.Add(UnknownStatus(cachedApp, CacheReason.InspectionFailed, product));
                        }
                        continue;
                    }
                }
                else
                {
                    isUpToDate = StringComparer.Ordinal.Equals(cachedApp.Revision, currentRevision);
                }
                if (!isUpToDate.HasValue)
                {
                    if (cacheStatusVersion == 2)
                    {
                        apps.Add(UnknownStatus(cachedApp, CacheReason.NoCacheEvidence, product));
                    }
                    continue;
                }

                apps.Add(new AppCacheStatus
                {
                    AppId = cachedApp.AppId,
                    Name = product.DisplayName,
                    IsUpToDate = isUpToDate.Value,
                    Outcome = cacheStatusVersion == 2
                        ? isUpToDate.Value ? CacheOutcome.Current : CacheOutcome.Outdated
                        : null
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (inspectionCancellation.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                deadlineIndex = index;
                break;
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DeadlineReached() || inspectionCancellation.IsCancellationRequested)
                {
                    deadlineIndex = index;
                    break;
                }
                _progress.OnLog(LogLevel.Warning,
                    $"Failed to inspect cache status for {product.DisplayName}: {exception.Message}");
                if (cacheStatusVersion == 2)
                {
                    apps.Add(UnknownStatus(cachedApp, CacheReason.InspectionFailed, product));
                }
            }
        }

        if (cacheStatusVersion == 2)
        {
            for (var index = deadlineIndex; index < requestedApps.Count; index++)
            {
                apps.Add(UnknownStatus(requestedApps[index], CacheReason.DeadlineReached));
            }
        }

        return new CacheStatusResult
        {
            Apps = apps,
            Message = cacheStatusVersion == 2 ? null : $"Checked {apps.Count} apps",
            Version = cacheStatusVersion
        };
    }
#pragma warning restore CA1068

    /// <summary>
    /// Status of the currently selected apps, including whether each has been prefilled before.
    /// </summary>
    public async Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(IReadOnlyList<CachedAppInput>? cachedApps,
        CancellationToken cancellationToken = default)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        var selectedAppIds = GetSelectedApps();
        if (selectedAppIds.Count == 0)
        {
            return new SelectedAppsStatus
            {
                Apps = new List<AppStatus>(),
                TotalDownloadSize = 0,
                Message = "No apps selected"
            };
        }

        var apps = new List<AppStatus>();
        long totalDownloadSize = 0;
        bool markerErrorLogged = false;

        foreach (var appId in selectedAppIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var product = ResolveProduct(appId);
            // A manager request carries the list the run decides from, empty included; only a request from an older
            // manager has no list, and then the container's own markers decide, as before. A new container has no
            // markers (its cache folder is an anonymous volume), while the manager's cached versions say what the run
            // will skip. A version that cannot be read, or an id with no product, is never up to date.
            string? currentVersion = null;
            if (cachedApps != null && product != null)
            {
                try
                {
                    var handler = new TactProductHandler(_console, false, NullProgress.Instance,
                        _settings with { OperationId = Guid.NewGuid().ToString("D"), SkipDownloads = true });
                    currentVersion = await handler.GetProductRevisionAsync(product, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _progress.OnLog(LogLevel.Warning,
                        $"Failed to read the current version for {product.DisplayName}: {exception.Message}");
                }
            }
            string? marker = null;
            bool markerUnread = false;
            // With a list, the mark only names the size of a game whose current version was not read.
            if (cachedApps == null || (product != null && string.IsNullOrEmpty(currentVersion)))
            {
                try
                {
                    marker = ReadPrefillMarker(product?.ProductCode ?? appId);
                }
                catch (Exception exception)
                {
                    // One line for the whole answer: a folder that cannot be read refuses every mark in it.
                    if (!markerErrorLogged)
                    {
                        _progress.OnLog(LogLevel.Warning, $"The mark of a finished game could not be read: {exception.Message}");
                    }
                    markerErrorLogged = true;
                    markerUnread = true;
                }
            }
            bool isUpToDate = CachedAppInput.IsUpToDateForStatus(
                cachedApps, appId, currentVersion ?? string.Empty, marker != null);
            long? downloadSize = null;

            // Only run the (network-touching) size pass for products that still need downloading. Without a list, a mark
            // that cannot be read leaves open whether this one does.
            if (product != null && !isUpToDate && (cachedApps != null || !markerUnread))
            {
                downloadSize = await GetCachedDownloadSizeAsync(product,
                    string.IsNullOrEmpty(currentVersion) ? marker : currentVersion, cancellationToken);
            }

            bool sizeFailed = downloadSize == null && !isUpToDate;
            totalDownloadSize += downloadSize ?? 0;
            apps.Add(new AppStatus
            {
                AppId = appId,
                Name = product?.DisplayName ?? appId,
                DownloadSize = downloadSize ?? 0,
                IsUpToDate = isUpToDate,
                UnavailableReason = sizeFailed ? "Failed to calculate size" : null,
                UnavailableReasonCode = sizeFailed ? "size-failed" : null
            });
        }

        return new SelectedAppsStatus
        {
            Apps = apps,
            TotalDownloadSize = totalDownloadSize
        };
    }

    // Size-only handlers capture their own options and cannot disable another run. Null means the size could not be read.
    private async Task<long?> GetCachedDownloadSizeAsync(TactProduct product, string? version, CancellationToken cancellationToken)
    {
        string cacheKey = BuildSizeCacheKey(product.ProductCode, version);
        if (_downloadSizeCache.TryGetValue(cacheKey, out var cachedSize))
        {
            return cachedSize;
        }

        await _sizePassLock.WaitAsync(cancellationToken);
        try
        {
            // Re-check after acquiring: another poll may have computed it, or a prefill may have started
            // while we were waiting on the semaphore.
            if (_downloadSizeCache.TryGetValue(cacheKey, out cachedSize))
            {
                return cachedSize;
            }

            try
            {
                // The caller already decided the product needs downloading; a local marker that the manager's list
                // overrides must not shrink the estimate to nothing.
                var handler = new TactProductHandler(_console, true, NullProgress.Instance,
                    _settings with { OperationId = Guid.NewGuid().ToString("D"), SkipDownloads = true });
                var downloadSize = await handler.GetProductDownloadSizeAsync(product, cancellationToken);
                _downloadSizeCache[cacheKey] = downloadSize;
                return downloadSize;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Surface the lancache target so a wrong-IP / lancache-misconfig is obvious from the
                // daemon log. The build-config read (and thus the size estimate) is routed through
                // LANCACHE_IP; if that points at something that is not a lancache cache (e.g. the
                // lancache-manager app), this fails with "Error reading build config!".
                var lancacheIp = Environment.GetEnvironmentVariable("LANCACHE_IP");
                var lancacheInfo = string.IsNullOrWhiteSpace(lancacheIp)
                    ? "LANCACHE_IP not set (using DNS auto-detect)"
                    : $"LANCACHE_IP={lancacheIp}";
                var inner = ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : string.Empty;
                _progress.OnLog(LogLevel.Warning,
                    $"Failed to get size for {product.DisplayName} [{lancacheInfo}]: {ex.Message}{inner}");
                return null;
            }
        }
        finally
        {
            _sizePassLock.Release();
        }
    }

    /// <summary>
    /// Builds the size-cache key from the product code and its current version, so a new version is sized again.
    /// When the current version was not read, the caller hands in the prefill-marker version instead, or null for "none".
    /// </summary>
    private static string BuildSizeCacheKey(string productCode, string? version)
        => $"{productCode}@{version ?? "none"}";

    internal Task<PrefillResult> PrefillAsync(PrefillRun run, CancellationToken cancellationToken)
    {
        var ids = run.Options.AppIds
            ?? TactProduct.AllEnumValues.Select(product => product.ProductCode).ToArray();
        if (!run.Progress.Snapshot.SelectionResolved)
        {
            run.Progress.ResolveSelection(ids);
        }
        return PrefillAsync(ids, run.Options.Force, run,
            _settings with
            {
                OperationId = run.Progress.Snapshot.OperationId,
                MaxConcurrency = run.Options.MaxConcurrency,
                Run = run
            }, run, cancellationToken);
    }

    private async Task<PrefillResult> PrefillAsync(IReadOnlyList<string> ids, bool force,
        PrefillRun progress, PrefillSettings settings, PrefillRun run,
        CancellationToken cancellationToken)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();
        var products = ids.Select(id => ResolveProduct(id)
            ?? throw new ArgumentException("Unknown Battle.net product.", nameof(ids))).Distinct().ToArray();
        if (products.Length == 0)
        {
            return new PrefillResult { Success = false, ErrorMessage = "No apps selected for prefill" };
        }

        var timer = Stopwatch.StartNew();
        var cachedApps = run.Options.CachedApps.ToDictionary(
            app => app.AppId, app => app.Revision, StringComparer.OrdinalIgnoreCase);
        var handler = new TactProductHandler(
            new ApiConsoleAdapter(progress), force, progress, settings, cachedApps);
        var updated = 0;
        var cached = 0;
        var failed = 0;
        foreach (var product in products)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var app = new AppDownloadInfo { AppId = product.ProductCode, Name = product.DisplayName };
            var claim = _claims.TryClaim(settings.OperationId, new[] { product.ProductCode });
            progress.OnAppStarted(app);
            if (claim == null)
            {
                progress.OnAppCompleted(app, AppDownloadResult.Skipped);
                continue;
            }
            run.Hold(claim);
            try
            {
                var failuresBefore = handler.Summary.FailedApps;
                var cachedBefore = handler.Summary.AlreadyUpToDate;
                await handler.ProcessProductAsync(product, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var completedApp = new AppDownloadInfo
                {
                    AppId = app.AppId,
                    Name = app.Name,
                    CacheRevision = handler.LastRevision
                };
                if (handler.Summary.FailedApps != failuresBefore)
                {
                    failed++;
                    progress.OnAppCompleted(app, AppDownloadResult.Failed);
                }
                else if (handler.Summary.AlreadyUpToDate != cachedBefore)
                {
                    cached++;
                    progress.OnAppCompleted(completedApp, AppDownloadResult.AlreadyUpToDate);
                }
                else if (!settings.SkipDownloads)
                {
                    updated++;
                    foreach (var key in _downloadSizeCache.Keys.Where(key =>
                        key.StartsWith(product.ProductCode + "@", StringComparison.Ordinal)))
                    {
                        _downloadSizeCache.TryRemove(key, out _);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
                || run.Progress.Terminal?.State == "canceled")
            {
                throw;
            }
            catch (Exception exception)
            {
                failed++;
                progress.OnLog(LogLevel.Warning, $"Prefill failed for {product.DisplayName}: {exception.Message}");
                progress.OnAppCompleted(app, AppDownloadResult.Failed);
            }
        }
        progress.OnPrefillCompleted(new PrefillSummary
        {
            TotalApps = products.Length,
            UpdatedApps = updated,
            AlreadyUpToDate = cached,
            FailedApps = failed,
            TotalBytesTransferred = (long)handler.Summary.TotalBytesTransferred.Bytes,
            TotalTime = timer.Elapsed
        });
        return new PrefillResult
        {
            Success = failed == 0,
            ErrorMessage = failed == 0 ? null : $"{failed} product(s) failed to prefill",
            TotalTime = timer.Elapsed
        };
    }

    internal static TactProduct? ResolveProduct(string appId)
    {
        return TactProduct.AllEnumValues
            .FirstOrDefault(p => string.Equals(p.ProductCode, appId, StringComparison.OrdinalIgnoreCase));
    }

    private string PrefillMarkerPath(string productCode)
        => Path.Combine(_settings.ConfigDirectory, $"prefilledVersion-{productCode}.txt");

    private string? ReadPrefillMarker(string productCode)
    {
        try
        {
            return File.ReadAllText(PrefillMarkerPath(productCode));
        }
        // Only a missing file means that the game was not prefilled.
        catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static (int FileCount, long TotalBytes)? GetCacheStats()
    {
        var cacheDir = new DirectoryInfo(AppConfig.CacheDir);
        if (!cacheDir.Exists)
            return null;

        // The daemon's own log lives in this folder but is not cache.
        List<FileInfo> files = cacheDir.EnumerateFiles("*.*", SearchOption.AllDirectories)
            .Where(file => file.FullName != FileLogger.LogFilePath)
            .ToList();
        return (files.Count, files.Sum(e => e.Length));
    }

    // A test replaces the delete to fail it: the folder is a fixed path, and the daemon runs as root.
    internal static Action<string, bool> DeleteDirectory { get; set; } = Directory.Delete;

    public static ClearCacheResult ClearCache()
    {
        var stats = GetCacheStats();
        if (stats is not { FileCount: > 0 })
        {
            return new ClearCacheResult { Success = true, FileCount = 0, BytesCleared = 0, Message = "Cache directory is already empty" };
        }

        var (fileCount, totalBytes) = stats.Value;

        try
        {
            try
            {
                DeleteDirectory(AppConfig.CacheDir, true);
            }
            // The log goes with the cache. A line logged during the delete writes the log back, and then only the folder
            // itself cannot be removed; every cache file is already gone.
            catch (IOException) when (Directory.EnumerateFileSystemEntries(AppConfig.CacheDir).All(entry => entry == FileLogger.LogFilePath))
            {
            }
            Directory.CreateDirectory(AppConfig.CacheDir);
            var clearedSize = ByteSize.FromBytes(totalBytes);
            return new ClearCacheResult
            {
                Success = true,
                FileCount = fileCount,
                BytesCleared = totalBytes,
                Message = $"Cleared {fileCount} files ({clearedSize.ToDecimalString()})"
            };
        }
        catch (Exception ex)
        {
            return new ClearCacheResult { Success = false, FileCount = 0, BytesCleared = 0, Message = $"Failed to clear cache: {ex.Message}" };
        }
    }

    public static ClearCacheResult GetCacheInfo()
    {
        var stats = GetCacheStats();
        if (stats == null)
        {
            return new ClearCacheResult { Success = true, FileCount = 0, BytesCleared = 0, Message = "Cache directory is empty" };
        }

        var (fileCount, totalBytes) = stats.Value;
        var cacheSize = ByteSize.FromBytes(totalBytes);

        return new ClearCacheResult
        {
            Success = true,
            FileCount = fileCount,
            BytesCleared = totalBytes,
            Message = $"Cache contains {fileCount} files ({cacheSize.ToDecimalString()})"
        };
    }

    public void Shutdown()
    {
        _isInitialized = false;
        _progress.OnLog(LogLevel.Info, "Battle.net prefill shut down");
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        Shutdown();
        _sizePassLock.Dispose();
        _isDisposed = true;
    }

    private void ThrowIfNotInitialized()
    {
        if (!_isInitialized)
            throw new InvalidOperationException("BattleNetPrefillApi not initialized. Call InitializeAsync first.");
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }
}
