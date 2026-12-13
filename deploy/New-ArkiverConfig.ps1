#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$OutputFile,
    [Parameter(Mandatory)][string]$ProjectRoot,
    [Parameter(Mandatory)][string]$LedgerDirectory,
    [Parameter(Mandatory)][string]$Origin,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$CertificateThumbprint,
    [Parameter(Mandatory)][guid]$TenantId,
    [Parameter(Mandatory)][guid]$ClientId,
    [Parameter(Mandatory)][guid]$ApiId,
    [Parameter(Mandatory)][guid[]]$UserId,
    [Parameter(Mandatory)][ValidatePattern('^P[0-9]{2}_[0-9]{4}$')][string]$ProjectCode,
    [Parameter(Mandatory)][ValidateSet('sales','design','purchase')][string[]]$Phase,
    [ValidateRange(1,100)][int]$MaxMiB = 25,
    [ValidateRange(0,1048576)][int]$ReserveMiB = 16
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Use the same settings parser and project resolver as the service. This command
# does not register a service, change permissions or look up accounts or certificates.
function Get-LocalConfigPath {
    param([string]$Name)
    if ($Name -match '^[\\/]{2}' -or $Name -notmatch '^(?:[A-Za-z]:[\\/]|/)') {
        throw 'Use an absolute local path.'
    }
    $full = [IO.Path]::GetFullPath($Name)
    if ($env:OS -eq 'Windows_NT' -and
       [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full)).DriveType -ne 'Fixed') {
        throw 'Use a fixed local disk.'
    }
    return $full
}

$target = Get-LocalConfigPath $OutputFile
$projects = Get-LocalConfigPath $ProjectRoot
$ledger = Get-LocalConfigPath $LedgerDirectory
if ([IO.Path]::GetExtension($target) -ne '.json' -or (Test-Path -LiteralPath $target)) {
    throw 'Specify a new local .json file.'
}
$parent = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($target))
foreach ($dir in @($parent,[IO.DirectoryInfo]::new($projects),[IO.DirectoryInfo]::new($ledger))) {
    for ($part=$dir; $null -ne $part; $part=$part.Parent) {
        if (!$part.Exists -or ($part.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Use existing local folders without links.'
        }
    }
}
foreach ($folder in @($projects,$ledger,$PSScriptRoot)) {
    $prefix = $folder.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if ($target.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Keep settings outside the application, projects and ledger.'
    }
}
if ($CertificateThumbprint -eq ('0' * 40) -or $Origin -notmatch '^https://' -or
    ([uri]$Origin).Host.EndsWith('.invalid') -or !$UserId.Count -or !$Phase.Count) {
    throw 'Replace placeholders and choose explicit users and phases.'
}
$grants = foreach ($user in $UserId) {
    [ordered]@{ UserId=$user.ToString(); Projects=@(); PhaseAccess=@{ $ProjectCode=@($Phase) }; MoveProjects=@() }
}
$draft = [ordered]@{
    ProjectRoot=$projects; LedgerDirectory=$ledger; Origin=$Origin; NetworkRoot=$null
    CertificateThumbprint=$CertificateThumbprint; TenantId=$TenantId.ToString()
    ClientId=$ClientId.ToString(); ApiId=$ApiId.ToString(); Grants=@($grants)
    MaxBytes=([long]$MaxMiB * 1MB); ReserveBytes=([long]$ReserveMiB * 1MB)
}
if (!$PSCmdlet.ShouldProcess($target,'Create a validated first-project configuration')) { return }
$staged = Join-Path $parent.FullName ('.arkiver-' + [guid]::NewGuid().ToString('N') + '.tmp')
$stream = [IO.File]::Open($staged,'CreateNew','Write','None')
try {
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($draft | ConvertTo-Json -Depth 8))
        $stream.Write($bytes,0,$bytes.Length)
        $stream.Flush($true)
    } finally { $stream.Dispose() }

    $exe = Join-Path $PSScriptRoot 'win-x64/Arkiver.exe'
    if (Test-Path -LiteralPath $exe -PathType Leaf) {
        $reply = & $exe --validate-settings $staged
    } else {
        $dll = Join-Path $PSScriptRoot '../server/bin/Release/net10.0/Arkiver.dll'
        if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw 'Missing service binary.' }
        $reply = & dotnet $dll --validate-settings $staged
    }
    if ($LASTEXITCODE) { throw "Settings or assigned folders failed validation. $($reply -join ' ')" }
    $report = $reply | ConvertFrom-Json
    if (!$report.Valid -or $report.Users -ne $UserId.Count) { throw 'Unexpected validation result.' }
    [IO.File]::Move($staged,$target)
    $report
} finally {
    if ([IO.File]::Exists($staged)) { [IO.File]::Delete($staged) }
}
