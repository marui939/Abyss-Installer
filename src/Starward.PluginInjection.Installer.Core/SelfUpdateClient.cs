using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Starward.PluginInjection.Installer;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Skipped,
    Failed,
    Superseded,
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateRelease? Release, string Message, bool FromCache = false, bool UsedFallback = false, bool StatePersisted = true);

public sealed class SelfUpdateCachedRelease
{
    public string VersionText { get; set; } = "";

    public string TagName { get; set; } = "";

    public string Title { get; set; } = "";

    public string Notes { get; set; } = "";

    public string ReleaseUrl { get; set; } = "";

    public string AssetName { get; set; } = "";

    public string DownloadUrl { get; set; } = "";

    public long AssetSize { get; set; }

    public string Sha256 { get; set; } = "";

    public bool IsPrerelease { get; set; }

    public string Channel { get; set; } = "";
}

public sealed class SelfUpdateState
{
    public string? ETag { get; set; }

    public string? LastFeedJson { get; set; }

    public string? CacheSource { get; set; }

    public SelfUpdateCachedRelease? CachedWebsiteRelease { get; set; }

    public string? FallbackETag { get; set; }

    public DateTimeOffset? NextCheckAt { get; set; }

    public int ConsecutiveFailures { get; set; }

    public string? LastFailureMessage { get; set; }

    public string? SkippedVersion { get; set; }

    public bool PreviewChannel { get; set; }

    public long Revision { get; set; }
}

public enum SelfUpdateStateUpdateResult
{
    Committed,
    RevisionChanged,
    PersistFailed,
}

public sealed class SelfUpdateStateStore
{
    private static readonly ConcurrentDictionary<string, object> PathLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CrossProcessLockTimeout = TimeSpan.FromSeconds(2);

    private readonly object _sync;
    private readonly string _mutexName;

    public SelfUpdateStateStore(string? path = null)
    {
        Path = System.IO.Path.GetFullPath(path ?? DefaultPath);
        _sync = PathLocks.GetOrAdd(Path, _ => new object());
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.ToUpperInvariant()));
        _mutexName = "Local\\AbyssInstallerUpdateState_" + Convert.ToHexString(hash, 0, 16);
    }

    public string Path { get; }

    public static string DefaultPath => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), SelfUpdateStorage.DirectoryName, "update-state.json");

    public SelfUpdateState Load()
    {
        lock (_sync)
        {
            using MutexLease? lease = TryAcquireCrossProcessLock();
            return LoadCore();
        }
    }

    public bool Save(SelfUpdateState state)
    {
        lock (_sync)
        {
            using MutexLease? lease = TryAcquireCrossProcessLock();
            if (lease is null)
            {
                return false;
            }
            state.Revision++;
            return PersistCore(state);
        }
    }

    public T Update<T>(Func<SelfUpdateState, T> action)
    {
        TryMutate(action, out T result);
        return result;
    }

    public SelfUpdateStateUpdateResult TryMutate<T>(Func<SelfUpdateState, T> action, out T result)
    {
        lock (_sync)
        {
            using MutexLease? lease = TryAcquireCrossProcessLock();
            if (lease is null)
            {
                result = default!;
                return SelfUpdateStateUpdateResult.PersistFailed;
            }
            SelfUpdateState state = LoadCore();
            result = action(state);
            state.Revision++;
            return PersistCore(state) ? SelfUpdateStateUpdateResult.Committed : SelfUpdateStateUpdateResult.PersistFailed;
        }
    }

    public SelfUpdateStateUpdateResult TryUpdate(long expectedRevision, Action<SelfUpdateState> mutate, out SelfUpdateState committed)
    {
        lock (_sync)
        {
            using MutexLease? lease = TryAcquireCrossProcessLock();
            if (lease is null)
            {
                SelfUpdateState fallbackState = LoadCore();
                committed = fallbackState;
                return fallbackState.Revision != expectedRevision
                    ? SelfUpdateStateUpdateResult.RevisionChanged
                    : SelfUpdateStateUpdateResult.PersistFailed;
            }
            SelfUpdateState state = LoadCore();
            if (state.Revision != expectedRevision)
            {
                committed = state;
                return SelfUpdateStateUpdateResult.RevisionChanged;
            }
            mutate(state);
            state.Revision = expectedRevision + 1;
            committed = state;
            return PersistCore(state) ? SelfUpdateStateUpdateResult.Committed : SelfUpdateStateUpdateResult.PersistFailed;
        }
    }

    private MutexLease? TryAcquireCrossProcessLock()
    {
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: false, _mutexName);
            bool acquired;
            try
            {
                acquired = mutex.WaitOne(CrossProcessLockTimeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
            {
                mutex.Dispose();
                return null;
            }
            return new MutexLease(mutex);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            mutex?.Dispose();
            return null;
        }
    }

    private sealed class MutexLease : IDisposable
    {
        private Mutex? _mutex;

        public MutexLease(Mutex mutex)
        {
            _mutex = mutex;
        }

        public void Dispose()
        {
            Mutex? mutex = Interlocked.Exchange(ref _mutex, null);
            if (mutex is null)
            {
                return;
            }
            try
            {
                mutex.ReleaseMutex();
            }
            finally
            {
                mutex.Dispose();
            }
        }
    }

    private SelfUpdateState LoadCore()
    {
        try
        {
            if (!File.Exists(Path))
            {
                return new SelfUpdateState();
            }
            return JsonSerializer.Deserialize<SelfUpdateState>(File.ReadAllText(Path)) ?? new SelfUpdateState();
        }
        catch (Exception)
        {
            return new SelfUpdateState();
        }
    }

    private bool PersistCore(SelfUpdateState state)
    {
        string? temp = null;
        try
        {
            string? directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            temp = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, Path, overwrite: true);
            temp = null;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); } catch (Exception) { }
            }
        }
    }
}

