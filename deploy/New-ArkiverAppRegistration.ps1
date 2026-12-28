#Requires -Version 7.4
# Creates the two Entra registrations from OPERATIONS.md. Without -Apply it only shows what
# would be created: no sign-in, no network. With -Apply it uses the Microsoft Graph session
# an administrator has opened. It never deletes or changes an existing registration.
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)][string]$Origin,
    [Parameter(Mandatory)][guid[]]$UserId,
    [ValidatePattern('^[\w .-]{3,60}$')][string]$Name = 'Arkiver ARE',
    [switch]$Apply
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$address = $null
if (![uri]::TryCreate($Origin,'Absolute',[ref]$address) -or $address.Scheme -ne 'https' -or $address.UserInfo -or
    $address.HostNameType -ne 'Dns' -or $address.GetLeftPart('Authority') -cne $Origin -or $address.Host.EndsWith('.invalid')) {
    throw 'Use the real HTTPS origin of the service, without a path or trailing slash.'
}
if (!$UserId.Count -or $UserId -contains [guid]::Empty -or @($UserId | Select-Object -Unique).Count -ne $UserId.Count) {
    throw 'Give the Object ID of each pilot user once.'
}

$scope = [guid]::NewGuid().ToString()
$api = [ordered]@{
    displayName = "$Name API"
    signInAudience = 'AzureADMyOrg'
    api = [ordered]@{
        requestedAccessTokenVersion = 2   # The service only accepts version 2 tokens.
        oauth2PermissionScopes = @([ordered]@{
            id = $scope; value = 'Archive.Write'; type = 'Admin'; isEnabled = $true
            adminConsentDisplayName = 'Arkivere e-post i prosjektmapper'
            adminConsentDescription = 'Lar Arkiver lagre valgt e-post i prosjektmappene brukeren har tilgang til.'
        })
    }
}
$panel = [ordered]@{
    displayName = "$Name Outlook"
    signInAudience = 'AzureADMyOrg'
    # Outlook brokers the sign-in. The address is the origin of the panel, port included.
    spa = [ordered]@{ redirectUris = @('brk-multihub://' + $address.Authority) }
    requiredResourceAccess = @([ordered]@{
        resourceAppId = '<ApiId>'
        resourceAccess = @([ordered]@{ id = $scope; type = 'Scope' })
    })
}
$plan = [pscustomobject]@{
    Applied = $false
    Api = $api
    ApiIdentifier = 'api://<ApiId>'
    Panel = $panel
    Consent = "Archive.Write for $($UserId.Count) named user(s) only. No access to mail, Graph or other users."
    GraphPermissions = 'Application.ReadWrite.All, DelegatedPermissionGrant.ReadWrite.All'
}
if (!$Apply) { return $plan }

if (!(Get-Command Invoke-MgGraphRequest -ErrorAction SilentlyContinue)) {
    throw 'Install the module Microsoft.Graph.Authentication first.'
}
$session = Get-MgContext
if (!$session) {
    throw "Sign in first: Connect-MgGraph -Scopes 'Application.ReadWrite.All','DelegatedPermissionGrant.ReadWrite.All'"
}
function Send-Graph([string]$Method,[string]$Path,$Body) {
    $call = @{ Method = $Method; Uri = "https://graph.microsoft.com/v1.0/$Path"; OutputType = 'PSObject' }
    if ($Body) { $call.Body = $Body | ConvertTo-Json -Depth 10; $call.ContentType = 'application/json' }
    Invoke-MgGraphRequest @call
}
foreach ($title in $api.displayName,$panel.displayName) {
    $found = Send-Graph GET ("applications?`$select=appId&`$filter=" + [uri]::EscapeDataString("displayName eq '$title'"))
    if (@($found.value).Count) { throw "A registration named '$title' already exists. Review it, or choose another -Name." }
}
if (!$PSCmdlet.ShouldProcess("tenant $($session.TenantId) as $($session.Account)","Create '$($api.displayName)' and '$($panel.displayName)'")) { return $plan }

$created = [ordered]@{}
try {
    $apiApp = Send-Graph POST 'applications' $api
    $created.ApiId = $apiApp.appId
    $null = Send-Graph PATCH "applications/$($apiApp.id)" @{ identifierUris = @("api://$($apiApp.appId)") }
    $apiService = Send-Graph POST 'servicePrincipals' @{ appId = $apiApp.appId }

    $panel.requiredResourceAccess[0].resourceAppId = $apiApp.appId
    $panelApp = Send-Graph POST 'applications' $panel
    $created.ClientId = $panelApp.appId
    $panelService = Send-Graph POST 'servicePrincipals' @{ appId = $panelApp.appId }

    foreach ($user in $UserId) {
        $null = Send-Graph POST 'oauth2PermissionGrants' ([ordered]@{
            clientId = $panelService.id; consentType = 'Principal'; principalId = $user.ToString()
            resourceId = $apiService.id; scope = 'Archive.Write'
        })
    }
} catch {
    $ids = ($created.GetEnumerator() | ForEach-Object { "$($_.Key) $($_.Value)" }) -join ', '
    throw "Stopped half way. Created so far: $(if ($ids) { $ids } else { 'nothing' }). Review them in Entra before a new attempt. $($_.Exception.Message)"
}
# These values go to New-ArkiverConfig.ps1.
[pscustomobject]@{
    Applied = $true
    TenantId = $session.TenantId
    ClientId = $panelApp.appId
    ApiId = $apiApp.appId
    UserId = $UserId
    Origin = $Origin
}
