[CmdletBinding()]
param(
    [ValidateRange(1, 512)][int]$Brains = 5,
    [ValidateRange(2, 6600)][int]$Frames = 120,
    [ValidateSet(256, 512, 1024)][int]$Threads = 512,
    [ValidateSet("mixed", "stress", "idle", "seek")][string]$Mode = "mixed",
    [switch]$CpuOnly,
    [switch]$VerifyOnly
)

$ErrorActionPreference = "Stop"
foreach ($line in Get-Content -LiteralPath (Join-Path $PSScriptRoot "SHA256SUMS")) {
    $expected, $name = $line -split "  ", 2
    $path = Join-Path $PSScriptRoot $name
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $expected) {
        throw "Checksum mismatch for $name"
    }
}

Write-Output "FlyBrainTrauma validation files verified."
if ($VerifyOnly) { return }

$graph = Join-Path $PSScriptRoot "malecns-v1.0.fbg"
$replay = Join-Path $PSScriptRoot "replay.bin"
$stamp = Get-Date -Format "yyyyMMdd-HHmmss-fff"
$log = Join-Path $PSScriptRoot "validation-$stamp.txt"

function Invoke-FlyBrainTrial([string]$Build, [string[]]$Arguments) {
    $program = Join-Path $PSScriptRoot "$Build/fbt_validate.exe"
    Write-Output "$Build $Arguments" | Tee-Object -FilePath $log -Append
    & $program $graph @Arguments 2>&1 | Tee-Object -FilePath $log -Append
    if ($LASTEXITCODE -ne 0) {
        throw "Validation failed. See $log"
    }
}

$originalThreads = $env:FBT_HIP_THREADS
try {
    $env:FBT_HIP_THREADS = "$Threads"
    Invoke-FlyBrainTrial "cpu" @("--cpu", "--learning", "--matrix", "--frames", "26")
    $build = "cpu"
    $backend = "--cpu"
    if (!$CpuOnly) {
        $build = "hip"
        $backend = "--hip"
        Invoke-FlyBrainTrial $build @("--auto", "--learning")
        Invoke-FlyBrainTrial $build @($backend, "--learning", "--matrix", "--frames", "26")
    }

    Invoke-FlyBrainTrial $build @($backend, "--replay", $replay, "--frames", "12")
    Invoke-FlyBrainTrial $build @($backend, "--brains", "$Brains", "--frames", "$Frames", "--mode", $Mode, "--learning")
    Write-Output "Validation passed. See $log"
}
finally {
    $env:FBT_HIP_THREADS = $originalThreads
}
