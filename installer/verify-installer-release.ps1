[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Version,
    [string]$Repository = 'marui939/Abyss-Installer',
    [string]$AssetPath = '',
    [string]$GitHubToken = '',
    [switch]$AllowPrerelease,
    [switch]$AllowMissingCompatibilityAlias
)

$ErrorActionPreference = 'Stop'
$Version = $Version.TrimStart([char[]]'vV')
$releaseTag = "v$Version"
$contractPath = Join-Path $PSScriptRoot 'release-contract.json'
if (-not (Test-Path -LiteralPath $contractPath -PathType Leaf)) {
    throw "找不到发布资产契约：$contractPath"
}
$contract = Get-Content -LiteralPath $contractPath -Raw -Encoding utf8 | ConvertFrom-Json
$assetName = [string]$contract.canonicalAssetName
$legacyTemplate = [string]$contract.legacyAssetNameTemplate
if ([string]::IsNullOrWhiteSpace($assetName) -or $assetName -notmatch '\.exe$' -or [string]::IsNullOrWhiteSpace($legacyTemplate) -or -not $legacyTemplate.Contains('{version}')) {
    throw "发布资产契约无效：$contractPath"
}
$compatibilityAssetName = $legacyTemplate.Replace('{version}', $Version)
if ($compatibilityAssetName -notmatch '\.exe$' -or $compatibilityAssetName -eq $assetName) {
    throw "兼容资产名无效：$compatibilityAssetName"
}
$token = if ($GitHubToken) { $GitHubToken } elseif ($env:GITHUB_TOKEN) { $env:GITHUB_TOKEN } elseif ($env:GH_TOKEN) { $env:GH_TOKEN } else { '' }
$userAgent = 'Abyss-Installer-Release-Check/1.1'

function Get-RemoteSizeFromResponse {
    param([string]$Uri)
    $client = [System.Net.Http.HttpClient]::new()
    try {
        $client.DefaultRequestHeaders.UserAgent.ParseAdd($userAgent)
        $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Head, [Uri]$Uri)
        $response = $client.SendAsync($request).GetAwaiter().GetResult()
        try {
            if ($response.IsSuccessStatusCode -and $null -ne $response.Content.Headers.ContentLength -and $response.Content.Headers.ContentLength -gt 0) {
                return [long]$response.Content.Headers.ContentLength
            }
        }
        finally {
            $response.Dispose()
            $request.Dispose()
        }
        $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, [Uri]$Uri)
        $request.Headers.Range = [System.Net.Http.Headers.RangeHeaderValue]::new(0, 0)
        $response = $client.SendAsync($request).GetAwaiter().GetResult()
        try {
            if ($response.StatusCode -eq [System.Net.HttpStatusCode]::PartialContent -and $response.Content.Headers.ContentRange.Length -gt 0) {
                return [long]$response.Content.Headers.ContentRange.Length
            }
            if ($response.IsSuccessStatusCode -and $null -ne $response.Content.Headers.ContentLength -and $response.Content.Headers.ContentLength -gt 0) {
                return [long]$response.Content.Headers.ContentLength
            }
        }
        finally {
            $response.Dispose()
            $request.Dispose()
        }
    }
    finally {
        $client.Dispose()
    }
    throw "无法读取远端资产大小：$Uri"
}

function Get-ReleaseFromApi {
    $headers = @{
        'User-Agent' = $userAgent
        'Accept' = 'application/vnd.github+json'
        'X-GitHub-Api-Version' = '2022-11-28'
    }
    if ($token) {
        $headers['Authorization'] = "Bearer $token"
    }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/releases/tags/$releaseTag" -Headers $headers
    $assets = @($release.assets | ForEach-Object {
        [pscustomobject]@{
            Name = [string]$_.name
            Size = [long]$_.size
            Digest = ([string]$_.digest).ToLowerInvariant()
            DownloadUrl = [string]$_.browser_download_url
        }
    })
    return [pscustomobject]@{
        Draft = [bool]$release.draft
        Prerelease = [bool]$release.prerelease
        Assets = $assets
        Source = 'GitHub API'
    }
}

