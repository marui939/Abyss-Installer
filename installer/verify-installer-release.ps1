[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Version,
    [string]$Repository = 'marui939/Abyss-Installer',
    [string]$AssetPath = '',
    [switch]$AllowPrerelease
)

$ErrorActionPreference = 'Stop'
$Version = $Version.TrimStart([char[]]'vV')
$assetName = 'Abyss.exe'
$releaseTag = "v$Version"
$release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/releases/tags/$releaseTag" -Headers @{
    'User-Agent' = 'Abyss-Installer-Release-Check/1.0'
    'Accept' = 'application/vnd.github+json'
}
if ($release.draft) {
    throw "Release $releaseTag 仍是草稿。"
}
if ($release.prerelease -and -not $AllowPrerelease) {
    throw "Release $releaseTag 被标记为预发布；稳定通道不会向用户提供该版本。如确为预览发布，请显式传入 -AllowPrerelease。"
}
$asset = @($release.assets | Where-Object { $_.name -eq $assetName }) | Select-Object -First 1
if (-not $asset) {
    throw "Release $releaseTag 中找不到更新器要求的资产名：$assetName"
}
if ($asset.digest -notmatch '^sha256:[0-9a-f]{64}$') {
    throw "GitHub Release 资产缺少有效的 sha256 digest：$($asset.digest)"
}
if ($AssetPath) {
    if (-not (Test-Path -LiteralPath $AssetPath -PathType Leaf)) {
        throw "本地发布资产不存在：$AssetPath"
    }
    $file = Get-Item -LiteralPath $AssetPath
    if ($file.Name -ne $assetName) {
        throw "本地资产名 $($file.Name) 与更新器要求的 $assetName 不一致。"
    }
    if ($file.Length -ne [long]$asset.size) {
        throw "远端资产大小 $($asset.size) 与本地 $($file.Length) 不一致。"
    }
    $localDigest = 'sha256:' + (Get-FileHash -LiteralPath $AssetPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($localDigest -ne $asset.digest.ToLowerInvariant()) {
        throw "远端 API digest $($asset.digest) 与本地摘要 $localDigest 不一致。"
    }
    Write-Host "发布资产核验通过：$assetName，大小 $($asset.size)，digest $localDigest"
}
else {
    Write-Host "远端发布资产存在且 digest 有效：$assetName，大小 $($asset.size)，digest $($asset.digest)"
}
if ($release.prerelease) {
    Write-Warning '该发布已标记为预发布，只应通过显式开启预览通道的用户或手动安装包分发。'
}
