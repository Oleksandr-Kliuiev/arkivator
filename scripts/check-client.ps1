#Requires -Version 7.4
# No sockets. Exercise the exact response checks using generated files and local fixtures.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'deploy/ClientChecks.ps1')
$origin = [uri]'https://pilot.example.invalid:8443'
$fixtureManifest = [IO.File]::ReadAllText((Join-Path $root 'server/manifest.xml')).Replace('__ORIGIN__',$origin.GetLeftPart('Authority'))
$index = [IO.File]::ReadAllText((Join-Path $root 'server/wwwroot/index.html'))
$settings = @{
    clientId = [guid]::NewGuid()
    apiId = [guid]::NewGuid()
    tenantId = [guid]::NewGuid()
    maxBytes = 26214400
}
$seen = [Collections.Generic.List[string]]::new()
$reply = {
    param($method, $url)
    if ($url.GetLeftPart('Authority') -ne $origin.GetLeftPart('Authority')) { throw 'Origin mismatch.' }
    $route = $url.AbsolutePath
    $seen.Add("$method $route")
    $status = 200
    $body = switch ($route) {
        '/health' { '{"status":"up"}' }
        '/manifest.xml' { $fixtureManifest }
        '/index.html' { $index }
        '/api/config' { $settings | ConvertTo-Json -Compress }
        default {
            if ($route.StartsWith('/api/')) { $status = 401 }
            'test'
        }
    }
    if ($fault -eq 'write' -and $method -eq 'PUT') { $status = 204 }
    if ($fault -eq 'receipt' -and $method -eq 'GET' -and $route.StartsWith('/api/archives/')) { $status = 200 }
    if ($route -eq '/manifest.xml') {
        if ($fault -eq 'rights') { $body = $body.Replace('ReadItem','ReadWriteMailbox') }
        if ($fault -eq 'version') { $body = $body.Replace('1.0.7.0','1.0.6.0') }
        if ($fault -eq 'host') { $body = $body.Replace('pilot.example.invalid','other.example.invalid') }
        $body = [Text.Encoding]::UTF8.GetBytes($body)
    }
    if ($fault -eq 'config' -and $route -eq '/api/config') { $body = '{}' }
    if ($fault -eq 'demo' -and $route -eq '/index.html') { $body += '<div id="sandbox"></div>' }
    [pscustomobject]@{ StatusCode=$status; Content=$body; RawContentLength=$body.Length }
}
$fault = ''
$result = Invoke-ArkiverClientChecks $origin $reply
if ($result.AnonymousDenied -ne 11 -or $result.ManifestVersion -ne '1.0.7.0' -or
    $seen.Count -ne 19 -or !($seen -match '^PUT /api/archives/') -or !($seen -match '^GET /api/archives/')) {
    throw 'The client test omitted required checks.'
}
foreach ($fault in 'rights','host','version','write','receipt','config','demo') {
    $failed = $false
    try { $null = Invoke-ArkiverClientChecks $origin $reply } catch { $failed = $true }
    if (!$failed) { throw "Client preflight accepted invalid response $fault." }
}
$fault = ''
foreach ($bad in 'http://test.invalid','https://test.invalid/extra','https://test.invalid/#data') {
    $seen.Clear()
    $rejected = $false
    try { $null = Invoke-ArkiverClientChecks ([uri]$bad) $reply } catch { $rejected = $true }
    if (!$rejected -or $seen.Count) { throw 'Invalid origin must be rejected before any requests.' }
}
# Browser policies: the outcomes measured in Edge 159 and Chromium 156, see docs/BROWSER_ACCESS.md.
$all = $ArkiverOutlookOrigins
$cases = @(
    @{ Expect = 'Not set'; Policy = @{} }
    @{ Expect = 'Not set'; Policy = @{ LocalNetworkAccessPermissionsPolicyDefaultEnabled = 1 } }
    @{ Expect = 'Not set'; Policy = @{ LocalNetworkAccessAllowedForUrls = @('https://arkiver.example.invalid'); LocalNetworkAccessPermissionsPolicyDefaultEnabled = 1 } }
    @{ Expect = 'Direct frame only'; Policy = @{ LocalNetworkAccessAllowedForUrls = $all } }
    @{ Expect = 'Allowed'; Policy = @{ LocalNetworkAccessAllowedForUrls = $all; LocalNetworkAccessPermissionsPolicyDefaultEnabled = 1 } }
    @{ Expect = 'Allowed'; Policy = @{ LocalNetworkAllowedForUrls = @('[*.]office.com','[*.]office365.com','https://outlook.cloud.microsoft:443/'); LocalNetworkAccessPermissionsPolicyDefaultEnabled = 1 } }
    @{ Expect = 'Set for some Outlook addresses'; Policy = @{ LocalNetworkAccessAllowedForUrls = @($all[0]); LocalNetworkAccessPermissionsPolicyDefaultEnabled = 1 } }
    @{ Expect = 'Blocked'; Policy = @{ LocalNetworkBlockedForUrls = @('*'); LocalNetworkAccessAllowedForUrls = $all } }
    @{ Expect = 'Allowed by a temporary policy'; Policy = @{ LocalNetworkAccessRestrictionsTemporaryOptOut = 1 } }
)
foreach ($case in $cases) {
    $actual = Get-ArkiverFrameAccess $case.Policy
    if ($actual -cne $case.Expect) { throw "Browser policy: expected '$($case.Expect)', got '$actual'." }
}
Write-Output 'Offline client check passed. Eight public resources, 11 protected calls, seven bad responses and three bad origins.'
