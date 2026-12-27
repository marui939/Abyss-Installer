using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class SelfUpdateLiveTests
{
    [LiveFact]
    [Trait("Category", "Live")]
    public async Task Live_github_official_metadata_works_when_anonymous_api_is_limited()
    {
        using var temp = new TempDirectory();
        bool expectFallback = Environment.GetEnvironmentVariable("ABYSS_LIVE_EXPECT_FALLBACK") == "1";
        string? resultFile = Environment.GetEnvironmentVariable("ABYSS_LIVE_RESULT_FILE");
        var lines = new List<string>();
        void Record(string line)
        {
            lines.Add(line);
            if (!string.IsNullOrWhiteSpace(resultFile))
            {
                File.AppendAllText(resultFile, line + Environment.NewLine);
            }
        }
        SelfUpdateVersion oldVersion = SelfUpdateService.ParseSemanticVersion("1.1.7")!;

        using (var previewClient = new SelfUpdateClient(new SelfUpdateOptions
        {
            StateFilePath = temp.Combine("preview.json"),
            Channel = SelfUpdateChannel.Preview,
            FallbackTimeout = TimeSpan.FromSeconds(30),
        }))
        {
            UpdateCheckResult preview = await previewClient.CheckForUpdateAsync(oldVersion);
            Record($"preview: status={preview.Status} fallback={preview.UsedFallback} cache={preview.FromCache} version={preview.Release?.VersionText} asset={preview.Release?.AssetName} size={preview.Release?.AssetSize} sha256={preview.Release?.Sha256} message={preview.Message}");
            Assert.Equal(UpdateCheckStatus.UpdateAvailable, preview.Status);
            Assert.NotNull(preview.Release);
            Assert.True(preview.Release!.Version.CompareTo(new Version(1, 2, 0, 0)) >= 0);
            Assert.True(preview.Release.AssetSize > 16 * 1024);
            Assert.Equal(64, preview.Release.Sha256.Length);
            Assert.Equal(SelfUpdateService.UpdateAssetName, preview.Release.AssetName);
            Assert.Equal(0, SelfUpdateService.GetUpdateAssetPriority(preview.Release.AssetName));
            if (expectFallback)
            {
                Assert.True(preview.UsedFallback);
            }
        }

        using (var stableClient = new SelfUpdateClient(new SelfUpdateOptions
        {
            StateFilePath = temp.Combine("stable.json"),
            Channel = SelfUpdateChannel.Stable,
            FallbackTimeout = TimeSpan.FromSeconds(30),
        }))
        {
            UpdateCheckResult stable = await stableClient.CheckForUpdateAsync(oldVersion);
            Record($"stable-1.1.7: status={stable.Status} fallback={stable.UsedFallback} cache={stable.FromCache} version={stable.Release?.VersionText} message={stable.Message}");
            Assert.NotEqual(UpdateCheckStatus.Failed, stable.Status);
            if (stable.Release is not null)
            {
                Assert.Equal(SelfUpdateService.UpdateAssetName, stable.Release.AssetName);
                Assert.Equal(0, SelfUpdateService.GetUpdateAssetPriority(stable.Release.AssetName));
            }
            if (expectFallback)
            {
                Assert.True(stable.UsedFallback);
            }
            if (Environment.GetEnvironmentVariable("ABYSS_LIVE_EXPECT_STABLE_UP_TO_DATE") == "1")
            {
                Assert.Equal(UpdateCheckStatus.UpToDate, stable.Status);
            }
        }

        using (var currentClient = new SelfUpdateClient(new SelfUpdateOptions
        {
            StateFilePath = temp.Combine("current.json"),
            Channel = SelfUpdateChannel.Stable,
            FallbackTimeout = TimeSpan.FromSeconds(30),
        }))
        {
            UpdateCheckResult current = await currentClient.CheckForUpdateAsync(SelfUpdateService.ParseSemanticVersion("1.2.1")!);
            Record($"stable-1.2.1: status={current.Status} fallback={current.UsedFallback} cache={current.FromCache} version={current.Release?.VersionText} message={current.Message}");
            Assert.NotEqual(UpdateCheckStatus.Failed, current.Status);
            if (expectFallback)
            {
                Assert.True(current.UsedFallback);
            }
            if (Environment.GetEnvironmentVariable("ABYSS_LIVE_EXPECT_CURRENT_UP_TO_DATE") == "1")
            {
                Assert.Equal(UpdateCheckStatus.UpToDate, current.Status);
            }
        }

        _ = lines;
    }
}

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("ABYSS_RUN_LIVE_UPDATE_TESTS"), "1", StringComparison.Ordinal))
        {
            Skip = "真实发布契约测试需显式启用：设置 ABYSS_RUN_LIVE_UPDATE_TESTS=1 后以 Category=Live 运行；发布构建会强制要求实际执行。";
        }
    }
}
