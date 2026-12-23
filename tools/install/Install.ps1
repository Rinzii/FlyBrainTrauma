[CmdletBinding(PositionalBinding = $false)]
param(
    [Alias("game-dir")] [ValidateNotNullOrEmpty()] [string] $GameDir,
    [Alias("server-dir")] [ValidateNotNullOrEmpty()] [string] $ServerDir,
    [Alias("steam-root")] [ValidateNotNullOrEmpty()] [string[]] $SteamRoot,
    [Alias("server-only")] [switch] $ServerOnly,
    [switch] $Proton,
    [switch] $Native,
    [Alias("dry-run")] [switch] $DryRun,
    [switch] $Rollback,
    [ValidateNotNullOrEmpty()] [string] $BackupId,
    [Alias("list-backups")] [switch] $ListBackups,
    [switch] $Recover,
    [Alias("verify-only")] [switch] $VerifyOnly,
    [switch] $Help,
    [Parameter(ValueFromRemainingArguments = $true)] [ValidateNotNullOrEmpty()] [string[]] $Arguments
)

$ErrorActionPreference = "Stop"
$options = @("-IB", (Join-Path $PSScriptRoot "install.py"))
if ($GameDir) { $options += @("--game-dir", $GameDir) }
if ($ServerDir) { $options += @("--server-dir", $ServerDir) }
foreach ($root in $SteamRoot) { $options += @("--steam-root", $root) }
if ($ServerOnly) { $options += "--server-only" }
if ($Proton) { $options += "--proton" }
if ($Native) { $options += "--native" }
if ($DryRun) { $options += "--dry-run" }
if ($ListBackups) { $options += "--list-backups" }
if ($Recover) { $options += "--recover" }
if ($VerifyOnly) { $options += "--verify-only" }
if ($Help) { $options += "--help" }
if ($Rollback) { $options += "--rollback" }
if ($BackupId) {
    if (!$Rollback) { throw "-BackupId requires -Rollback." }
    $options += $BackupId
}
$options += $Arguments

if (Get-Command py.exe -CommandType Application -ErrorAction SilentlyContinue) {
    & py.exe -3 @options
} elseif (Get-Command python3 -CommandType Application -ErrorAction SilentlyContinue) {
    & python3 @options
} elseif (Get-Command python -CommandType Application -ErrorAction SilentlyContinue) {
    & python @options
} else {
    throw "FlyBrainTrauma requires Python 3.11 or newer."
}
exit $LASTEXITCODE
