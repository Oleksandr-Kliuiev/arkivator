# Local validation is separated from HTTP so the same checks can be exercised offline.
function Test-ArkiverManifestContent {
    param([string]$Content, [uri]$Origin)
    $xml = [xml]::new()
    $xml.XmlResolver = $null
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.MaxCharactersInDocument = 262144
    $reader = [Xml.XmlReader]::Create([IO.StringReader]::new($Content),$settings)
    try { $xml.Load($reader) } finally { $reader.Dispose() }
    $url = [uri]::new($Origin,'index.html').AbsoluteUri
    $panels = $xml.SelectNodes("//*[local-name()='SourceLocation' and @DefaultValue] | //*[local-name()='Url' and @id='Panel.Url']")
    $pin = $xml.SelectNodes("//*[local-name()='SupportsPinning' and text()='true']")
    $rights = $xml.SelectNodes("//*[local-name()='Permissions']")
    if ($xml.OfficeApp.Id -ne '29efa8cf-4f29-4634-b859-87501bfd9d91' -or
        $xml.OfficeApp.Version -ne '1.0.7.0' -or $Content.Contains('__ORIGIN__') -or
        $rights.Count -ne 1 -or $rights[0].InnerText -cne 'ReadItem' -or
        $panels.Count -ne 3 -or $pin.Count -ne 1 -or
        @($panels | Where-Object { $_.DefaultValue -cne $url }).Count) {
        throw 'Unexpected manifest version, permissions, add-in ID, panel origin or pinning.'
    }
    return $xml.OfficeApp.Version
}

function Invoke-ArkiverClientChecks {
    param(
        [Parameter(Mandatory)][uri]$Origin,
        [Parameter(Mandatory)][scriptblock]$Request
    )
    if (!$Origin.IsAbsoluteUri -or $Origin.Scheme -ne 'https' -or $Origin.UserInfo -or
        $Origin.PathAndQuery -ne '/' -or $Origin.Fragment -or $Origin.HostNameType -ne 'Dns') {
        throw 'Supply the HTTPS origin of the internal service.'
    }

    $manifest = $null
    foreach ($path in 'health','index.html','app.js','panel.css','help.html','manifest.xml','icon-32.png','api/config') {
        $page = & $Request 'GET' ([uri]::new($Origin,$path))
        if ($page.StatusCode -ne 200 -or $page.RawContentLength -lt 1) { throw "Failed to load $path." }
        if ($path -in 'health','api/config','manifest.xml','index.html') {
            $body = if ($page.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($page.Content) } else { $page.Content }
            if ($path -eq 'health' -and ($body | ConvertFrom-Json).status -cne 'up') { throw 'Health check failed.' }
            if ($path -eq 'manifest.xml') { $manifest = Test-ArkiverManifestContent $body $Origin }
            if ($path -eq 'index.html' -and (!$body.Contains('officeapis.public.onecdn.static.microsoft/1/office.js') -or
                !$body.Contains('/app.js') -or $body.Contains('id="sandbox"'))) { throw 'Unexpected add-in page.' }
            if ($path -eq 'api/config') {
                $config = $body | ConvertFrom-Json
                foreach ($id in $config.clientId,$config.tenantId,$config.apiId) {
                    if ([guid]$id -eq [guid]::Empty) { throw 'The add-in is not configured.' }
                }
                if ([guid]$config.clientId -eq [guid]$config.apiId -or
                    [long]$config.maxBytes -lt 1024 -or [long]$config.maxBytes -gt 104857600) {
                    throw 'Unexpected client settings.'
                }
            }
        }
    }

    # Empty PUT, no project/phase headers. No credential, token or mail bytes are sent.
    $receipt = 'api/archives/' + [guid]::NewGuid().ToString()
    $move = 'api/corrections/' + [guid]::NewGuid().ToString()
    $routes = [ordered]@{
        GET = @('api/session','api/projects/recent',$receipt,$move)
        POST = @('api/projects/resolve','api/projects/search','api/archives/history',
            'api/corrections/preview',$move,($receipt + '/check'))
        PUT = @($receipt)
    }
    $denied = 0
    foreach ($method in $routes.Keys) {
        foreach ($path in $routes[$method]) {
            $response = & $Request $method ([uri]::new($Origin,$path))
            if ($response.StatusCode -ne 401) { throw "Expected HTTP 401 for anonymous $method $path." }
            $denied++
        }
    }
    [pscustomobject]@{ ManifestVersion = $manifest; AnonymousDenied = $denied }
}
