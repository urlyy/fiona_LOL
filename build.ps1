<#
  build.ps1 — build, pack and publish Fiona_LOL (Fiona_LOL).

  .\build.ps1                                编译 Debug
  .\build.ps1 -Pack                          从本机 LOL 重新裁一份 content/（需要 -Source 或 practice.json 的 source）
  .\build.ps1 -Release                       本机完整发布：程序 + content + data + tools → dist/ 与 zip
  .\build.ps1 -Release -SelfContained        同上，但自带 .NET 运行时

#>
[CmdletBinding()]
param(
    [switch]$Pack,
    [switch]$Release,
    [switch]$SelfContained,
    [switch]$ContentPack,
    [string]$Source,
    [string]$Version,
    [string]$Configuration,
    [string]$Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'src/LocalLOLPracticeTool/LocalLOLPracticeTool.csproj'
$name = 'Fiona_LOL'
if (-not $Configuration) { $Configuration = if ($Release) { 'Release' } else { 'Debug' } }
if (-not $Version) {
    $Version = if ($env:GITHUB_REF -like 'refs/tags/v*') { $env:GITHUB_REF -replace '^refs/tags/v', '' } else { '0.0.0-dev' }
}

function Initialize-Environment {
    # keep the SDK's caches inside the checkout when the machine has none configured
    if (-not $env:DOTNET_CLI_HOME) { $env:DOTNET_CLI_HOME = Join-Path $root '.dotnet-home' }
    if (-not $env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = Join-Path $root '.nuget' }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:AVALONIA_TELEMETRY_OPTOUT = '1'
}

function Invoke-Build {
    Initialize-Environment
    & $Dotnet build $project -c $Configuration -nologo -nodeReuse:false
    if ($LASTEXITCODE -ne 0) { throw "build failed ($LASTEXITCODE)" }
}

function Get-Exe([string]$configuration) {
    foreach ($path in @(
            (Join-Path $root "src/LocalLOLPracticeTool/bin/$configuration/net10.0-windows/$name.exe"),
            (Join-Path $root "src/LocalLOLPracticeTool/bin/$configuration/net10.0-windows/$name.dll"))) {
        if (Test-Path $path) { return $path }
    }
    throw "找不到 $name.exe，先编译一次"
}

function Expand-HashCache {
    # the repository carries the full dictionary compressed (255 MB gzips to 43 MB, under GitHub's file limit)
    $cache = Join-Path $root 'data/hashes/merged_hashes.cache'
    if (Test-Path $cache) { return }
    $gz = "$cache.gz"
    if (-not (Test-Path $gz)) {
        throw 'no hash dictionary: put merged_hashes.cache (or .gz) in data/hashes, or run --sync-hashes once'
    }
    Write-Host 'expanding data/hashes/merged_hashes.cache.gz …'
    $in = [IO.File]::OpenRead($gz)
    $out = [IO.File]::Create($cache)
    $unzip = New-Object IO.Compression.GZipStream($in, [IO.Compression.CompressionMode]::Decompress)
    $unzip.CopyTo($out)
    $unzip.Dispose(); $out.Dispose(); $in.Dispose()
}

function Invoke-Pack {
    Expand-HashCache
    Invoke-Build
    $exe = Get-Exe $Configuration
    $content = Join-Path $root 'content'
    $log = Join-Path (Split-Path $exe) 'practice-run.log'
    if (Test-Path $log) { Remove-Item $log -Force }

    $arguments = @('--pack', $content)
    if ($Source) { $arguments += @('--source', $Source) }
    Write-Host 'packing content from the installed client -> content/'
    $process = Start-Process -FilePath $exe -ArgumentList $arguments -PassThru -WindowStyle Hidden
    if (-not $process.WaitForExit(30 * 60 * 1000)) { $process.Kill(); throw 'packing timed out' }
    if ($process.ExitCode -ne 0) {
        if (Test-Path $log) { Get-Content $log -Tail 30 | Write-Host }
        throw "packing failed (exit $($process.ExitCode))"
    }
    if (Test-Path $log) { Get-Content $log | Select-String 'pack:' | ForEach-Object { $_.Line } }
}

function Invoke-ContentPack {
    # content/ + the trimmed dictionary, nothing else. Keeps a machine that no longer has League installed
    # able to rebuild the shipped package: unpack it over a fresh clone and .\build.ps1 -Release works.
    $staging = Join-Path $root "dist/.content-staging-$Version"
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    New-Item -ItemType Directory -Force (Join-Path $staging 'data/hashes') | Out-Null
    if (-not (Test-Path (Join-Path $root 'content'))) { throw '缺少 content/，先跑 .\build.ps1 -Pack' }
    if (-not (Test-Path (Join-Path $root 'data/hashes/practice.hashes.txt'))) { throw '缺少 data/hashes/practice.hashes.txt，先跑 .\build.ps1 -Pack' }
    Copy-Item (Join-Path $root 'content') (Join-Path $staging 'content') -Recurse -Force
    Copy-Item (Join-Path $root 'data/hashes/practice.hashes.txt') (Join-Path $staging 'data/hashes') -Force

    New-Item -ItemType Directory -Force (Join-Path $root 'dist') | Out-Null
    $zip = Join-Path $root "dist/$name-$Version-content.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    # the WADs are already zstd-compressed, so Fastest costs nothing in size and saves minutes;
    # includeBaseDirectory=false so it unpacks to content/ and data/ at the repo root
    [System.IO.Compression.ZipFile]::CreateFromDirectory($staging, $zip,
        [System.IO.Compression.CompressionLevel]::Fastest, $false)
    Remove-Item $staging -Recurse -Force
    Write-Host ("content pack: {0}  ({1:n0} MB)" -f $zip, ((Get-Item $zip).Length / 1MB))
}

function Invoke-Publish {
    $publish = Join-Path $root "dist/$name"
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

    Initialize-Environment
    # Always publish for a single RID. Without it every native asset of every platform lands in runtimes/ —
    # 650 MB of Linux and macOS copies nothing here can load.
    $runtimeArgs = if ($SelfContained) { @('-r', 'win-x64', '--self-contained', 'true') }
                   else { @('-r', 'win-x64', '--self-contained', 'false') }
    # One exe instead of 250 loose files, and deliberately WITHOUT bundle compression or native self-extract:
    # both of those make the host unpack itself into %TEMP%\.net on every launch, which fails outright on a
    # machine whose temp folder is restricted. Uncompressed managed assemblies are mapped straight out of the
    # bundle, and the handful of native libraries sit next to the exe.
    $singleFileArgs = @(
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=false',
        '-p:DebugType=none'
    )

    & $Dotnet publish $project -c Release -o $publish --nologo -nodeReuse:false -p:Version=$Version @runtimeArgs @singleFileArgs
    if ($LASTEXITCODE -ne 0) { throw "publish failed ($LASTEXITCODE)" }
    # Skia/HarfBuzz ship their own native .pdb next to the exe; they are 100 MB of debug symbols nobody ships
    Get-ChildItem $publish -Recurse -Include *.pdb -File -ErrorAction SilentlyContinue | Remove-Item -Force

    # the package is always complete: the program is not playable without the game data
    foreach ($folder in 'content', 'data', 'tools') {
        $from = Join-Path $root $folder
        if (-not (Test-Path $from)) { throw "缺少 $folder/，先跑 .\build.ps1 -Pack" }
        Copy-Item $from (Join-Path $publish $folder) -Recurse -Force
    }
    # the shipped program only needs the trimmed dictionary (38 MB); the full one is a build-time tool
    $shippedHashes = Join-Path $publish 'data/hashes'
    foreach ($stale in 'merged_hashes.cache', 'merged_hashes.cache.gz') {
        $path = Join-Path $shippedHashes $stale
        if (Test-Path $path) { Remove-Item $path -Force }
    }
    foreach ($extra in 'communitydragon', 'mimir') {
        $path = Join-Path $shippedHashes $extra
        if (Test-Path $path) { Remove-Item $path -Recurse -Force }
    }

    New-Item -ItemType Directory -Force (Join-Path $publish 'licenses/vgmstream') | Out-Null
    Copy-Item (Join-Path $root 'tools/vgmstream/COPYING') (Join-Path $publish 'licenses/vgmstream/COPYING') -Force
    Copy-Item (Join-Path $root 'docs/third-party-notices.md') (Join-Path $publish 'licenses/THIRD-PARTY-NOTICES.md') -Force
    Copy-Item (Join-Path $root 'docs/reyengine-LICENSE.txt') (Join-Path $publish 'licenses/reyengine-LICENSE.txt') -Force

    # the shipped config says nothing about this machine: only champion, skin and the bundled content
    @{ champion = 'Fiora'; skin = 0; game = 'content' } |
        ConvertTo-Json | Set-Content (Join-Path $publish 'practice.json') -Encoding UTF8

    Get-Content (Join-Path $root 'docs/first-run.md') | Set-Content (Join-Path $publish 'README-使用说明.md') -Encoding UTF8

    New-Item -ItemType Directory -Force (Join-Path $root 'dist') | Out-Null
    $tag = 'full'
    $zip = Join-Path $root "dist/$name-$Version-win-x64-$tag.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip,
        [System.IO.Compression.CompressionLevel]::Fastest, $true)
    $size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
    Write-Host "dist: $zip ($size MB)"
}

if ($Pack) { Invoke-Pack }
if ($ContentPack) { Invoke-ContentPack }
if ($Release) { Invoke-Publish }
if (-not $Pack -and -not $Release -and -not $ContentPack) { Invoke-Build; Write-Host "built: $(Get-Exe $Configuration)" }
