using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class SelfUpdateClientTests
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task Download_fails_over_after_hanging_mirror_idle_timeout()
    {
        using var temp = new TempDirectory();
        byte[] payload = MakePayload(300_000);
        UpdateRelease release = MakeRelease(payload);
        string root = temp.Combine("download-" + Guid.NewGuid().ToString("N"));
        using var handler = new ScriptedHandler(request =>
        {
            if (request.RequestUri!.Host == "hang.test")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream(Encoding.UTF8.GetBytes("MZ-partial"))) };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        });
        using var client = new SelfUpdateClient(new SelfUpdateOptions
        {
            DownloadRoot = root,
            DownloadIdleTimeout = TimeSpan.FromMilliseconds(120),
            DownloadAttemptTimeout = TimeSpan.FromSeconds(5),
            DownloadSessionTimeout = TimeSpan.FromSeconds(10),
        }, handler);
        var benchmark = new[]
        {
            new MirrorSpeedResult(new MirrorEndpoint("hanging", "https://hang.test/"), true, 9_000_000, 1, TimeSpan.FromMilliseconds(1), null),
            new MirrorSpeedResult(new MirrorEndpoint("good", "https://good.test/"), true, 100_000, 1, TimeSpan.FromMilliseconds(1), null),
        };
        var stopwatch = Stopwatch.StartNew();
        string path = await client.DownloadUpdateAsync(release, benchmark);
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"故障转移耗时过长：{stopwatch.Elapsed}");
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(release.Sha256, InstallerUpdateTransaction.ComputeSha256(path));
    }

    [Fact]
    public async Task Slow_steady_download_is_not_killed_by_idle_timeout()
    {
        using var temp = new TempDirectory();
        byte[] payload = MakePayload(16 * 1024);
        UpdateRelease release = MakeRelease(payload);
        string root = temp.Combine("slow-" + Guid.NewGuid().ToString("N"));
        using var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new DripStream(payload, 1024, TimeSpan.FromMilliseconds(30))) });
        using var client = new SelfUpdateClient(new SelfUpdateOptions
        {
            DownloadRoot = root,
            DownloadIdleTimeout = TimeSpan.FromMilliseconds(150),
            DownloadAttemptTimeout = TimeSpan.FromSeconds(5),
            DownloadSessionTimeout = TimeSpan.FromSeconds(10),
        }, handler);
        var benchmark = new[] { new MirrorSpeedResult(new MirrorEndpoint("slow", "https://slow.test/"), true, 1, 1, TimeSpan.FromMilliseconds(1), null) };
        string path = await client.DownloadUpdateAsync(release, benchmark);
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Hash_failure_discards_partial_download_and_created_root()
    {
        using var temp = new TempDirectory();
        byte[] served = MakePayload(80_000);
        byte[] expected = MakePayload(80_000);
        expected[0] ^= 0xFF;
        UpdateRelease release = MakeRelease(expected);
        string root = temp.Combine("badhash-" + Guid.NewGuid().ToString("N"));
        using var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served) });
        using var client = new SelfUpdateClient(new SelfUpdateOptions { DownloadRoot = root }, handler);
        var benchmark = new[] { new MirrorSpeedResult(new MirrorEndpoint("badhash", "https://badhash.test/"), true, 1, 1, TimeSpan.FromMilliseconds(1), null) };
        SelfUpdateException error = await Assert.ThrowsAsync<SelfUpdateException>(() => client.DownloadUpdateAsync(release, benchmark));
        Assert.Contains("SHA-256", error.Message);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task User_cancel_discards_partial_download_and_created_root()
    {
        using var temp = new TempDirectory();
        byte[] payload = MakePayload(200_000);
        UpdateRelease release = MakeRelease(payload);
        string root = temp.Combine("cancel-" + Guid.NewGuid().ToString("N"));
        using var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream(Encoding.UTF8.GetBytes("MZ-cancel"))) });
        using var client = new SelfUpdateClient(new SelfUpdateOptions
        {
            DownloadRoot = root,
            DownloadIdleTimeout = TimeSpan.FromSeconds(5),
            DownloadAttemptTimeout = TimeSpan.FromSeconds(30),
            DownloadSessionTimeout = TimeSpan.FromSeconds(60),
        }, handler);
        var benchmark = new[] { new MirrorSpeedResult(new MirrorEndpoint("hanging", "https://hang.test/"), true, 1, 1, TimeSpan.FromMilliseconds(1), null) };
        using var cancel = new CancellationTokenSource();
        Task<string> download = client.DownloadUpdateAsync(release, benchmark, cancellationToken: cancel.Token);
        await Task.Delay(120);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task Failed_check_is_not_hard_cached_across_restart_but_success_is_cached()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        int apiRequests = 0;
        string mode = "denied";
        using var handler = new ScriptedHandler(request =>
        {
            bool isApi = request.RequestUri!.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);
            if (mode == "denied")
            {
                if (isApi)
                {
                    Interlocked.Increment(ref apiRequests);
                }
                var denied = new HttpResponseMessage(HttpStatusCode.Forbidden);
                denied.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(30));
                return denied;
            }
            if (!isApi)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            Interlocked.Increment(ref apiRequests);
            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed("v1.2.1", false), Encoding.UTF8, "application/json") };
            ok.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
            return ok;
        });
        string statePath = temp.Combine("state.json");
        var options = new SelfUpdateOptions { StateFilePath = statePath, UtcNow = () => now };
        SelfUpdateVersion current = SelfUpdateService.ParseSemanticVersion("1.2.0")!;
        using (var firstClient = new SelfUpdateClient(options, handler))
        {
            UpdateCheckResult first = await firstClient.CheckForUpdateAsync(current);
            Assert.Equal(UpdateCheckStatus.Failed, first.Status);
            Assert.False(first.FromCache);
            Assert.Equal(1, apiRequests);
        }
        SelfUpdateState failedState = new SelfUpdateStateStore(statePath).Load();
        Assert.Null(failedState.NextCheckAt);
        Assert.Equal(1, failedState.ConsecutiveFailures);
        Assert.False(string.IsNullOrWhiteSpace(failedState.LastFailureMessage));

        mode = "ok";
        using var restartedClient = new SelfUpdateClient(options, handler);
        UpdateCheckResult afterRestart = await restartedClient.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, afterRestart.Status);
        Assert.Equal("1.2.1", afterRestart.Release!.VersionText);
        Assert.False(afterRestart.FromCache);
        Assert.Equal(2, apiRequests);
        UpdateCheckResult cachedSuccess = await restartedClient.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, cachedSuccess.Status);
        Assert.True(cachedSuccess.FromCache);
        Assert.Equal(2, apiRequests);
    }

    [Fact]
    public async Task Legacy_persisted_failure_backoff_is_ignored_after_upgrade()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string statePath = temp.Combine("state.json");
        var store = new SelfUpdateStateStore(statePath);
        store.Save(new SelfUpdateState
        {
            ConsecutiveFailures = 3,
            NextCheckAt = now.AddHours(6),
            LastFailureMessage = "legacy HTTP 403",
            LastFeedJson = Feed("v9.9.9", false),
        });
        int requests = 0;
        using var handler = new ScriptedHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed("v1.2.1", false), Encoding.UTF8, "application/json") };
        });
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath, UtcNow = () => now }, handler);
        UpdateCheckResult result = await client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.0")!);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.2.1", result.Release!.VersionText);
        Assert.False(result.FromCache);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task Rate_limited_api_falls_back_to_official_atom_release_page_and_asset_digest()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        int apiRequests = 0;
        int atomRequests = 0;
        int tagRequests = 0;
        int assetPageRequests = 0;
        int headRequests = 0;
        string? conditionalAtom = null;
        const string assetName = "Abyss.exe";
        const long assetSize = 18_300_000;
        using var handler = new ScriptedHandler(request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                apiRequests++;
                var denied = new HttpResponseMessage(HttpStatusCode.Forbidden);
                denied.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(30));
                return denied;
            }
            if (request.Method == HttpMethod.Head)
            {
                headRequests++;
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = assetSize;
                return head;
            }
            if (uri.AbsolutePath.Equals("/marui939/Abyss-Installer/releases.atom", StringComparison.Ordinal))
            {
                atomRequests++;
                conditionalAtom = request.Headers.IfNoneMatch.ToString();
                if (atomRequests > 1 && conditionalAtom.Contains("atom-etag", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                }
                var atom = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Atom("v1.2.2", "<h2>修复内容</h2><p>稳定性改进 &amp; 校验</p>"), Encoding.UTF8, "application/atom+xml") };
                atom.Headers.ETag = new EntityTagHeaderValue("\"atom-etag\"");
                return atom;
            }
            if (uri.AbsolutePath.EndsWith("/releases/tag/v1.2.2", StringComparison.Ordinal))
            {
                tagRequests++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"<html>/marui939/Abyss-Installer/releases/tag/v1.2.2 /marui939/Abyss-Installer/releases/expanded_assets/v1.2.2</html>") };
            }
            if (uri.AbsolutePath.EndsWith("/releases/expanded_assets/v1.2.2", StringComparison.Ordinal))
            {
                assetPageRequests++;
                string rows = AssetRow("v1.2.2", "Abyss-Installer-1.2.2-win-x64.exe", Digest)
                    + AssetRow("v1.2.2", "Abyss.zip", Digest)
                    + AssetRow("v1.2.2", assetName, Digest);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rows) };
            }
            throw new InvalidOperationException($"Unexpected URL: {uri}");
        });
        var options = new SelfUpdateOptions { StateFilePath = temp.Combine("state.json"), UtcNow = () => now };
        using var client = new SelfUpdateClient(options, handler);
        SelfUpdateVersion current = SelfUpdateService.ParseSemanticVersion("1.2.0")!;
        UpdateCheckResult result = await client.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.True(result.UsedFallback);
        Assert.False(result.FromCache);
        Assert.Equal("1.2.2", result.Release!.VersionText);
        Assert.Equal("v1.2.2", result.Release.TagName);
        Assert.Equal(assetName, result.Release.AssetName);
        Assert.Equal(assetSize, result.Release.AssetSize);
        Assert.Equal(Digest, result.Release.Sha256);
        Assert.Equal("https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/" + assetName, result.Release.DownloadUrl.AbsoluteUri);
        Assert.Contains("修复内容", result.Release.Notes);
        Assert.Contains("稳定性改进 & 校验", result.Release.Notes);
        Assert.Equal((1, 1, 1, 1, 1), (apiRequests, atomRequests, tagRequests, assetPageRequests, headRequests));

        UpdateCheckResult cached = await client.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, cached.Status);
        Assert.True(cached.FromCache);
        Assert.True(cached.UsedFallback);
        Assert.Equal((1, 1, 1, 1, 1), (apiRequests, atomRequests, tagRequests, assetPageRequests, headRequests));

        UpdateCheckResult atCachedVersion = await client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.2")!);
        Assert.Equal(UpdateCheckStatus.UpToDate, atCachedVersion.Status);
        Assert.True(atCachedVersion.FromCache);
        Assert.True(atCachedVersion.UsedFallback);
        Assert.Null(atCachedVersion.Release);
        UpdateCheckResult aboveCachedVersion = await client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.3")!);
        Assert.Equal(UpdateCheckStatus.UpToDate, aboveCachedVersion.Status);
        Assert.Null(aboveCachedVersion.Release);
        Assert.Equal((1, 1, 1, 1, 1), (apiRequests, atomRequests, tagRequests, assetPageRequests, headRequests));

        now += TimeSpan.FromHours(7);
        UpdateCheckResult revalidated = await client.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, revalidated.Status);
        Assert.Equal("1.2.2", revalidated.Release!.VersionText);
        Assert.Equal(2, atomRequests);
        Assert.Equal(1, tagRequests);
        Assert.Equal(1, headRequests);

        now += TimeSpan.FromHours(7);
        UpdateCheckResult notModifiedAtCachedVersion = await client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.2")!);
        Assert.Equal(UpdateCheckStatus.UpToDate, notModifiedAtCachedVersion.Status);
        Assert.True(notModifiedAtCachedVersion.FromCache);
        Assert.Null(notModifiedAtCachedVersion.Release);
        Assert.Equal(3, atomRequests);
        Assert.Equal(1, tagRequests);
        Assert.Equal(1, headRequests);
    }

    [Fact]
    public async Task Fallback_respects_official_prerelease_label_for_stable_and_preview_channels()
    {
        using var temp = new TempDirectory();
        int headRequests = 0;
        const string tag = "v1.3.0";
        const string assetName = "Abyss-Installer-1.3.0-win-x64.exe";
        using var handler = new ScriptedHandler(request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (request.Method == HttpMethod.Head)
            {
                headRequests++;
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = 19_000_000;
                return head;
            }
            if (uri.AbsolutePath.Equals("/marui939/Abyss-Installer/releases.atom", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Atom(tag, "<p>预览构建</p>"), Encoding.UTF8, "application/atom+xml") };
            }
            if (uri.AbsolutePath.EndsWith($"/releases/tag/{tag}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"<html>/marui939/Abyss-Installer/releases/expanded_assets/{tag}<span class=\"Label Label--warning Label--large\">Pre-release</span></html>") };
            }
            if (uri.AbsolutePath.EndsWith($"/releases/expanded_assets/{tag}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AssetRow(tag, assetName, Digest)) };
            }
            throw new InvalidOperationException($"Unexpected URL: {uri}");
        });
        SelfUpdateVersion current = SelfUpdateService.ParseSemanticVersion("1.2.0")!;
        using var stable = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = temp.Combine("stable.json"), Channel = SelfUpdateChannel.Stable }, handler);
        UpdateCheckResult stableResult = await stable.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.UpToDate, stableResult.Status);
        Assert.True(stableResult.UsedFallback);
        Assert.Equal(0, headRequests);

        using var preview = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = temp.Combine("preview.json"), Channel = SelfUpdateChannel.Preview }, handler);
        UpdateCheckResult previewResult = await preview.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, previewResult.Status);
        Assert.True(previewResult.UsedFallback);
        Assert.True(previewResult.Release!.IsPrerelease);
        Assert.Equal("1.3.0", previewResult.Release.VersionText);
        Assert.Equal(1, headRequests);
    }

    [Fact]
    public async Task Conditional_request_uses_etag_and_parses_not_modified_from_cache()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        int requests = 0;
        string? conditionalHeader = null;
        using var handler = new ScriptedHandler(request =>
        {
            requests++;
            string? seen = request.Headers.IfNoneMatch.ToString();
            if (requests == 1)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed("v1.2.1", false), Encoding.UTF8, "application/json") };
                ok.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
                return ok;
            }
            conditionalHeader = seen;
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = temp.Combine("state.json"), UtcNow = () => now }, handler);
        SelfUpdateVersion current = SelfUpdateService.ParseSemanticVersion("1.2.0")!;
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, (await client.CheckForUpdateAsync(current)).Status);
        now += TimeSpan.FromHours(7);
        UpdateCheckResult after304 = await client.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, after304.Status);
        Assert.Equal("1.2.1", after304.Release!.VersionText);
        Assert.Equal(2, requests);
        Assert.Contains("etag-1", conditionalHeader);
    }

    [Fact]
    public async Task Skipped_version_stays_hidden_until_a_newer_version_arrives()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string version = "v1.2.1";
        using var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed(version, false), Encoding.UTF8, "application/json") });
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = temp.Combine("state.json"), UtcNow = () => now }, handler);
        SelfUpdateVersion current = SelfUpdateService.ParseSemanticVersion("1.2.0")!;
        UpdateCheckResult first = await client.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, first.Status);
        client.SkipVersion(first.Release!);
        now += TimeSpan.FromHours(7);
        UpdateCheckResult skipped = await client.CheckForUpdateAsync(current);
        Assert.Equal(UpdateCheckStatus.Skipped, skipped.Status);
        version = "v1.2.2";
        UpdateCheckResult newer = await client.CheckForUpdateAsync(current, ignoreCache: true);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, newer.Status);
        Assert.Equal("1.2.2", newer.Release!.VersionText);
    }

    [Fact]
    public async Task Channel_change_during_check_wins_and_stale_success_is_superseded()
    {
        using var temp = new TempDirectory();
        string statePath = temp.Combine("state.json");
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AsyncHandler(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                requestStarted.TrySetResult();
                await releaseResponse.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed("v1.2.2", false), Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });
        var options = new SelfUpdateOptions { StateFilePath = statePath, UtcNow = () => now, Channel = SelfUpdateChannel.Stable };
        using var client = new SelfUpdateClient(options, handler);
        Task<UpdateCheckResult> pending = client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.0")!);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        client.SetPreviewChannel(true);
        var store = new SelfUpdateStateStore(statePath);
        Assert.True(store.Load().PreviewChannel);
        Assert.Equal(1, store.Load().Revision);
        releaseResponse.TrySetResult();

        UpdateCheckResult stale = await pending;
        Assert.Equal(UpdateCheckStatus.Superseded, stale.Status);
        SelfUpdateState final = store.Load();
        Assert.True(final.PreviewChannel);
        Assert.Equal(1, final.Revision);
        Assert.Null(final.LastFeedJson);
        Assert.Null(final.ETag);
    }

    [Fact]
    public async Task Channel_change_during_check_prevents_stale_failure_from_being_recorded()
    {
        using var temp = new TempDirectory();
        string statePath = temp.Combine("state.json");
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AsyncHandler(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                requestStarted.TrySetResult();
                await releaseResponse.Task.WaitAsync(cancellationToken);
            }
            throw new HttpRequestException("offline");
        });
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath }, handler);
        Task<UpdateCheckResult> pending = client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.0")!);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        client.SetPreviewChannel(true);
        releaseResponse.TrySetResult();

        UpdateCheckResult stale = await pending;
        Assert.Equal(UpdateCheckStatus.Superseded, stale.Status);
        SelfUpdateState final = new SelfUpdateStateStore(statePath).Load();
        Assert.True(final.PreviewChannel);
        Assert.Equal(0, final.ConsecutiveFailures);
        Assert.Null(final.LastFailureMessage);
        Assert.Equal(1, final.Revision);
    }

    [Fact]
    public void Store_rejects_update_computed_from_stale_revision()
    {
        using var temp = new TempDirectory();
        var store = new SelfUpdateStateStore(temp.Combine("state.json"));
        SelfUpdateState initial = store.Load();
        store.Update(state => state.PreviewChannel = true);

        SelfUpdateStateUpdateResult result = store.TryUpdate(initial.Revision, state => state.LastFailureMessage = "stale", out SelfUpdateState committed);

        Assert.Equal(SelfUpdateStateUpdateResult.RevisionChanged, result);
        Assert.True(committed.PreviewChannel);
        Assert.Null(committed.LastFailureMessage);
        Assert.Null(store.Load().LastFailureMessage);
    }

    [Fact]
    public async Task Channel_switch_clears_skipped_version_and_resets_cache()
    {
        using var temp = new TempDirectory();
        string statePath = temp.Combine("state.json");
        using var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed("v1.2.2", false), Encoding.UTF8, "application/json") });
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath }, handler);
        SelfUpdateVersion current = SelfUpdateService.ParseSemanticVersion("1.2.0")!;
        UpdateCheckResult first = await client.CheckForUpdateAsync(current);
        client.SkipVersion(first.Release!);
        Assert.Equal("1.2.2", new SelfUpdateStateStore(statePath).Load().SkippedVersion);

        client.SetPreviewChannel(true);

        SelfUpdateState final = new SelfUpdateStateStore(statePath).Load();
        Assert.True(final.PreviewChannel);
        Assert.Null(final.SkippedVersion);
        Assert.Null(final.LastFeedJson);
        Assert.Null(final.NextCheckAt);
    }

    [Fact]
    public async Task Website_cache_from_another_channel_is_rejected_and_refetched()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        int atomRequests = 0;
        var atomConditionals = new List<string>();
        const string tag = "v1.3.0-beta.1";
        using var handler = new ScriptedHandler(request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = 19_000_000;
                return head;
            }
            if (uri.AbsolutePath.Equals("/marui939/Abyss-Installer/releases.atom", StringComparison.Ordinal))
            {
                atomRequests++;
                atomConditionals.Add(request.Headers.IfNoneMatch.ToString());
                var atom = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Atom(tag, "<p>预览构建</p>"), Encoding.UTF8, "application/atom+xml") };
                atom.Headers.ETag = new EntityTagHeaderValue("\"preview-atom\"");
                return atom;
            }
            if (uri.AbsolutePath.EndsWith($"/releases/tag/{tag}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"<html>/marui939/Abyss-Installer/releases/expanded_assets/{tag}<span class=\"Label Label--warning Label--large\">Pre-release</span></html>") };
            }
            if (uri.AbsolutePath.EndsWith($"/releases/expanded_assets/{tag}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AssetRow(tag, "Abyss.exe", Digest)) };
            }
            throw new InvalidOperationException($"Unexpected URL: {uri}");
        });
        string statePath = temp.Combine("shared-state.json");
        SelfUpdateVersion current = SelfUpdateService.ParseSemanticVersion("1.2.0")!;
        using (var preview = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath, UtcNow = () => now, Channel = SelfUpdateChannel.Preview }, handler))
        {
            UpdateCheckResult previewResult = await preview.CheckForUpdateAsync(current);
            Assert.Equal(UpdateCheckStatus.UpdateAvailable, previewResult.Status);
            Assert.True(previewResult.Release!.IsPrerelease);
            Assert.Equal("Preview", new SelfUpdateStateStore(statePath).Load().CachedWebsiteRelease!.Channel);
        }

        using (var stable = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath, UtcNow = () => now, Channel = SelfUpdateChannel.Stable }, handler))
        {
            UpdateCheckResult stableResult = await stable.CheckForUpdateAsync(current);
            Assert.Equal(UpdateCheckStatus.UpToDate, stableResult.Status);
            Assert.True(stableResult.UsedFallback);
            Assert.False(stableResult.FromCache);
            Assert.Null(stableResult.Release);
        }
        Assert.Equal(2, atomRequests);
        Assert.All(atomConditionals, value => Assert.DoesNotContain("preview-atom", value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Legacy_website_cache_without_channel_is_revalidated_instead_of_trusted()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string statePath = temp.Combine("legacy-state.json");
        new SelfUpdateStateStore(statePath).Save(new SelfUpdateState
        {
            CacheSource = "website",
            NextCheckAt = now.AddHours(6),
            CachedWebsiteRelease = new SelfUpdateCachedRelease
            {
                VersionText = "1.2.2",
                TagName = "v1.2.2",
                Title = "旧缓存",
                ReleaseUrl = "https://github.com/marui939/Abyss-Installer/releases/tag/v1.2.2",
                AssetName = "Abyss.exe",
                DownloadUrl = "https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/Abyss.exe",
                AssetSize = 18_000_000,
                Sha256 = Digest,
            },
        });
        int requests = 0;
        using var handler = new ScriptedHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed("v1.2.3", false), Encoding.UTF8, "application/json") };
        });
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath, UtcNow = () => now }, handler);
        UpdateCheckResult result = await client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.2")!);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.2.3", result.Release!.VersionText);
        Assert.False(result.FromCache);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task Persistence_failure_is_reported_without_hiding_the_update_result()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string statePath = temp.Combine("state-is-a-directory");
        Directory.CreateDirectory(statePath);
        using var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed("v1.2.2", false), Encoding.UTF8, "application/json") });
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath, UtcNow = () => now }, handler);
        UpdateCheckResult result = await client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.0")!);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.2.2", result.Release!.VersionText);
        Assert.False(result.StatePersisted);
        Assert.False(client.SkipVersion(result.Release));
        Assert.False(client.SetPreviewChannel(true));
        Assert.False(new SelfUpdateStateStore(statePath).Save(new SelfUpdateState()));
        Assert.Equal(0, new SelfUpdateStateStore(statePath).Load().Revision);
        Assert.Empty(Directory.EnumerateFiles(temp.Path));
    }

    [Fact]
    public async Task Concurrent_state_mutations_keep_every_revision_and_field()
    {
        using var temp = new TempDirectory();
        string statePath = temp.Combine("state.json");
        var stores = Enumerable.Range(0, 8).Select(_ => new SelfUpdateStateStore(statePath)).ToArray();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() =>
        {
            SelfUpdateStateUpdateResult outcome = stores[i % stores.Length].TryMutate(state =>
            {
                state.ConsecutiveFailures++;
                state.LastFailureMessage = "writer-" + i;
                return state.ConsecutiveFailures;
            }, out _);
            Assert.Equal(SelfUpdateStateUpdateResult.Committed, outcome);
        })));
        SelfUpdateState final = new SelfUpdateStateStore(statePath).Load();
        Assert.Equal(40, final.Revision);
        Assert.Equal(40, final.ConsecutiveFailures);
        Assert.StartsWith("writer-", final.LastFailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cross_process_lock_blocks_state_mutation_until_the_other_process_releases_it()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var temp = new TempDirectory();
        string statePath = temp.Combine("state.json");
        string fullPath = Path.GetFullPath(statePath);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()));
        string mutexName = "Local\\AbyssInstallerUpdateState_" + Convert.ToHexString(hash, 0, 16);
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"$ErrorActionPreference='Stop'; $m=[System.Threading.Mutex]::new($false,'{mutexName}'); if(-not $m.WaitOne(5000)){{exit 2}}; [Console]::Out.WriteLine('LOCKED'); [Console]::Out.Flush(); [Console]::In.ReadLine()|Out-Null; $m.ReleaseMutex(); $m.Dispose()");
        Process? holder;
        try
        {
            holder = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return;
        }
        Assert.NotNull(holder);
        using (holder)
        {
            Assert.Equal("LOCKED", await holder!.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            var store = new SelfUpdateStateStore(statePath);
            SelfUpdateStateUpdateResult blocked = store.TryMutate(state => state.ConsecutiveFailures = 1, out _);
            Assert.Equal(SelfUpdateStateUpdateResult.PersistFailed, blocked);
            Assert.False(File.Exists(statePath));

            await holder.StandardInput.WriteLineAsync();
            await holder.StandardInput.FlushAsync();
            using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await holder.WaitForExitAsync(exitTimeout.Token);
            Assert.Equal(0, holder.ExitCode);
        }

        var releasedStore = new SelfUpdateStateStore(statePath);
        SelfUpdateStateUpdateResult committed = releasedStore.TryMutate(state => state.ConsecutiveFailures = 1, out _);
        Assert.Equal(SelfUpdateStateUpdateResult.Committed, committed);
        Assert.Equal(1, releasedStore.Load().ConsecutiveFailures);
    }

    [Fact]
    public async Task Website_fallback_clears_api_cache_generation_and_does_not_replay_old_feed()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        int apiRequests = 0;
        int headRequests = 0;
        string? conditionalApi = null;
        const string tag = "v1.2.2";
        using var handler = new ScriptedHandler(request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                apiRequests++;
                conditionalApi = request.Headers.IfNoneMatch.ToString();
                if (apiRequests == 1)
                {
                    var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed("v1.2.1", false), Encoding.UTF8, "application/json") };
                    ok.Headers.ETag = new EntityTagHeaderValue("\"api-generation-1\"");
                    return ok;
                }
                if (apiRequests == 2)
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }
                if (conditionalApi.Contains("api-generation-1", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("旧 API ETag 在 website 回退后仍被发送。");
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed("v1.2.3", false), Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Head)
            {
                headRequests++;
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = 19_000_000;
                return head;
            }
            if (uri.AbsolutePath.Equals("/marui939/Abyss-Installer/releases.atom", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Atom(tag, "<p>网页回退发现新版</p>"), Encoding.UTF8, "application/atom+xml") };
            }
            if (uri.AbsolutePath.EndsWith($"/releases/tag/{tag}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"<html>/marui939/Abyss-Installer/releases/expanded_assets/{tag}</html>") };
            }
            if (uri.AbsolutePath.EndsWith($"/releases/expanded_assets/{tag}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AssetRow(tag, "Abyss.exe", Digest)) };
            }
            throw new InvalidOperationException($"Unexpected URL: {uri}");
        });
        string statePath = temp.Combine("state.json");
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath, UtcNow = () => now }, handler);
        SelfUpdateVersion current = SelfUpdateService.ParseSemanticVersion("1.2.0")!;
        UpdateCheckResult first = await client.CheckForUpdateAsync(current);
        Assert.Equal("1.2.1", first.Release!.VersionText);
        Assert.NotNull(new SelfUpdateStateStore(statePath).Load().ETag);

        now += TimeSpan.FromHours(7);
        UpdateCheckResult fallback = await client.CheckForUpdateAsync(current);
        Assert.Equal("1.2.2", fallback.Release!.VersionText);
        Assert.True(fallback.UsedFallback);
        SelfUpdateState websiteState = new SelfUpdateStateStore(statePath).Load();
        Assert.Equal("website", websiteState.CacheSource);
        Assert.Null(websiteState.ETag);
        Assert.Null(websiteState.LastFeedJson);
        Assert.Equal("1.2.2", websiteState.CachedWebsiteRelease!.VersionText);

        now += TimeSpan.FromHours(7);
        UpdateCheckResult third = await client.CheckForUpdateAsync(current);
        Assert.Equal("1.2.3", third.Release!.VersionText);
        Assert.False(third.UsedFallback);
        Assert.Equal(3, apiRequests);
        Assert.Equal(string.Empty, conditionalApi);
        Assert.Equal(1, headRequests);
    }

    [Fact]
    public async Task Website_cache_never_accepts_api_304_even_when_legacy_state_contains_api_fields()
    {
        using var temp = new TempDirectory();
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string statePath = temp.Combine("legacy-mixed-state.json");
        new SelfUpdateStateStore(statePath).Save(new SelfUpdateState
        {
            CacheSource = "website",
            ETag = "\"stale-api-etag\"",
            LastFeedJson = Feed("v1.2.1", false),
            FallbackETag = "\"website-etag\"",
            NextCheckAt = now.AddMinutes(-1),
            CachedWebsiteRelease = new SelfUpdateCachedRelease
            {
                VersionText = "1.2.2",
                TagName = "v1.2.2",
                Title = "网页缓存",
                ReleaseUrl = "https://github.com/marui939/Abyss-Installer/releases/tag/v1.2.2",
                AssetName = "Abyss.exe",
                DownloadUrl = "https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/Abyss.exe",
                AssetSize = 18_000_000,
                Sha256 = Digest,
                Channel = "Stable",
            },
        });
        int apiRequests = 0;
        int atomRequests = 0;
        using var handler = new ScriptedHandler(request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                apiRequests++;
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }
            if (uri.AbsolutePath.Equals("/marui939/Abyss-Installer/releases.atom", StringComparison.Ordinal))
            {
                atomRequests++;
                Assert.Contains("website-etag", request.Headers.IfNoneMatch.ToString(), StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }
            throw new InvalidOperationException($"Unexpected URL: {uri}");
        });
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath, UtcNow = () => now }, handler);
        UpdateCheckResult result = await client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.0")!);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.2.2", result.Release!.VersionText);
        Assert.True(result.FromCache);
        Assert.True(result.UsedFallback);
        Assert.Equal((1, 1), (apiRequests, atomRequests));
        SelfUpdateState final = new SelfUpdateStateStore(statePath).Load();
        Assert.Equal("website", final.CacheSource);
        Assert.Null(final.ETag);
        Assert.Null(final.LastFeedJson);
    }

    [Fact]
    public async Task Cross_process_lock_timeout_reports_revision_change_and_never_simulates_a_commit()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var temp = new TempDirectory();
        string statePath = temp.Combine("state.json");
        string fullPath = Path.GetFullPath(statePath);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()));
        string mutexName = "Local\\AbyssInstallerUpdateState_" + Convert.ToHexString(hash, 0, 16);
        var store = new SelfUpdateStateStore(statePath);
        Assert.True(store.Save(new SelfUpdateState()));
        long initialRevision = store.Load().Revision;
        var start = new ProcessStartInfo
        {
            FileName = "pwsh",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($"$ErrorActionPreference='Stop'; $m=[System.Threading.Mutex]::new($false,'{mutexName}'); if(-not $m.WaitOne(5000)){{exit 2}}; [Console]::Out.WriteLine('LOCKED'); [Console]::Out.Flush(); [Console]::In.ReadLine()|Out-Null; $m.ReleaseMutex(); $m.Dispose()");
        Process? holder;
        try
        {
            holder = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return;
        }
        Assert.NotNull(holder);
        try
        {
            Assert.Equal("LOCKED", await holder!.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            File.WriteAllText(statePath, JsonSerializer.Serialize(new SelfUpdateState { Revision = initialRevision + 4, ConsecutiveFailures = 7, LastFailureMessage = "other-process" }));
            int staleMutations = 0;
            SelfUpdateStateUpdateResult changed = store.TryUpdate(initialRevision, state =>
            {
                staleMutations++;
                state.LastFailureMessage = "stale";
            }, out SelfUpdateState committedChanged);
            Assert.Equal(SelfUpdateStateUpdateResult.RevisionChanged, changed);
            Assert.Equal(0, staleMutations);
            Assert.Equal(initialRevision + 4, committedChanged.Revision);
            Assert.Equal("other-process", committedChanged.LastFailureMessage);
            Assert.Equal(initialRevision + 4, JsonSerializer.Deserialize<SelfUpdateState>(File.ReadAllText(statePath))!.Revision);

            File.WriteAllText(statePath, JsonSerializer.Serialize(new SelfUpdateState { Revision = initialRevision, ConsecutiveFailures = 2 }));
            int uncommittedMutations = 0;
            SelfUpdateStateUpdateResult timedOut = store.TryUpdate(initialRevision, state =>
            {
                uncommittedMutations++;
                state.ConsecutiveFailures = 99;
            }, out SelfUpdateState committedTimedOut);
            Assert.Equal(SelfUpdateStateUpdateResult.PersistFailed, timedOut);
            Assert.Equal(0, uncommittedMutations);
            Assert.Equal(initialRevision, committedTimedOut.Revision);
            Assert.Equal(2, committedTimedOut.ConsecutiveFailures);
            Assert.Equal(2, JsonSerializer.Deserialize<SelfUpdateState>(File.ReadAllText(statePath))!.ConsecutiveFailures);
        }
        finally
        {
            if (!holder.HasExited)
            {
                await holder.StandardInput.WriteLineAsync();
                await holder.StandardInput.FlushAsync();
                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await holder.WaitForExitAsync(exitTimeout.Token); } catch (OperationCanceledException) { holder.Kill(entireProcessTree: true); }
            }
            holder.Dispose();
        }
    }

    [Fact]
    public async Task Website_fallback_uses_valid_legacy_alias_when_canonical_asset_is_invalid()
    {
        using var temp = new TempDirectory();
        const string tag = "v1.3.0";
        const string legacyName = "Abyss-Installer-1.3.0-win-x64.exe";
        int headRequests = 0;
        using var handler = new ScriptedHandler(request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (request.Method == HttpMethod.Head)
            {
                headRequests++;
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = uri.AbsolutePath.EndsWith("/Abyss.exe", StringComparison.Ordinal) ? 1024 : 19_000_000;
                return head;
            }
            if (uri.AbsolutePath.Equals("/marui939/Abyss-Installer/releases.atom", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Atom(tag, "<p>新版</p>"), Encoding.UTF8, "application/atom+xml") };
            }
            if (uri.AbsolutePath.EndsWith($"/releases/tag/{tag}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"<html>/marui939/Abyss-Installer/releases/expanded_assets/{tag}</html>") };
            }
            if (uri.AbsolutePath.EndsWith($"/releases/expanded_assets/{tag}", StringComparison.Ordinal))
            {
                string rows = AssetRow(tag, "Abyss.exe", Digest) + AssetRow(tag, legacyName, Digest);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rows) };
            }
            throw new InvalidOperationException($"Unexpected URL: {uri}");
        });
        string statePath = temp.Combine("state.json");
        using var client = new SelfUpdateClient(new SelfUpdateOptions { StateFilePath = statePath }, handler);
        UpdateCheckResult result = await client.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.2")!);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.True(result.UsedFallback);
        Assert.Equal(legacyName, result.Release!.AssetName);
        Assert.Equal(19_000_000, result.Release.AssetSize);
        Assert.Equal(Digest, result.Release.Sha256);
        Assert.Equal(2, headRequests);
        Assert.Equal(legacyName, new SelfUpdateStateStore(statePath).Load().CachedWebsiteRelease!.AssetName);
    }

    private static byte[] MakePayload(int length)
    {
        byte[] data = new byte[length];
        new Random(12345 + length).NextBytes(data);
        return data;
    }

    private static UpdateRelease MakeRelease(byte[] payload)
    {
        string sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        return new UpdateRelease(new Version(1, 2, 1, 0), "1.2.1", "v1.2.1", "test", "", SelfUpdateService.ReleasesPage, "Abyss-Installer-1.2.1-win-x64.exe", new Uri("https://github.com/marui939/Abyss-Installer/releases/download/v1.2.1/Abyss-Installer-1.2.1-win-x64.exe"), payload.Length, sha);
    }

    private static string Atom(string tag, string bodyHtml)
    {
        string version = tag.TrimStart('v');
        return $"""<?xml version="1.0" encoding="UTF-8"?><feed xmlns="http://www.w3.org/2005/Atom"><entry><id>tag:github.com,2008:Repository/1512589619/{tag}</id><updated>2026-12-26T14:09:55Z</updated><link rel="alternate" type="text/html" href="https://github.com/marui939/Abyss-Installer/releases/tag/{tag}"/><title>深渊安装器 {version}</title><content type="html">{WebUtility.HtmlEncode(bodyHtml)}</content></entry></feed>""";
    }

    private static string AssetRow(string tag, string assetName, string sha256)
    {
        return $"""<ul><li data-view-component="true" class="Box-row d-flex"><a href="/marui939/Abyss-Installer/releases/download/{tag}/{assetName}"><span class="text-bold">{assetName}</span></a><span>sha256:{sha256}</span></li></ul>""";
    }

    private static string Feed(string tag, bool prerelease)
    {
        return $$"""[{"tag_name":"{{tag}}","name":"新版","draft":false,"prerelease":{{(prerelease ? "true" : "false")}},"body":"修复","html_url":"https://github.com/marui939/Abyss-Installer/releases/tag/{{tag}}","assets":[{"name":"Abyss-Installer-{{tag.TrimStart('v')}}-win-x64.exe","size":18000000,"digest":"sha256:{{Digest}}","browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/{{tag}}/Abyss-Installer-{{tag.TrimStart('v')}}-win-x64.exe"}]}]""";
    }

    private sealed class AsyncHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _responder(request, cancellationToken);
        }
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class HangingStream : Stream
    {
        private readonly byte[] _prefix;
        private bool _sent;

        public HangingStream(byte[] prefix)
        {
            _prefix = prefix;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                int count = Math.Min(_prefix.Length, buffer.Length);
                _prefix.AsMemory(0, count).CopyTo(buffer);
                return count;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DripStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunk;
        private readonly TimeSpan _delay;
        private int _offset;

        public DripStream(byte[] data, int chunk, TimeSpan delay)
        {
            _data = data;
            _chunk = chunk;
            _delay = delay;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= _data.Length)
            {
                return 0;
            }
            await Task.Delay(_delay, cancellationToken);
            int count = Math.Min(Math.Min(_chunk, buffer.Length), _data.Length - _offset);
            _data.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
