#Requires -Version 7.4
#Requires -RunAsAdministrator
# Installs the service the way OPERATIONS.md tells IT to, with the shipped scripts, and
# operates it: start, crash, backup, review, release, stop, removal. It registers the real
# service name, trusts a test certificate and edits the hosts file. Only for a machine
# that is thrown away afterwards, such as a GitHub Actions runner.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'Run this on a disposable CI machine only. See WINDOWS_LAB.md for other tests.' }
$name = 'ArkiverARE'
if (Get-Service -Name $name -ErrorAction SilentlyContinue) { throw 'The service already exists on this machine.' }
$root = Split-Path (Split-Path $PSScriptRoot)
$base = Join-Path $env:ProgramData ('ArkiverCI-' + [guid]::NewGuid().ToString('N'))
$hostName = 'arkiver.ci.test'
$origin = "https://${hostName}:8443"
$account = "NT SERVICE\$name"
$passed = [Collections.Generic.List[string]]::new()

function Assert-That([bool]$Condition,[string]$What) {
    if (!$Condition) { throw "Failed: $What" }
    $passed.Add($What)
    Write-Output "OK: $What"
}
function Assert-Refused([scriptblock]$Command,[string]$Message,[string]$What) {
    $refusal = ''
    try { & $Command | Out-Null } catch { $refusal = $_.Exception.Message }
    Assert-That ($refusal -like "*$Message*") "$What ($refusal)"
}
function Grant-Right([string]$Path,[string]$Right) {
    & icacls.exe $Path /grant "${account}:$Right" | Out-Null
    if ($LASTEXITCODE) { throw "Could not grant rights on $Path." }
}
function Wait-Until([scriptblock]$Condition,[int]$Seconds) {
    $until = [datetime]::UtcNow.AddSeconds($Seconds)
    while ([datetime]::UtcNow -lt $until) {
        if (& $Condition) { return $true }
        Start-Sleep -Milliseconds 300
    }
    return $false
}
function Get-ServiceProcessId { (Get-CimInstance Win32_Service -Filter "Name='$name'").ProcessId }
function Test-Health {
    try { (Invoke-RestMethod "$origin/health" -TimeoutSec 3).status -eq 'up' } catch { $false }
}

# The package as package.ps1 lays it out.
$package = Join-Path $base 'package'
$data = Join-Path $base 'data'
$projects = Join-Path $base 'projects'
$settings = Join-Path $base 'settings'
foreach ($folder in $package,$data,$projects,$settings) { New-Item -ItemType Directory -Path $folder | Out-Null }
$phases = '1-Salsfase','2-Prosjekteringsfase','3-Prosjektinnkjøp'
foreach ($phase in $phases) { New-Item -ItemType Directory -Path "$projects/P22_1087 Test/$phase" | Out-Null }
dotnet publish "$root/server/Arkiver.csproj" -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -o "$package/win-x64" -v q -nologo
if ($LASTEXITCODE) { throw 'Windows build failed.' }
Copy-Item -Path "$root/deploy/*.ps1","$root/server/manifest.xml" -Destination $package
$manage = Join-Path $package 'Manage-Arkiver.ps1'

$certificate = $null
$trusted = $null
try {
    $certificate = New-SelfSignedCertificate -DnsName $hostName -CertStoreLocation 'Cert:\LocalMachine\My' `
        -KeyAlgorithm RSA -KeyLength 2048 -NotAfter (Get-Date).AddDays(90)
    $public = Join-Path $base 'ci.cer'
    Export-Certificate -Cert $certificate -FilePath $public | Out-Null
    $trusted = Import-Certificate -FilePath $public -CertStoreLocation 'Cert:\LocalMachine\Root'
    Add-Content -LiteralPath "$env:SystemRoot\System32\drivers\etc\hosts" -Value "`r`n127.0.0.1 $hostName"

    # 1. Settings, preflight and registration
    $config = Join-Path $settings 'settings.json'
    $setup = @{
        OutputFile = $config; ProjectRoot = $projects; LedgerDirectory = $data; Origin = $origin
        CertificateThumbprint = $certificate.Thumbprint; TenantId = [guid]::NewGuid(); ClientId = [guid]::NewGuid()
        ApiId = [guid]::NewGuid(); UserId = @([guid]::NewGuid()); ProjectCode = 'P22_1087'; Phase = @('sales','design')
    }
    $created = & (Join-Path $package 'New-ArkiverConfig.ps1') @setup
    Assert-That $created.Valid 'the wizard writes settings the service accepts'
    Assert-That (@(& $manage -Action Access -Config $config | Where-Object Granted).Count -eq 2) 'Access lists two granted phases'
    & $manage -Action Check -Config $config | Out-Null
    Assert-That ($LASTEXITCODE -eq 0) 'Check accepts the settings and the certificate'
    & $manage -Action Manifest -Config $config -OutputFile (Join-Path $base 'manifest.xml')
    Assert-That ((Get-Content (Join-Path $base 'manifest.xml') -Raw).Contains("$origin/index.html")) 'the manifest names this service'
    & $manage -Action Register -Config $config | Out-Null
    $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
    Assert-That ($service.StartName -eq $account -and $service.State -eq 'Stopped' -and $service.StartMode -eq 'Manual') 'registered, stopped, under its own account'
    Assert-Refused { & $manage -Action Register -Config $config } 'already exists' 'a second registration is refused'
    $recovery = (& sc.exe qfailure $name) -join "`n"
    Assert-That ($recovery -match '5000' -and $recovery -match '60000') 'restart after a crash is configured'

    # 2. Least rights, as in OPERATIONS.md
    Grant-Right $package '(OI)(CI)RX'
    Grant-Right $settings '(OI)(CI)R'
    Grant-Right $data '(OI)(CI)M'
    Grant-Right $projects '(OI)(CI)M'
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate)
    $keyFile = Join-Path $env:ProgramData "Microsoft\Crypto\Keys\$($key.Key.UniqueName)"
    if (!(Test-Path -LiteralPath $keyFile)) { throw 'The private key file was not found.' }
    Grant-Right $keyFile 'R'

    # 3. Start and the checks IT runs from a client
    & $manage -Action Start -Config $config
    Assert-That (Wait-Until { Test-Health } 30) 'started and answers over HTTPS'
    Assert-That ((Get-Service $name).StartType -eq 'Automatic') 'starts with Windows from now on'
    $client = & (Join-Path $package 'Test-Client.ps1') -Origin $origin -Network Office
    Assert-That ($client.AnonymousDenied -eq 11) 'client check: assets, manifest and eleven refusals without sign-in'
    $report = & $manage -Action Diagnose -Config $config
    Assert-That (!$report.NeedsAttention -and $report.Service -eq 'Running' -and $report.Ledger.Status -eq 'ok' -and
        [datetime]$report.CertificateExpiresUtc -gt (Get-Date)) 'Diagnose is clean with a valid certificate'

    # 4. A crash is not a stop
    $before = Get-ServiceProcessId
    Stop-Process -Id $before -Force
    Assert-That (Wait-Until { (Get-ServiceProcessId) -notin 0,$before -and (Test-Health) } 60) 'restarted by Windows after a crash'

    # 5. Backup while it runs
    $copy = & $manage -Action Backup -Config $config -OutputFolder (Join-Path $base 'backup')
    Assert-That ((Get-FileHash $copy.File).Hash -eq $copy.Sha256 -and (Test-Health)) 'the ledger is copied while the service runs'

    # 6. An operation left for review, with another file under the reserved name
    & $manage -Action Stop
    Assert-That ((Get-Service $name).Status -eq 'Stopped' -and (Get-Service $name).StartType -eq 'Disabled') 'stopped and stays stopped'
    $id = [guid]::NewGuid().ToString()
    $file = "2026-11-24_0818_Ola_Prove_$($id.Replace('-','').Substring(0,10)).eml"
    Set-Content -LiteralPath "$projects/P22_1087 Test/1-Salsfase/$file" -Value 'another file'
    $seed = @'
