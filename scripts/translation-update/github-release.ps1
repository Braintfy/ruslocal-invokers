# GitHub release helpers for the translation channel. Dot-source only.
# The token comes from Git Credential Manager (the same login `git push` uses) and is never printed.
$ErrorActionPreference = 'Stop'
$script:releaseApi = 'https://api.github.com/repos/Braintfy/ruslocal-invokers'
$script:releasePrefix = 'https://github.com/Braintfy/ruslocal-invokers/releases/download/'

function Initialize-GitHubRelease {
    # A caller's UTF-8 $OutputEncoding would prefix a BOM and git rejects "missing protocol field".
    $OutputEncoding = New-Object Text.UTF8Encoding $false
    $credentialLines = "protocol=https`nhost=github.com`n`n" | git credential fill
    if ($LASTEXITCODE -ne 0) { throw 'GitHub credential lookup failed. Run "git push" once to log in.' }
    $credential = @{}
    foreach ($line in $credentialLines) {
        if ($line -match '^([^=]+)=(.*)$') { $credential[$matches[1]] = $matches[2] }
    }
    if (-not $credential.password) { throw 'Missing GitHub credential. Run "git push" once to log in.' }
    $script:releaseHeaders = @{
        Authorization = "Bearer $($credential.password)"
        Accept = 'application/vnd.github+json'
        'X-GitHub-Api-Version' = '2022-11-28'
        'User-Agent' = 'InvokersRu-release-publisher'
    }
}

function Invoke-ReleaseApi {
    param([string]$Method, [string]$Path, $Body)
    $arguments = @{ Method = $Method; Uri = "$script:releaseApi/$Path"; Headers = $script:releaseHeaders; TimeoutSec = 60 }
    if ($null -ne $Body) {
        $arguments.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 10 -Compress))
        $arguments.ContentType = 'application/json; charset=utf-8'
    }
    # Windows PowerShell 5.1 emits a JSON array as one Object[]; unroll it so list callers can filter by property.
    $response = Invoke-RestMethod @arguments
    if ($response -is [Array]) { foreach ($item in $response) { $item } } else { $response }
}

function Send-ReleaseAsset {
    param([long]$ReleaseId, [string]$File, [string]$Name)
    $hash = (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash.ToLowerInvariant()
    $assets = @(Invoke-ReleaseApi GET "releases/$ReleaseId/assets?per_page=100")
    $existing = @($assets | Where-Object name -CEQ $Name)
    if ($existing.Count -gt 0) {
        if ($existing.Count -ne 1 -or $existing[0].digest -ne "sha256:$hash") { throw "Conflicting existing asset: $Name" }
        return $existing[0]
    }
    $uri = "https://uploads.github.com/repos/Braintfy/ruslocal-invokers/releases/$ReleaseId/assets?name=$([Uri]::EscapeDataString($Name))"
    $asset = Invoke-RestMethod -Method Post -Uri $uri -Headers $script:releaseHeaders -ContentType 'application/octet-stream' -InFile $File -TimeoutSec 300
    if ($asset.digest -ne "sha256:$hash") { throw "Uploaded digest mismatch: $Name" }
    return $asset
}

function Test-PublicAsset {
    param([string]$Url, [string]$ExpectedHash, [string]$ScratchDirectory)
    if (-not $Url.StartsWith($script:releasePrefix, [StringComparison]::Ordinal)) { throw "Unexpected download origin: $Url" }
    [IO.Directory]::CreateDirectory($ScratchDirectory) | Out-Null
    # The mutable channel pointer can be served stale by GitHub's CDN for a few minutes after a rename.
    $attempts = 12
    for ($attempt = 1; $attempt -le $attempts; $attempt++) {
        $file = Join-Path $ScratchDirectory ([Guid]::NewGuid().ToString('N') + '.verify')
        try {
            Invoke-WebRequest -Uri $Url -OutFile $file -TimeoutSec 120 -UseBasicParsing
            if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ceq $ExpectedHash.ToUpperInvariant()) {
                Write-Host "  Проверено скачивание: $Url"
                return
            }
            Write-Host "  Попытка $attempt из ${attempts}: GitHub пока отдаёт старую версию, жду обновления кэша..."

        } catch {
            Write-Warning "Попытка $attempt скачать $Url не удалась: $($_.Exception.Message)"
        } finally {
            if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
        }
        if ($attempt -lt $attempts) { Start-Sleep -Seconds 20 }
    }
    throw "Public download did not match the expected hash: $Url"
}