function Get-ReleaseFromWebsite {
    $headers = @{ 'User-Agent' = $userAgent }
    $tagPage = Invoke-WebRequest -Uri "https://github.com/$Repository/releases/tag/$releaseTag" -Headers $headers
    $tagHtml = [string]$tagPage.Content
    $prerelease = [regex]::IsMatch($tagHtml, '<span\b[^>]*>\s*Pre-release\s*</span>', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $assetsPage = Invoke-WebRequest -Uri "https://github.com/$Repository/releases/expanded_assets/$releaseTag" -Headers $headers
    $assetsHtml = [string]$assetsPage.Content
    $assets = [System.Collections.Generic.List[object]]::new()
    $downloadPrefix = "/$Repository/releases/download/$releaseTag/"
    foreach ($row in [regex]::Matches($assetsHtml, '<li\b[^>]*class="[^"]*\bBox-row\b[^"]*"[^>]*>.*?</li>', [System.Text.RegularExpressions.RegexOptions]::Singleline)) {
        $html = $row.Value
        $hrefMatch = [regex]::Match($html, 'href="(?<href>[^"]+)"')
        $digestMatch = [regex]::Match($html, 'sha256:(?<sha>[0-9a-fA-F]{64})')
        if (-not $hrefMatch.Success -or -not $digestMatch.Success) {
            continue
        }
        $href = [System.Net.WebUtility]::HtmlDecode($hrefMatch.Groups['href'].Value)
        if (-not $href.StartsWith($downloadPrefix, [System.StringComparison]::Ordinal)) {
            continue
        }
        $name = [uri]::UnescapeDataString($href.Substring($downloadPrefix.Length))
        if ($name.Contains('/') -or $name.Contains('\')) {
            continue
        }
        $downloadUrl = "https://github.com$href"
        $size = Get-RemoteSizeFromResponse -Uri $downloadUrl
        $assets.Add([pscustomobject]@{
            Name = $name
            Size = $size
            Digest = 'sha256:' + $digestMatch.Groups['sha'].Value.ToLowerInvariant()
            DownloadUrl = $downloadUrl
        })
    }
    return [pscustomobject]@{
        Draft = $false
        Prerelease = $prerelease
        Assets = @($assets)
        Source = 'GitHub Releases 页面回退'
    }
}

$release = $null
$apiError = $null
try {
    $release = Get-ReleaseFromApi
}
catch {
    $apiError = $_.Exception.Message
    Write-Warning "GitHub API 核验不可用（$apiError），改用官方 Releases 页面回退。"
    $release = Get-ReleaseFromWebsite
}
if ($release.Draft) {
    throw "Release $releaseTag 仍是草稿。"
}
if ($release.Prerelease -and -not $AllowPrerelease) {
    throw "Release $releaseTag 被标记为预发布；稳定通道不会向用户提供该版本。如确为预览发布，请显式传入 -AllowPrerelease。"
}
$asset = @($release.Assets | Where-Object { $_.Name -eq $assetName }) | Select-Object -First 1
if (-not $asset) {
    throw "Release $releaseTag 中找不到更新器要求的规范资产名：$assetName"
}
if ($asset.Digest -notmatch '^sha256:[0-9a-f]{64}$') {
    throw "GitHub Release 规范资产缺少有效的 sha256 digest：$($asset.Digest)"
}
if ($asset.Size -le 16KB) {
    throw "GitHub Release 规范资产大小无效：$($asset.Size)"
}
$compatibilityAsset = @($release.Assets | Where-Object { $_.Name -eq $compatibilityAssetName }) | Select-Object -First 1
if (-not $compatibilityAsset) {
    if (-not $AllowMissingCompatibilityAlias) {
        throw "Release $releaseTag 中找不到旧更新器兼容资产名：$compatibilityAssetName。仅为历史版本核验时可显式传入 -AllowMissingCompatibilityAlias。"
    }
    Write-Warning "Release $releaseTag 没有过渡兼容资产 $compatibilityAssetName；仅适用于已发布的历史版本核验。"
}
else {
    if ($compatibilityAsset.Digest -ne $asset.Digest -or $compatibilityAsset.Size -ne $asset.Size) {
        throw "兼容资产 $compatibilityAssetName 与规范资产 $assetName 的大小或摘要不一致。"
    }
}
if ($AssetPath) {
    if (-not (Test-Path -LiteralPath $AssetPath -PathType Leaf)) {
        throw "本地发布资产不存在：$AssetPath"
    }
    $file = Get-Item -LiteralPath $AssetPath
    if ($file.Name -ne $assetName) {
        throw "本地资产名 $($file.Name) 与发布契约规范名 $assetName 不一致。"
    }
    if ($file.Length -ne [long]$asset.Size) {
        throw "远端资产大小 $($asset.Size) 与本地 $($file.Length) 不一致。"
    }
    $localDigest = 'sha256:' + (Get-FileHash -LiteralPath $AssetPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($localDigest -ne $asset.Digest) {
        throw "远端摘要 $($asset.Digest) 与本地摘要 $localDigest 不一致。"
    }
    $localCompatibility = Join-Path $file.DirectoryName $compatibilityAssetName
    if (-not (Test-Path -LiteralPath $localCompatibility -PathType Leaf)) {
        if (-not $AllowMissingCompatibilityAlias) {
            throw "本地发布目录缺少兼容资产：$compatibilityAssetName"
        }
    }
    else {
        $localCompatibilityDigest = 'sha256:' + (Get-FileHash -LiteralPath $localCompatibility -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($localCompatibilityDigest -ne $localDigest) {
            throw "本地兼容资产 $compatibilityAssetName 与规范资产摘要不一致。"
        }
    }
    Write-Host "发布资产核验通过（$($release.Source)）：$assetName，大小 $($asset.Size)，digest $localDigest"
}
else {
    Write-Host "远端发布资产核验通过（$($release.Source)）：$assetName，大小 $($asset.Size)，digest $($asset.Digest)"
}
if ($compatibilityAsset) {
    Write-Host "兼容资产核验通过：$compatibilityAssetName 与规范资产同摘要。"
}
if ($release.Prerelease) {
    Write-Warning '该发布已标记为预发布，只应通过显式开启预览通道的用户或手动安装包分发。'
}
