param(
    [string]$Config      = "Release",
    [string]$GameDir     = "F:\Steam\steamapps\common\Slay the Spire 2",
    [string]$SdkRoot     = "D:\A-Developing\tools\sts2_sdk_by_version",
    [switch]$NoLocalDeploy,
    [switch]$StageWorkshop
)

$ErrorActionPreference = "Stop"
$ProjectRoot = $PSScriptRoot
$ModId = "LoadOrderManager"
$stageRoot = Join-Path $ProjectRoot "build\mods\$ModId"
$toReleaseDir = Join-Path $ProjectRoot "torelease"

# 用最低支持版本的 SDK 编译。游戏直接在根 DLL 里查找 [ModInitializer]。
$projectPath = Join-Path $ProjectRoot "$ModId.csproj"
[xml]$project = Get-Content -LiteralPath $projectPath -Raw -Encoding UTF8
$modVersion = $project.Project.PropertyGroup.Version
if (-not $modVersion) { throw "Missing Version in $projectPath" }
$manifest = Get-Content -LiteralPath (Join-Path $ProjectRoot "mod_manifest.json") -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.id -cne $ModId -or -not $manifest.has_dll -or -not $manifest.min_game_version) {
    throw "Invalid manifest for $ModId"
}
$manifest.version = $modVersion
$sdkDir = Join-Path $SdkRoot "v$($manifest.min_game_version)"
Write-Host "Building $ModId $modVersion ($Config) against $sdkDir" -ForegroundColor Cyan
dotnet build $projectPath -c $Config --nologo -v q "/p:Sts2DataDir=$sdkDir"
if ($LASTEXITCODE -ne 0) { throw "Build failed for $ModId" }

$dll = Join-Path $ProjectRoot ".godot\mono\temp\bin\$Config\$ModId.dll"
$assembly = [System.Reflection.AssemblyName]::GetAssemblyName($dll)
if ($assembly.Name -cne $ModId -or $assembly.Version.ToString(3) -ne $modVersion) {
    throw "Unexpected assembly: $($assembly.FullName)"
}
$languages = @(Get-ChildItem -LiteralPath (Join-Path $ProjectRoot "i18n") -Filter "*.lang" -File)
if ($languages.Name -notcontains "en.lang") { throw "Missing fallback translation en.lang" }
$packageFiles = @("$ModId.dll", "mod_manifest.json") + @($languages | ForEach-Object { "i18n\$($_.Name)" })

function Initialize-LoadOrderDirectory([string]$Destination) {
    # 仅清理 v0.4.0 的已知实现文件。遇到其他文件时保留原目录，避免误删或混入包体。
    $legacyDll = "bin\g0.107.1\$ModId.Impl.dll"
    if (Test-Path -LiteralPath $Destination) {
        $root = Get-Item -LiteralPath $Destination -Force
        if (-not $root.PSIsContainer -or $root.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Expected a regular directory: $Destination"
        }
        foreach ($item in Get-ChildItem -LiteralPath $Destination -Force -Recurse) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Refusing to replace a link: $($item.FullName)"
            }
            if ($item.PSIsContainer) { continue }
            $name = $item.FullName.Substring($root.FullName.Length + 1)
            if ($name -ne $legacyDll -and $packageFiles -notcontains $name) {
                throw "Unexpected file preserved: $($item.FullName)"
            }
        }
        $legacyPath = Join-Path $Destination $legacyDll
        if (Test-Path -LiteralPath $legacyPath -PathType Leaf) {
            Remove-Item -LiteralPath $legacyPath -Force
            foreach ($folder in "bin\g0.107.1", "bin") {
                $path = Join-Path $root.FullName $folder
                if (-not (Get-ChildItem -LiteralPath $path -Force)) { [IO.Directory]::Delete($path) }
            }
        }
    }
    New-Item -ItemType Directory -Path (Join-Path $Destination "i18n") -Force | Out-Null
}

Initialize-LoadOrderDirectory $stageRoot
Copy-Item -LiteralPath $dll -Destination $stageRoot -Force
Copy-Item -LiteralPath $languages.FullName -Destination (Join-Path $stageRoot "i18n") -Force
$stagedManifest = Join-Path $stageRoot "mod_manifest.json"
[IO.File]::WriteAllText($stagedManifest, ($manifest | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))

$dlls = @(Get-ChildItem -LiteralPath $stageRoot -File -Recurse -Force -Filter "*.dll")
if ($dlls.Count -ne 1 -or $dlls[0].FullName -cne (Join-Path $stageRoot "$ModId.dll")) {
    throw "Package must contain exactly one root DLL named $ModId.dll"
}
$check = Get-Content -LiteralPath $stagedManifest -Raw -Encoding UTF8 | ConvertFrom-Json
if ($check.version -ne $modVersion -or $check.min_game_version -ne $manifest.min_game_version) {
    throw "Manifest version mismatch"
}
$hashes = @{}
foreach ($name in $packageFiles) {
    $hashes[$name] = (Get-FileHash -LiteralPath (Join-Path $stageRoot $name)).Hash
}
Write-Host "Package verified: 1 DLL, $($languages.Count) translations, $stagedManifest" -ForegroundColor Green

function Copy-LoadOrderPackage([string]$Source, [string]$Destination) {
    Initialize-LoadOrderDirectory $Destination
    foreach ($name in $packageFiles) {
        $target = Join-Path $Destination $name
        Copy-Item -LiteralPath (Join-Path $Source $name) -Destination $target -Force
        if ((Get-FileHash -LiteralPath $target).Hash -ne $hashes[$name]) {
            throw "Copied file differs from build: $target"
        }
    }
    Write-Host "Verified $Destination" -ForegroundColor Green
}

Copy-LoadOrderPackage $stageRoot $toReleaseDir

if (-not $NoLocalDeploy) {
    $localMods = Join-Path $GameDir "mods"
    if (-not (Test-Path -LiteralPath $localMods -PathType Container)) { throw "Mods folder not found: $localMods" }
    $running = Get-Process -Name "SlayTheSpire2" -ErrorAction SilentlyContinue
    if ($running) { throw "Close Slay the Spire 2 before deploying. Package ready at $toReleaseDir" }
    Copy-LoadOrderPackage $toReleaseDir (Join-Path $localMods $ModId)
}

# 仅按需同步工坊本地工作区，不执行上传。
if ($StageWorkshop) {
    $workspace = Join-Path (Split-Path $ProjectRoot -Parent) "_workshop_workspaces\$ModId"
    if (-not (Test-Path -LiteralPath $workspace -PathType Container)) { throw "Workshop workspace not found: $workspace" }
    Copy-LoadOrderPackage $toReleaseDir (Join-Path $workspace "content")
}