# Publishes an already signed data release and then switches the single mutable channel pointer.
function Publish-DataRelease {
    param(
        [string]$ReleaseDirectory, [string]$ReleaseTag, [string]$Title, [string]$Notes,
        [string]$TargetCommit, [UInt64]$Sequence, [string]$PreviousEnvelopeSha256, [string]$ScratchDirectory
    )
    $channelTag = 'invokersru-update-channel-v1'
    $names = @('ru_RU.jsonl.br', 'update-envelope.json', 'update-manifest.payload.json', 'update-release-receipt.json')
    $hashes = @{}
    foreach ($name in $names) { $hashes[$name] = (Get-FileHash -LiteralPath (Join-Path $ReleaseDirectory $name) -Algorithm SHA256).Hash }

    try { $release = Invoke-ReleaseApi GET "releases/tags/$ReleaseTag" } catch {
        if ($null -eq $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 404) { throw }
        $release = Invoke-ReleaseApi POST 'releases' @{
            tag_name = $ReleaseTag; target_commitish = $TargetCommit; name = $Title
            prerelease = $true; draft = $false; make_latest = 'false'; body = $Notes
        }
    }
    if ($release.tag_name -cne $ReleaseTag -or $release.draft -ne $false) { throw 'Unexpected data release identity.' }
    foreach ($name in $names) {
        $asset = Send-ReleaseAsset -ReleaseId $release.id -File (Join-Path $ReleaseDirectory $name) -Name $name
        Test-PublicAsset $asset.browser_download_url $hashes[$name] $ScratchDirectory
    }

    $channel = Invoke-ReleaseApi GET "releases/tags/$channelTag"
    $assets = @(Invoke-ReleaseApi GET "releases/$($channel.id)/assets?per_page=100")
    if ($assets.Count -ge 100) { throw 'Channel assets require pagination; no pointer change made.' }
    $pointer = 'update-envelope.v1.json'
    $current = @($assets | Where-Object name -CEQ $pointer)
    $newDigest = 'sha256:' + $hashes['update-envelope.json'].ToLowerInvariant()
    $oldDigest = 'sha256:' + $PreviousEnvelopeSha256.ToLowerInvariant()
    $archiveName = "update-envelope.v1.sequence-$($Sequence - 1).archived.json"
    $stageName = "update-envelope.v1.sequence-$Sequence.staged.json"
    if ($current.Count -gt 1) { throw 'Duplicate channel pointers.' }
    if ($current.Count -eq 1 -and $current[0].digest -ceq $newDigest) {
        Write-Host "  Канал уже указывает на выпуск $Sequence."
        return $release.html_url
    }
    if ($current.Count -eq 1 -and $current[0].digest -cne $oldDigest) { throw 'Канал изменился после подготовки: кто-то опубликовал другой выпуск. Ничего не переключено.' }
    $archive = @($assets | Where-Object name -CEQ $archiveName)
    if ($archive.Count -gt 1 -or ($archive.Count -eq 1 -and $archive[0].digest -cne $oldDigest)) { throw 'Unexpected predecessor archive.' }
    if ($current.Count -eq 0 -and $archive.Count -ne 1) { throw 'Neither the previous head nor its archive exists.' }
    $staged = Send-ReleaseAsset -ReleaseId $channel.id -File (Join-Path $ReleaseDirectory 'update-envelope.json') -Name $stageName
    Test-PublicAsset $staged.browser_download_url $hashes['update-envelope.json'] $ScratchDirectory
    if ($current.Count -eq 1) {
        if ($archive.Count -ne 0) { throw 'Predecessor archive already exists.' }
        $saved = Invoke-ReleaseApi PATCH "releases/assets/$($current[0].id)" @{ name = $archiveName }
        if ($saved.name -cne $archiveName -or $saved.digest -cne $oldDigest) { throw 'Could not preserve previous pointer.' }
    }
    $published = Invoke-ReleaseApi PATCH "releases/assets/$($staged.id)" @{ name = $pointer }
    if ($published.name -cne $pointer -or $published.digest -cne $newDigest) { throw 'Could not switch translation channel.' }
    Test-PublicAsset $published.browser_download_url $hashes['update-envelope.json'] $ScratchDirectory
    return $release.html_url
}