import sqlite3, sys
path, id, actor, relative = sys.argv[1:]
with sqlite3.connect(path) as db:
    db.execute("INSERT INTO operations(id,actor,project,requested,phase,mail_key,digest,relative,state) VALUES(?,?,?,?,?,?,?,?,?)",
        (id, actor, "P22_1087", "sales", "sales", "id:" + "A" * 64, "B" * 64, relative, "review"))
'@
    python -c $seed "$data\arkiver.sqlite" $id $setup.UserId[0].ToString() "P22_1087 Test\1-Salsfase\$file"
    if ($LASTEXITCODE) { throw 'Could not prepare the review case.' }
    & $manage -Action Start -Config $config
    Assert-That (Wait-Until { Test-Health } 30) 'starts again after Stop'
    $open = & $manage -Action Review -Config $config
    Assert-That (@($open.Operations).Count -eq 1 -and $open.Operations[0].Id -eq $id -and $open.Operations[0].Finding -eq 'changed') 'Review names the file that differs'
    Assert-That (& $manage -Action Diagnose -Config $config).NeedsAttention 'Diagnose asks for attention'
    Assert-Refused { & $manage -Action Release -Config $config -OperationId $id } 'Stop the service first' 'Release waits until the service is stopped'
    & $manage -Action Stop
    $released = & $manage -Action Release -Config $config -OperationId $id
    Assert-That ($released.Released -and $released.State -eq 'failed') 'Release gives the name up'
    Assert-That ((Get-Content -LiteralPath "$projects/P22_1087 Test/1-Salsfase/$file") -eq 'another file') 'and leaves the file alone'
    & $manage -Action Start -Config $config
    Assert-That (Wait-Until { Test-Health } 30) 'starts after Release'
    Assert-That (@((& $manage -Action Review -Config $config).Operations).Count -eq 0) 'nothing is left for review'

    # 7. Removal
    Assert-Refused { & $manage -Action Remove } 'Stop the service first' 'a running service is not removed'
    & $manage -Action Stop
    & $manage -Action Remove
    Assert-That (Wait-Until { !(Get-Service -Name $name -ErrorAction SilentlyContinue) } 15) 'the registration is removed'
    Assert-That (Test-Path -LiteralPath "$data/arkiver.sqlite") 'ledger and files stay'
    Write-Output "Windows installation passed. $($passed.Count) checks."
} catch {
    # The service writes to the Windows event log. Its lines hold no names or paths.
    Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddMinutes(-15) } -MaxEvents 40 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'Arkiver|\.NET Runtime' } | Format-List TimeCreated,ProviderName,Message | Out-String | Write-Output
    throw
} finally {
    $left = Get-Service -Name $name -ErrorAction SilentlyContinue
    if ($left) {
        if ($left.Status -ne 'Stopped') { Stop-Service -Name $name -Force }
        & sc.exe delete $name | Out-Null
    }
    if ($trusted) { Remove-Item -LiteralPath "Cert:\LocalMachine\Root\$($trusted.Thumbprint)" }
    if ($certificate) { Remove-Item -LiteralPath "Cert:\LocalMachine\My\$($certificate.Thumbprint)" }
}
