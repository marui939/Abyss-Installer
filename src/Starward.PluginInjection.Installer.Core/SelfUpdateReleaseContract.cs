using System.Text.Json;

namespace Starward.PluginInjection.Installer;

internal sealed class SelfUpdateReleaseContractData
{
    public string CanonicalAssetName { get; set; } = "";

    public string LegacyAssetNameTemplate { get; set; } = "";
}

internal static class SelfUpdateReleaseContract
{
    private const string ResourceName = "Starward.PluginInjection.Installer.Core.release-contract.json";
    private static readonly Lazy<SelfUpdateReleaseContractData> Current = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string CanonicalAssetName => Current.Value.CanonicalAssetName;

    public static string GetLegacyAssetName(string version)
    {
        return Current.Value.LegacyAssetNameTemplate.Replace("{version}", version, StringComparison.Ordinal);
    }

    private static SelfUpdateReleaseContractData Load()
    {
        using Stream stream = typeof(SelfUpdateReleaseContract).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("安装器缺少发布资产契约。");
        SelfUpdateReleaseContractData contract = JsonSerializer.Deserialize<SelfUpdateReleaseContractData>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("安装器发布资产契约无效。");
        if (string.IsNullOrWhiteSpace(contract.CanonicalAssetName)
            || !contract.CanonicalAssetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(contract.LegacyAssetNameTemplate)
            || !contract.LegacyAssetNameTemplate.Contains("{version}", StringComparison.Ordinal))
        {
            throw new InvalidDataException("安装器发布资产契约包含无效的资产名。");
        }
        return contract;
    }
}
