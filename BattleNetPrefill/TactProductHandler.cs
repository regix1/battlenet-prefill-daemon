#nullable enable

namespace BattleNetPrefill
{
    public sealed class TactProductHandler
    {
        private readonly IAnsiConsole _ansiConsole;
        private readonly bool _forcePrefill;
        private readonly IPrefillProgress _progress;
        private readonly PrefillSettings _settings;
        private readonly IReadOnlyDictionary<string, string?>? _cachedApps;

        private readonly PrefillSummaryResult _prefillSummaryResult = new PrefillSummaryResult();

        public TactProductHandler(IAnsiConsole ansiConsole, bool forcePrefill = false, IPrefillProgress? progress = null)
            : this(ansiConsole, forcePrefill, progress ?? NullProgress.Instance, AppConfig.Capture())
        {
        }

        internal TactProductHandler(IAnsiConsole ansiConsole, bool forcePrefill, IPrefillProgress progress, PrefillSettings settings)
            : this(ansiConsole, forcePrefill, progress, settings, null)
        {
        }

        internal TactProductHandler(IAnsiConsole ansiConsole, bool forcePrefill, IPrefillProgress progress,
            PrefillSettings settings, IReadOnlyDictionary<string, string?>? cachedApps)
        {
            _ansiConsole = ansiConsole;
            _forcePrefill = forcePrefill;
            _progress = progress ?? NullProgress.Instance;
            _settings = settings;
            _cachedApps = cachedApps;
        }

        /// <summary>
        /// The accumulated prefill summary for this handler instance, including the real
        /// <see cref="PrefillSummaryResult.TotalBytesTransferred"/> summed across every processed product.
        /// </summary>
        public PrefillSummaryResult Summary => _prefillSummaryResult;
        public string? LastRevision { get; private set; }

        public async Task<string?> GetProductRevisionAsync(
            TactProduct product,
            CancellationToken cancellationToken = default)
        {
            using var cdnRequestManager = new CdnRequestManager(
                _ansiConsole, _settings with { SkipDownloads = true }, NullProgress.Instance,
                product.ProductCode, product.DisplayName);
            var configFileHandler = new ConfigFileHandler(cdnRequestManager);
            VersionsEntry? targetVersion = await configFileHandler.GetLatestVersionEntryAsync(product, cancellationToken);
            return targetVersion.Value.versionsName;
        }

        // A separate handler owns the size estimate; process defaults remain unchanged.
        public async Task<long> GetProductDownloadSizeAsync(
            TactProduct product,
            CancellationToken cancellationToken = default)
        {
            var handler = new TactProductHandler(_ansiConsole, _forcePrefill, NullProgress.Instance,
                _settings with { SkipDownloads = true });
            await handler.ProcessProductAsync(product, cancellationToken);
            return (long)handler.Summary.TotalBytesTransferred.Bytes;
        }

