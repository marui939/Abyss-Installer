namespace Starward.PluginInjection.Installer.Tests;

public sealed class DisclaimerConsentStoreTests
{
    private const string Terms = "免责声明与风险警告\r\n请在继续前逐条阅读。";

    [Fact]
    public void Accepted_terms_are_remembered_for_later_launches()
    {
        using var temp = new TempDirectory();
        string path = temp.Combine("consent", "disclaimer-consent.json");
        string fingerprint = DisclaimerConsentStore.ComputeTermsFingerprint(Terms);
        var first = new DisclaimerConsentStore(path);
        Assert.False(first.HasAccepted(fingerprint));

        Assert.True(first.TryAccept(fingerprint));

        var nextLaunch = new DisclaimerConsentStore(path);
        Assert.True(nextLaunch.HasAccepted(fingerprint));
        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(System.IO.Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void Changed_terms_require_consent_again()
    {
        using var temp = new TempDirectory();
        string path = temp.Combine("consent.json");
        var store = new DisclaimerConsentStore(path);
        string oldTerms = DisclaimerConsentStore.ComputeTermsFingerprint(Terms);
        string newTerms = DisclaimerConsentStore.ComputeTermsFingerprint(Terms + "\r\n新增条款。");
        Assert.True(store.TryAccept(oldTerms));

        Assert.False(store.HasAccepted(newTerms));
        Assert.True(store.TryAccept(newTerms));
        Assert.True(store.HasAccepted(newTerms));
        Assert.False(store.HasAccepted(oldTerms));
    }

    [Fact]
    public void Fingerprint_ignores_line_endings_but_not_content()
    {
        string windows = DisclaimerConsentStore.ComputeTermsFingerprint("第一行\r\n第二行");
        string unix = DisclaimerConsentStore.ComputeTermsFingerprint("第一行\n第二行");
        string changed = DisclaimerConsentStore.ComputeTermsFingerprint("第一行\n第二行。");

        Assert.Equal(windows, unix);
        Assert.NotEqual(windows, changed);
    }

    [Fact]
    public void Corrupt_record_is_not_trusted_and_can_be_replaced()
    {
        using var temp = new TempDirectory();
        string path = temp.Combine("consent.json");
        File.WriteAllText(path, "{not-json");
        var store = new DisclaimerConsentStore(path);
        string fingerprint = DisclaimerConsentStore.ComputeTermsFingerprint(Terms);

        Assert.False(store.HasAccepted(fingerprint));
        Assert.True(store.TryAccept(fingerprint));
        Assert.True(store.HasAccepted(fingerprint));
    }

    [Fact]
    public void Missing_or_invalid_fingerprint_is_never_accepted()
    {
        using var temp = new TempDirectory();
        string path = temp.Combine("consent.json");
        var store = new DisclaimerConsentStore(path);

        Assert.False(store.HasAccepted(""));
        Assert.False(store.TryAccept(" "));
        Assert.False(store.HasAccepted(""));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Unknown_schema_is_not_trusted()
    {
        using var temp = new TempDirectory();
        string path = temp.Combine("consent.json");
        string fingerprint = DisclaimerConsentStore.ComputeTermsFingerprint(Terms);
        File.WriteAllText(path, $$"""{"SchemaVersion":99,"AcceptedTermsFingerprint":"{{fingerprint}}","AcceptedAtUtc":"2026-01-01T00:00:00Z"}""");
        var store = new DisclaimerConsentStore(path);

        Assert.False(store.HasAccepted(fingerprint));
        Assert.True(store.TryAccept(fingerprint));
        Assert.True(store.HasAccepted(fingerprint));
    }

    [Fact]
    public void Stale_temporary_files_are_cleaned_without_touching_fresh_ones()
    {
        using var temp = new TempDirectory();
        string path = temp.Combine("disclaimer-consent.json");
        string stale = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string fresh = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(stale, "stale");
        File.WriteAllText(fresh, "fresh");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));
        var store = new DisclaimerConsentStore(path);

        Assert.True(store.TryAccept(DisclaimerConsentStore.ComputeTermsFingerprint(Terms)));

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void Write_failure_is_reported_without_throwing()
    {
        using var temp = new TempDirectory();
        string blocker = temp.Combine("not-a-directory");
        File.WriteAllText(blocker, "x");
        string path = System.IO.Path.Combine(blocker, "consent.json");
        var store = new DisclaimerConsentStore(path);

        Assert.False(store.TryAccept(DisclaimerConsentStore.ComputeTermsFingerprint(Terms), out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.False(store.HasAccepted(DisclaimerConsentStore.ComputeTermsFingerprint(Terms)));
    }

    [Fact]
    public void Concurrent_instances_do_not_lose_or_corrupt_consent()
    {
        using var temp = new TempDirectory();
        string path = temp.Combine("consent", "disclaimer-consent.json");
        string fingerprint = DisclaimerConsentStore.ComputeTermsFingerprint(Terms);

        Parallel.For(0, 16, _ =>
        {
            var store = new DisclaimerConsentStore(path);
            Assert.True(store.TryAccept(fingerprint));
            Assert.True(store.HasAccepted(fingerprint));
        });

        Assert.True(new DisclaimerConsentStore(path).HasAccepted(fingerprint));
        Assert.Empty(Directory.GetFiles(System.IO.Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void Shipped_terms_fingerprint_is_stable()
    {
        Assert.Equal("A10AC440BAD38123BEB2DE0A698A999201E4E0E1BB6DC97798317A278B15DBA1", DisclaimerTerms.Fingerprint);
        Assert.Equal(DisclaimerConsentStore.ComputeTermsFingerprint(DisclaimerTerms.Text), DisclaimerTerms.Fingerprint);
    }
}
