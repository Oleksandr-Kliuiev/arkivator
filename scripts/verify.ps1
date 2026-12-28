#Requires -Version 7.2
[CmdletBinding()]
param([switch]$Installed)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
$root = Split-Path $PSScriptRoot
function Assert-NativeSuccess([string]$Step) {
    if ($LASTEXITCODE -ne 0) { throw "$Step failed ($LASTEXITCODE)." }
}
Push-Location $root
try {
    if (!$Installed) {
        npm --prefix addin ci --ignore-scripts --no-fund --registry=https://registry.npmjs.org
        Assert-NativeSuccess 'npm ci'
        dotnet restore Arkiver.slnx --locked-mode --source https://api.nuget.org/v3/index.json
        Assert-NativeSuccess 'NuGet restore'
    }
    npm --prefix addin test
    Assert-NativeSuccess 'TypeScript, bundle and UI tests'
    dotnet build Arkiver.slnx -c Release --no-restore
    Assert-NativeSuccess 'Build'
    dotnet test --project tests/Arkiver.Tests.csproj -c Release --no-build --no-restore
    Assert-NativeSuccess 'Server tests'
    & (Join-Path $PSScriptRoot 'check-client.ps1')
    & (Join-Path $PSScriptRoot 'check-config.ps1')
    & (Join-Path $PSScriptRoot 'check-registration.ps1')
    $isolated = dotnet pilot/bin/Release/net10.0/Arkiver.Pilot.dll --self-test
    Assert-NativeSuccess 'Isolated pilot test'
    $summary = $isolated | ConvertFrom-Json
    if (!$summary.Passed -or $summary.Checks.Count -ne 9 -or $summary.ServiceAccountAndOutlookVerified) {
        throw 'Unexpected offline pilot result.'
    }
    Write-Output "Offline pilot passed on $($summary.Platform). Nine isolated checks with the production archive library."
    node addin/tests/check-transfer.mjs
    Assert-NativeSuccess 'Duplicate detection, history and corrections over loopback HTTP'
    node addin/tests/rehearse.mjs --check-only
    Assert-NativeSuccess 'Outlook panel simulation and isolated restore'
    # Uses the installed Chrome or Edge. Says so and goes on when there is none, except in CI.
    node addin/tests/browser.mjs
    Assert-NativeSuccess 'Production panel in a real browser'
    $errors = @()
    foreach ($file in (Get-ChildItem -Path scripts,deploy -Filter '*.ps1')) {
        $parseErrors = $null
        [void][Management.Automation.Language.Parser]::ParseFile($file.FullName,[ref]$null,[ref]$parseErrors)
        $errors += $parseErrors
    }
    if ($errors.Count) { throw ($errors | Out-String) }
    $matrix = @(& ./deploy/Manage-Arkiver.ps1 -Action Access -Config ./deploy/settings.example.json)
    if ($matrix.Count -ne 6 -or @($matrix | Where-Object CanMove).Count -ne 0 -or @($matrix | Where-Object Granted).Count -ne 4 -or
        @($matrix | Where-Object { $_.Granted -and $_.Phase -eq '1-Salsfase' }).Count -ne 2) {
        throw 'Expected one full project grant and one sales-only grant.'
    }
    $scratch = [IO.Path]::GetTempFileName()
    try {
        $example = Get-Content ./deploy/settings.example.json -Raw | ConvertFrom-Json
        $example.Grants[0].MoveProjects = @('P22_1087')
        $example.Grants[1].PhaseAccess.P22_1087 = @('sales','design')
        $example.Grants[1] | Add-Member -NotePropertyName MoveProjects -NotePropertyValue @('P22_1087')
        $example | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $scratch
        $moves = @(& ./deploy/Manage-Arkiver.ps1 -Action Access -Config $scratch)
        if (@($moves | Where-Object CanMove).Count -ne 5 -or
            @($moves | Where-Object { $_.CanMove -and !$_.Granted }).Count) {
            throw 'Unexpected project move permissions.'
        }
    } finally { Remove-Item -LiteralPath $scratch }
    Write-Output 'Access matrix verified for two users, three phases and optional move permissions.'
} finally { Pop-Location }
