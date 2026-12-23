[CmdletBinding(PositionalBinding = $false)]
param(
    [Alias("-game-dir")] [ValidateNotNullOrEmpty()] [string] $GameDir,
    [Alias("-server-dir")] [ValidateNotNullOrEmpty()] [string] $ServerDir,
    [Alias("-steam-root")] [ValidateNotNullOrEmpty()] [string[]] $SteamRoot,
    [Alias("-server-only")] [switch] $ServerOnly,
    [Alias("-proton")] [switch] $Proton,
    [Alias("-native")] [switch] $Native,
    [Alias("-dry-run")] [switch] $DryRun,
    [Alias("-rollback")] [switch] $Rollback,
    [Parameter(Position = 0)] [ValidateNotNullOrEmpty()] [string] $BackupId,
    [Alias("-list-backups")] [switch] $ListBackups,
    [Alias("-recover")] [switch] $Recover,
    [Alias("-verify-only")] [switch] $VerifyOnly,
    [Alias("-help")] [switch] $Help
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
if ($Rollback) { $options += "--rollback" }
if ($BackupId) {
    if (!$Rollback) { throw "-BackupId requires -Rollback." }
    $options += $BackupId
}
if ($ListBackups) { $options += "--list-backups" }
if ($Recover) { $options += "--recover" }
if ($VerifyOnly) { $options += "--verify-only" }
if ($Help) { $options += "--help" }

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
