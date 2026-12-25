#nullable enable

namespace BattleNetPrefill.Web
{
    public sealed class CdnRequestManager : IDisposable
    {
        private readonly HttpClient _client;
        private readonly IAnsiConsole _ansiConsole;
        private readonly PrefillSettings _settings;

        /// <summary>
        /// Socket progress sink. Receives the up-front total + a "preparing" state before the transfer
        /// loop, then throttled live byte progress during the transfer. Defaults to <see cref="NullProgress"/>
        /// so the upstream Spectre.Console TUI path (CLI usage) is unaffected.
        /// </summary>
        private readonly IPrefillProgress _progress;

        /// <summary>Product code reported on every <see cref="DownloadProgressInfo"/> for this run.</summary>
        private readonly string _progressAppId;

        /// <summary>Display name reported on every <see cref="DownloadProgressInfo"/> for this run.</summary>
        private readonly string _progressAppName;

        /// <summary>Running total of bytes transferred for the current <see cref="DownloadQueuedRequestsAsync"/> call (Interlocked).</summary>
        private long _progressBytesDownloaded;

        /// <summary>Ticks of the last throttled progress emit for the current download (Interlocked CAS, mirrors Epic).</summary>
        private long _lastProgressReportTicks;

        /// <summary>Up-front total bytes for the current download, reported on every progress emit.</summary>
        private long _progressTotalBytes;

        /// <summary>Throttle window for live byte-progress emits (matches the socket BroadcastThrottle).</summary>
        private static readonly TimeSpan ProgressThrottle = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// How long a response may go without producing data before the transfer is treated as dead.  Requests are
        /// made with <see cref="HttpCompletionOption.ResponseHeadersRead"/>, which returns as soon as the headers
        /// arrive and leaves every subsequent read on the body outside <see cref="HttpClient.Timeout"/>.  Without
        /// this, a CDN that sends headers and then stops sending bytes stalls the prefill with no error at all.
        /// </summary>
        private static readonly TimeSpan ResponseBodyTimeout = TimeSpan.FromSeconds(90);

        /// <summary>
        /// How long the client waits for response headers.  Because the requests use
        /// <see cref="HttpCompletionOption.ResponseHeadersRead"/>, this covers only the wait up to the headers and
        /// then stops applying, so it ADDS to whatever bound the body read has rather than sharing it.  The BCL
        /// default of 100 seconds made that sum long enough to matter; waiting 30 seconds for headers is already
        /// far more than a cache serving a request needs.
        /// </summary>
        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// User-Agent prefix of every chunk request sent to the cache; the product code follows it, so the manager
        /// can tell products apart (WoW Classic from retail WoW).  It and BATTLENET_PRODUCT_USER_AGENT_PREFIX in the
        /// manager's rust-processor/src/service_utils.rs are one contract written in two languages.
        /// </summary>
        private const string ProductUserAgentPrefix = "lancache-prefill-battlenet/";

        /// <summary>
        /// Deadline for one attempt at a single config or index request.  Shorter than <see cref="ResponseBodyTimeout"/>
        /// because these responses are small and every one of them is retried, so the per-attempt figure multiplies:
        /// three attempts at this length give up on a dead host in about two minutes rather than tying up a whole
        /// scheduled run.  Bulk content does not come through here, it goes through DownloadRequestAsync.
        /// </summary>
        private static readonly TimeSpan SingleRequestTimeout = TimeSpan.FromSeconds(40);

        private readonly List<string> _cdnList = new List<string>
        {
            AppConfig.BattleNetTriggerDomain,  // Level3
            "cdn.blizzard.com",     // Official region-less CDN - Slow downloads
            "us.cdn.blizzard.com"
        };

        private int _retryCount;
        private string _currentCdn => _cdnList[_retryCount];

        /// <summary>
        /// The URL/IP Address where the Lancache has been detected.
        /// </summary>
        private string _lancacheAddress = string.Empty;

