#Requires -Version 7.2
# Exercises New-ArkiverAppRegistration.ps1 against a stand-in for Microsoft Graph. No sign-in, no network.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot '../deploy/New-ArkiverAppRegistration.ps1'
$users = [guid]::NewGuid(),[guid]::NewGuid()
$origin = 'https://arkiver.example.test:8443'
$global:ArkiverCalls = [Collections.Generic.List[object]]::new()
$global:ArkiverExisting = 0
$global:ArkiverFailAt = ''
function global:Get-MgContext { [pscustomobject]@{ TenantId = '11111111-1111-1111-1111-111111111111'; Account = 'admin@example.invalid' } }
function global:Invoke-MgGraphRequest {
    param($Method,$Uri,$Body,$ContentType,$OutputType)
    $data = if ($Body) { $Body | ConvertFrom-Json -AsHashtable } else { $null }
    $path = $Uri -replace '^https://graph\.microsoft\.com/v1\.0/',''
    $global:ArkiverCalls.Add([pscustomobject]@{ Method = $Method; Path = $path; Body = $data })
    if ($global:ArkiverFailAt -and "$Method $path" -like $global:ArkiverFailAt) { throw 'Forbidden' }
    if ($Method -eq 'GET') { return [pscustomobject]@{ value = @(1..3 | Select-Object -First $global:ArkiverExisting) } }
    [pscustomobject]@{ id = "object-$($global:ArkiverCalls.Count)"; appId = "app-$($global:ArkiverCalls.Count)" }
}
function Assert-Throws([scriptblock]$Command,[string]$Pattern) {
    try { & $Command | Out-Null } catch { if ($_.Exception.Message -like $Pattern) { return }; throw }
    throw "Expected a refusal like $Pattern"
}
try {
    $plan = & $script -Origin $origin -UserId $users
    if ($plan.Applied -or $global:ArkiverCalls.Count -or $plan.Panel.spa.redirectUris[0] -cne 'brk-multihub://arkiver.example.test:8443' -or
        $plan.Api.api.requestedAccessTokenVersion -ne 2) { throw 'Unexpected plan, or a call without -Apply.' }
    foreach ($bad in 'http://arkiver.example.test','https://arkiver.example.test/','https://arkiver.example.invalid','https://10.0.0.4','https://u@arkiver.example.test') {
        Assert-Throws { & $script -Origin $bad -UserId $users } '*HTTPS origin*'
    }
    Assert-Throws { & $script -Origin $origin -UserId $users[0],$users[0] } '*once*'
    & $script -Origin $origin -UserId $users -Apply -WhatIf | Out-Null
    if (@($global:ArkiverCalls | Where-Object Method -ne 'GET').Count) { throw 'WhatIf changed something.' }
    $global:ArkiverExisting = 1
    Assert-Throws { & $script -Origin $origin -UserId $users -Apply -Confirm:$false } '*already exists*'
    if (@($global:ArkiverCalls | Where-Object Method -ne 'GET').Count) { throw 'An existing registration was not respected.' }

    $global:ArkiverExisting = 0
    $global:ArkiverCalls.Clear()
    $result = & $script -Origin $origin -UserId $users -Apply -Confirm:$false
    $writes = @($global:ArkiverCalls | Where-Object Method -ne 'GET')
    $order = ($writes | ForEach-Object { "$($_.Method) $(($_.Path -split '/')[0])" }) -join '; '
    if ($order -cne 'POST applications; PATCH applications; POST servicePrincipals; POST applications; POST servicePrincipals; POST oauth2PermissionGrants; POST oauth2PermissionGrants') { throw "Unexpected calls: $order" }
    $scope = $writes[0].Body.api.oauth2PermissionScopes[0]
    $access = $writes[3].Body.requiredResourceAccess[0]
    if ($scope.value -cne 'Archive.Write' -or $writes[1].Body.identifierUris[0] -cne "api://$($result.ApiId)" -or
        $access.resourceAppId -cne $result.ApiId -or $access.resourceAccess[0].id -cne $scope.id -or $access.resourceAccess[0].type -cne 'Scope') { throw 'The panel does not ask for the scope of the API.' }
    foreach ($index in 0,1) {
        $grant = $writes[5 + $index].Body
        if ($grant.consentType -cne 'Principal' -or $grant.principalId -cne $users[$index].ToString() -or $grant.scope -cne 'Archive.Write') { throw 'Consent is wider than the named users.' }
    }
    if (!$result.Applied -or $result.ClientId -ceq $result.ApiId -or $result.TenantId -cne (Get-MgContext).TenantId) { throw 'Unexpected result.' }

    $global:ArkiverFailAt = 'POST servicePrincipals*'
    Assert-Throws { & $script -Origin $origin -UserId $users -Apply -Confirm:$false } '*Stopped half way*ApiId app-*Forbidden*'
    Write-Output 'Entra registration script OK against a stand-in for Graph. No tenant was contacted.'
} finally {
    Remove-Item -Path function:global:Get-MgContext,function:global:Invoke-MgGraphRequest
    Remove-Variable -Scope Global -Name ArkiverCalls,ArkiverExisting,ArkiverFailAt
}