public sealed class SelfUpdateClient : IDisposable
{
    private const int ProbeBytes = 256 * 1024;
    private readonly HttpClient _http;
    private readonly SelfUpdateOptions _options;
    private readonly SelfUpdateStateStore _states;
    private readonly SelfUpdateStorage _storage = new();
    private readonly SemaphoreSlim _checkGate = new(1, 1);

    public SelfUpdateClient(SelfUpdateOptions? options = null, HttpMessageHandler? handler = null)
    {
        _options = options ?? new SelfUpdateOptions();
        if (handler is null)
        {
            var sockets = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(6),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            };
            _http = new HttpClient(sockets, disposeHandler: true);
        }
        else
        {
            _http = new HttpClient(handler, disposeHandler: false);
        }
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Abyss-Installer-Update/1.1");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        _states = new SelfUpdateStateStore(_options.StateFilePath);
    }

    public bool PreviewChannelEnabled
    {
        get => _states.Load().PreviewChannel;
        set => SetPreviewChannel(value);
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(SelfUpdateVersion currentVersion, bool ignoreCache = false, CancellationToken cancellationToken = default)
    {
        await _checkGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CheckForUpdateCoreAsync(currentVersion, ignoreCache, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private static readonly Uri WebsiteAtomUri = new("https://github.com/marui939/Abyss-Installer/releases.atom");
    private static readonly Uri WebsiteReleasesUri = new("https://github.com/marui939/Abyss-Installer/releases/");

    private async Task<UpdateCheckResult> CheckForUpdateCoreAsync(SelfUpdateVersion currentVersion, bool ignoreCache, CancellationToken cancellationToken)
    {
        SelfUpdateState state = _states.Load();
        long revision = state.Revision;
        DateTimeOffset now = _options.UtcNow();
        if (!ignoreCache && state.ConsecutiveFailures == 0 && state.NextCheckAt is { } next && next > now)
        {
            if (string.Equals(state.CacheSource, "website", StringComparison.Ordinal))
            {
                UpdateRelease? cachedWebsite = ToUpdateRelease(state.CachedWebsiteRelease);
                if (cachedWebsite is not null && IsCachedWebsiteForCurrentChannel(state.CachedWebsiteRelease, cachedWebsite))
                {
                    return EvaluateRelease(cachedWebsite, currentVersion, state, fromCache: true, usedFallback: true);
                }
            }
            else if (!string.IsNullOrWhiteSpace(state.LastFeedJson))
            {
                return EvaluateFeed(state.LastFeedJson!, currentVersion, state, fromCache: true, statePersisted: true);
            }
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, _options.FeedUri);
        if (!string.IsNullOrWhiteSpace(state.ETag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", state.ETag);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.FeedTimeout);
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                bool hasApiCache = (string.Equals(state.CacheSource, "api", StringComparison.Ordinal) || state.CacheSource is null)
                    && !string.IsNullOrWhiteSpace(state.LastFeedJson);
                if (!hasApiCache)
                {
                    return await CheckWebsiteFallbackAsync(currentVersion, state, now, revision, "HTTP 304 但缺少当前 API 缓存元数据", cancellationToken).ConfigureAwait(false);
                }
                string apiFeedJson = state.LastFeedJson!;
                state.CacheSource = "api";
                state.CachedWebsiteRelease = null;
                state.FallbackETag = null;
                state.ConsecutiveFailures = 0;
                state.NextCheckAt = now + _options.CacheTtl;
                state.LastFailureMessage = null;
                SelfUpdateStateUpdateResult api304Commit = TryCommitCheckState(state, revision, out _);
                if (api304Commit == SelfUpdateStateUpdateResult.RevisionChanged)
                {
                    return SupersededResult();
                }
                return EvaluateFeed(apiFeedJson, currentVersion, state, fromCache: false, statePersisted: api304Commit == SelfUpdateStateUpdateResult.Committed);
            }
            if (!response.IsSuccessStatusCode)
            {
                return await CheckWebsiteFallbackAsync(currentVersion, state, now, revision, $"HTTP {(int)response.StatusCode}", cancellationToken).ConfigureAwait(false);
            }
            string text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('['))
            {
                return await CheckWebsiteFallbackAsync(currentVersion, state, now, revision, "API 返回的不是 Release 列表", cancellationToken).ConfigureAwait(false);
            }
            _ = SelfUpdateService.ParseLatestRelease(text, currentVersion, _options.Channel);
            state.ETag = response.Headers.ETag?.ToString();
            state.LastFeedJson = text;
            state.CacheSource = "api";
            state.CachedWebsiteRelease = null;
            state.FallbackETag = null;
            state.ConsecutiveFailures = 0;
            state.NextCheckAt = now + _options.CacheTtl;
            state.LastFailureMessage = null;
            SelfUpdateStateUpdateResult api200Commit = TryCommitCheckState(state, revision, out SelfUpdateState committedApi);
            if (api200Commit == SelfUpdateStateUpdateResult.RevisionChanged)
            {
                return SupersededResult();
            }
            SelfUpdateState effectiveApiState = api200Commit == SelfUpdateStateUpdateResult.Committed ? committedApi : state;
            return EvaluateFeed(text, currentVersion, effectiveApiState, fromCache: false, statePersisted: api200Commit == SelfUpdateStateUpdateResult.Committed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return await CheckWebsiteFallbackAsync(currentVersion, state, now, revision, "API 超时", cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return await CheckWebsiteFallbackAsync(currentVersion, state, now, revision, $"API 请求失败：{ex.Message}", cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            return await CheckWebsiteFallbackAsync(currentVersion, state, now, revision, $"API 读取失败：{ex.Message}", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return await CheckWebsiteFallbackAsync(currentVersion, state, now, revision, $"API 元数据无效：{ex.Message}", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<UpdateCheckResult> CheckWebsiteFallbackAsync(SelfUpdateVersion currentVersion, SelfUpdateState state, DateTimeOffset now, long revision, string primaryFailure, CancellationToken cancellationToken)
    {
        using var fallbackTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        fallbackTimeout.CancelAfter(_options.FallbackTimeout);
        CancellationToken fallbackToken = fallbackTimeout.Token;
        try
        {
            UpdateRelease? cachedWebsite = ToUpdateRelease(state.CachedWebsiteRelease);
            string? conditionalEtag = string.Equals(state.CacheSource, "website", StringComparison.Ordinal)
                && cachedWebsite is not null
                && IsCachedWebsiteForCurrentChannel(state.CachedWebsiteRelease, cachedWebsite)
                ? state.FallbackETag
                : null;
            using var atomRequest = CreateWebsiteRequest(HttpMethod.Get, WebsiteAtomUri);
            if (!string.IsNullOrWhiteSpace(conditionalEtag))
            {
                atomRequest.Headers.TryAddWithoutValidation("If-None-Match", conditionalEtag);
            }
            using HttpResponseMessage atomResponse = await _http.SendAsync(atomRequest, HttpCompletionOption.ResponseContentRead, fallbackToken).ConfigureAwait(false);
            if (atomResponse.StatusCode == HttpStatusCode.NotModified && !string.IsNullOrWhiteSpace(conditionalEtag))
            {
                state.ConsecutiveFailures = 0;
                state.NextCheckAt = now + _options.CacheTtl;
                state.CacheSource = "website";
                state.LastFailureMessage = null;
                state.ETag = null;
                state.LastFeedJson = null;
                SelfUpdateStateUpdateResult commit = TryCommitCheckState(state, revision, out _);
                if (commit == SelfUpdateStateUpdateResult.RevisionChanged)
                {
                    return SupersededResult();
                }
                UpdateRelease? cached = ToUpdateRelease(state.CachedWebsiteRelease);
                return cached is null
                    ? new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, "已是最新版本。", FromCache: true, UsedFallback: true, StatePersisted: commit == SelfUpdateStateUpdateResult.Committed)
                    : EvaluateRelease(cached, currentVersion, state, fromCache: true, usedFallback: true, statePersisted: commit == SelfUpdateStateUpdateResult.Committed);
            }
            if (!atomResponse.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"官方 Releases Atom 返回 HTTP {(int)atomResponse.StatusCode}");
            }
            string atomXml = await atomResponse.Content.ReadAsStringAsync(fallbackToken).ConfigureAwait(false);
            IReadOnlyList<WebsiteReleaseEntry> entries = SelfUpdateWebsiteMetadata.ParseAtom(atomXml);
            IEnumerable<WebsiteReleaseEntry> candidates = entries
                .Where(x => x.Version.CompareTo(currentVersion) > 0)
                .Where(x => _options.Channel == SelfUpdateChannel.Preview || x.Version.Prerelease is null)
                .OrderByDescending(x => x.Version);
            foreach (WebsiteReleaseEntry candidate in candidates)
            {
                string tag = candidate.TagName;
                string tagHtml = await GetWebsiteTextAsync(new Uri(WebsiteReleasesUri, $"tag/{Uri.EscapeDataString(tag)}"), fallbackToken).ConfigureAwait(false);
                ReleasePageKind kind = SelfUpdateWebsiteMetadata.DetectReleasePageKind(tagHtml, tag);
                if (_options.Channel == SelfUpdateChannel.Stable && kind != ReleasePageKind.Stable)
                {
                    continue;
                }
                bool isPrerelease = kind == ReleasePageKind.Prerelease || candidate.Version.Prerelease is not null;
                string assetsHtml = await GetWebsiteTextAsync(new Uri(WebsiteReleasesUri, $"expanded_assets/{Uri.EscapeDataString(tag)}"), fallbackToken).ConfigureAwait(false);
                IReadOnlyList<WebsiteAsset> websiteAssets = SelfUpdateWebsiteMetadata.ParseExpandedAssets(assetsHtml, tag);
                var candidateAssets = websiteAssets
                    .Select(x => (Asset: x, Priority: SelfUpdateService.GetUpdateAssetPriority(x.Name)))
                    .Where(x => x.Priority >= 0)
                    .OrderBy(x => x.Priority)
                    .ToList();
                Exception? lastAssetError = null;
                foreach (var candidateAsset in candidateAssets)
                {
                    WebsiteAsset asset = candidateAsset.Asset;
                    long assetSize;
                    try
                    {
                        assetSize = await ResolveOfficialAssetSizeAsync(asset.DownloadUrl, fallbackToken).ConfigureAwait(false);
                        if (assetSize <= 16 * 1024)
                        {
                            throw new InvalidDataException($"官方发布资产大小无效：{asset.Name}");
                        }
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TimeoutException)
                    {
                        lastAssetError = ex;
                        continue;
                    }
                    var release = new UpdateRelease(candidate.Version.ToVersion(), candidate.Version.ToNormalizedString(), tag, candidate.Title, candidate.Notes, candidate.ReleaseUrl.AbsoluteUri, asset.Name, asset.DownloadUrl, assetSize, asset.Sha256)
                    {
                        IsPrerelease = isPrerelease,
                    };
                    state.FallbackETag = atomResponse.Headers.ETag?.ToString();
                    state.CacheSource = "website";
                    state.CachedWebsiteRelease = ToCachedRelease(release, _options.Channel);
                    state.ETag = null;
                    state.LastFeedJson = null;
                    state.ConsecutiveFailures = 0;
                    state.NextCheckAt = now + _options.CacheTtl;
                    state.LastFailureMessage = null;
                    SelfUpdateStateUpdateResult commit = TryCommitCheckState(state, revision, out SelfUpdateState committed);
                    if (commit == SelfUpdateStateUpdateResult.RevisionChanged)
                    {
                        return SupersededResult();
                    }
                    SelfUpdateState effectiveWebsiteState = commit == SelfUpdateStateUpdateResult.Committed ? committed : state;
                    return EvaluateRelease(release, currentVersion, effectiveWebsiteState, fromCache: false, usedFallback: true, statePersisted: commit == SelfUpdateStateUpdateResult.Committed);
                }
                if (lastAssetError is not null)
                {
                    throw lastAssetError;
                }
            }
            state.FallbackETag = atomResponse.Headers.ETag?.ToString();
            state.CacheSource = "website";
            state.CachedWebsiteRelease = null;
            state.ETag = null;
            state.LastFeedJson = null;
            state.ConsecutiveFailures = 0;
            state.NextCheckAt = now + _options.CacheTtl;
            state.LastFailureMessage = null;
            SelfUpdateStateUpdateResult emptyCommit = TryCommitCheckState(state, revision, out _);
            if (emptyCommit == SelfUpdateStateUpdateResult.RevisionChanged)
            {
                return SupersededResult();
            }
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, "已是最新版本。", UsedFallback: true, StatePersisted: emptyCommit == SelfUpdateStateUpdateResult.Committed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return RecordFailure(state, revision, $"更新检查失败：{primaryFailure}；官方 Release 页面回退超时。", now);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or System.Xml.XmlException or JsonException or TimeoutException)
        {
            return RecordFailure(state, revision, $"更新检查失败：{primaryFailure}；官方 Release 页面回退失败：{ex.Message}", now);
        }
    }

    private async Task<string> GetWebsiteTextAsync(Uri uri, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = CreateWebsiteRequest(HttpMethod.Get, uri);
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"官方 Release 页面返回 HTTP {(int)response.StatusCode}");
        }
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static HttpRequestMessage CreateWebsiteRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd(method == HttpMethod.Head ? "*/*" : "application/atom+xml, text/html;q=0.9, */*;q=0.8");
        return request;
    }

    private async Task<long> ResolveOfficialAssetSizeAsync(Uri uri, CancellationToken cancellationToken)
    {
        using (HttpRequestMessage head = CreateWebsiteRequest(HttpMethod.Head, uri))
        using (HttpResponseMessage response = await _http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
        {
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is > 0 and long headLength)
            {
                return headLength;
            }
        }
        using HttpRequestMessage rangeRequest = CreateWebsiteRequest(HttpMethod.Get, uri);
        rangeRequest.Headers.Range = new RangeHeaderValue(0, 0);
        using HttpResponseMessage rangeResponse = await _http.SendAsync(rangeRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (rangeResponse.StatusCode == HttpStatusCode.PartialContent && rangeResponse.Content.Headers.ContentRange?.Length is long total)
        {
            return total;
        }
        if (rangeResponse.StatusCode == HttpStatusCode.OK && rangeResponse.Content.Headers.ContentLength is long fullLength)
        {
            return fullLength;
        }
        throw new HttpRequestException($"无法从官方发布资产响应读取精确大小：HTTP {(int)rangeResponse.StatusCode}");
    }

    private UpdateCheckResult EvaluateFeed(string json, SelfUpdateVersion currentVersion, SelfUpdateState state, bool fromCache, bool statePersisted)
    {
        UpdateRelease? release;
        try
        {
            release = SelfUpdateService.ParseLatestRelease(json, currentVersion, _options.Channel);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, null, $"更新元数据解析失败：{ex.Message}", fromCache, StatePersisted: statePersisted);
        }
        return EvaluateRelease(release, currentVersion, state, fromCache, usedFallback: false, statePersisted);
    }

    private UpdateCheckResult EvaluateRelease(UpdateRelease? release, SelfUpdateVersion currentVersion, SelfUpdateState state, bool fromCache, bool usedFallback, bool statePersisted = true)
    {
        if (release is null || !IsReleaseNewerForChannel(release, currentVersion, _options.Channel))
        {
            Trace.TraceInformation("Abyss 更新检查：status=UpToDate version={0} fromCache={1} fallback={2} persisted={3}", FormatVersionIdentity(currentVersion), fromCache, usedFallback, statePersisted);
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, "已是最新版本。", fromCache, usedFallback, statePersisted);
        }
        if (string.Equals(state.SkippedVersion, release.VersionText, StringComparison.OrdinalIgnoreCase))
        {
            Trace.TraceInformation("Abyss 更新检查：status=Skipped current={0} version={1} asset={2} fromCache={3} fallback={4} persisted={5}", FormatVersionIdentity(currentVersion), release.VersionText, release.AssetName, fromCache, usedFallback, statePersisted);
            return new UpdateCheckResult(UpdateCheckStatus.Skipped, release, $"已跳过版本 v{release.VersionText}。", fromCache, usedFallback, statePersisted);
        }
        Trace.TraceInformation("Abyss 更新检查：status=UpdateAvailable current={0} version={1} asset={2} fromCache={3} fallback={4} persisted={5}", FormatVersionIdentity(currentVersion), release.VersionText, release.AssetName, fromCache, usedFallback, statePersisted);
        return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, release, $"发现新版本 v{release.VersionText}。", fromCache, usedFallback, statePersisted);
    }

    private static string FormatVersionIdentity(SelfUpdateVersion version)
    {
        return string.IsNullOrEmpty(version.BuildMetadata) ? version.ToNormalizedString() : version.ToNormalizedString() + "+" + version.BuildMetadata;
    }

    private static bool IsReleaseNewerForChannel(UpdateRelease release, SelfUpdateVersion currentVersion, SelfUpdateChannel channel)
    {
        SelfUpdateVersion? candidate = SelfUpdateService.ParseSemanticVersion(release.VersionText);
        if (candidate is null || candidate.CompareTo(currentVersion) <= 0)
        {
            return false;
        }
        return channel == SelfUpdateChannel.Preview || (!release.IsPrerelease && candidate.Prerelease is null);
    }

    private bool IsCachedWebsiteForCurrentChannel(SelfUpdateCachedRelease? cached, UpdateRelease release)
    {
        if (cached is null || !string.Equals(cached.Channel, _options.Channel.ToString(), StringComparison.Ordinal))
        {
            return false;
        }
        return _options.Channel == SelfUpdateChannel.Preview || (!cached.IsPrerelease && !release.IsPrerelease);
    }

    private UpdateCheckResult RecordFailure(SelfUpdateState state, long revision, string message, DateTimeOffset now)
    {
        state.ConsecutiveFailures = Math.Min(state.ConsecutiveFailures + 1, 20);
        state.NextCheckAt = null;
        state.LastFailureMessage = message;
        SelfUpdateStateUpdateResult commit = TryCommitCheckState(state, revision, out _);
        if (commit == SelfUpdateStateUpdateResult.RevisionChanged)
        {
            return SupersededResult();
        }
        return new UpdateCheckResult(UpdateCheckStatus.Failed, null, message, StatePersisted: commit == SelfUpdateStateUpdateResult.Committed);
    }

    private SelfUpdateStateUpdateResult TryCommitCheckState(SelfUpdateState local, long expectedRevision, out SelfUpdateState committed)
    {
        SelfUpdateStateUpdateResult outcome = _states.TryUpdate(expectedRevision, current =>
        {
            current.ETag = local.ETag;
            current.LastFeedJson = local.LastFeedJson;
            current.CacheSource = local.CacheSource;
            current.CachedWebsiteRelease = local.CachedWebsiteRelease;
            current.FallbackETag = local.FallbackETag;
            current.NextCheckAt = local.NextCheckAt;
            current.ConsecutiveFailures = local.ConsecutiveFailures;
            current.LastFailureMessage = local.LastFailureMessage;
        }, out committed);
        if (outcome == SelfUpdateStateUpdateResult.PersistFailed)
        {
            Trace.TraceWarning("Abyss 更新检查：检查状态未能写入 {0}，本次结果仍可使用，但缓存、退避或跳过设置未保存。", _states.Path);
        }
        return outcome;
    }

    private static UpdateCheckResult SupersededResult()
    {
        return new UpdateCheckResult(UpdateCheckStatus.Superseded, null, "更新检查结果已被新的设置取代。");
    }

    private static SelfUpdateCachedRelease ToCachedRelease(UpdateRelease release, SelfUpdateChannel channel)
    {
        return new SelfUpdateCachedRelease
        {
            VersionText = release.VersionText,
            TagName = release.TagName,
            Title = release.Title,
            Notes = release.Notes,
            ReleaseUrl = release.ReleaseUrl,
            AssetName = release.AssetName,
            DownloadUrl = release.DownloadUrl.AbsoluteUri,
            AssetSize = release.AssetSize,
            Sha256 = release.Sha256,
            IsPrerelease = release.IsPrerelease,
            Channel = channel.ToString(),
        };
    }

    private static UpdateRelease? ToUpdateRelease(SelfUpdateCachedRelease? cached)
    {
        if (cached is null)
        {
            return null;
        }
        SelfUpdateVersion? version = SelfUpdateService.ParseSemanticVersion(cached.VersionText);
        if (version is null
            || SelfUpdateService.GetUpdateAssetPriority(cached.AssetName) < 0
            || cached.AssetSize <= 16 * 1024
            || !Uri.TryCreate(cached.DownloadUrl, UriKind.Absolute, out Uri? downloadUri)
            || downloadUri.Scheme != Uri.UriSchemeHttps
            || cached.Sha256.Length != 64
            || !cached.Sha256.All(Uri.IsHexDigit))
        {
            return null;
        }
        return new UpdateRelease(version.ToVersion(), cached.VersionText, cached.TagName, cached.Title, cached.Notes, cached.ReleaseUrl, cached.AssetName, downloadUri, cached.AssetSize, cached.Sha256)
        {
            IsPrerelease = cached.IsPrerelease,
        };
    }

    public bool SkipVersion(UpdateRelease release)
    {
        SelfUpdateStateUpdateResult outcome = _states.TryMutate(state => state.SkippedVersion = release.VersionText, out _);
        if (outcome == SelfUpdateStateUpdateResult.PersistFailed)
        {
            Trace.TraceWarning("Abyss 更新设置：跳过版本 v{0} 未能保存到 {1}。", release.VersionText, _states.Path);
        }
        return outcome == SelfUpdateStateUpdateResult.Committed;
    }

    public bool SetPreviewChannel(bool enabled)
    {
        SelfUpdateStateUpdateResult outcome = _states.TryMutate(state =>
        {
            if (state.PreviewChannel != enabled)
            {
                state.PreviewChannel = enabled;
                state.ETag = null;
                state.LastFeedJson = null;
                state.CacheSource = null;
                state.CachedWebsiteRelease = null;
                state.FallbackETag = null;
                state.LastFailureMessage = null;
                state.NextCheckAt = null;
                state.ConsecutiveFailures = 0;
                state.SkippedVersion = null;
            }
            return enabled;
        }, out _);
        if (outcome == SelfUpdateStateUpdateResult.PersistFailed)
        {
            Trace.TraceWarning("Abyss 更新设置：更新通道未能保存到 {0}。", _states.Path);
        }
        return outcome == SelfUpdateStateUpdateResult.Committed;
    }

    public async Task<IReadOnlyList<MirrorSpeedResult>> BenchmarkMirrorsAsync(UpdateRelease release, CancellationToken cancellationToken = default)
    {
        Task<MirrorSpeedResult>[] tasks = _options.Mirrors.Select(mirror => ProbeMirrorAsync(mirror, release, cancellationToken)).ToArray();
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<MirrorSpeedResult> ProbeMirrorAsync(MirrorEndpoint mirror, UpdateRelease release, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        int probeSize = (int)Math.Min(ProbeBytes, release.AssetSize);
        if (probeSize < 2)
        {
            return new MirrorSpeedResult(mirror, false, 0, 0, stopwatch.Elapsed, "资产过小");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.MirrorProbeTimeout);
        try
        {
            Uri uri = SelfUpdateService.GetMirrorUrl(mirror, release);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(0, probeSize - 1);
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent && response.StatusCode != HttpStatusCode.OK)
            {
                return new MirrorSpeedResult(mirror, false, 0, 0, stopwatch.Elapsed, $"HTTP {(int)response.StatusCode}");
            }
            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            byte[] buffer = new byte[probeSize];
            int total = 0;
            while (total < probeSize)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total, probeSize - total), timeout.Token).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }
                total += read;
            }
            stopwatch.Stop();
            if (total != probeSize || buffer[0] != (byte)'M' || buffer[1] != (byte)'Z')
            {
                return new MirrorSpeedResult(mirror, false, 0, total, stopwatch.Elapsed, total != probeSize ? "探测数据不完整" : "返回内容不是有效 EXE");
            }
            double speed = total / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
            return new MirrorSpeedResult(mirror, true, speed, total, stopwatch.Elapsed, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new MirrorSpeedResult(mirror, false, 0, 0, stopwatch.Elapsed, "测速超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            stopwatch.Stop();
            return new MirrorSpeedResult(mirror, false, 0, 0, stopwatch.Elapsed, ex.Message);
        }
    }

    public async Task<string> DownloadUpdateAsync(UpdateRelease release, IReadOnlyList<MirrorSpeedResult> benchmark, IProgress<SelfUpdateProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var candidates = benchmark.Where(x => x.Success).OrderByDescending(x => x.BytesPerSecond).ToList();
        if (candidates.Count == 0)
        {
            throw new SelfUpdateException("所有更新镜像均不可用或测速超时。");
        }
        string fileName = Path.GetFileName(release.AssetName);
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new SelfUpdateException("更新资产名称无效。");
        }
        bool customRoot = !string.IsNullOrWhiteSpace(_options.DownloadRoot);
        bool rootExisted = customRoot && Directory.Exists(_options.DownloadRoot);
        string root = customRoot ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(_options.DownloadRoot!)) : _storage.CreateUpdateDirectory();
        if (!rootExisted)
        {
            Directory.CreateDirectory(root);
        }
        bool deleteRootOnFailure = !customRoot || !rootExisted;
        string destination = Path.Combine(root, fileName);
        string temp = destination + ".download";
        bool completed = false;
        var failures = new List<string>();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        session.CancelAfter(_options.DownloadSessionTimeout);
        try
        {
            foreach (MirrorSpeedResult candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (session.IsCancellationRequested)
                {
                    failures.Add("下载总时限已到");
                    break;
                }
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                    Uri uri = SelfUpdateService.GetMirrorUrl(candidate.Mirror, release);
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                    attempt.CancelAfter(_options.DownloadAttemptTimeout);
                    using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                    }
                    long? contentLength = response.Content.Headers.ContentLength;
                    if (response.StatusCode == HttpStatusCode.OK && contentLength is > 0 && contentLength != release.AssetSize)
                    {
                        throw new IOException($"文件大小不符：{contentLength} / {release.AssetSize}");
                    }
                    await using Stream input = await response.Content.ReadAsStreamAsync(attempt.Token).ConfigureAwait(false);
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true))
                    {
                        byte[] buffer = new byte[131072];
                        long total = 0;
                        long lastReport = 0;
                        var stopwatch = Stopwatch.StartNew();
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
                        while (true)
                        {
                            idle.CancelAfter(_options.DownloadIdleTimeout);
                            int read;
                            try
                            {
                                read = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!attempt.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                            {
                                throw new TimeoutException($"镜像在 {_options.DownloadIdleTimeout.TotalSeconds:0} 秒内没有返回新数据。");
                            }
                            if (read <= 0)
                            {
                                break;
                            }
                            total += read;
                            if (total > release.AssetSize)
                            {
                                throw new IOException("下载内容超过发布清单声明的文件大小。");
                            }
                            await output.WriteAsync(buffer.AsMemory(0, read), attempt.Token).ConfigureAwait(false);
                            if (total - lastReport >= 262144 || total == release.AssetSize)
                            {
                                lastReport = total;
                                int percent = (int)Math.Clamp(total * 100 / Math.Max(release.AssetSize, 1), 0, 100);
                                double speed = total / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
                                progress?.Report(new SelfUpdateProgress(SelfUpdateStage.Downloading, percent, $"正在从 {candidate.Mirror.Name} 下载更新…", $"{SelfUpdateService.FormatBytes(total)} / {SelfUpdateService.FormatBytes(release.AssetSize)} · {SelfUpdateService.FormatSpeed(speed)}"));
                            }
                        }
                        await output.FlushAsync(attempt.Token).ConfigureAwait(false);
                        output.Flush(flushToDisk: true);
                        if (total != release.AssetSize)
                        {
                            throw new IOException($"下载不完整：{total} / {release.AssetSize}");
                        }
                    }
                    progress?.Report(new SelfUpdateProgress(SelfUpdateStage.Verifying, 99, "下载完成，正在校验 SHA-256…", candidate.Mirror.Name));
                    string actualHash;
                    await using (var stream = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true))
                    {
                        actualHash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, attempt.Token).ConfigureAwait(false)).ToLowerInvariant();
                    }
                    if (!string.Equals(actualHash, release.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException($"SHA-256 校验失败：{actualHash}");
                    }
                    File.Move(temp, destination, overwrite: true);
                    completed = true;
                    progress?.Report(new SelfUpdateProgress(SelfUpdateStage.Verifying, 100, "更新包校验通过，准备备份并替换安装器…", candidate.Mirror.Name));
                    return destination;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (session.IsCancellationRequested)
                {
                    failures.Add($"{candidate.Mirror.Name}: 下载会话超时");
                    TryDeleteFile(temp);
                    break;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
                {
                    failures.Add($"{candidate.Mirror.Name}: {ex.Message}");
                    TryDeleteFile(temp);
                }
            }
            throw new SelfUpdateException("所有镜像下载或校验均失败：" + string.Join("；", failures));
        }
        finally
        {
            if (!completed)
            {
                TryDeleteFile(temp);
                if (deleteRootOnFailure)
                {
                    try
                    {
                        if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
                        {
                            Directory.Delete(root);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
    }

    public bool DiscardDownloadedUpdate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(_options.DownloadRoot))
        {
            return _storage.TryDeleteDownloadedFile(path);
        }
        try
        {
            string full = Path.GetFullPath(path);
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_options.DownloadRoot));
            if (!string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (File.Exists(full))
            {
                File.Delete(full);
            }
            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
            {
                Directory.Delete(root);
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _checkGate.Dispose();
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }
    }
}
