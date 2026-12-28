#Requires -Version 7.4
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Check','Diagnose','Review','Release','Backup','Access','Manifest','Register','Start','Stop','Remove')]
    [string]$Action,
    [string]$Config,
    [string]$OutputFile,
    [string]$OutputFolder,
    [string]$OperationId
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$name = 'ArkiverARE'
$exe = Join-Path $PSScriptRoot 'win-x64/Arkiver.exe'

# Restart after a crash: at once, then after a minute, then stay down for IT. A broken
# configuration therefore cannot loop. The count starts again after a day without failure.
function Set-Recovery {
    & sc.exe failure $name reset= 86400 actions= restart/5000/restart/60000 | Out-Null
    if ($LASTEXITCODE) { throw 'Could not set the recovery actions of the service.' }
}

if ($Action -in 'Manifest','Check','Register','Access','Diagnose','Review','Release','Backup') {
    if (!$Config) { throw 'A local configuration path is required.' }
    $Config = (Resolve-Path -LiteralPath $Config).Path
    if ($Action -in 'Review','Release','Backup') {
        if (!$IsWindows -or $Config.StartsWith('\\')) { throw 'Run this locally on the Windows server.' }
        if ($Action -eq 'Review') {
            # Names archived files, which hold sender and subject. Keep the output inside IT.
            $json = & $exe --review $Config
            if ($LASTEXITCODE -notin 0,2 -or !$json) { throw 'Cannot read configuration or the ledger.' }
            $json | ConvertFrom-Json
            return
        }
        if ($Action -eq 'Backup') {
            # The service may keep running. Copy the ledger first and the project files after it.
            if (!$OutputFolder -or ![IO.Path]::IsPathFullyQualified($OutputFolder) -or
                (Test-Path -LiteralPath $OutputFolder)) { throw 'Specify a new local folder with -OutputFolder.' }
            if ($PSCmdlet.ShouldProcess($OutputFolder,'Copy the ledger')) {
                $json = & $exe --backup $Config $OutputFolder
                if ($LASTEXITCODE -or !$json) { throw 'Could not copy the ledger.' }
                $json | ConvertFrom-Json
            }
            return
        }
        if ($OperationId -notmatch '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$') {
            throw 'Give the operation ID from the review list.'
        }
        $service = Get-Service -Name $name -ErrorAction SilentlyContinue
        if ($service -and $service.Status -ne 'Stopped') { throw 'Stop the service first: the ledger has one owner.' }
        if ($PSCmdlet.ShouldProcess($OperationId,'Give up the reserved file name and leave any file in place')) {
            $json = & $exe --release $Config $OperationId
            if ($LASTEXITCODE -notin 0,2 -or !$json) { throw 'Cannot read configuration or the ledger.' }
            $json | ConvertFrom-Json
        }
        return
    }
    if ($Action -eq 'Diagnose') {
        if (!$IsWindows -or $Config.StartsWith('\\')) { throw 'Run diagnostics locally on the Windows server.' }
        $json = & $exe --diagnose $Config
        if ($LASTEXITCODE -notin 0,2 -or !$json) { throw 'Cannot read configuration or run diagnostics.' }
        $report = $json | ConvertFrom-Json
        $service = Get-Service -Name $name -ErrorAction SilentlyContinue
        $status = if ($service) { $service.Status.ToString() } else { 'NotInstalled' }
        $report | Add-Member -NotePropertyName Service -NotePropertyValue $status
        if ($status -ne 'Running') { $report.NeedsAttention = $true }
        $report
        return
    }
    $options = Get-Content -LiteralPath $Config -Raw | ConvertFrom-Json
    if ($Action -in 'Check','Register','Access') {
        $names = [ordered]@{ sales = '1-Salsfase'; design = '2-Prosjekteringsfase'; purchase = '3-Prosjektinnkjøp' }
        if ($options.PSObject.Properties['Phases'] -and $null -ne $options.Phases) {
            $names = [ordered]@{}
            foreach ($entry in $options.Phases) {
                if ($names.Contains($entry.Id)) { throw "Phase $($entry.Id) is listed twice." }
                $names[$entry.Id] = $entry.Name
            }
        }
        $matrix = foreach ($grant in $options.Grants) {
            $assignments = @{}
            foreach ($code in $grant.Projects) { $assignments[$code] = @($names.Keys) }
            if ($grant.PSObject.Properties['PhaseAccess'] -and $null -ne $grant.PhaseAccess) {
                foreach ($item in $grant.PhaseAccess.PSObject.Properties) {
                    if ($assignments.ContainsKey($item.Name) -or !$item.Value -or
                        @($item.Value | Where-Object { $_ -cnotin $names.Keys }).Count) {
                        throw "Invalid or overlapping phase rule for $($item.Name)."
                    }
                    $assignments[$item.Name] = @($item.Value)
                }
            }
            $moveProjects = @()
            if ($grant.PSObject.Properties['MoveProjects'] -and $null -ne $grant.MoveProjects) {
                $moveProjects = @($grant.MoveProjects)
                foreach ($code in $moveProjects) {
                    if ($code -cnotin $assignments.Keys -or $assignments[$code].Count -lt 2 -or
                        @($moveProjects | Where-Object { $_ -ceq $code }).Count -gt 1) {
                        throw "Invalid move permission for $code."
                    }
                }
            }
            foreach ($code in ($assignments.Keys | Sort-Object)) {
                foreach ($phase in $names.Keys) {
                    [pscustomobject]@{
                        UserId = $grant.UserId
                        Project = $code
                        Phase = $names[$phase]
                        Granted = $phase -cin $assignments[$code]
                        CanMove = $code -cin $moveProjects -and $phase -cin $assignments[$code]
                    }
                }
            }
        }
        if ($Action -eq 'Access') {
            # Planned application permissions only. This does not read NTFS or the mailbox.
            $matrix
            return
        }
    }
    $origin = [uri]$options.Origin
    if ($origin.Scheme -ne 'https' -or $origin.UserInfo -or
        $origin.HostNameType -ne 'Dns' -or $origin.GetLeftPart('Authority') -cne $options.Origin -or
        $origin.Host.EndsWith('.invalid')) {
        throw 'Use the real HTTPS origin, without a path or trailing slash.'
    }
}
if ($Action -eq 'Manifest') {
    if (!$OutputFile -or (Test-Path -LiteralPath $OutputFile)) { throw 'Specify a new manifest filename.' }
    $template = Join-Path $PSScriptRoot 'manifest.xml'
    if (!(Test-Path -LiteralPath $template)) { $template = Join-Path $PSScriptRoot '../server/manifest.xml' }
    $xml = [IO.File]::ReadAllText($template).Replace('__ORIGIN__',$options.Origin)
    [xml]$parsed = $xml
    if ($parsed.OfficeApp.Permissions -ne 'ReadItem' -or $xml.Contains('__ORIGIN__')) { throw 'Invalid template.' }
    if ($PSCmdlet.ShouldProcess($OutputFile,'Create Outlook manifest')) {
        $xml | Out-File -FilePath $OutputFile -Encoding utf8NoBOM -NoClobber
    }
    return
}
if (!$IsWindows) { throw 'Run service management on the Windows file server.' }
if ($Action -in 'Check','Register') {
    if ($Config.Contains('"') -or $Config.StartsWith('\\') -or $exe.Contains('"')) { throw 'Use local paths.' }
    if ($Config.StartsWith((Join-Path $PSScriptRoot 'win-x64\wwwroot'),[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Configuration must be outside the web root.'
    }
    & $exe --check $Config
    if ($LASTEXITCODE -ne 0) { throw 'Preflight failed.' }
    $missing = 0
    $directories = Get-ChildItem -LiteralPath $options.ProjectRoot -Directory
    $codes = $matrix | Where-Object Granted | Select-Object -ExpandProperty Project -Unique
    foreach ($code in $codes) {
        $items = @($directories | Where-Object { $_.Name -match ('^' + [regex]::Escape($code).Replace('_','[ _-]') + '($|[ _-])') })
        if ($items.Count -ne 1 -or ($items[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Missing, linked or ambiguous project $code."
        }
        foreach ($phase in $names.Values) {
            $folder = Join-Path $items[0].FullName $phase
            if (!(Test-Path -LiteralPath $folder -PathType Container)) {
                Write-Warning "Missing $phase in $code"
                $missing++
            } elseif ((Get-Item -LiteralPath $folder).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Linked folder in $code."
            }
        }
    }
    if ($missing) { Write-Warning 'Only existing phases will appear in the panel.' }
    if ($Action -eq 'Check') { return }
}
$existing = Get-Service -Name $name -ErrorAction SilentlyContinue
switch ($Action) {
    'Register' {
        if ($existing) { throw 'Service already exists. Review the current installation before changing it.' }
        if ($PSCmdlet.ShouldProcess($name,'Register a stopped service under its virtual account')) {
            $binary = '"{0}" --config "{1}"' -f $exe,$Config
            & sc.exe create $name binPath= $binary start= demand obj= "NT SERVICE\$name" DisplayName= 'ARE Arkiver'
            if ($LASTEXITCODE) { throw 'Service registration failed.' }
            Set-Recovery
            Write-Output "Grant minimum permissions to NT SERVICE\$name before starting the service."
        }
    }
    'Start' {
        if (!$existing) { throw 'Service is not registered.' }
        if ($PSCmdlet.ShouldProcess($name,'Start and enable automatic start')) {
            # Also brings an installation registered by an earlier version up to date.
            Set-Recovery
            Set-Service -Name $name -StartupType Manual
            Start-Service -Name $name
            (Get-Service $name).WaitForStatus('Running',[TimeSpan]::FromSeconds(30))
            Set-Service -Name $name -StartupType Automatic
        }
    }
    'Stop' {
        if ($existing -and $PSCmdlet.ShouldProcess($name,'Disable autostart and stop')) {
            Set-Service -Name $name -StartupType Disabled
            Stop-Service -Name $name
            (Get-Service $name).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
        }
    }
    'Remove' {
        if (!$existing) { return }
        if ($existing.Status -ne 'Stopped') { throw 'Stop the service first.' }
        if ($PSCmdlet.ShouldProcess($name,'Remove the service registration only')) {
            Remove-Service -Name $name
        }
    }
}