        /// <summary>
        /// Downloads a specified game, in the same manner that Battle.net does.  Should be used to pre-fill a LanCache with game data from Blizzard's CDN.
        /// </summary>
        public async Task<ComparisonResult?> ProcessProductAsync(TactProduct product, CancellationToken cancellationToken = default)
        {
            var metadataTimer = Stopwatch.StartNew();

            // Initializing classes, now that we have our CDN info loaded.
            // The size-only pass (AppConfig.SkipDownloads) uses NullProgress so no download progress is emitted;
            // a real prefill passes the live socket sink + app identity so the UI gets preparing/byte progress.
            var progressSink = _settings.SkipDownloads ? NullProgress.Instance : _progress;
            using var cdnRequestManager = new CdnRequestManager(_ansiConsole, _settings, progressSink, product.ProductCode, product.DisplayName);
            var downloadFileHandler = new DownloadFileHandler(cdnRequestManager);
            var configFileHandler = new ConfigFileHandler(cdnRequestManager);
            var installFileHandler = new InstallFileHandler(cdnRequestManager);
            var archiveIndexHandler = new ArchiveIndexHandler(_ansiConsole, cdnRequestManager, product);
            var patchLoader = new PatchLoader(cdnRequestManager);
            await cdnRequestManager.InitializeAsync(product, cancellationToken);

            // Finding the latest version of the game
            VersionsEntry? targetVersion = await configFileHandler.GetLatestVersionEntryAsync(product, cancellationToken);
            LastRevision = targetVersion.Value.versionsName;

            // Skip prefilling if we've already prefilled the latest version
            if (!_forcePrefill && IsProductUpToDate(product, targetVersion.Value.versionsName) == true)
            {
                _prefillSummaryResult.AlreadyUpToDate++;
                return null;
            }

            _ansiConsole.LogMarkupLine($"Starting {Cyan(product.DisplayName)}");

            await _ansiConsole.StatusSpinner().StartAsync("Start", async ctx =>
            {
                // Getting other configuration files for this version, that detail where we can download the required files from.
                ctx.Status("Getting latest config files...");
                BuildConfigFile buildConfig = await BuildConfigParser.GetBuildConfigAsync(
                    targetVersion.Value,
                    cdnRequestManager,
                    cancellationToken);
                CDNConfigFile cdnConfig = await configFileHandler.GetCdnConfigAsync(
                    targetVersion.Value,
                    cancellationToken);

                ctx.Status("Building Archive Indexes...");
                await Task.WhenAll(
                    archiveIndexHandler.BuildArchiveIndexesAsync(cdnConfig, ctx, cancellationToken),
                    downloadFileHandler.ParseDownloadFileAsync(buildConfig, cancellationToken));

                // Start processing to determine which files need to be downloaded
                ctx.Status("Determining files to download...");
                await installFileHandler.HandleInstallFileAsync(
                    buildConfig,
                    archiveIndexHandler,
                    cdnConfig,
                    cancellationToken);
                await downloadFileHandler.HandleDownloadFileAsync(
                    archiveIndexHandler,
                    cdnConfig,
                    product,
                    cancellationToken);
                await patchLoader.HandlePatchesAsync(
                    buildConfig,
                    product,
                    cdnConfig,
                    cancellationToken);
            });

            _ansiConsole.LogMarkupLine("Retrieved product metadata", metadataTimer);

            // Actually start the download of any deferred requests
            var downloadSuccessful = await cdnRequestManager.DownloadQueuedRequestsAsync(_prefillSummaryResult, cancellationToken, forceRecache: _forcePrefill);

            // TODO I don't like the way that this has to be written just to get the debug output working.
            if (AppConfig.CompareAgainstRealRequests)
            {
                return await ComparisonUtil.CompareAgainstRealRequestsAsync(cdnRequestManager.allRequestsMade.ToList(), product);
            }
            if (_settings.SkipDownloads)
            {
                return null;
            }

            if (downloadSuccessful)
            {
                if (_settings.BeforeCommit != null) { await _settings.BeforeCommit(cancellationToken); }
                cancellationToken.ThrowIfCancellationRequested();
                string versionFilePath = $"{_settings.ConfigDirectory}/prefilledVersion-{product.ProductCode}.txt";
                await CdnRequestManager.CommitAsync(versionFilePath, Encoding.UTF8.GetBytes(targetVersion.Value.versionsName),
                    (temporary, target) =>
                    {
                        void Commit()
                        {
                            if (_settings.CommitFile != null) { _settings.CommitFile(temporary, target); }
                            else { File.Move(temporary, target, overwrite: true); }
                        }
                        if (_settings.Run == null) { Commit(); }
                        else
                        {
                            _settings.Run.Commit(new AppDownloadInfo
                            {
                                AppId = product.ProductCode,
                                Name = product.DisplayName,
                                CacheRevision = targetVersion.Value.versionsName
                            },
                                Commit, cancellationToken);
                        }
                    }, cancellationToken);
                _prefillSummaryResult.Updated++;
            }
            else
            {
                _prefillSummaryResult.FailedApps++;
            }

            return null;
        }


        /// <summary>
        /// Checks to see if the previously prefilled version is up to date with the latest version on the CDN
        /// </summary>
        internal bool? IsProductUpToDate(TactProduct product, string latestVersion)
        {
            if (_cachedApps != null)
            {
                return _cachedApps.TryGetValue(product.ProductCode, out var revision)
                    && !string.IsNullOrWhiteSpace(revision)
                    ? StringComparer.Ordinal.Equals(revision, latestVersion)
                    : null;
            }
            // Checking to see if a file has been previously prefilled
            string versionFilePath = $"{_settings.ConfigDirectory}/prefilledVersion-{product.ProductCode}.txt";
            string lastPrefilledVersion;
            try
            {
                lastPrefilledVersion = File.ReadAllText(versionFilePath);
            }
            // Only a missing file means that the game was not prefilled.
            catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }

            // Checking to see if the game version previously prefilled is up to date with the latest version on the CDN.
            return latestVersion == lastPrefilledVersion;
        }


        #region Select Apps

        public void SetAppsAsSelected(List<TuiAppInfo> tuiAppModels)
        {
            List<string> selectedAppIds = tuiAppModels.Where(e => e.IsSelected)
                                                    .Select(e => e.AppId)
                                                    .ToList();
            string json = JsonSerializer.Serialize(selectedAppIds, SerializationContext.Default.ListString);
            lock (SelectedAppsLock)
            {
                // A reader sees the old file or the new one whole, never a half-written one.
                string tempPath = AppConfig.UserSelectedAppsPath + ".tmp";
                try
                {
                    File.WriteAllText(tempPath, json);
                    File.Move(tempPath, AppConfig.UserSelectedAppsPath, overwrite: true);
                }
                catch
                {
                    // A failed save leaves no partial copy in the config folder.
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                    throw;
                }
            }

            _ansiConsole.LogMarkupLine($"Selected {Magenta(selectedAppIds.Count)} apps to prefill!");
        }

        public static List<TactProduct> LoadPreviouslySelectedApps()
        {
            string json;
            lock (SelectedAppsLock)
            {
                try
                {
                    json = File.ReadAllText(AppConfig.UserSelectedAppsPath);
                }
                // Only a missing file or folder means that no products were saved.
                catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
                {
                    return new List<TactProduct>();
                }
            }

            return (JsonSerializer.Deserialize(json, SerializationContext.Default.ListString)
                    ?? throw new InvalidDataException("Selected products must be a JSON array."))
                                 .Select(e => TactProduct.Parse(e))
                                 .ToList();
        }

        // The socket server handles clients concurrently, so saves and reads of the selection file take turns.
        private static readonly object SelectedAppsLock = new object();

        #endregion
    }
}
