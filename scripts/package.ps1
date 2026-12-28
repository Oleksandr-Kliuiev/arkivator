#Requires -Version 7.4
[CmdletBinding()]
param([switch]$Installed)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'verify.ps1') -Installed:$Installed
$root = Split-Path $PSScriptRoot
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'

function Assert-ArkiverRuntime {
    param([string]$Directory,[string]$Program)
    foreach ($suffix in '.exe','.dll','.deps.json','.runtimeconfig.json') {
        if (!(Test-Path -LiteralPath (Join-Path $Directory "$Program$suffix") -PathType Leaf)) {
            throw "Missing launcher file for $Program$suffix."
        }
    }
    $deps = Get-Content -LiteralPath "$Directory/$Program.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    $target = $deps.targets[$deps.runtimeTarget.name]
    if (!$target -or !$deps.runtimeTarget.name.EndsWith('/win-x64')) { throw "Unexpected target for $Program." }
    foreach ($dependency in $target.Values) {
        foreach ($kind in 'native','runtime') {
            if (!$dependency.Contains($kind)) { continue }
            foreach ($file in $dependency[$kind].Keys) {
                $path = Join-Path $Directory ([IO.Path]::GetFileName($file))
                if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing $Program dependency $file." }
            }
        }
    }
}

function Export-ArkiverZip {
    param([string]$Folder,[string]$Label,[string[]]$Required,[string]$Forbidden,[int]$Mails)
    $zip = Join-Path $root "artifacts/$Label-$stamp.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($Folder,$zip)
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $names = $archive.Entries.FullName
        foreach ($item in $Required) {
            if ($item -cnotin $names) { throw "Missing item $item" }
        }
        if ($names -match '\.(pfx|pem|key|sqlite|local\.json)$|(^|/)Demo\.' -or
            $names -match $Forbidden -or @($names -match '\.eml$').Count -ne $Mails) {
            throw "Unexpected content in $Label."
        }
    } finally { $archive.Dispose() }
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash
    "$hash  $(Split-Path -Leaf $zip)" | Out-File -LiteralPath "$zip.sha256" -Encoding ascii -NoClobber
    Write-Output $zip
    Write-Output $hash
}

Push-Location $root
try {
    $build = Join-Path $root ('artifacts/build-' + [guid]::NewGuid().ToString('N'))
    $output = Join-Path $build 'win-x64'
    $pilot = Join-Path $root "artifacts/Arkiver-Pilot-win-x64-$stamp"
    $publish = Join-Path $root ('pilot/bin/Release/publish-' + [guid]::NewGuid().ToString('N'))
    $publishOptions = @('-c','Release','-r','win-x64','--self-contained','true','-p:DebugType=None',
        '-p:DebugSymbols=false','-p:RuntimeFrameworkVersion=10.0.16','-p:RestoreLockedMode=true')
    if ($Installed) {
        $cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
        $publishOptions += "-p:RestoreSources=$cache"
    } else { $publishOptions += '-p:RestoreSources=https://api.nuget.org/v3/index.json' }
    dotnet publish server/Arkiver.csproj @publishOptions -o $output
    if ($LASTEXITCODE) { throw 'Windows build failed.' }
    Copy-Item -Path deploy/Manage-Arkiver.ps1,deploy/New-ArkiverConfig.ps1,deploy/New-ArkiverAppRegistration.ps1,deploy/Test-Client.ps1,deploy/ClientChecks.ps1,deploy/settings.example.json,server/manifest.xml,docs/OPERATIONS.md,docs/PILOT.md,docs/KLARGJORING.md -Destination $build
    Copy-Item -Path addin/src/help.html,addin/src/panel.css,server/wwwroot/icon-64.png -Destination $build
    if (Select-String -Path "$output/wwwroot/app.js" -SimpleMatch 'Fixture local-') { throw 'Demo login in service package.' }

    # The companion runs separately with its own .NET runtime and the same archive implementation.
    dotnet publish pilot/Arkiver.Pilot.csproj @publishOptions -o $publish
    if ($LASTEXITCODE) { throw 'Windows pilot build failed.' }
    foreach ($file in 'Arkiver.dll','e_sqlite3.dll','MimeKit.Core.dll') {
        if ((Get-FileHash -LiteralPath "$publish/$file").Hash -ne (Get-FileHash -LiteralPath "$output/$file").Hash) {
            throw "Pilot and service libraries differ for $file."
        }
    }
    $tool = New-Item -ItemType Directory -Path "$pilot/win-x64"
    Copy-Item -Path "$publish/*.dll","$publish/createdump.exe","$publish/Arkiver.Pilot.exe","$publish/Arkiver.Pilot.deps.json","$publish/Arkiver.Pilot.runtimeconfig.json" -Destination $tool.FullName
    Assert-ArkiverRuntime $output 'Arkiver'
    Assert-ArkiverRuntime $tool.FullName 'Arkiver.Pilot'
    Copy-Item -Path docs/PILOT_TOOL.md,docs/PILOT.md,addin/src/help.html,addin/src/panel.css,server/wwwroot/icon-64.png -Destination $pilot
    $cases = Join-Path $pilot 'Cases'
    dotnet pilot/bin/Release/net10.0/Arkiver.Pilot.dll --create $cases P22_1087
    if ($LASTEXITCODE) { throw 'Could not generate the synthetic case set.' }

    node addin/tests/rehearse.mjs --cases $cases --stamp $stamp
    if ($LASTEXITCODE) { throw 'The synthetic series failed the panel or restore rehearsal.' }

    Export-ArkiverZip $build 'Arkiver-ARE-win-x64' @('win-x64/Arkiver.exe','win-x64/e_sqlite3.dll',
        'win-x64/wwwroot/app.js','manifest.xml','PILOT.md','OPERATIONS.md','New-ArkiverConfig.ps1','New-ArkiverAppRegistration.ps1','Test-Client.ps1','ClientChecks.ps1') '(^|/)(Arkiver\.Pilot\.|Cases/)' 0
    Export-ArkiverZip $pilot 'Arkiver-Pilot-win-x64' @('win-x64/Arkiver.Pilot.exe','win-x64/Arkiver.Pilot.dll',
        'win-x64/Arkiver.dll','win-x64/e_sqlite3.dll','PILOT_TOOL.md','Cases/Start.html','Cases/series.json') '(^|/)(Arkiver\.exe|Manage-Arkiver\.ps1|wwwroot/)' 12
    Export-ArkiverZip $cases 'Arkiver-Cases' @('Start.html','series.json','Resultater.csv','SHA256SUMS') '\.(exe|dll|ps1|js|bat|cmd)$' 12
} finally { Pop-Location }
