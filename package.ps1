param(
    [switch]$FrameworkDependent,
    [switch]$ReadyToRun,
    [ValidateSet('Slim', 'Full', 'None')]
    [string]$RuntimeProfile = 'Slim'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
if (-not $env:NUGET_PACKAGES -and (Test-Path -LiteralPath "$root\.nuget\packages")) {
    $env:NUGET_PACKAGES = "$root\.nuget\packages"
}

$dist = Join-Path $root 'dist\AeroMonitor'
if (Test-Path -LiteralPath $dist) {
    # Clean old binaries while keeping user data/
    Get-ChildItem -LiteralPath $dist -Exclude 'data', 'runtime' | Remove-Item -Recurse -Force
}

$commonProps = @(
    '-c', 'Release',
    '-p:PublishSingleFile=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-p:SatelliteResourceLanguages=zh-Hans'
)

if ($FrameworkDependent) {
    Write-Host 'Publishing ultra-light single-file build (requires .NET 8 Desktop Runtime)...'
    dotnet publish "$root\AeroMonitor.csproj" @commonProps -r win-x64 --self-contained false -o $dist
} else {
    Write-Host 'Publishing compressed self-contained single-file win-x64 build (zero .NET prerequisite)...'
    $r2rFlag = if ($ReadyToRun) { 'true' } else { 'false' }
    dotnet publish "$root\AeroMonitor.csproj" @commonProps -r win-x64 --self-contained true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReadyToRun=$r2rFlag -o $dist
}
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }

$runtime = Join-Path $root 'runtime\ollama'
$exe = Join-Path $runtime 'ollama.exe'
$dest = Join-Path $dist 'runtime\ollama'

if ($RuntimeProfile -eq 'None') {
    if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
    Write-Host 'RuntimeProfile=None: produced ultra-light monitor-only single-file package.'
} elseif (Test-Path -LiteralPath $exe -PathType Leaf) {
    if ($RuntimeProfile -eq 'Slim') {
        Write-Host 'Staging Slim Ollama runtime (Vulkan universal GPU + CPU, excluding ~3.3 GB redundant CUDA/ROCm)...'
        if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
        New-Item -ItemType Directory -Path (Join-Path $dest 'lib\ollama') -Force | Out-Null
        Copy-Item -LiteralPath $exe -Destination (Join-Path $dest 'ollama.exe') -Force
        $srcLib = Join-Path $runtime 'lib\ollama'
        $dstLib = Join-Path $dest 'lib\ollama'
        if (Test-Path -LiteralPath $srcLib) {
            Get-ChildItem -LiteralPath $srcLib -File | Copy-Item -Destination $dstLib -Force
            $vulkanSrc = Join-Path $srcLib 'vulkan'
            if (Test-Path -LiteralPath $vulkanSrc) {
                Copy-Item -LiteralPath $vulkanSrc -Destination (Join-Path $dstLib 'vulkan') -Recurse -Force
            }
        }
    } else {
        Write-Host 'Staging Full Ollama runtime (all CUDA/ROCm/Vulkan/CPU backends)...'
        New-Item -ItemType Directory -Path $dest -Force | Out-Null
        Copy-Item -Path "$runtime\*" -Destination $dest -Recurse -Force
    }
} else {
    Write-Warning 'No staged runtime/ollama/ollama.exe. The package does not include Ollama.'
}

$totalBytes = (Get-ChildItem -LiteralPath $dist -Recurse -File | Where-Object { $_.FullName -notlike "*\data\*" } | Measure-Object Length -Sum).Sum
$exeSize = [math]::Round((Get-Item (Join-Path $dist 'AeroMonitor.exe')).Length / 1MB, 1)
Write-Host ("Publish complete: {0} | AeroMonitor.exe={1} MB | PackageTotal={2} MB" -f $dist, $exeSize, [math]::Round($totalBytes / 1MB, 1))
