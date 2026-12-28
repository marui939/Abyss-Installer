[CmdletBinding()]
param(
    [switch]$CopyToDesktop,
    [string]$PluginSourceDir = '',
    [string]$SigningCertThumbprint = '',
    [string]$TimestampUrl = 'http://timestamp.digicert.com',
    [string]$ExpectedVersion = '',
    [switch]$AllowUnsigned
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$payloadRoot = Join-Path $repo 'artifacts\Starward'
$installerRoot = Join-Path $repo 'artifacts\StarwardPluginInjectionInstaller'
$packageDir = Join-Path $installerRoot 'package'
$zipPath = Join-Path $packageDir 'payload.zip'
$manifestPath = Join-Path $packageDir 'manifest.json'
$expectedManifestPath = Join-Path $packageDir 'starward.expected.manifest.json'
$deltaStage = Join-Path $installerRoot 'starward-delta-stage'
$baselineManifestPath = Join-Path $PSScriptRoot 'starward-0.19.6-official-baseline.json'
$pluginZipPath = Join-Path $packageDir 'plugins.zip'
$pluginManifestPath = Join-Path $packageDir 'plugins.manifest.json'
$mihoyoPatchSource = Join-Path $repo 'artifacts\miHoYoLauncherInjection\mihoyo.patch.bin'
$mihoyoPatchFile = Join-Path $packageDir 'mihoyo.patch.bin'
$mihoyoVersion = '1.20.1.392'
$mihoyoPatch = Join-Path $repo 'artifacts\miHoYoLauncherInjection\feapp-patched-lean.dat'
$pluginSnapshot = Join-Path $installerRoot 'plugins-snapshot'
$pluginSanitized = Join-Path $installerRoot 'plugins-sanitized'
$sanitizeScript = Join-Path $PSScriptRoot 'sanitize-plugins.py'
$binarySanitizer = Join-Path $PSScriptRoot 'sanitize-binaries.py'
$project = Join-Path $repo 'src\Starward.PluginInjection.Installer\Starward.PluginInjection.Installer.csproj'
$publishDir = Join-Path $installerRoot 'publish'
$finalExe = Join-Path $repo 'artifacts\深渊安装器.exe'
[xml]$installerProjectXml = Get-Content -LiteralPath $project -Raw -Encoding utf8
function Get-InstallerProjectVersionProperty([string]$propertyName) {
    return @($installerProjectXml.Project.PropertyGroup | ForEach-Object { $_.$propertyName } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) | Select-Object -First 1
}
$installerVersion = Get-InstallerProjectVersionProperty 'Version'
$installerFileVersion = Get-InstallerProjectVersionProperty 'FileVersion'
$installerAssemblyVersion = Get-InstallerProjectVersionProperty 'AssemblyVersion'
$installerInformationalVersion = Get-InstallerProjectVersionProperty 'InformationalVersion'
if ([string]::IsNullOrWhiteSpace($installerVersion)) {
    throw '无法从安装器项目读取版本号。'
}
$expectedFourPartVersion = "$installerVersion.0"
if ($installerVersion -notmatch '^\d+\.\d+\.\d+$' -or $expectedFourPartVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "安装器版本号不是有效的数字版本：Version=$installerVersion。"
}
if ($installerInformationalVersion -ne $installerVersion -or $installerFileVersion -ne $expectedFourPartVersion -or $installerAssemblyVersion -ne $expectedFourPartVersion) {
    throw "安装器版本字段不一致：Version=$installerVersion，InformationalVersion=$installerInformationalVersion，FileVersion=$installerFileVersion，AssemblyVersion=$installerAssemblyVersion。"
}
if (-not [string]::IsNullOrWhiteSpace($ExpectedVersion)) {
    $normalizedExpectedVersion = $ExpectedVersion.TrimStart([char[]]'vV')
    if ($installerVersion -ne $normalizedExpectedVersion) {
        throw "安装器项目版本 $installerVersion 与期望发布版本 $normalizedExpectedVersion 不一致。"
    }
}
Write-Host "版本门禁通过：深渊安装器 $installerVersion（FileVersion/AssemblyVersion $expectedFourPartVersion）。"
$sourceRevision = ''
$workingTreeDirty = $false
try {
    $revisionOutput = @(& git -C $repo rev-parse --short=12 HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and $revisionOutput.Count -gt 0) {
        $sourceRevision = ([string]$revisionOutput[0]).Trim()
        $statusOutput = @(& git -C $repo status --porcelain --untracked-files=normal 2>$null)
        if ($LASTEXITCODE -ne 0) {
            $workingTreeDirty = $true
        }
        else {
            $workingTreeDirty = @($statusOutput | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count -gt 0
        }
    }
}
catch {
    $sourceRevision = ''
    $workingTreeDirty = $false
}
if (-not [string]::IsNullOrWhiteSpace($SigningCertThumbprint)) {
    if ([string]::IsNullOrWhiteSpace($sourceRevision)) {
        throw '正式签名构建必须从 Git 工作区运行，以写入可追溯的来源提交。'
    }
    if ($workingTreeDirty) {
        throw '正式签名构建要求 Git 工作区干净；请先提交或清理修改与未跟踪文件。本地未签名验证不受此限制，并会写入 -dirty 来源标记。'
    }
}
$releaseDir = Join-Path $repo 'artifacts\release'
$releaseContractPath = Join-Path $PSScriptRoot 'release-contract.json'
if (-not (Test-Path -LiteralPath $releaseContractPath -PathType Leaf)) {
    throw "找不到发布资产契约：$releaseContractPath"
}
$releaseContract = Get-Content -LiteralPath $releaseContractPath -Raw -Encoding utf8 | ConvertFrom-Json
$releaseAssetName = [string]$releaseContract.canonicalAssetName
$legacyAssetNameTemplate = [string]$releaseContract.legacyAssetNameTemplate
if ([string]::IsNullOrWhiteSpace($releaseAssetName) -or $releaseAssetName -notmatch '\.exe$' -or [string]::IsNullOrWhiteSpace($legacyAssetNameTemplate) -or -not $legacyAssetNameTemplate.Contains('{version}')) {
    throw "发布资产契约无效：$releaseContractPath"
}
$compatibilityAssetName = $legacyAssetNameTemplate.Replace('{version}', $installerVersion)
if ($compatibilityAssetName -notmatch '\.exe$' -or $compatibilityAssetName -eq $releaseAssetName) {
    throw "兼容资产名无效：$compatibilityAssetName"
}
$releaseAsset = Join-Path $releaseDir $releaseAssetName
$compatibilityAsset = Join-Path $releaseDir $compatibilityAssetName
$checksumManifest = Join-Path $releaseDir 'SHA256SUMS.txt'

foreach ($required in @('Starward.exe', 'Starward.dll', 'Starward.PluginInjection.dll', 'Starward.runtimeconfig.json')) {
    if (-not (Test-Path -LiteralPath (Join-Path $payloadRoot $required) -PathType Leaf)) {
        throw "增强版发布产物不完整，缺少：$required（请先生成 artifacts\Starward）"
    }
}

if (Test-Path -LiteralPath $packageDir) {
    Remove-Item -LiteralPath $packageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $packageDir -Force | Out-Null

function New-PayloadManifest {
    param([string]$Root, [string]$Version, [string]$Destination)
    $rootFull = (Resolve-Path -LiteralPath $Root).Path.TrimEnd('\')
    $files = @(Get-ChildItem -LiteralPath $rootFull -Recurse -File | Sort-Object { $_.FullName.Substring($rootFull.Length + 1) })
    $entries = [System.Collections.Generic.List[object]]::new()
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($rootFull.Length + 1).Replace('\', '/')
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $entries.Add([ordered]@{ path = $relative; length = $file.Length; sha256 = $hash })
    }
    $manifest = [ordered]@{
        schemaVersion = 1
        productVersion = $Version
        fileCount = $entries.Count
        files = $entries.ToArray()
    }
    $json = $manifest | ConvertTo-Json -Depth 5 -Compress
    [System.IO.File]::WriteAllText($Destination, $json, [System.Text.UTF8Encoding]::new($false))
    return $entries.Count
}

$payloadFull = (Resolve-Path -LiteralPath $payloadRoot).Path.TrimEnd('\')
$version = (Get-Item -LiteralPath (Join-Path $payloadRoot 'Starward.exe')).VersionInfo.ProductVersion
if ([string]::IsNullOrWhiteSpace($version)) {
    throw '无法读取增强版 Starward.exe 的版本号。'
}

if (-not (Test-Path -LiteralPath $baselineManifestPath -PathType Leaf)) {
    throw "找不到官方 Starward 基线清单：$baselineManifestPath"
}
$baselineManifest = Get-Content -LiteralPath $baselineManifestPath -Raw -Encoding utf8 | ConvertFrom-Json
$baselineHashes = @{}
foreach ($item in $baselineManifest.files) {
    $baselineHashes[$item.path] = $item.sha256.ToLowerInvariant()
}

Write-Host "1/5 生成 Starward $version 精简增量包和完整性清单..."
Write-Host '    清除变化程序集内的编译器调试路径与本机信息...'
& python $binarySanitizer --delta $payloadRoot $baselineManifestPath
if ($LASTEXITCODE -ne 0) {
    throw '程序集调试信息净化失败。'
}
$fullEntries = [System.Collections.Generic.List[object]]::new()
$deltaEntries = [System.Collections.Generic.List[object]]::new()
if (Test-Path -LiteralPath $deltaStage) {
    Remove-Item -LiteralPath $deltaStage -Recurse -Force
}
New-Item -ItemType Directory -Path $deltaStage -Force | Out-Null
$finalFiles = @(Get-ChildItem -LiteralPath $payloadRoot -Recurse -File | Where-Object { $_.Extension -ine '.pdb' } | Sort-Object { $_.FullName.Substring($payloadFull.Length + 1) })
foreach ($file in $finalFiles) {
    $relative = $file.FullName.Substring($payloadFull.Length + 1).Replace('\', '/')
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $entry = [ordered]@{ path = $relative; length = $file.Length; sha256 = $hash }
    $fullEntries.Add($entry)
    $sameAsOfficial = $baselineHashes.ContainsKey($relative) -and $baselineHashes[$relative] -eq $hash
    if (-not $sameAsOfficial) {
        $deltaEntries.Add($entry)
        $destination = Join-Path $deltaStage $relative.Replace('/', '\')
        $parent = Split-Path -Parent $destination
        if (-not (Test-Path -LiteralPath $parent)) {
            New-Item -ItemType Directory -Path $parent -Force | Out-Null
        }
        Copy-Item -LiteralPath $file.FullName -Destination $destination -Force
    }
}
$expectedManifest = [ordered]@{ schemaVersion = 1; productVersion = $version; fileCount = $fullEntries.Count; files = $fullEntries.ToArray() }
$deltaManifest = [ordered]@{ schemaVersion = 1; productVersion = $version; fileCount = $deltaEntries.Count; files = $deltaEntries.ToArray() }
[System.IO.File]::WriteAllText($expectedManifestPath, ($expectedManifest | ConvertTo-Json -Depth 5 -Compress), [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText($manifestPath, ($deltaManifest | ConvertTo-Json -Depth 5 -Compress), [System.Text.UTF8Encoding]::new($false))
$appCount = $fullEntries.Count
$deltaCount = $deltaEntries.Count
$deltaRawMb = [math]::Round((($deltaEntries | ForEach-Object { $_.length }) | Measure-Object -Sum).Sum / 1MB, 1)
Write-Host "    最终校验文件：$appCount 个（不含调试符号 .pdb）"
Write-Host "    相对官方原版只需打包：$deltaCount 个变化文件，原始大小 $deltaRawMb MB"

Write-Host "2/5 准备经锁定的内置插件快照..."
if (-not [string]::IsNullOrWhiteSpace($PluginSourceDir)) {
    if (-not (Test-Path -LiteralPath $PluginSourceDir -PathType Container)) {
        throw "显式指定的插件源目录不存在：$PluginSourceDir"
    }
    if (Test-Path -LiteralPath $pluginSnapshot) {
        Remove-Item -LiteralPath $pluginSnapshot -Recurse -Force
    }
    New-Item -ItemType Directory -Path $pluginSnapshot -Force | Out-Null
    $pluginDirs = @(Get-ChildItem -LiteralPath $PluginSourceDir -Directory | Where-Object {
            Test-Path -LiteralPath (Join-Path $_.FullName 'config.ini') -PathType Leaf
        } | Sort-Object Name)
    if ($pluginDirs.Count -eq 0) {
        throw "插件源目录中没有找到包含 config.ini 的插件：$PluginSourceDir"
    }
    $excluded = [System.Collections.Generic.List[string]]::new()
    $copied = 0
    foreach ($pluginDir in $pluginDirs) {
        $files = @(Get-ChildItem -LiteralPath $pluginDir.FullName -Recurse -File -Force)
        foreach ($file in $files) {
            $relativeInside = $file.FullName.Substring($pluginDir.FullName.Length + 1)
            if ($file.Name -like '*.log' -or $file.Name -ieq 'uids.json' -or $file.Name -like '*.tmp') {
                $excluded.Add("$($pluginDir.Name)\$relativeInside")
                continue
            }
            $destination = Join-Path (Join-Path $pluginSnapshot $pluginDir.Name) $relativeInside
            $parent = Split-Path -Parent $destination
            if (-not (Test-Path -LiteralPath $parent)) {
                New-Item -ItemType Directory -Path $parent -Force | Out-Null
            }
            Copy-Item -LiteralPath $file.FullName -Destination $destination -Force
            $copied++
        }
    }
    Write-Host "    显式插件源目录：$PluginSourceDir"
    Write-Host "    采集插件：$(($pluginDirs | ForEach-Object Name) -join '、')"
    Write-Host "    内置文件：$copied 个；排除运行时日志/账号状态：$($excluded.Count) 个"
}
elseif (Test-Path -LiteralPath (Join-Path $pluginSnapshot 'FuFuPlugin\config.ini') -PathType Leaf) {
    Write-Host "    未指定 -PluginSourceDir，使用受控的已锁定插件快照：$pluginSnapshot"
}
else {
    throw "未提供 -PluginSourceDir，且不存在锁定插件快照。请显式指定受控插件源目录后重试。"
}

Write-Host '    净化内置插件副本：移除说明文档、注释、作者/版本/功能描述和帮助文本...'
& python $sanitizeScript $pluginSnapshot $pluginSanitized
if ($LASTEXITCODE -ne 0) {
    throw '内置插件净化失败。'
}
$mainPluginConfigPath = Join-Path $pluginSanitized 'FuFuPlugin\config.ini'
if (-not (Test-Path -LiteralPath $mainPluginConfigPath -PathType Leaf) -or -not (Select-String -LiteralPath $mainPluginConfigPath -Pattern '^\s*GameVersion\s*=' -Quiet)) {
    throw '内置主插件 config.ini 缺少 GameVersion 支持规则，游戏版本校验不会生效。'
}
$pluginBinaries = @(Get-ChildItem -LiteralPath $pluginSanitized -Recurse -File | Where-Object { $_.Extension -in '.dll', '.exe', '.disabled' })
if ($pluginBinaries.Count -gt 0) {
    $pluginBinaryPaths = @($pluginBinaries | ForEach-Object FullName)
    Write-Host '    清除插件二进制中的编译器调试路径...'
    & python $binarySanitizer --file @pluginBinaryPaths
    if ($LASTEXITCODE -ne 0) {
        throw '插件二进制调试信息净化失败。'
    }
    & python $binarySanitizer --verify @pluginBinaryPaths
    if ($LASTEXITCODE -ne 0) {
        throw '插件二进制仍包含敏感标识或调试路径。'
    }
}
$pluginCount = New-PayloadManifest -Root $pluginSanitized -Version $version -Destination $pluginManifestPath
if ($pluginCount -le 0) {
    throw '内置插件清单为空。'
}

Write-Host '3/6 压缩 Starward 增量包和内置插件载荷...'
[System.IO.Compression.ZipFile]::CreateFromDirectory($deltaStage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
[System.IO.Compression.ZipFile]::CreateFromDirectory($pluginSanitized, $pluginZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "    Starward 增量压缩包：$([math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 2)) MB"
Write-Host "    内置插件：$pluginCount 个文件，$([math]::Round((Get-Item -LiteralPath $pluginZipPath).Length / 1KB, 1)) KB"

Write-Host '4/6 打包米哈游启动器精简补丁...'
if (-not (Test-Path -LiteralPath $mihoyoPatchSource -PathType Leaf)) {
    throw "找不到米哈游启动器精简补丁：$mihoyoPatchSource"
}
Copy-Item -LiteralPath $mihoyoPatchSource -Destination $mihoyoPatchFile -Force
Write-Host "    米哈游启动器 $mihoyoVersion 精简增量补丁：$([math]::Round((Get-Item -LiteralPath $mihoyoPatchFile).Length / 1KB, 1)) KB（不再内置 24.8 MB 完整界面包）"

$dotnetRoot = Join-Path $env:LOCALAPPDATA 'dotnet11'
$dotnet = Join-Path $dotnetRoot 'dotnet.exe'
if (Test-Path -LiteralPath $dotnet -PathType Leaf) {
    $env:DOTNET_ROOT = $dotnetRoot
    $env:PATH = "$dotnetRoot;$env:PATH"
}
else {
    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
}

$testProject = Join-Path $repo 'tests\Starward.PluginInjection.Installer.Tests\Starward.PluginInjection.Installer.Tests.csproj'
Write-Host '5/7 运行安装器离线回归测试（含真实载荷与插件快照）...'
& $dotnet test $testProject -c Release --nologo -v:minimal --filter "Category!=Live"
if ($LASTEXITCODE -ne 0) {
    throw "安装器回归测试失败，退出码：$LASTEXITCODE；已中止发布。"
}
if (-not [string]::IsNullOrWhiteSpace($SigningCertThumbprint)) {
    if ($env:ABYSS_RUN_LIVE_UPDATE_TESTS -ne '1') {
        throw '正式发布构建必须设置 ABYSS_RUN_LIVE_UPDATE_TESTS=1 并运行真实发布契约测试；未运行的真实测试不得计为通过。'
    }
    Write-Host '5b/7 运行真实 GitHub Release 更新契约测试...'
    & $dotnet test $testProject -c Release --no-build --nologo -v:minimal --filter "Category=Live"
    if ($LASTEXITCODE -ne 0) {
        throw "真实发布契约测试失败，退出码：$LASTEXITCODE；已中止发布。"
    }
}

Write-Host '6/7 生成精简单文件安装器（复用系统已安装的 .NET 11 Desktop Runtime）...'
if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}
$publishArguments = @($project, '-c', 'Release', '-r', 'win-x64', '-o', $publishDir, '--self-contained', 'false', '-p:EnableCompressionInSingleFile=false', '--nologo', '-v:minimal', "-p:PayloadPackageDir=$packageDir")
if (-not [string]::IsNullOrWhiteSpace($sourceRevision)) {
    $sourceMarker = if ($workingTreeDirty) { "$sourceRevision-dirty" } else { $sourceRevision }
    $publishArguments += "-p:InformationalVersion=$installerVersion+$sourceMarker"
}
& $dotnet publish @publishArguments
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败，退出码：$LASTEXITCODE"
}

$built = @(Get-ChildItem -LiteralPath $publishDir -Filter '*.exe' | Where-Object { $_.Name -like '*安装器*' })
if ($built.Count -ne 1) {
    throw '发布目录中没有找到唯一的一键安装器可执行文件。'
}
Write-Host '    清除最终安装器内嵌程序集的调试符号路径与本机标识...'
& python $binarySanitizer --file ($built[0].FullName)
if ($LASTEXITCODE -ne 0) {
    throw '最终安装器隐私净化失败。'
}
Copy-Item -LiteralPath $built[0].FullName -Destination $finalExe -Force
& python $binarySanitizer --verify $finalExe
if ($LASTEXITCODE -ne 0) {
    Remove-Item -LiteralPath $finalExe -Force -ErrorAction SilentlyContinue
    throw '最终安装器仍包含本机标识，已中止发布。'
}

if (-not [string]::IsNullOrWhiteSpace($SigningCertThumbprint)) {
    $signToolCommand = Get-Command signtool.exe -ErrorAction SilentlyContinue
    $signTool = if ($signToolCommand) { $signToolCommand.Source } else { $null }
    if (-not $signTool) {
        $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
        if (Test-Path -LiteralPath $kitsRoot) {
            $signTool = Get-ChildItem -LiteralPath $kitsRoot -Directory |
                Sort-Object Name -Descending |
                ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } |
                Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
                Select-Object -First 1
        }
    }
    if (-not $signTool) {
        throw '找不到 signtool.exe，无法完成 Authenticode 签名。'
    }
    $thumb = $SigningCertThumbprint -replace '\s', ''
    & $signTool sign /sha1 $thumb /fd SHA256 /tr $TimestampUrl /td SHA256 /d '深渊安装器' $finalExe
    if ($LASTEXITCODE -ne 0) {
        Remove-Item -LiteralPath $finalExe -Force -ErrorAction SilentlyContinue
        throw "Authenticode 签名失败，退出码：$LASTEXITCODE"
    }
    & $signTool verify /pa /v $finalExe
    if ($LASTEXITCODE -ne 0) {
        Remove-Item -LiteralPath $finalExe -Force -ErrorAction SilentlyContinue
        throw 'Authenticode 验签失败，已中止发布。'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $finalExe
    if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        Remove-Item -LiteralPath $finalExe -Force -ErrorAction SilentlyContinue
        throw "安装器签名状态无效：$($signature.Status)"
    }
    Write-Host "Authenticode 签名有效：$($signature.SignerCertificate.Subject)"
}
elseif ($AllowUnsigned) {
    Write-Warning '本次为显式允许的未签名本地构建，不得作为正式发布物分发。'
}
else {
    Remove-Item -LiteralPath $finalExe -Force -ErrorAction SilentlyContinue
    throw '正式构建必须提供 -SigningCertThumbprint；仅本地验证可显式加 -AllowUnsigned。'
}
$finalHash = (Get-FileHash -LiteralPath $finalExe -Algorithm SHA256).Hash

Write-Host '7/7 校验最终安装器...'
Write-Host ''
Write-Host "安装器已生成：$finalExe"
Write-Host "大小：$([math]::Round((Get-Item -LiteralPath $finalExe).Length / 1MB, 1)) MB"
Write-Host "SHA-256：$finalHash"

if (-not [string]::IsNullOrWhiteSpace($SigningCertThumbprint)) {
    if (Test-Path -LiteralPath $releaseDir) {
        Remove-Item -LiteralPath $releaseDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
    Copy-Item -LiteralPath $finalExe -Destination $releaseAsset -Force
    Copy-Item -LiteralPath $finalExe -Destination $compatibilityAsset -Force
    foreach ($publishedAsset in @($releaseAsset, $compatibilityAsset)) {
        $publishedHash = (Get-FileHash -LiteralPath $publishedAsset -Algorithm SHA256).Hash
        if ($publishedHash -ne $finalHash) {
            throw "发布资产副本 $([System.IO.Path]::GetFileName($publishedAsset)) 的 SHA-256 与已签名安装器不一致。"
        }
    }
    $releaseNames = @($releaseAssetName, $compatibilityAssetName)
    $sumLines = @($releaseNames | ForEach-Object { "$($finalHash.ToLowerInvariant())  $_" })
    $existingSums = @()
    if (Test-Path -LiteralPath $checksumManifest -PathType Leaf) {
        $existingSums = @(Get-Content -LiteralPath $checksumManifest -Encoding ascii | Where-Object {
            $line = $_
            $line -and -not ($releaseNames | Where-Object { $line -match "\s+$([regex]::Escape($_))$" })
        })
    }
    [System.IO.File]::WriteAllLines($checksumManifest, @($existingSums + $sumLines), [System.Text.UTF8Encoding]::new($false))
    Write-Host "规范发布资产：$releaseAsset"
    Write-Host "兼容旧更新器资产：$compatibilityAsset（与规范资产同字节、同摘要）"
    Write-Host "发布摘要：$checksumManifest"
    Write-Host '上传到 GitHub Release 后请运行 installer\verify-installer-release.ps1，确认规范资产及兼容别名、大小和 API digest 与本地发布资产一致。'
}
else {
    if (Test-Path -LiteralPath $releaseDir) {
        Remove-Item -LiteralPath $releaseDir -Recurse -Force
    }
    Write-Warning "本次为未签名构建，不生成正式发布资产 $releaseAssetName 与 $compatibilityAssetName。"
}

if ($CopyToDesktop) {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $desktopExe = Join-Path $desktop '深渊安装器.exe'
    Copy-Item -LiteralPath $finalExe -Destination $desktopExe -Force
    Write-Host "已复制到桌面：$desktopExe"
}