        /// <summary>
        /// The lancache server IP/host all CDN requests are routed through (URL-rewrite + Host-header spoof).
        /// Exposed for diagnostics so a wrong / misconfigured lancache target is obvious in the log when a
        /// request fails (e.g. "Error reading build config!").
        /// </summary>
        public string LancacheAddress => _lancacheAddress;

        /// <summary>
        /// The CDN host name currently being spoofed as the request's Host header. Diagnostics only.
        /// </summary>
        public string CurrentCdn => _currentCdn;

        /// <summary>
        /// Builds the absolute URL a request would be sent to (lancache IP + product path + hash).
        /// Diagnostics only - mirrors how <see cref="GetRequestAsBytesAsync"/> forms its URL.
        /// </summary>
        public Uri BuildRequestUrl(RootFolder rootPath, MD5Hash hash, bool isIndex = false)
        {
            var request = new Request(_productBasePath, rootPath, hash, isIndex: isIndex);
            return new Uri($"http://{_lancacheAddress}/{request.Uri}");
        }

        /// <summary>
        /// The root path used to find the product's data on the CDN.  Must be queried from the patch API.
        /// </summary>
        private string _productBasePath = string.Empty;

        private readonly List<Request> _queuedRequests = new List<Request>();

        #region Debugging

        /// <summary>
        /// Used only for debugging purposes.  Records all requests made, so that they can be later compared against the expected requests made.
        ///
        /// Must always be a ConcurrentBag, otherwise odd issues with unit tests can pop up due to concurrency
        /// </summary>
        public readonly ConcurrentBag<Request> allRequestsMade = new ConcurrentBag<Request>();

        #endregion

        public CdnRequestManager(IAnsiConsole ansiConsole, IPrefillProgress? progress = null, string? progressAppId = null, string? progressAppName = null)
            : this(ansiConsole, AppConfig.Capture(), progress ?? NullProgress.Instance, progressAppId, progressAppName)
        {
        }

        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "The manager owns the HTTP client and disposes it with the product.")]
        internal CdnRequestManager(IAnsiConsole ansiConsole, PrefillSettings settings,
            IPrefillProgress progress, string? progressAppId = null, string? progressAppName = null)
            : this(ansiConsole, settings.CreateClient?.Invoke() ?? new HttpClient { Timeout = HeaderTimeout },
                progress, progressAppId, progressAppName, settings)
        {
            _lancacheAddress = settings.LancacheAddress ?? string.Empty;
        }

        internal CdnRequestManager(
            IAnsiConsole ansiConsole,
            HttpClient client,
            string lancacheAddress,
            string productBasePath,
            IPrefillProgress? progress = null,
            string? progressAppId = null,
            string? progressAppName = null)
            : this(ansiConsole, client, progress, progressAppId, progressAppName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(lancacheAddress);
            ArgumentException.ThrowIfNullOrWhiteSpace(productBasePath);
            _lancacheAddress = lancacheAddress;
            _productBasePath = productBasePath;
        }

        private CdnRequestManager(
            IAnsiConsole ansiConsole,
            HttpClient client,
            IPrefillProgress? progress,
            string? progressAppId,
            string? progressAppName,
            PrefillSettings? settings = null)
        {
            _ansiConsole = ansiConsole;
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _progress = progress ?? NullProgress.Instance;
            _progressAppId = progressAppId ?? string.Empty;
            _progressAppName = progressAppName ?? string.Empty;
            _settings = settings ?? AppConfig.Capture();
        }

        /// <summary>
        /// Initialization logic must be called prior to using this class.  Determines which root folder to download the CDN data from
        /// </summary>
        public async Task InitializeAsync(TactProduct currentProduct, CancellationToken cancellationToken = default)
        {
            // Loading current CDNs
            var entries = await CdnsFileParser.ParseCdnsFileAsync(this, currentProduct, cancellationToken);

            // Adds any missing CDN hosts
            foreach (var host in entries.SelectMany(e => e.hosts))
            {
                if (!_cdnList.Contains(host))
                {
                    _cdnList.Add(host);
                }
            }

            _productBasePath = entries[0].path;
            if (string.IsNullOrEmpty(_lancacheAddress))
            {
                _lancacheAddress = await LancacheIpResolver
                    .ResolveLancacheIpAsync(_ansiConsole, _currentCdn)
                    .WaitAsync(cancellationToken);
            }
        }

        #region Queued Request Handling

        public void QueueRequest(RootFolder rootPath, in MD5Hash hash, in long? startBytes = null, in long? endBytes = null, bool isIndex = false)
        {
            var request = new Request(_productBasePath, rootPath, hash, startBytes, endBytes, isIndex);
            _queuedRequests.Add(request);
        }

        /// <summary>
        /// Attempts to download all queued requests.  If all downloads are successful, will return true.
        /// In the case of any failed downloads, the failed downloads will be retried up to 3 times.  If the downloads fail 3 times, then
        /// false will be returned
        /// </summary>
        /// <returns>True if all downloads succeeded.  False if downloads failed 3 times.</returns>
