#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][uri]$Origin,
    [Parameter(Mandatory)][ValidateSet('Office','VPN')][string]$Network,
    [string]$FolderPath,
    [string]$ReportPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ClientChecks.ps1')
if ($FolderPath -and $FolderPath -notmatch '^\\\\[^\\?\.][^\\]*\\[^\\]+\\') {
    throw 'Use a trusted UNC folder path copied from a confirmed receipt.'
}
if ($ReportPath) {
    $ReportPath = [IO.Path]::GetFullPath($ReportPath, $PWD.Path)
    if ($ReportPath.StartsWith('\\') -or [IO.Path]::GetExtension($ReportPath) -ne '.json' -or
        (Test-Path -LiteralPath $ReportPath)) { throw 'Choose a new local .json file.' }
}
$clock = [Diagnostics.Stopwatch]::StartNew()
$send = {
    param([string]$Method,[uri]$Url)
    $request = @{
        Uri = $Url
        Method = $Method
        TimeoutSec = 20
        MaximumRedirection = 0
        SkipHttpErrorCheck = $true
    }
    if ($Method -eq 'POST') { $request.ContentType = 'application/json'; $request.Body = '{}' }
    if ($Method -eq 'PUT') { $request.ContentType = 'message/rfc822'; $request.Body = [byte[]]::new(0) }
    Invoke-WebRequest @request
}
$checks = Invoke-ArkiverClientChecks $Origin $send
$frames = [ordered]@{}
foreach ($browser in 'Edge','Chrome') {
    $frames[$browser] = if ($IsWindows) { Get-ArkiverFrameAccess (Read-ArkiverBrowserPolicy $browser) } else { 'Not checked' }
}
if ($IsWindows -and $frames.Edge -ne 'Allowed') {
    Write-Warning "Edge may refuse the panel in Outlook on the web (policy: $($frames.Edge)). See 'Nettleserpolicy' in OPERATIONS.md."
}
$folderResult = 'Not checked'
if ($FolderPath) {
    if (!(Test-Path -LiteralPath $FolderPath -PathType Container)) { throw 'Folder is not accessible to this Windows user.' }
    $folderResult = 'Visible to current Windows user'
}
$report = [pscustomobject]@{
    Network = $Network
    NetworkSelection = 'Operator supplied'
    Timestamp = (Get-Date).ToUniversalTime().ToString('o')
    DurationMs = $clock.ElapsedMilliseconds
    HttpsAndStaticAssets = 'OK'
    ManifestVersion = $checks.ManifestVersion
    AnonymousDenied = $checks.AnonymousDenied
    AnonymousWriteApi = 'Denied'
    AnonymousSession = 'Denied'
    AnonymousProjectLists = 'Denied'
    AnonymousCorrections = 'Denied'
    AnonymousHistoryAndCheck = 'Denied'
    Folder = $folderResult
    PanelInEdge = $frames.Edge
    PanelInChrome = $frames.Chrome
    OutlookAndSignInVerified = $false
    Pending = 'Open the actual add-in, sign in and archive a synthetic message in each Outlook client.'
}
if ($ReportPath) {
    $report | ConvertTo-Json | Out-File -LiteralPath $ReportPath -Encoding utf8NoBOM -NoClobber
}
$report
