#Requires -Version 5.1
#Requires -RunAsAdministrator
# For the isolated Windows lab only. No machine certificate, firewall rule, real account or reboot.
[CmdletBinding()]
param([switch]$DevelopmentBuild)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-StrictMode -Version Latest
if ($PSScriptRoot -notmatch '^C:\\ProgramData\\ArkiverLab-[a-f0-9]{12}$' -or
    !(Get-Acl -LiteralPath $PSScriptRoot).AreAccessRulesProtected) { throw 'Use an ACL-protected lab directory.' }
$identity = 'ArkiverLab-' + [guid]::NewGuid().ToString('N').Substring(0,12)
$work = Join-Path $PSScriptRoot $identity
$previous = Join-Path $PSScriptRoot 'previous\win-x64'
$current = if ($DevelopmentBuild) { Join-Path $PSScriptRoot 'dev' } else { Join-Path $PSScriptRoot 'release\win-x64' }
$tools = if ($DevelopmentBuild) { Join-Path $PSScriptRoot 'labtools' } else { Join-Path $PSScriptRoot 'launchers' }
$exe = "$work\bin\Arkiver.Lab.exe"
$account = "NT SERVICE\$identity"
$created = $false
$cleanup = $false
$steps = [Collections.Generic.List[object]]::new()
$phase = 'initial'
$project = "$work\projects\P22_1087 Test"
$purchase = '3-Prosjektinnkj' + [char]0xf8 + 'p'
$phaseNames = '1-Salsfase','2-Prosjekteringsfase',$purchase
$checks = [ordered]@{}
function Invoke-LabServiceCommand {
    param([string[]]$Arguments)
    $result = & sc.exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Service operation $($Arguments[0]) failed ($LASTEXITCODE)." }
}
function Set-LabAccess {
    param([string]$Path,[string]$Right)
    $null = & icacls.exe $Path /grant:r "$account$([char]58)$Right"
    if ($LASTEXITCODE -ne 0) { throw 'Test permissions failed.' }
}
function Stop-LabHost {
    $svc = Get-Service -Name $identity
    if ($svc.Status -ne 'Stopped') {
        Stop-Service -Name $identity
        $svc.WaitForStatus('Stopped',[timespan]::FromSeconds(30))
    }
    $svc.Dispose()
}
function Set-LabVersion {
    param([string]$Source,[string]$Kind)
    if ((Get-Service -Name $identity).Status -ne 'Stopped') { throw 'The test service is still active.' }
    if (Test-Path "$work\bin") {
        # Keep the preceding version intact until the run has finished.
        Move-Item -LiteralPath "$work\bin" -Destination "$work\old-$([guid]::NewGuid().ToString('N'))"
    }
    Copy-Item -LiteralPath $Source -Destination "$work\bin" -Recurse
    if (!(Test-Path "$work\bin\wwwroot")) { [void](New-Item -ItemType Directory -Path "$work\bin\wwwroot") }
    Copy-Item -Path "$tools\$Kind\Arkiver.Lab.*" -Destination "$work\bin"
    if ((Get-FileHash "$Source\Arkiver.dll").Hash -ne (Get-FileHash "$work\bin\Arkiver.dll").Hash) {
        throw 'Library hash mismatch.'
    }
    Set-LabAccess "$work\bin" '(OI)(CI)RX'
}
function Invoke-LabStep {
    param([string]$Step,[string]$Expected)
    $script:phase = $Step
    Invoke-LabServiceCommand @('config',$identity,'binPath=',"$exe $Step",'start=','demand')
    $result = "$work\results\$Step.json"
    Start-Service -Name $identity
    $until = [datetime]::UtcNow.AddSeconds(40)
    while (!(Test-Path -LiteralPath $result) -and [datetime]::UtcNow -lt $until) {
        if ((Get-Service -Name $identity).Status -eq 'Stopped') { break }
        Start-Sleep -Milliseconds 250
    }
    if (!(Test-Path -LiteralPath $result)) { throw 'Service did not report.' }
    Start-Sleep -Milliseconds 200
    $summary = Get-Content -LiteralPath $result -Raw -Encoding UTF8 | ConvertFrom-Json
    if (!$summary.passed) { throw "Test failed at $($summary.stage) with $($summary.error)." }
    if ($summary.version -ne $Expected -or (Get-Service -Name $identity).Status -ne 'Running') {
        throw 'Unexpected running version or status.'
    }
    if ($Step -eq 'upgrade') {
        Set-Service -Name $identity -StartupType Automatic
        if ((Get-Service -Name $identity).StartType -ne 'Automatic') { throw 'Automatic start not configured.' }
        $checks.AutomaticStartConfigured = $true
        Set-Service -Name $identity -StartupType Manual
    }
    Stop-LabHost
    $steps.Add([pscustomobject]@{Stage=$Step; Version=$summary.version; Passed=$true})
}
function Read-LabAudit {
    param([string]$Pilot,[int]$Duplicates,[int]$Moves)
    $db = "$work\data\arkiver.sqlite"
    $before = (Get-FileHash -LiteralPath $db).Hash
    $report = & $Pilot --audit-copy "$work\projects" "$work\data" $before
    if ($LASTEXITCODE) { throw "Audit error $LASTEXITCODE. $($report -join ' ')" }
    $summary = $report | ConvertFrom-Json
    if (!$summary.Passed -or !$summary.ReferenceMatched -or $summary.Originals -ne 1 -or
        $summary.Duplicates -ne $Duplicates -or $summary.Moves -ne $Moves -or
        (Get-FileHash -LiteralPath $db).Hash -ne $before) { throw 'Unexpected audit state.' }
}

