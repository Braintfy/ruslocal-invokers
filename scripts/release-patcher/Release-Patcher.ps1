<#
Выпуск Windows-патчера одной командой (только на ПК владельца).

  Status  : версия в коде, версия у игроков, собран ли установщик.
  Build   : собирает установщик для версии из src\InvokersRu.Gui\InvokersRu.Gui.csproj.
  Publish : подписывает обновление, выкладывает его на GitHub, обновляет ссылки на скачивание
            и последним шагом переключает канал автообновления. Можно запускать повторно: сделанные шаги пропускаются.

Текст для игроков: work\patcher-<версия>\notes.ru.txt (или -NotesFile).
#>
[CmdletBinding()]
param(
    [ValidateSet('Status', 'Build', 'Publish')]
    [string]$Action = 'Status',
    [string]$NotesFile,
    [string]$Title,
    [switch]$DryRun,
    [switch]$Json
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$utf8 = New-Object Text.UTF8Encoding($false)

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$workRoot = Join-Path $repo 'work'
$keyRoot = Join-Path $env:LOCALAPPDATA 'InvokersRuReleaseKeys\update-signing-v1'
$releaseTag = 'v3.1.4-preview'                       # versioned installers, signed envelopes, main download alias
$aliasTags = @('v3.1.4-preview', 'v3.1.2-preview')   # old download links that always serve the newest installer
$channelTag = 'invokersru-update-channel-v1'
$pointerName = 'patcher-update.v1.json'
$publicPrefix = 'https://github.com/Braintfy/ruslocal-invokers/releases/download/'
# Bootstrap catalog pinned by config\runtime-cache-profile.0.60.1247.json; rebuilt byte-exact from git.
$bootstrapCommit = 'cf144f0c5840e5a24d0717eaec7f952ae7a8fbcc'
$bootstrapSha256 = '78D129B19F4619754BEE92AB876DA24FECC73807032D4A13B27CEAA5EE9619D1'

function Say([string]$Text) { Write-Host $Text -ForegroundColor Cyan }
function Step([string]$Text) { Write-Host ''; Write-Host "== $Text" -ForegroundColor Yellow }
function Stop-WithAdvice([string]$Text) { Write-Host ''; Write-Host $Text -ForegroundColor Red; exit 2 }
function Hash([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
function Read-Json([string]$Path) { Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json }
function Invoke-Script([string]$Relative, [hashtable]$Arguments) {
    $global:LASTEXITCODE = 0
    & (Join-Path $repo $Relative) @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$Relative failed ($LASTEXITCODE)" }
}

function Get-SourceVersion {
    $versions = foreach ($project in @('src\InvokersRu.Gui\InvokersRu.Gui.csproj', 'src\InvokersRu.Cli\InvokersRu.Cli.csproj')) {
        $text = [IO.File]::ReadAllText((Join-Path $repo $project))
        if ($text -notmatch '<Version>(\d+\.\d+\.\d+)-preview</Version>') { throw "No <Version>X.Y.Z-preview</Version> in $project" }
        $matches[1]
    }
    if ($versions[0] -cne $versions[1]) { Stop-WithAdvice "Версии GUI ($($versions[0])) и CLI ($($versions[1])) в коде различаются." }
    return $versions[0]
}

function Get-PublishedPatcher {
    # Display and sequence hint only: the signing tool enforces the protected history chain itself.
    $url = "$publicPrefix$channelTag/$pointerName" + '?nocache=' + [Guid]::NewGuid().ToString('N')
    try { $envelope = Invoke-RestMethod -Uri $url -TimeoutSec 60 -UseBasicParsing }
    catch {
        # A crash between archiving the old pointer and renaming the staged one leaves no pointer:
        # fall back to the newest archived pointer so Publish can rerun and finish the switch.
        $listing = Invoke-RestMethod -Uri "https://api.github.com/repos/Braintfy/ruslocal-invokers/releases/tags/$channelTag" -TimeoutSec 60 -UseBasicParsing
        $archived = @($listing.assets | ForEach-Object { $_ } | Where-Object { $_.name -match '^patcher-update\.v1\.sequence-(\d+)\.archived\.json$' } |
            Sort-Object { [long]($_.name -replace '^patcher-update\.v1\.sequence-(\d+)\.archived\.json$', '$1') } | Select-Object -Last 1)
        if ($archived.Count -eq 0) { throw }
        Write-Warning "Указатель $pointerName не найден; беру последний архивный $($archived[0].name)."
        $envelope = Invoke-RestMethod -Uri $archived[0].browser_download_url -TimeoutSec 60 -UseBasicParsing
    }
    $payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($envelope.payload_b64)) | ConvertFrom-Json
    return [pscustomobject]@{ Version = [string]$payload.version; Sequence = [long]$payload.sequence; Expires = [string]$payload.expires_utc }
}

function Get-Paths([string]$Version) {
    $folder = Join-Path $workRoot "patcher-$Version"
    $installerDir = Join-Path $workRoot "installer-$Version-preview-final"
    $installerName = "InvokersRu-3.1-Preview-$Version-preview-win-x64.exe"
    return [pscustomobject]@{
        Folder = $folder; InstallerDir = $installerDir; InstallerName = $installerName
        Installer = Join-Path $installerDir $installerName
        BuildInfo = Join-Path $folder 'build.json'; Notes = Join-Path $folder 'notes.ru.txt'
        Signed = Join-Path $folder 'channel'
    }
}

$version = Get-SourceVersion
$paths = Get-Paths $version

# ---------------------------------------------------------------- Status
if ($Action -eq 'Status' -and $Json) {
    $published = Get-PublishedPatcher
    [ordered]@{ published_version = $published.Version; published_sequence = $published.Sequence; source_version = $version
        installer = $(if (Test-Path -LiteralPath $paths.Installer) { $paths.Installer } else { $null })
        notes_file = $paths.Notes; notes_present = (Test-Path -LiteralPath $paths.Notes)
        newer_in_source = ([version]$version -gt [version]$published.Version) } | ConvertTo-Json -Compress
    exit 0
}
if ($Action -eq 'Status') {
    $published = Get-PublishedPatcher
    Say "У игроков: патчер $($published.Version) (выпуск канала $($published.Sequence))."
    Say "В коде: $version."
    if (Test-Path -LiteralPath $paths.Installer) { Say "Установщик $version собран: $($paths.Installer)" }
    elseif ([version]$version -gt [version]$published.Version) { Say "Установщик $version ещё не собран." }
    if ([version]$version -le [version]$published.Version) { Say 'Новой версии в коде нет: выпускать нечего.' }
    elseif (-not (Test-Path -LiteralPath $paths.Notes)) { Say "Текст для игроков ещё не написан: $($paths.Notes)" }
    exit 0
}

# ---------------------------------------------------------------- Build
if ($Action -eq 'Build') {
    $free = [math]::Round((Get-PSDrive -Name $repo.Substring(0, 1)).Free / 1GB, 1)
    if ($free -lt 50) { Stop-WithAdvice "На диске осталось $free ГБ (меньше 50). Освободите место." }
    if (Test-Path -LiteralPath $paths.InstallerDir) { Stop-WithAdvice "Папка установщика $version уже есть: $($paths.InstallerDir)" }
    $dirty = @(git -C $repo status --porcelain --untracked-files=no)
    if ($dirty.Count -gt 0) { Stop-WithAdvice "В репозитории есть незакоммиченные изменения:`n$($dirty -join "`n")`nУстановщик собирается только из сохранённого кода." }
    git -C $repo fetch -q origin main
    git -C $repo merge-base --is-ancestor HEAD origin/main
    if ($LASTEXITCODE -ne 0) { Stop-WithAdvice 'Текущий коммит ещё не отправлен на GitHub (git push). Установщик ссылается на исходный коммит, он должен быть публичным.' }
    $commit = (git -C $repo rev-parse HEAD).Trim()

    [IO.Directory]::CreateDirectory($paths.Folder) | Out-Null
    $stage = Join-Path $paths.Folder ('build-' + [Guid]::NewGuid().ToString('N'))
    try {
        Step "Готовлю базовый каталог из коммита $($bootstrapCommit.Substring(0, 7))"
        New-Item -ItemType Directory -Path $stage | Out-Null
        $zip = Join-Path $stage 'bootstrap.zip'
        git -C $repo archive --format=zip "--output=$zip" $bootstrapCommit translations/ru_RU.jsonl
        if ($LASTEXITCODE -ne 0) { throw 'git archive failed.' }
        Expand-Archive -LiteralPath $zip -DestinationPath (Join-Path $stage 'bootstrap')
        $bootstrap = Join-Path $stage 'bootstrap\translations\ru_RU.jsonl'
        if ((Hash $bootstrap) -cne $bootstrapSha256) { throw 'Bootstrap catalog hash mismatch.' }

        Step "Собираю программу $version"
        $payload = Join-Path $stage 'payload'
        Invoke-Script 'scripts\publish-windows-preview.ps1' @{ OutputDirectory = $payload; AppVersion = "$version-preview"
            TranslationCatalog = $bootstrap; RuntimeCacheProfile = 'config\runtime-cache-profile.0.60.1247.json'
            SignedUpdateChannelConfig = 'config\signed-update-channel.v1.json' }

        Step 'Проверяю пакет'
        Invoke-Script 'scripts\test-windows-packaging.ps1' @{ PayloadDirectory = $payload; AppVersion = "$version-preview" }
        Invoke-Script 'scripts\build-installer.ps1' @{ InputDirectory = $payload; AppVersion = "$version-preview"; VerifyOnly = $true }

        Step 'Собираю установщик'
        # Built inside the stage and moved into place only with build.json written: an interrupted Build leaves nothing half-done.
        $stagedInstallerDir = Join-Path $stage 'installer'
        Invoke-Script 'scripts\build-installer.ps1' @{ InputDirectory = $payload; AppVersion = "$version-preview"; OutputDirectory = $stagedInstallerDir }
        $stagedInstaller = Join-Path $stagedInstallerDir $paths.InstallerName
        if (-not (Test-Path -LiteralPath $stagedInstaller)) { throw "Installer was not produced: $stagedInstaller" }
        $info = [ordered]@{ version = $version; commit = $commit; installer = $paths.InstallerName
            sha256 = Hash $stagedInstaller; bytes = (Get-Item -LiteralPath $stagedInstaller).Length
            built_utc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ') }
        [IO.File]::WriteAllText($paths.BuildInfo, (($info | ConvertTo-Json) + "`n"), $utf8)
        Move-Item -LiteralPath $stagedInstallerDir -Destination $paths.InstallerDir
    } finally {
        if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    }
    Say "Готово: $($paths.Installer)"
    Say "SHA-256: $($info.sha256)"
    if (-not (Test-Path -LiteralPath $paths.Notes)) { Say "Перед публикацией напишите текст для игроков в $($paths.Notes)" }
    exit 0
}

# ---------------------------------------------------------------- Publish
$published = Get-PublishedPatcher
if (-not $DryRun -and [version]$version -le [version]$published.Version) {
    if ($published.Version -ceq $version) { Say "Патчер $version уже опубликован (выпуск канала $($published.Sequence))."; exit 0 }
    Stop-WithAdvice "В коде $version, а у игроков уже $($published.Version)."
}
if (-not (Test-Path -LiteralPath $paths.Installer) -or -not (Test-Path -LiteralPath $paths.BuildInfo)) {
    Stop-WithAdvice "Установщик $version ещё не собран. Сначала выполните -Action Build."
}
$build = Read-Json $paths.BuildInfo
$installerHash = Hash $paths.Installer
if ($installerHash -cne $build.sha256) { Stop-WithAdvice 'Установщик изменился после сборки. Соберите его заново.' }
$notes = if ($NotesFile) { $NotesFile } else { $paths.Notes }
if (-not (Test-Path -LiteralPath $notes) -or [string]::IsNullOrWhiteSpace([IO.File]::ReadAllText($notes))) {
    Stop-WithAdvice "Нет текста для игроков. Напишите его в $notes"
}
$notesText = [IO.File]::ReadAllText($notes).Trim()

if ($DryRun) {
    # The release tool verifies against the players' pinned public key, so a throwaway key cannot sign.
    # A dry run checks every precondition and the GitHub state without signing or uploading.
    Step 'Проверка без публикации'
    if (-not (Test-Path -LiteralPath (Join-Path $keyRoot 'update-signing-private.pem'))) { Stop-WithAdvice 'Ключ подписи не найден на этом ПК.' }
    . (Join-Path $repo 'scripts\translation-update\github-release.ps1')
    Initialize-GitHubRelease
    foreach ($tag in @($aliasTags + $channelTag)) { $null = Invoke-ReleaseApi GET "releases/tags/$tag"; Say "  Доступ к выпуску $tag есть." }
    Say "  Установщик: $($paths.Installer) ($installerHash)"
    Say "  Подпись получит выпуск канала $($published.Sequence + 1); сейчас у игроков $($published.Version)."
    Say 'Проверка пройдена. Ничего не подписано и не опубликовано.'
    exit 0
}
Step 'Подписываю обновление патчера'
$sequence = $published.Sequence + 1
$envelopeFile = Join-Path $paths.Signed 'patcher-update.v1.json'
$payloadFile = Join-Path $paths.Signed 'patcher-update.payload.json'
$historyEntry = Join-Path $keyRoot ('patcher-history-v1\sequence-{0:D8}.json' -f $sequence)
$interrupted = "Подпись прервалась после того, как выпуск канала $sequence был зарезервирован. " +
    "Скопируйте $historyEntry в $envelopeFile (создав папку) и запустите публикацию снова. Номер повторно не используется."
if (Test-Path -LiteralPath $paths.Signed) {
    if (-not (Test-Path -LiteralPath $envelopeFile)) { Stop-WithAdvice $interrupted }
    if (-not (Test-Path -LiteralPath $payloadFile)) {
        # The tool writes the envelope first; the readable payload is the exact signed bytes inside it.
        [IO.File]::WriteAllBytes($payloadFile, [Convert]::FromBase64String((Read-Json $envelopeFile).payload_b64))
        Say 'Восстановлен файл patcher-update.payload.json из подписанного конверта.'
    }
    $signedPayload = Read-Json $payloadFile
    if ($signedPayload.version -cne $version -or $signedPayload.installer_sha256 -cne $installerHash) {
        Stop-WithAdvice "В $($paths.Signed) лежит подпись для другого установщика. Разберитесь вручную."
    }
    $sequence = [long]$signedPayload.sequence
    Say "Используется уже подписанное обновление (выпуск канала $sequence)."
} else {
    & (Join-Path $repo 'scripts\update-channel\New-PatcherUpdate.ps1') -Installer $paths.Installer -Version $version -ReleaseTag $releaseTag `
        -Sequence $sequence -PrivateKey (Join-Path $keyRoot 'update-signing-private.pem') -OutputDirectory $paths.Signed -NotesFile $notes | Out-Host
    if ($LASTEXITCODE -ne 0) {
        if (Test-Path -LiteralPath $historyEntry) { Stop-WithAdvice $interrupted }
        throw 'Signing failed.'
    }
}
$envelopeHash = Hash $envelopeFile

. (Join-Path $repo 'scripts\translation-update\github-release.ps1')
Initialize-GitHubRelease
$scratch = Join-Path $paths.Folder ('verify-' + [Guid]::NewGuid().ToString('N'))
$upload = Join-Path $paths.Folder ('upload-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $upload | Out-Null
try {
    Step "Выкладываю установщик $version на GitHub"
    $release = Invoke-ReleaseApi GET "releases/tags/$releaseTag"
    $versionedSidecar = Join-Path $upload "$($paths.InstallerName).sha256"
    [IO.File]::WriteAllText($versionedSidecar, "$installerHash *$($paths.InstallerName)`n", $utf8)
    $files = [ordered]@{
        $paths.InstallerName = $paths.Installer
        "$($paths.InstallerName).sha256" = $versionedSidecar
        "patcher-update-$version.v1.json" = $envelopeFile
        "patcher-update-$version.payload.json" = $payloadFile
    }
    foreach ($name in $files.Keys) {
        $asset = Send-ReleaseAsset -ReleaseId $release.id -File $files[$name] -Name $name
        Test-PublicAsset $asset.browser_download_url (Hash $files[$name]) $scratch
    }

    Step 'Обновляю старые ссылки на скачивание'
    $newDigest = 'sha256:' + $installerHash.ToLowerInvariant()
    foreach ($tag in $aliasTags) {
        $aliasRelease = Invoke-ReleaseApi GET "releases/tags/$tag"
        $aliasVersion = $tag.Substring(1, $tag.Length - 'v-preview'.Length)
        $alias = "InvokersRu-3.1-Preview-$aliasVersion-preview-win-x64.exe"
        $assets = @(Invoke-ReleaseApi GET "releases/$($aliasRelease.id)/assets?per_page=100")
        if ($assets.Count -ge 100) { throw "Release $tag has too many assets for one page." }
        $current = @($assets | Where-Object name -CEQ $alias)
        $aliasSidecar = Join-Path $upload "$tag.sha256"
        [IO.File]::WriteAllText($aliasSidecar, "$installerHash  $alias`n", $utf8)
        if ($current.Count -eq 1 -and $current[0].digest -ceq $newDigest) {
            if (@($assets | Where-Object name -CEQ "$alias.sha256").Count -eq 0) {
                $null = Send-ReleaseAsset -ReleaseId $aliasRelease.id -File $aliasSidecar -Name "$alias.sha256"
            }
            Say "  $tag уже отдаёт $version."
            continue
        }
        # Keep the bytes players downloaded before: rename the old alias instead of deleting it.
        $archivedNow = @()
        try {
            foreach ($pair in @(@($alias, "$alias.archived-$($published.Version).exe"), @("$alias.sha256", "$alias.archived-$($published.Version).sha256"))) {
                $old = @($assets | Where-Object name -CEQ $pair[0])
                if ($old.Count -eq 0) { continue }
                if (@($assets | Where-Object name -CEQ $pair[1]).Count -gt 0) { throw "Archive $($pair[1]) already exists in $tag; check the release by hand." }
                $renamed = Invoke-ReleaseApi PATCH "releases/assets/$($old[0].id)" @{ name = $pair[1] }
                if ($renamed.name -cne $pair[1]) { throw "Could not archive $($pair[0]) in $tag." }
                $archivedNow += , @($old[0].id, $pair[0])
            }
            $asset = Send-ReleaseAsset -ReleaseId $aliasRelease.id -File $paths.Installer -Name $alias
            Test-PublicAsset $asset.browser_download_url $installerHash $scratch
            $null = Send-ReleaseAsset -ReleaseId $aliasRelease.id -File $aliasSidecar -Name "$alias.sha256"
        } catch {
            # A failed upload must not leave the download link dead: put the archived assets back under their names.
            $failure = $_
            $left = @(Invoke-ReleaseApi GET "releases/$($aliasRelease.id)/assets?per_page=100")
            foreach ($item in $archivedNow) {
                foreach ($blocker in @($left | Where-Object name -CEQ $item[1])) { Invoke-ReleaseApi DELETE "releases/assets/$($blocker.id)" | Out-Null }
                try { $null = Invoke-ReleaseApi PATCH "releases/assets/$($item[0])" @{ name = $item[1] } }
                catch { Write-Warning "Не удалось вернуть $($item[1]) в $tag; верните вручную на странице выпуска." }
            }
            throw $failure
        }
        Say "  $tag теперь отдаёт $version."
    }

    Step 'Обновляю страницу выпуска'
    $releaseTitle = if ($Title) { $Title } else { "InvokersRu $version Preview" }
    $body = @"
## Windows-патчер $version Preview

$notesText

Обновление приходит через встроенное автообновление патчера (3.1.5 и новее). Можно и вручную: скачайте установщик ниже и установите поверх старого. Перевод, выбранная папка и резервные копии сохранятся.

Исходный коммит: ``$($build.commit)``.

SHA-256 Windows-установщика: ``$installerHash``.

Установщик пока без Authenticode-подписи, поэтому Windows может предупредить о неизвестном издателе. Описание автообновления подписано ECDSA, размер и SHA-256 установщика патчер проверяет сам.
"@
    $null = Invoke-ReleaseApi PATCH "releases/$($release.id)" @{ name = $releaseTitle; body = $body }

    Step "Переключаю автообновление на $version"
    $channel = Invoke-ReleaseApi GET "releases/tags/$channelTag"
    $assets = @(Invoke-ReleaseApi GET "releases/$($channel.id)/assets?per_page=100")
    if ($assets.Count -ge 100) { throw 'Channel assets require pagination; no pointer change made.' }
    $pointerDigest = 'sha256:' + $envelopeHash.ToLowerInvariant()
    $current = @($assets | Where-Object name -CEQ $pointerName)
    if ($current.Count -gt 1) { throw 'Duplicate patcher pointers.' }
    if ($current.Count -eq 1 -and $current[0].digest -ceq $pointerDigest) {
        Say '  Канал уже указывает на это обновление.'
    } else {
        $archiveName = "patcher-update.v1.sequence-$($sequence - 1).archived.json"
        $stageName = "patcher-update.v1.sequence-$sequence.staged.json"
        if (@($assets | Where-Object name -CEQ $archiveName).Count -gt 0 -and $current.Count -eq 1) { throw "$archiveName already exists; check the channel by hand." }
        $staged = Send-ReleaseAsset -ReleaseId $channel.id -File $envelopeFile -Name $stageName
        Test-PublicAsset $staged.browser_download_url $envelopeHash $scratch
        if ($current.Count -eq 1) {
            $saved = Invoke-ReleaseApi PATCH "releases/assets/$($current[0].id)" @{ name = $archiveName }
            if ($saved.name -cne $archiveName) { throw 'Could not preserve the previous patcher pointer.' }
        }
        $switched = Invoke-ReleaseApi PATCH "releases/assets/$($staged.id)" @{ name = $pointerName }
        if ($switched.name -cne $pointerName -or $switched.digest -cne $pointerDigest) { throw 'Could not switch the patcher channel.' }
        Test-PublicAsset $switched.browser_download_url $envelopeHash $scratch
    }
} finally {
    foreach ($path in @($scratch, $upload)) { if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force } }
}
Say "Готово. Патчеры 3.1.5+ предложат обновиться до $version, ссылки на скачивание отдают новый установщик."
Say "https://github.com/Braintfy/ruslocal-invokers/releases/tag/$releaseTag"
exit 0