#pragma warning disable CA1068 // forceRecache goes last so every existing call keeps passing its token by position.
        public async Task<bool> DownloadQueuedRequestsAsync(PrefillSummaryResult prefillSummaryResult, CancellationToken cancellationToken = default, bool forceRecache = false)
#pragma warning restore CA1068
        {
            // Combining requests to improve download performance
            List<Request> coalescedRequests = _queuedRequests.CoalesceRequests(true);
            _queuedRequests.Clear();

            ByteSize totalDownloadSize = coalescedRequests.SumTotalBytes();

            _ansiConsole.LogMarkupVerbose($"Downloading {Magenta(totalDownloadSize.ToDecimalString())} from {LightYellow(coalescedRequests.Count)} queued requests");

            if (_settings.SkipDownloads)
            {
                prefillSummaryResult.TotalBytesTransferred += totalDownloadSize;
                // Size-only pass (metadata estimate): NEVER emit download progress here — the socket UI must not
                // see byte progress for the SkipDownloads estimate. Only a real prefill emits to _progress.
                //TODO not a fan of writing it like this just so that the comparison logic keeps working
                foreach (var request in coalescedRequests)
                {
                    allRequestsMade.Add(request);
                }
                _ansiConsole.WriteLine();
                return true;
            }

            var totalDownloadBytes = (long)totalDownloadSize.Bytes;

            // Reset per-download progress accumulators for this run.
            Interlocked.Exchange(ref _progressBytesDownloaded, 0);
            Interlocked.Exchange(ref _lastProgressReportTicks, 0);
            _progressTotalBytes = totalDownloadBytes;

            // Hand the known total to the socket UI up-front (before the first byte) so it immediately shows
            // "0 B / <total>" instead of N/A / 0 B / 0 B. The "preparing" state is rendered by the frontend.
            if (!cancellationToken.IsCancellationRequested)
            {
                _progress.OnDownloadProgress(new DownloadProgressInfo
                {
                    State = "preparing",
                    AppId = _progressAppId,
                    AppName = _progressAppName,
                    TotalBytes = totalDownloadBytes,
                    BytesDownloaded = 0,
                    BytesPerSecond = 0,
                    Elapsed = TimeSpan.Zero
                });
            }

            var downloadTimer = Stopwatch.StartNew();
            var failedRequests = new ConcurrentBag<Request>();
            var anyRequestSucceeded = false;
            try
            {
                await _ansiConsole.CreateSpectreProgress(AppConfig.TransferSpeedUnit).StartAsync(async ctx =>
                {
                    //TODO can probably cleanup this attempt 3 times logic since there is the polly stuff in place now.
                    // Run the initial download
                    var attemptedCount = coalescedRequests.Count;
                    failedRequests = await AttemptDownloadAsync(ctx, "Downloading..", coalescedRequests, downloadTimer, forceRecache: forceRecache, cancellationToken: cancellationToken);
                    anyRequestSucceeded |= failedRequests.Count < attemptedCount;

                    // Handle any failed requests.  Each attempt moves _currentCdn to the next host, so the limit is
                    // the number of hosts to try, not a plain retry count.  Two retries walks all three entries
                    // _cdnList starts with; going further would index past the end when the CDN response adds none.
                    // An attempt that abandons its queue still comes back here, so a dead host does not stop the
                    // next one from being tried.
                    while (failedRequests.Any() && _retryCount < 2)
                    {
                        _retryCount++;
                        attemptedCount = failedRequests.Count;
                        failedRequests = await AttemptDownloadAsync(ctx, $"Retrying  {_retryCount}..", failedRequests.ToList(), downloadTimer, forceRecache: forceRecache, cancellationToken: cancellationToken);
                        anyRequestSucceeded |= failedRequests.Count < attemptedCount;
                        await Task.Delay(2000 * _retryCount, cancellationToken);
                    }
                });
            }
            finally
            {
                var actualBytes = Interlocked.Read(ref _progressBytesDownloaded);
                prefillSummaryResult.TotalBytesTransferred += ByteSize.FromBytes(actualBytes);
                _progress.OnDownloadProgress(new DownloadProgressInfo
                {
                    AppId = _progressAppId,
                    AppName = _progressAppName,
                    TotalBytes = totalDownloadBytes,
                    BytesDownloaded = actualBytes,
                    Elapsed = downloadTimer.Elapsed
                });
            }

            // Final 100% report so the UI lands on full completion (only when nothing failed and not canceled).
            if (!failedRequests.Any() && !cancellationToken.IsCancellationRequested)
            {
                var finalElapsed = downloadTimer.Elapsed;
                var finalBytes = Interlocked.Read(ref _progressBytesDownloaded);
                var finalRate = finalElapsed.TotalSeconds > 0 ? finalBytes / finalElapsed.TotalSeconds : 0;
                _progress.OnDownloadProgress(new DownloadProgressInfo
                {
                    State = "downloading",
                    AppId = _progressAppId,
                    AppName = _progressAppName,
                    TotalBytes = totalDownloadBytes,
                    BytesDownloaded = finalBytes,
                    BytesPerSecond = finalRate,
                    Elapsed = finalElapsed
                });
            }

            // Every host has been tried and not one request came back with data, so report the source as the
            // problem instead of printing a line per file and reporting the product as merely not updated.
            if (!anyRequestSucceeded && failedRequests.Any() && Interlocked.Read(ref _progressBytesDownloaded) == 0)
            {
                throw new TimeoutException(
                    $"Gave up downloading from {_lancacheAddress}.  Every request failed and not one byte arrived " +
                    $"across {_retryCount + 1} attempts, the last of them against {_currentCdn}, so the remaining " +
                    "queue was abandoned rather than waiting on every file in it.  Check that the cache is " +
                    "running and that it can reach the internet.");
            }

            // Handling final failed requests
            if (failedRequests.Any())
            {
                _ansiConsole.MarkupLine(Red($"{failedRequests.Count} failed downloads"));
                foreach (var request in failedRequests)
                {
                    _ansiConsole.MarkupLine(Red($"Error downloading : {request.Uri} {request.LowerByteRange}-{request.UpperByteRange}"));
                }
                return false;
            }

            // Logging some metrics about the download
            _ansiConsole.LogMarkupLine($"Finished in {LightYellow(downloadTimer.FormatElapsedString())} - {Magenta(totalDownloadSize.CalculateBitrate(downloadTimer))}");
            _ansiConsole.WriteLine();


            return true;
        }

        /// <summary>
        /// Attempts to download the specified requests.  Returns a list of any requests that have failed.
        /// </summary>
        /// <param name="forceRecache">When specified, will cause the cache to delete the existing cached data for a request, and re-download it again.</param>
        /// <returns>A list of failed requests</returns>
        private async Task<ConcurrentBag<Request>> AttemptDownloadAsync(ProgressContext ctx, string taskTitle, List<Request> requests, Stopwatch downloadTimer, bool forceRecache = false, CancellationToken cancellationToken = default)
        {
            var progressTask = ctx.AddTask(taskTitle, new ProgressTaskSettings { MaxValue = requests.SumTotalBytes().Bytes });

            var failedRequests = new ConcurrentBag<Request>();

            // A per-request timeout does not bound a download against a dead source, because the cost is the queue
            // length divided by the concurrency, times that timeout.  So the pass gives up once two waves of the run's
            // limit fail in a row, before or after a success: that is a source that stopped serving, while one failed
            // wave that recovers is not.  Any success starts the count again.
            var consecutiveFailures = 0;
            var sourceIsDown = 0;

            // Splitting up small/large requests into two batches.  Splitting into two batches with different # of parallel requests will prevent the small
            // requests from choking out overall throughput.
            var byteThreshold = (long)ByteSize.FromMegaBytes(1).Bytes;

            // The request budget limits requests in flight to the run's current limit; fixed pools of 15 and 10 capped
            // every run at 25 whatever its limit, so each pool is sized to the process ceiling.
            var smallRequests = requests.Where(e => e.TotalBytes < byteThreshold).ToList();
            var smallDownloadTask = Parallel.ForEachAsync(smallRequests, new ParallelOptions { MaxDegreeOfParallelism = _settings.Budget.MaxConcurrentRequests, CancellationToken = cancellationToken }, async (request, ct) => await DownloadRequestWrapper(request, ct));

            var largeRequests = requests.Where(e => e.TotalBytes >= byteThreshold).ToList();
            var largeDownloadTask = Parallel.ForEachAsync(largeRequests, new ParallelOptions { MaxDegreeOfParallelism = _settings.Budget.MaxConcurrentRequests, CancellationToken = cancellationToken }, async (request, ct) => await DownloadRequestWrapper(request, ct));

            await Task.WhenAll(smallDownloadTask, largeDownloadTask);

            // Making sure the progress bar is always set to its max value, some files don't have a size, so the progress bar will appear as unfinished.
            return failedRequests;

            async Task DownloadRequestWrapper(Request request, CancellationToken ct)
            {
                // This host stopped serving (two waves of the run's limit failed in a row), so drain the rest of the
                // queue without asking it again.
                if (Volatile.Read(ref sourceIsDown) != 0)
                {
                    failedRequests.Add(request);
                    return;
                }

                // Two waves of the run's start limit until a permit is held, for a request whose permit wait fails.
                var failuresBeforeSourceIsDown = _settings.MaxConcurrency * 2;
                IDisposable? permit = null;
                try
                {
                    permit = await _settings.Budget.AcquireAsync(_settings.OperationId, _settings.MaxConcurrency, ct);

                    // The pool is wider than the run's limit, so a worker can wait out both waves for its permit.
                    if (Volatile.Read(ref sourceIsDown) != 0)
                    {
                        failedRequests.Add(request);
                        return;
                    }

                    // Two waves of the run's current limit, read while this request's permit keeps the run's queue in
                    // the budget, so a limit changed mid-run moves the threshold with it.
                    failuresBeforeSourceIsDown = _settings.Budget.LimitFor(_settings.OperationId) * 2;

                    await DownloadRequestAsync(request, ct, forceRecache);
                    Volatile.Write(ref consecutiveFailures, 0);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    failedRequests.Add(request);
                    if (Interlocked.Increment(ref consecutiveFailures) >= failuresBeforeSourceIsDown)
                    {
                        Volatile.Write(ref sourceIsDown, 1);
                    }
                }
                finally
                {
                    // Returned after the failure is counted, so the request that takes this permit next sees the
                    // source judged down instead of being sent.
                    permit?.Dispose();
                }

                progressTask.Increment(request.TotalBytes);

                // Emit throttled live byte progress to the socket UI (mirrors epic-prefill DownloadHandler).
                // Skip emitting once cancellation is requested so we don't race the terminal state.
                var downloaded = Interlocked.Read(ref _progressBytesDownloaded);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                var nowTicks = DateTime.UtcNow.Ticks;
                long prevTicks = Volatile.Read(ref _lastProgressReportTicks);
                if (prevTicks == 0 || (nowTicks - prevTicks) >= ProgressThrottle.Ticks)
                {
                    if (Interlocked.CompareExchange(ref _lastProgressReportTicks, nowTicks, prevTicks) == prevTicks)
                    {
                        var elapsed = downloadTimer.Elapsed;
                        var bytesPerSecond = elapsed.TotalSeconds > 0 ? downloaded / elapsed.TotalSeconds : 0;
                        _progress.OnDownloadProgress(new DownloadProgressInfo
                        {
                            State = "downloading",
                            AppId = _progressAppId,
                            AppName = _progressAppName,
                            TotalBytes = _progressTotalBytes,
                            BytesDownloaded = downloaded,
                            BytesPerSecond = bytesPerSecond,
                            Elapsed = elapsed
                        });
                    }
                }
            };
        }

        #endregion

        /// <summary>
        /// Requests data from Blizzard's CDN, and returns the raw response.  Will retry automatically.
        /// </summary>
        /// <param name="isIndex">If true, will attempt to download a .index file for the specified hash</param>
        /// <param name="writeToDevNull">If true, the response data will be ignored, and dumped to a null stream.
        ///                              This can be used with "non-required" requests, to speed up processing since we only care about reading the data once to prefill.
        /// </param>
        /// <returns></returns>
        public async Task<byte[]> GetRequestAsBytesAsync(
            RootFolder rootPath,
            MD5Hash hash,
            bool isIndex = false,
            bool writeToDevNull = false,
            long? startBytes = null,
            long? endBytes = null,
            CancellationToken cancellationToken = default)
        {
            Request request = new Request(_productBasePath, rootPath, hash, startBytes, endBytes, isIndex);
            return await AppConfig.RetryPolicy.ExecuteAsync(
                token => GetRequestAsBytes_SingleRequestAsync(request, token),
                cancellationToken);
        }

        //TODO not a fan of how many times forceRecache is passed down
        private async Task<byte[]> GetRequestAsBytes_SingleRequestAsync(
            Request request,
            CancellationToken cancellationToken,
            bool forceRecache = false)
        {
            allRequestsMade.Add(request);

            var uri = new Uri($"http://{_lancacheAddress}/{request.Uri}");
            if (forceRecache)
            {
                uri = new Uri($"http://{_lancacheAddress}/{request.Uri}?nocache=1");
            }

            var outputFilePath = _settings.CacheDirectory + uri.AbsolutePath;
            if (!request.DownloadWholeFile)
            {
                outputFilePath += $".{request.LowerByteRange}-{request.UpperByteRange}";
            }
            using var cacheLease = await CacheLease.AcquireAsync(outputFilePath, cancellationToken);
            // The cache claim covers the read, HTTP body, and replacement as one transaction.
            if (!_settings.NoLocalCache)
            {
                if (File.Exists(outputFilePath))
                {
                    return await File.ReadAllBytesAsync(outputFilePath, cancellationToken);
                }
            }

            using var requestMessage = new HttpRequestMessage(HttpMethod.Get, uri);
            requestMessage.Headers.Host = _currentCdn;
            if (_progressAppId.Length > 0)
            {
                requestMessage.Headers.TryAddWithoutValidation("User-Agent", ProductUserAgentPrefix + _progressAppId);
            }
            if (!request.DownloadWholeFile)
            {
                requestMessage.Headers.Range = new RangeHeaderValue(request.LowerByteRange, request.UpperByteRange);
            }

            byte[] byteArray;
            using var permit = await _settings.Budget.AcquireAsync(_settings.OperationId, _settings.MaxConcurrency, cancellationToken);
            using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCancellation.CancelAfter(SingleRequestTimeout);
            try
            {
                using var responseMessage = await _client.SendAsync(
                    requestMessage,
                    HttpCompletionOption.ResponseHeadersRead,
                    requestCancellation.Token);
                await using Stream responseStream = await responseMessage.Content.ReadAsStreamAsync(requestCancellation.Token);
                responseMessage.EnsureSuccessStatusCode();

                await using var memoryStream = new MemoryStream();
                await responseStream.CopyToAsync(memoryStream, requestCancellation.Token);
                byteArray = memoryStream.ToArray();
                if (byteArray.Length == 0)
                {
                    throw new HttpRequestException($"The response for {uri} was empty.");
                }
                ThrowIfRangeCut(request, responseMessage, byteArray.Length);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException($"Timed out downloading {uri}", exception);
            }

            // Prevents the response from being cached to disk when --no-cache is specified
            if (_settings.NoLocalCache)
            {
                return await Task.FromResult(byteArray);
            }

            // Cache to disk
            await WriteCacheFileAsync(outputFilePath, byteArray, cancellationToken);

            return await Task.FromResult(byteArray);
        }

        // Several callers round a range up to 4096 bytes, so a file that ends earlier answers with fewer bytes and
        // names its full length in Content-Range. An answer without that header must hold everything asked for.
        private static void ThrowIfRangeCut(Request request, HttpResponseMessage response, long received)
        {
            long needed = response.Content.Headers.ContentRange?.Length is long fileBytes
                ? Math.Min(request.TotalBytes, fileBytes - request.LowerByteRange)
                : request.TotalBytes;
            if (!request.DownloadWholeFile && received < needed)
            {
                throw new HttpRequestException("The content response did not match the requested byte range.");
            }
        }

        //TODO comment the difference
        private async Task DownloadRequestAsync(
            Request request,
            CancellationToken cancellationToken,
            bool forceRecache = false)
        {
            allRequestsMade.Add(request);

            var uri = new Uri($"http://{_lancacheAddress}/{request.Uri}");
            if (forceRecache)
            {
                uri = new Uri($"http://{_lancacheAddress}/{request.Uri}?nocache=1");
            }

            using var requestMessage = new HttpRequestMessage(HttpMethod.Get, uri);
            requestMessage.Headers.Host = _currentCdn;
            if (_progressAppId.Length > 0)
            {
                requestMessage.Headers.TryAddWithoutValidation("User-Agent", ProductUserAgentPrefix + _progressAppId);
            }
            if (!request.DownloadWholeFile)
            {
                requestMessage.Headers.Range = new RangeHeaderValue(request.LowerByteRange, request.UpperByteRange);
            }

            using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCancellation.CancelAfter(ResponseBodyTimeout);
            try
            {
                using var responseMessage = await _client.SendAsync(
                    requestMessage,
                    HttpCompletionOption.ResponseHeadersRead,
                    requestCancellation.Token);
                await using Stream responseStream = await responseMessage.Content.ReadAsStreamAsync(requestCancellation.Token);
                responseMessage.EnsureSuccessStatusCode();

                // Don't save the data anywhere, so we don't have to waste time writing it to disk.
                var buffer = new byte[4096];
                long received = 0;
                int read;
                while ((read = await responseStream.ReadAsync(buffer, requestCancellation.Token)) != 0)
                {
                    received += read;
                    Interlocked.Add(ref _progressBytesDownloaded, read);
                    // Push the deadline out on every chunk that arrives, so this bounds a transfer that has gone
                    // quiet without capping how long a large but healthy transfer is allowed to take.
                    requestCancellation.CancelAfter(ResponseBodyTimeout);
                }
                ThrowIfRangeCut(request, responseMessage, received);
                // Nothing says how long a whole file is, but an answer without any bytes is not one.
                if (request.DownloadWholeFile && received == 0)
                {
                    throw new HttpRequestException("The content response was empty.");
                }
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException($"Timed out downloading {uri}", exception);
            }
        }

        /// <summary>
        /// Makes a request to the Patch API.  Caches the response if possible.
        ///
        /// https://wowdev.wiki/TACT#HTTP_URLs
        /// </summary>
        /// <returns></returns>
        public async Task<string> MakePatchRequestAsync(
            TactProduct tactProduct,
            PatchRequest endpoint,
            CancellationToken cancellationToken = default)
        {
            var cacheFile = $"{_settings.CacheDirectory}/{endpoint.Name}-{tactProduct.ProductCode}.txt";
            using var cacheLease = await CacheLease.AcquireAsync(cacheFile, cancellationToken);

            // Load cached version, only valid for 30 minutes so that updated versions don't get accidentally ignored
            if (!_settings.NoLocalCache && File.Exists(cacheFile) && DateTime.Now < File.GetLastWriteTime(cacheFile).AddMinutes(30))
            {
                return await File.ReadAllTextAsync(cacheFile, cancellationToken);
            }

            using var permit = await _settings.Budget.AcquireAsync(_settings.OperationId, _settings.MaxConcurrency, cancellationToken);
            using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCancellation.CancelAfter(ResponseBodyTimeout);
            using HttpResponseMessage response = await _client.GetAsync(
                new Uri($"{AppConfig.BattleNetPatchUri}{tactProduct.ProductCode}/{endpoint.Name}"),
                HttpCompletionOption.ResponseHeadersRead,
                requestCancellation.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new Exception("Error during retrieving HTTP cdns: Received bad HTTP code " + response.StatusCode);
            }
            using HttpContent res = response.Content;
            string content;
            try
            {
                content = await res.ReadAsStringAsync(requestCancellation.Token);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException(
                    $"Timed out reading the reply from the Battle.net patch service at {AppConfig.BattleNetPatchUri}. " +
                    "It accepted the request and then stopped sending data.",
                    exception);
            }
            if (content.Length == 0)
            {
                throw new HttpRequestException(
                    $"The response for {AppConfig.BattleNetPatchUri}{tactProduct.ProductCode}/{endpoint.Name} was empty.");
            }

            if (_settings.NoLocalCache)
            {
                return content;
            }

            // Writes results to disk, to be used as cache later
            await WriteCacheFileAsync(cacheFile, Encoding.UTF8.GetBytes(content), cancellationToken);
            return content;
        }

        private async Task WriteCacheFileAsync(string path, byte[] bytes, CancellationToken cancellationToken)
        {
            try
            {
                await CommitAsync(path, bytes, _settings.CommitFile, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The data is in memory, so a cache file that cannot be written must not end the work.
                FileLogger.LogException($"Could not write the cache file {path}", ex);
            }
        }

        internal static async Task CommitAsync(string path, byte[] bytes, Action<string, string>? commit,
            CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (commit == null)
                {
                    File.Move(temporary, path, overwrite: true);
                }
                else
                {
                    commit(temporary, path);
                }
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }

        private sealed class CacheLease : IDisposable
        {
            private static readonly Dictionary<string, CacheLease> _leases = new(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            private readonly string _path;
            private readonly SemaphoreSlim _gate = new(1, 1);
            private int _references;

            private CacheLease(string path) => _path = path;

            public static async Task<CacheLease> AcquireAsync(string path, CancellationToken cancellationToken)
            {
                path = Path.GetFullPath(path);
                CacheLease lease;
                lock (_leases)
                {
                    if (!_leases.TryGetValue(path, out lease!))
                    {
                        lease = new CacheLease(path);
                        _leases.Add(path, lease);
                    }
                    lease._references++;
                }
                try
                {
                    await lease._gate.WaitAsync(cancellationToken);
                    return lease;
                }
                catch (OperationCanceledException)
                {
                    lease.ReleaseReference();
                    throw;
                }
            }

            public void Dispose()
            {
                _gate.Release();
                ReleaseReference();
            }

            private void ReleaseReference()
            {
                lock (_leases)
                {
                    if (--_references == 0)
                    {
                        _leases.Remove(_path);
                        _gate.Dispose();
                    }
                }
            }
        }

        public void Dispose()
        {
            _client?.Dispose();
        }
    }
}