if ((Test-Path -LiteralPath $work) -or (Get-Service -Name $identity -ErrorAction SilentlyContinue)) {
    throw 'Existing service or folder.'
}
[void](New-Item -ItemType Directory -Path $work)
try {
    foreach ($entry in 'data','projects','results') { [void](New-Item -ItemType Directory -Path "$work\$entry") }
    foreach ($entry in $phaseNames) { [void](New-Item -ItemType Directory -Path "$project\$entry" -Force) }
    Copy-Item "$PSScriptRoot\previous\Cases\T01\Eksempel.eml" "$work\sample.eml"
    $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    $socket.Start()
    $port = $socket.LocalEndpoint.Port
    $socket.Stop()
    $options = [ordered]@{
        ProjectRoot="$work\projects"; LedgerDirectory="$work\data"; Origin="https://localhost:$port"
        CertificateThumbprint=('0' * 40); TenantId=[guid]::NewGuid().ToString(); ClientId=[guid]::NewGuid().ToString()
        ApiId=[guid]::NewGuid().ToString()
        Grants=@(@{UserId=[guid]::NewGuid().ToString(); Projects=@('P22_1087'); MoveProjects=@('P22_1087')})
    }
    $options | ConvertTo-Json -Depth 6 | Set-Content "$work\settings.json" -Encoding UTF8
    $phase='register'
    Invoke-LabServiceCommand @('create',$identity,'binPath=',"$exe seed",'start=','demand','obj=',$account)
    $created = $true
    Set-LabAccess $work 'RX'
    foreach ($file in 'sample.eml','settings.json') { Set-LabAccess "$work\$file" 'R' }
    Set-LabAccess "$work\data" '(OI)(CI)M'
    Set-LabAccess "$work\results" '(OI)(CI)M'
    Set-LabAccess "$work\projects" 'RX'
    Set-LabAccess $project 'RX'
    foreach ($folder in $phaseNames[0..1]) { Set-LabAccess "$project\$folder" '(OI)(CI)M' }
    Set-LabAccess "$project\$purchase" '(OI)(CI)RX'
    $phase = 'stage_legacy'
    Set-LabVersion $previous 'legacy'
    Invoke-LabStep 'seed' '0.7.0'
    $priorPilot = "$previous\Arkiver.Pilot.exe"
    Read-LabAudit $priorPilot 0 0
    $phase = 'snapshot'
    Copy-Item "$work\data" "$work\snapshot" -Recurse
    $snapshot = (Get-FileHash "$work\snapshot\arkiver.sqlite").Hash
    $original = Get-ChildItem "$project\1-Salsfase" -Filter '*.eml'
    $originalHash = (Get-FileHash $original.FullName).Hash
    $phase = 'stage_current'
    Set-LabVersion $current 'current'
    $null = & icacls.exe "$project\2-Prosjekteringsfase" /deny '*S-1-5-32-546:(OI)(CI)R'
    if ($LASTEXITCODE) { throw 'Cannot set a distinct test ACL.' }
    Invoke-LabStep 'upgrade' '0.8.0'
    $checks.NtfsWriteDenied = $true
    $checks.DifferentAclBlocked = $true
    $null = & icacls.exe "$project\2-Prosjekteringsfase" /remove:d '*S-1-5-32-546'
    if ($LASTEXITCODE) { throw 'Cannot restore the test ACL.' }
    Invoke-LabStep 'restart' '0.8.0'
    $checks.EqualAclRoundTrip = $true
    $phase = 'validate_current'
    $pilot = if ($DevelopmentBuild) { $priorPilot } else { "$PSScriptRoot\pilot\win-x64\Arkiver.Pilot.exe" }
    Read-LabAudit $pilot 2 2
    $diagnostics = & "$current\Arkiver.exe" --diagnose "$work\settings.json"
    if ($LASTEXITCODE -ne 2 -or ($diagnostics | ConvertFrom-Json).Ledger.Status -ne 'ok' -or
        ($diagnostics | ConvertFrom-Json).CertificateExpiresUtc) { throw 'Expected missing certificate and healthy storage.' }
    $checks.MissingCertificateReported = $true
    $phase = 'stage_rollback'
    Set-LabVersion $previous 'legacy'
    Invoke-LabStep 'rollback' '0.7.0'
    Read-LabAudit $priorPilot 3 2
    $checks.RollbackNewDataReadable = $true
    $phase = 'restore_snapshot'
    if ($originalHash -ne (Get-FileHash $original.FullName).Hash) { throw 'Unexpected EML change.' }
    Move-Item "$work\data" "$work\after-upgrade"
    Copy-Item "$work\snapshot" "$work\data" -Recurse
    Set-LabAccess "$work\data" '(OI)(CI)M'
    if ($snapshot -ne (Get-FileHash "$work\data\arkiver.sqlite").Hash) { throw 'Unexpected snapshot.' }
    Invoke-LabStep 'restore' '0.7.0'
    Read-LabAudit $priorPilot 1 0
    $checks.RestoreWithUnchangedOriginal = $true
    $checks.SystemRebooted = $false
    $checks.EntraVerified = $false
    $checks.CertificateInstalled = $false
} catch {
    if (Test-Path "$work\results\$phase.json") { Write-Output (Get-Content "$work\results\$phase.json" -Raw) }
    throw "Lab $identity, step $phase, line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)"
} finally {
    if ($created) {
        Stop-LabHost
        Invoke-LabServiceCommand @('delete',$identity)
        $until = [datetime]::UtcNow.AddSeconds(15)
        while ((Get-Service -Name $identity -ErrorAction SilentlyContinue) -and [datetime]::UtcNow -lt $until) {
            Start-Sleep -Milliseconds 250
        }
    }
    if (Get-Service -Name $identity -ErrorAction SilentlyContinue) { throw "Verify cleanup of $identity" }
    Remove-Item -LiteralPath $work -Force -Recurse
    $cleanup = !(Test-Path -LiteralPath $work)
}
[pscustomobject]@{Scope='isolated_windows_service'; Steps=$steps; Checks=$checks; Removed=$cleanup} |
    ConvertTo-Json -Depth 6
