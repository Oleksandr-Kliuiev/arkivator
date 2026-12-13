#Requires -Version 5.1
[CmdletBinding()]
param([string]$Package = (Join-Path $PSScriptRoot '../deploy'))
$ErrorActionPreference = 'Stop'
$tool = Join-Path $Package 'New-ArkiverConfig.ps1'
$base = if ($env:OS -eq 'Windows_NT') { [IO.Path]::GetTempPath() } else { Join-Path $PSScriptRoot '../artifacts' }
$root = Join-Path $base ('arkiver-test-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $root)
try {
    $projects = (New-Item -ItemType Directory -Path "$root/projects").FullName
    $ledger = (New-Item -ItemType Directory -Path "$root/data").FullName
    $null = New-Item -ItemType Directory -Path "$projects/P22_1087 Test/1-Salsfase" -Force
    $path = [IO.Path]::GetFullPath("$root/pilot.json")
    $params = @{
        Origin='https://pilot.example.test'; ProjectRoot=$projects; LedgerDirectory=$ledger
        CertificateThumbprint=('A' * 40); TenantId=[guid]::NewGuid(); ApiId=[guid]::NewGuid()
        ClientId=[guid]::NewGuid(); UserId=@([guid]::NewGuid(),[guid]::NewGuid())
        Phase=@('sales'); ProjectCode='P22_1087'; OutputFile=$path
    }
    $answer = & $tool @params
    if (!$answer.Valid -or $answer.Users -ne 2 -or $answer.CertificateVerified -or $answer.NtfsVerified) {
        throw 'The generator did not confirm the two explicit grants.'
    }
    $hash = (Get-FileHash -LiteralPath $path).Hash
    $config = Get-Content -LiteralPath $path -Encoding UTF8 -Raw | ConvertFrom-Json
    if ($config.Grants.Count -ne 2 -or $config.ReserveBytes -ne 16MB -or $config.MaxBytes -ne 25MB) {
        throw 'Unexpected settings defaults.'
    }
    foreach ($grant in $config.Grants) {
        if ($grant.MoveProjects.Count -or $grant.Projects.Count -or
            $grant.PhaseAccess.P22_1087.Count -ne 1 -or $grant.PhaseAccess.P22_1087[0] -ne 'sales') {
            throw 'Permission was broadened.'
        }
    }
    foreach ($fault in 'overwrite','missingPhase','duplicateUser','publicFolder','dataFolder','invalidOrigin','placeholder') {
        $bad = $params.Clone()
        if ($fault -ne 'overwrite') { $bad.OutputFile = "$root/invalid.json" }
        switch ($fault) {
            'missingPhase' { $bad.Phase = @('design') }
            'duplicateUser' { $bad.UserId = @($params.UserId[0],$params.UserId[0]) }
            'publicFolder' { $bad.OutputFile = "$projects/public.json" }
            'dataFolder' { $bad.OutputFile = "$ledger/private.json" }
            'invalidOrigin' { $bad.Origin = 'http://example.test' }
            'placeholder' { $bad.CertificateThumbprint = '0' * 40 }
        }
        $failed = $false
        try { $null = & $tool @bad 2>$null } catch { $failed = $true }
        if (!$failed -or ($fault -ne 'overwrite' -and (Test-Path -LiteralPath $bad.OutputFile))) {
            throw "Invalid settings accepted for $fault."
        }
    }
    if ((Get-FileHash -LiteralPath $path).Hash -ne $hash -or
        @(Get-ChildItem $root -Recurse -Force -File).Count -ne 1) { throw 'Unexpected side effects.' }
    Write-Output 'Config generator OK. Two users, limited access, seven invalid inputs refused, no extra files.'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
