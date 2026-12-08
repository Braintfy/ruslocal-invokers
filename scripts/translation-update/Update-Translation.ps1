<#
.SYNOPSIS
  Обновление русского перевода через Codex одной командой.

.DESCRIPTION
  Prepare (по умолчанию): снимает языковые файлы игры с этого ПК, переводит через Codex
  только новые и изменённые английские строки, проверяет перевод валидатором патчера,
  собирает историю вариантов и сертифицирует профили. Ничего не публикует.

  Publish: коммитит каталог, пушит, подписывает выпуск и переключает канал обновлений.
  Renew:   переподписывает текущий опубликованный перевод с новым сроком (ничего не переводит).
  Status:  показывает опубликованный выпуск, срок его действия и состояние игры на этом ПК.

  Подробно: scripts/translation-update/README.md
#>
[CmdletBinding()]
param(
    [ValidateSet('Prepare', 'Publish', 'Renew', 'Status')]
    [string]$Action = 'Prepare',
    [string]$GameLanguageFolder = (Join-Path $env:USERPROFILE 'AppData\LocalLow\Hit_Zone\Invokers\i18n'),
    [string]$Run,
    [string]$Model = '',
    [ValidateSet('low', 'medium', 'high', 'xhigh', 'max')]
    [string]$Effort = 'medium',
    [ValidateRange(1, 8)] [int]$Parallel = 3,
    [int]$LimitChunks = 0,
    [ValidateRange(7, 44)] [int]$ValidDays = 40,
    [string]$MinimumPatcherVersion,
    [string]$LatestPatcherVersion,
    [ValidateRange(1, 64)] [int]$MaxProfiles = 12,
    [switch]$NoPush,
    [switch]$DryRun,
    [switch]$Json,
    # Translation engine for Prepare: codex (ChatGPT subscription), opencode (OpenCode CLI, free models by default),
    # deepseek (DeepSeek API, key in the DEEPSEEK_API_KEY user variable).
    [ValidateSet('codex', 'opencode', 'deepseek')]
    [string]$Engine = 'codex'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$pipeline = Join-Path $repo 'work\translation-pipeline'
$runsRoot = Join-Path $pipeline 'runs'
$snapshotsRoot = Join-Path $pipeline 'snapshots'
$keyRoot = Join-Path $env:LOCALAPPDATA 'InvokersRuReleaseKeys\update-signing-v1'
$helper = Join-Path $PSScriptRoot 'translation_update.py'
$catalogPath = Join-Path $repo 'translations\ru_RU.jsonl'
$utf8 = [Text.UTF8Encoding]::new($false)

function Say([string]$Text) { Write-Host $Text -ForegroundColor Cyan }
function Step([string]$Text) { Write-Host ''; Write-Host "== $Text" -ForegroundColor Yellow }
function Stop-WithAdvice([string]$Text) { Write-Host ''; Write-Host $Text -ForegroundColor Red; exit 2 }
function Read-Json([string]$Path) { Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json }
function Write-Json([string]$Path, $Value) { [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 20) + "`n", $utf8) }
function Hash([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }

# ---------------------------------------------------------------- tools
function Resolve-Dotnet {
    $local = Join-Path $repo 'work\dotnet-sdk-10.0.302\dotnet.exe'
    if ($env:INVOKERSRU_DOTNET -and (Test-Path -LiteralPath $env:INVOKERSRU_DOTNET)) { return $env:INVOKERSRU_DOTNET }
    if (Test-Path -LiteralPath $local) { return $local }
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }
    Stop-WithAdvice 'Не найден .NET SDK 10. Установите его или положите в work\dotnet-sdk-10.0.302.'
}
$dotnet = Resolve-Dotnet
$env:INVOKERSRU_DOTNET = $dotnet
$cliDll = Join-Path $repo 'src\InvokersRu.Cli\bin\Release\net10.0\InvokersRu.Cli.dll'
$toolDll = Join-Path $repo 'tools\InvokersRu.UpdateReleaseTool\bin\Release\net10.0\InvokersRu.UpdateReleaseTool.dll'

function Build-Tools {
    foreach ($project in @('src\InvokersRu.Cli\InvokersRu.Cli.csproj', 'tools\InvokersRu.UpdateReleaseTool\InvokersRu.UpdateReleaseTool.csproj')) {
        & $dotnet build (Join-Path $repo $project) -c Release -nologo -v q | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
    }
}
function RuCli { & $dotnet $cliDll @args; if ($LASTEXITCODE -ne 0) { throw "InvokersRu.Cli $($args[0]) failed ($LASTEXITCODE)" } }
function RuTool { & $dotnet $toolDll @args; if ($LASTEXITCODE -ne 0) { throw "UpdateReleaseTool $($args[0]) failed ($LASTEXITCODE)" } }
function RuPy { & python -I -X utf8 $helper @args; if ($LASTEXITCODE -ne 0) { throw "translation_update.py $($args[0]) failed ($LASTEXITCODE)" } }
function Get-EngineStatus {
    # What each translation engine needs on this PC. Never prints or returns a key.
    $result = @{}
    $codex = Get-Command codex -ErrorAction SilentlyContinue
    $codexReady = $false; $codexDetail = 'Codex CLI не установлен.'
    if ($codex) {
        # codex prints the login state on stderr; under 'Stop' Windows PowerShell 5.1 would turn that into an error.
        $previousPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { $login = (& $codex.Source login status 2>&1 | Out-String).Trim() } finally { $ErrorActionPreference = $previousPreference }
        $codexReady = ($LASTEXITCODE -eq 0 -and $login -match 'Logged in')
        $codexDetail = if ($codexReady) { 'вход выполнен (подписка ChatGPT)' } else { 'нет входа: выполните codex login' }
    }
    $result.codex = [ordered]@{ ready = $codexReady; detail = $codexDetail }
    $opencode = Get-Command opencode -ErrorAction SilentlyContinue
    $opencodePath = if ($opencode) { $opencode.Source } else { Join-Path $env:LOCALAPPDATA 'Programs\OpenCode\resources\opencode-cli.exe' }
    $opencodeReady = Test-Path -LiteralPath $opencodePath
    $freeModels = @()
    if ($opencodeReady) {
        $previousPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { $freeModels = @(& $opencodePath models 2>$null | ForEach-Object { "$_".Trim() } | Where-Object { $_ -match '^opencode/\S+(-free|big-pickle)$' }) }
        finally { $ErrorActionPreference = $previousPreference }
    }
    $result.opencode = [ordered]@{ ready = $opencodeReady; path = $(if ($opencodeReady) { $opencodePath } else { $null }); models = $freeModels
        detail = $(if ($opencodeReady) { 'установлен; бесплатные модели работают, пока не исчерпан дневной лимит' } else { 'OpenCode не установлен (opencode.ai)' }) }
    if (-not $env:DEEPSEEK_API_KEY) { $env:DEEPSEEK_API_KEY = [Environment]::GetEnvironmentVariable('DEEPSEEK_API_KEY', 'User') }
    $deepseekReady = -not [string]::IsNullOrWhiteSpace($env:DEEPSEEK_API_KEY)
    $result.deepseek = [ordered]@{ ready = $deepseekReady
        detail = $(if ($deepseekReady) { 'ключ API задан' } else { 'нет ключа API (platform.deepseek.com, платно)' }) }
    return $result
}
function Inspect([string]$Path) { (RuCli inspect $Path) -join "`n" | ConvertFrom-Json }

function Get-Revision([string]$ContentVersion) {
    if ($ContentVersion -match '_(\d+)$') { return $matches[1] }
    return ($ContentVersion -replace '[^A-Za-z0-9]', '')
}

function Get-Head([string]$Destination, [switch]$Discard) {
    RuTool fetch-channel --repository-root $repo --output-directory $Destination | Out-Null
    $result = Read-Json (Join-Path $Destination 'channel-head.json')
    if ($Discard) { Remove-Item -LiteralPath $Destination -Recurse -Force }
    return $result
}
function Remove-Paths([string[]]$Paths) {
    foreach ($path in $Paths) { if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force } }
}

function Assert-FreeSpace {
    $free = [math]::Round((Get-PSDrive -Name ($repo.Substring(0, 1))).Free / 1GB, 1)
    if ($free -lt 50) {
        Stop-WithAdvice "На диске осталось $free ГБ (меньше 50). Освободите место и запустите снова (правило владельца для тяжёлой работы)."
    }
}

function Get-LatestRun {
    if ($Run) { return (Join-Path $runsRoot $Run) }
    $latest = Get-ChildItem -LiteralPath $runsRoot -Directory -ErrorAction SilentlyContinue | Where-Object Name -NotLike 'renew-*' | Sort-Object Name | Select-Object -Last 1
    if (-not $latest) { Stop-WithAdvice 'Подготовленных запусков нет. Сначала выполните Update-Translation.ps1 без параметров.' }
    return $latest.FullName
}

# ---------------------------------------------------------------- status
if ($Action -eq 'Status' -and $Json) {
    # Machine-readable status for the owner control panel (tools/InvokersRu.ControlPanel).
    Build-Tools
    $scratch = Join-Path $pipeline ('status-' + [Guid]::NewGuid().ToString('N'))
    try { $head = Get-Head $scratch } finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force } }
    $game = [ordered]@{}
    foreach ($name in @('dl_en_US.bin', 'dl_uk_UA.bin')) {
        $path = Join-Path $GameLanguageFolder $name
        $game[$name] = if (Test-Path -LiteralPath $path) { (Inspect $path).content_version } else { $null }
    }
    $pending = $null
    $latest = Get-ChildItem -LiteralPath $runsRoot -Directory -ErrorAction SilentlyContinue | Where-Object Name -NotLike 'renew-*' | Sort-Object Name | Select-Object -Last 1
    if ($latest -and (Test-Path -LiteralPath (Join-Path $latest.FullName 'release-plan.json'))) {
        $plan = Read-Json (Join-Path $latest.FullName 'release-plan.json')
        if (-not $plan.PSObject.Properties['published']) {
            $pending = [ordered]@{ run = $latest.Name; english_version = $plan.english_version; ukrainian_version = $plan.ukrainian_version
                translated_ids = $plan.translated_ids; failed_jobs = $plan.failed_jobs; flagged_for_review = $plan.flagged_for_review
                notes_file = $plan.notes_file }
        }
    }
    [ordered]@{ sequence = $head.sequence; release_id = $head.release_id; record_count = $head.record_count
        expires_utc = $head.expires_utc; game = $game; pending_run = $pending; engines = (Get-EngineStatus) } | ConvertTo-Json -Depth 5 -Compress
    exit 0
}
if ($Action -eq 'Status') {
    Build-Tools
    $scratch = Join-Path $pipeline ('status-' + [Guid]::NewGuid().ToString('N'))
    try {
        $head = Get-Head $scratch
        $expires = [DateTime]::Parse($head.expires_utc, [Globalization.CultureInfo]::InvariantCulture).ToUniversalTime()
        $days = [math]::Floor(($expires - [DateTime]::UtcNow).TotalDays)
        Say "Опубликован выпуск $($head.sequence) ($($head.release_id)), строк: $($head.record_count)."
        if ($days -lt 0) { Write-Host "Срок подписи истёк $(-$days) дн. назад: новые игроки не могут установить перевод. Выполните -Action Renew или Prepare+Publish." -ForegroundColor Red }
        elseif ($days -lt 10) { Write-Host "Подпись действует ещё $days дн. Скоро нужно -Action Renew (или новый выпуск)." -ForegroundColor Yellow }
        else { Say "Подпись действует ещё $days дн. (до $($head.expires_utc))." }
    } finally { if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force } }
    foreach ($name in @('dl_en_US.bin', 'dl_uk_UA.bin')) {
        $path = Join-Path $GameLanguageFolder $name
        if (Test-Path -LiteralPath $path) { $info = Inspect $path; Say "Игра на этом ПК: $name = $($info.content_version)" }
    }
    exit 0
}

# ---------------------------------------------------------------- signing (Publish and Renew)
function Use-DryRunKey {
    # A throwaway key outside the repository: the real key and its sequence state stay untouched.
    $script:keyRoot = Join-Path ([IO.Path]::GetTempPath()) ('invokersru-dryrun-key-' + [Guid]::NewGuid().ToString('N'))
    RuTool keygen --repository-root $repo --output-directory $script:keyRoot | Out-Null
    Say "Пробный режим: подпись временным ключом $script:keyRoot (игроки такой выпуск не примут), без git и GitHub."
}

function New-SignedRelease([string]$Catalog, [string]$Compatibility, [string]$Output, $Head, [string]$NotesFile, [string]$MinimumVersion, [string]$LatestVersion) {
    $state = Read-Json (Join-Path $keyRoot 'update-signing-state.json')
    $previous = [UInt64]$state.highest_reserved_sequence
    if (-not $DryRun -and $previous -lt [UInt64]$Head.sequence) { throw 'Signing state is behind the public channel.' }
    $sequence = $previous + 1
    $now = [DateTime]::UtcNow
    $releaseId = 'invokersru-data-{0:D8}' -f $sequence
    & (Join-Path $repo 'scripts\update-channel\New-SignedUpdateRelease.ps1') `
        -Catalog $Catalog -Compatibility $Compatibility `
        -PrivateKey (Join-Path $keyRoot 'update-signing-private.pem') `
        -SigningState (Join-Path $keyRoot 'update-signing-state.json') `
        -OutputDirectory $Output -ReleaseId $releaseId -ArtifactId ('ru-RU-data-{0:D8}' -f $sequence) `
        -Sequence $sequence -ExpectedPreviousSequence $previous `
        -IssuedUtc $now.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture) `
        -ExpiresUtc $now.AddDays($ValidDays).ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture) `
        -MinimumPatcherVersion $MinimumVersion -LatestPatcherVersion $LatestVersion `
        -TranslationPolicy 'validated-preview-v1' -NotesFile $NotesFile | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Signing failed.' }
    return [pscustomobject]@{ Sequence = $sequence; ReleaseId = $releaseId }
}

function Confirm-Published([UInt64]$Sequence, [string]$Scratch) {
    $check = Get-Head $Scratch -Discard
    if ([UInt64]$check.sequence -ne $Sequence) { throw "Канал отдаёт выпуск $($check.sequence), ожидался $Sequence." }
    Say "Проверено: канал отдаёт выпуск $Sequence, подпись действует до $($check.expires_utc)."
}

if ($Action -eq 'Renew') {
    Assert-FreeSpace
    Build-Tools
    . (Join-Path $PSScriptRoot 'github-release.ps1')
    if ($DryRun) { Use-DryRunKey } else { Initialize-GitHubRelease }
    $work = Join-Path $runsRoot ('renew-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $work | Out-Null
    Step 'Скачиваю и проверяю опубликованный выпуск'
    $head = Get-Head (Join-Path $work 'previous')
    $payload = Read-Json (Join-Path $work 'previous\update-manifest.payload.json')
    $notes = Join-Path $work 'notes.ru.txt'
    [IO.File]::WriteAllText($notes, "Продлён срок действия подписи. Перевод не изменился.`n" + $payload.notes_ru, $utf8)
    $minimum = if ($MinimumPatcherVersion) { $MinimumPatcherVersion } else { $head.minimum_patcher_version }
    $latest = if ($LatestPatcherVersion) { $LatestPatcherVersion } else { $head.latest_patcher_version }
    Step 'Подписываю тот же каталог с новым сроком'
    $signed = New-SignedRelease (Join-Path $work 'previous\ru_RU.jsonl') (Join-Path $work 'previous\compatibility.json') (Join-Path $work 'data-release') $head $notes $minimum $latest
    if ($DryRun) {
        Remove-Item -LiteralPath $script:keyRoot -Recurse -Force
        Say "Пробный выпуск $($signed.Sequence) подписан: $work\data-release. Ничего не опубликовано."
        exit 0
    }
    Step "Публикую выпуск $($signed.Sequence)"
    $commit = (git -C $repo rev-parse origin/main).Trim()
    $url = Publish-DataRelease -ReleaseDirectory (Join-Path $work 'data-release') -ReleaseTag $signed.ReleaseId `
        -Title "Translation data $($signed.Sequence) — renewed signature" -Notes ([IO.File]::ReadAllText($notes)) `
        -TargetCommit $commit -Sequence $signed.Sequence -PreviousEnvelopeSha256 $head.envelope_sha256 -ScratchDirectory (Join-Path $work 'verify')
    Confirm-Published $signed.Sequence (Join-Path $work 'check')
    Remove-Paths @((Join-Path $work 'previous'), (Join-Path $work 'verify'))
    Say "Готово: $url"
    exit 0
}

if ($Action -eq 'Publish') {
    Build-Tools
    $work = Get-LatestRun
    $plan = Read-Json (Join-Path $work 'release-plan.json')
    if ($plan.PSObject.Properties['published']) { Stop-WithAdvice "Этот запуск уже опубликован ($($plan.published))." }
    . (Join-Path $PSScriptRoot 'github-release.ps1')
    if ($DryRun) { Use-DryRunKey } else { Initialize-GitHubRelease }
    Step 'Проверяю, что канал не изменился после подготовки'
    $head = Get-Head (Join-Path $work ('head-' + [Guid]::NewGuid().ToString('N'))) -Discard
    $signedEnvelope = Join-Path $work 'data-release\update-envelope.json'
    if (-not $DryRun -and (Test-Path -LiteralPath $signedEnvelope) -and $head.envelope_sha256 -ceq (Hash $signedEnvelope)) {
        # An earlier attempt switched the channel but stopped before bookkeeping: finish it instead of refusing.
        $url = "https://github.com/Braintfy/ruslocal-invokers/releases/tag/$($head.release_id)"
        $plan | Add-Member -NotePropertyName published -NotePropertyValue $url -Force
        Write-Json (Join-Path $work 'release-plan.json') $plan
        Remove-Paths @((Join-Path $work 'snapshot'), (Join-Path $work 'previous'), $plan.plain_catalog, $plan.enriched_catalog, (Join-Path $work 'verify'))
        Say "Канал уже отдаёт выпуск $($head.sequence) из этого запуска. Публикация завершена: $url"
        exit 0
    }
    if ($head.envelope_sha256 -cne $plan.previous_envelope_sha256) {
        Stop-WithAdvice 'После подготовки кто-то опубликовал другой выпуск. Запустите подготовку заново.'
    }
    if ($DryRun) {
        $signed = New-SignedRelease $plan.enriched_catalog $plan.compatibility (Join-Path $work ('data-release-dryrun-' + [Guid]::NewGuid().ToString('N'))) $head $plan.notes_file $plan.minimum_patcher_version $plan.latest_patcher_version
        Remove-Item -LiteralPath $script:keyRoot -Recurse -Force
        Say "Пробный выпуск $($signed.Sequence) подписан. Каталог в репозитории, git и GitHub не тронуты."
        exit 0
    }
    Step 'Обновляю translations/ru_RU.jsonl и делаю коммит'
    $branch = (git -C $repo rev-parse --abbrev-ref HEAD).Trim()
    if ($branch -cne 'main') { Stop-WithAdvice "Сейчас ветка $branch. Переключитесь на main." }
    $dirty = @(git -C $repo status --porcelain --untracked-files=no | Where-Object { $_ -notmatch 'translations/ru_RU\.jsonl$' })
    if ($dirty.Count -gt 0) { Stop-WithAdvice "В репозитории есть незакоммиченные изменения:`n$($dirty -join "`n")`nЗакоммитьте или уберите их." }
    $current = Hash $catalogPath
    if ($current -cne $plan.plain_sha256) {
        if ($current -cne $plan.baseline_sha256) { Stop-WithAdvice 'translations/ru_RU.jsonl изменён после подготовки. Запустите подготовку заново.' }
        Copy-Item -LiteralPath $plan.plain_catalog -Destination $catalogPath -Force
    }
    git -C $repo add -- translations/ru_RU.jsonl
    git -C $repo diff --cached --quiet
    if ($LASTEXITCODE -ne 0) {
        git -C $repo commit -q -m "Update Russian translation for EN $($plan.english_version) / UK $($plan.ukrainian_version)" -m "Codex translated $($plan.translated_ids) ids; $($plan.failed_jobs) jobs left in English."
        if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
    }
    if (-not $NoPush) {
        git -C $repo push -q origin main
        if ($LASTEXITCODE -ne 0) { throw 'git push failed.' }
    }
    $commit = (git -C $repo rev-parse HEAD).Trim()
    Step 'Подписываю выпуск'
    $releaseDir = Join-Path $work 'data-release'
    if (Test-Path -LiteralPath $releaseDir) {
        $payload = Read-Json (Join-Path $releaseDir 'update-manifest.payload.json')
        $signed = [pscustomobject]@{ Sequence = [UInt64]$payload.sequence; ReleaseId = $payload.release_id }
        Say "Используется уже подписанный выпуск $($signed.Sequence) из прошлой попытки."
    } else {
        $minimum = if ($MinimumPatcherVersion) { $MinimumPatcherVersion } else { $plan.minimum_patcher_version }
        $latest = if ($LatestPatcherVersion) { $LatestPatcherVersion } else { $plan.latest_patcher_version }
        $signed = New-SignedRelease $plan.enriched_catalog $plan.compatibility $releaseDir $head $plan.notes_file $minimum $latest
    }
    Step "Публикую выпуск $($signed.Sequence) на GitHub"
    $url = Publish-DataRelease -ReleaseDirectory $releaseDir -ReleaseTag $signed.ReleaseId `
        -Title "Translation data $($signed.Sequence) — EN $($plan.english_version) / UK $($plan.ukrainian_version)" `
        -Notes ([IO.File]::ReadAllText($plan.notes_file) + "`nSource commit: $commit.") -TargetCommit $commit `
        -Sequence $signed.Sequence -PreviousEnvelopeSha256 $plan.previous_envelope_sha256 -ScratchDirectory (Join-Path $work 'verify')
    Confirm-Published $signed.Sequence (Join-Path $work ('check-' + [Guid]::NewGuid().ToString('N')))
    $plan | Add-Member -NotePropertyName published -NotePropertyValue $url -Force
    Write-Json (Join-Path $work 'release-plan.json') $plan
    Remove-Paths @((Join-Path $work 'snapshot'), (Join-Path $work 'previous'), $plan.plain_catalog, $plan.enriched_catalog, (Join-Path $work 'verify'))
    Say "Готово. Игроки получат перевод, нажав «Проверить» в патчере: $url"
    exit 0
}

# ================================================================ Prepare
Assert-FreeSpace
foreach ($command in @('python', 'git')) {
    if (-not (Get-Command $command -ErrorAction SilentlyContinue)) { Stop-WithAdvice "Не найдена программа $command." }
}
$engineStatus = Get-EngineStatus
if (-not $engineStatus[$Engine].ready) { Stop-WithAdvice "Движок $Engine недоступен: $($engineStatus[$Engine].detail)" }
foreach ($name in @('dl_en_US.bin', 'dl_uk_UA.bin', 'uk_UA.bin.src')) {
    if (-not (Test-Path -LiteralPath (Join-Path $GameLanguageFolder $name))) {
        Stop-WithAdvice "В папке игры нет $name ($GameLanguageFolder). Запустите игру на английском, потом на украинском, дождитесь главного меню и закройте её."
    }
}
Step 'Собираю инструменты'
Build-Tools

$work = if ($Run) { Join-Path $runsRoot $Run } else { $null }
if (-not $work) {
    $unfinished = Get-ChildItem -LiteralPath $runsRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notlike 'renew-*' -and -not (Test-Path -LiteralPath (Join-Path $_.FullName 'release-plan.json')) } |
        Sort-Object Name | Select-Object -Last 1
    $work = if ($unfinished) { $unfinished.FullName } else { Join-Path $runsRoot ([DateTime]::Now.ToString('yyyy-MM-dd-HHmm')) }
}
New-Item -ItemType Directory -Path $work -Force | Out-Null
Say "Папка запуска: $work"

# 1. Snapshot. A resumed run keeps its snapshot unless the game files changed.
Step 'Снимаю языковые файлы игры'
$snapshot = Join-Path $work 'snapshot'
$liveEn = Join-Path $GameLanguageFolder 'dl_en_US.bin'
$liveUk = Join-Path $GameLanguageFolder 'dl_uk_UA.bin'
if (Test-Path -LiteralPath $snapshot) {
    if ((Hash $liveEn) -cne (Hash (Join-Path $snapshot 'dl_en_US.bin')) -or (Hash $liveUk) -cne (Hash (Join-Path $snapshot 'dl_uk_UA.bin'))) {
        Stop-WithAdvice "Файлы игры изменились с начала этого запуска. Начните новый: удалите папку $work или передайте -Run <новое имя>."
    }
    Say 'Используется снимок этого запуска (продолжение).'
} else {
    New-Item -ItemType Directory -Path $snapshot | Out-Null
    foreach ($name in @('dl_en_US.bin', 'dl_uk_UA.bin', 'uk_UA.bin.src')) {
        Copy-Item -LiteralPath (Join-Path $GameLanguageFolder $name) -Destination (Join-Path $snapshot $name)
    }
    $ukHash = Hash (Join-Path $snapshot 'dl_uk_UA.bin')
    $index = 0
    foreach ($file in Get-ChildItem -LiteralPath $GameLanguageFolder -Filter 'prefetched_*_uk_UA.bin') {
        if ((Hash $file.FullName) -ceq $ukHash) { continue }
        $index++
        $variantDir = Join-Path $snapshot "variant-$index"
        New-Item -ItemType Directory -Path $variantDir | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $variantDir 'dl_uk_UA.bin')
    }
}
$en = Join-Path $snapshot 'dl_en_US.bin'
$uk = Join-Path $snapshot 'dl_uk_UA.bin'
$stamp = Join-Path $snapshot 'uk_UA.bin.src'
$enInfo = Inspect $en
$ukInfo = Inspect $uk
Say "Английский: $($enInfo.content_version)   Украинский: $($ukInfo.content_version)"
if ($enInfo.content_guid -cne $ukInfo.content_guid) {
    Remove-Item -LiteralPath $work -Recurse -Force
    Stop-WithAdvice ("Английский ($($enInfo.content_guid)) и украинский ($($ukInfo.content_guid)) файлы от разных версий игры.`n" +
        "Запустите игру, выберите English, дождитесь главного меню и полностью закройте игру и лаунчер.`n" +
        "Потом то же самое с «Українська». Затем запустите этот скрипт снова.")
}
$variants = @(Get-ChildItem -LiteralPath $snapshot -Directory -Filter 'variant-*' | ForEach-Object {
    $info = Inspect (Join-Path $_.FullName 'dl_uk_UA.bin')
    if ($info.content_guid -ceq $enInfo.content_guid) { [pscustomobject]@{ Dir = $_.FullName; Info = $info } }
    else { Say "Пропускаю заранее скачанный украинский файл другой версии: $($info.content_version)" }
})

# 2. Previous public release.
Step 'Скачиваю и проверяю опубликованный перевод'
$previousDir = Join-Path $work 'previous'
if (-not (Test-Path -LiteralPath (Join-Path $previousDir 'channel-head.json'))) {
    if (Test-Path -LiteralPath $previousDir) { Remove-Item -LiteralPath $previousDir -Recurse -Force }
    $null = Get-Head $previousDir
}
$head = Read-Json (Join-Path $previousDir 'channel-head.json')
Say "Опубликован выпуск $($head.sequence), действует до $($head.expires_utc)."

# 3. Hint rebinding and delta.
Step 'Ищу новые и изменённые строки'
$baselineSha = Hash $catalogPath
$pairs = Join-Path $work 'pairs.private.jsonl'
$rebound = Join-Path $work 'catalog.rebound.jsonl'
if (-not (Test-Path -LiteralPath $rebound)) {
    if (Test-Path -LiteralPath $pairs) { Remove-Item -LiteralPath $pairs }
    RuCli jobs --english $en --ukrainian $uk --translations $catalogPath --output $pairs --include-translated --per-id --include-sensitive --max-chars 100000 | Out-Null
    $rebind = (RuPy rebind --catalog $catalogPath --pairs $pairs --output $rebound) | ConvertFrom-Json
    Write-Json (Join-Path $work 'rebind-report.json') $rebind
    Remove-Item -LiteralPath $pairs
}
$rebind = Read-Json (Join-Path $work 'rebind-report.json')
Say "Без изменений: $($rebind.fresh); новая украинская подсказка: $($rebind.hint_rebound); изменён английский: $($rebind.stale_source); новые строки в игре: $($rebind.new_in_game)."
$delta = Join-Path $work 'delta.private.jsonl'
$chunks = Join-Path $work 'chunks'
if (-not (Test-Path -LiteralPath $delta)) {
    RuCli jobs --english $en --ukrainian $uk --translations $rebound --output $delta | Out-Null
}
if (-not (Test-Path -LiteralPath $chunks)) {
    $chunkInfo = (RuPy chunk --jobs $delta --catalog $rebound --out-dir $chunks) | ConvertFrom-Json
    Say "К переводу: $($chunkInfo.jobs) уникальных текстов, $($chunkInfo.chunks) частей."
}

# 4. Model translation.
Step "Перевожу через $Engine (можно прервать и запустить снова: готовое сохранится)"
$modelLabel = $Engine + $(if ($Model) { "-$Model" } elseif ($Engine -eq 'opencode') { '-opencode/deepseek-v4.1-flash-free' } elseif ($Engine -eq 'deepseek') { '-deepseek-chat' } else { '' })
$translateArgs = @('translate', '--chunks-dir', $chunks, '--catalog', $rebound, '--english', $en, '--dotnet', $dotnet, '--cli-dll', $cliDll,
    '--prompt', (Join-Path $repo 'prompts\translation-update.ru-v5.md'),
    '--glossary', (Join-Path $repo 'localization\glossary.ru.json'),
    '--style', (Join-Path $repo 'localization\style-guide.ru.md'),
    '--cache', (Join-Path $pipeline 'codex-cache.jsonl'),
    '--effort', $Effort, '--parallel', $Parallel, '--model-label', $modelLabel, '--engine', $Engine)
if ($Model) { $translateArgs += @('--model', $Model) }
if ($Engine -eq 'opencode') { $translateArgs += @('--opencode', $engineStatus.opencode.path) }
if ($LimitChunks -gt 0) { $translateArgs += @('--limit', $LimitChunks) }
& python -I -X utf8 $helper @translateArgs
if ($LASTEXITCODE -ne 0) { Stop-WithAdvice "Часть переводов не завершилась (сеть или лимит $Engine, причина выше). Запустите ещё раз, можно с другим движком: готовое сохранится." }
if ($LimitChunks -gt 0) { Say "Тестовый режим -LimitChunks: дальше не иду."; exit 0 }
$translated = Read-Json (Join-Path $chunks 'translate-summary.json')

# 5. Plain catalog and validation.
Step 'Собираю и проверяю каталог'
$plain = Join-Path $work 'ru_RU.plain.jsonl'
if (Test-Path -LiteralPath $plain) { Remove-Item -LiteralPath $plain }
$merge = (RuPy merge --catalog $rebound --chunks-dir $chunks --output $plain --revision ("codex-" + (Split-Path $work -Leaf))) | ConvertFrom-Json
RuCli validate --english $en --translations $plain --include-draft | Select-Object -First 3 | ForEach-Object { Say $_ }

# 6. History: the previous public catalog plus every UK variant of this game version.
Step 'Сохраняю историю вариантов для игроков со старыми файлами'
$previousCatalog = Join-Path $previousDir 'ru_RU.jsonl'
$previousSha = $head.catalog_sha256
$historyDir = Join-Path $work 'history'
if (Test-Path -LiteralPath $historyDir) { Remove-Item -LiteralPath $historyDir -Recurse -Force }
New-Item -ItemType Directory -Path $historyDir | Out-Null
$layers = @()
$n = 0
foreach ($variant in $variants) {
    $n++
    $variantPairs = Join-Path $historyDir "pairs-$n.private.jsonl"
    $variantPlain = Join-Path $historyDir "plain-$n.jsonl"
    RuCli jobs --english $en --ukrainian (Join-Path $variant.Dir 'dl_uk_UA.bin') --translations $plain --output $variantPairs --include-translated --per-id --include-sensitive --max-chars 100000 | Out-Null
    RuPy rebind --catalog $plain --pairs $variantPairs --output $variantPlain | Out-Null
    $layers += $variantPlain
}
$layers += $plain
$n = 0
foreach ($layer in $layers) {
    $n++
    $output = Join-Path $historyDir "enriched-$n.jsonl"
    & python -I -X utf8 (Join-Path $repo 'scripts\update-channel\merge_translation_history.py') --current $layer --previous-verified $previousCatalog --previous-sha256 $previousSha --output $output | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'History merge failed.' }
    $previousCatalog = $output
    $previousSha = Hash $output
}
$enriched = Join-Path $work 'ru_RU.enriched.jsonl'
if (Test-Path -LiteralPath $enriched) { Remove-Item -LiteralPath $enriched }
Move-Item -LiteralPath $previousCatalog -Destination $enriched
Remove-Item -LiteralPath $historyDir -Recurse -Force
$enrichedSha = Hash $enriched

# 7. Register this game version and certify exact profiles.
Step 'Проверяю перевод на всех сохранённых версиях игры'
New-Item -ItemType Directory -Path $snapshotsRoot -Force | Out-Null
function Register-Snapshot([string]$English, [string]$Base, $EnglishInfo, $BaseInfo) {
    $enHash = Hash $English
    $ukHash = Hash $Base
    foreach ($existing in Get-ChildItem -LiteralPath $snapshotsRoot -Directory) {
        if ((Hash (Join-Path $existing.FullName 'dl_en_US.bin')) -ceq $enHash -and (Hash (Join-Path $existing.FullName 'dl_uk_UA.bin')) -ceq $ukHash) {
            return $existing.Name
        }
    }
    $id = 'runtime-cache-win64-{0}-en{1}-uk{2}' -f $EnglishInfo.content_guid, (Get-Revision $EnglishInfo.content_version), (Get-Revision $BaseInfo.content_version)
    $dir = Join-Path $snapshotsRoot $id
    if (Test-Path -LiteralPath $dir) { throw "Profile id $id already exists with different files." }
    New-Item -ItemType Directory -Path $dir | Out-Null
    New-Item -ItemType HardLink -Path (Join-Path $dir 'dl_en_US.bin') -Target $English | Out-Null
    New-Item -ItemType HardLink -Path (Join-Path $dir 'dl_uk_UA.bin') -Target $Base | Out-Null
    New-Item -ItemType HardLink -Path (Join-Path $dir 'uk_UA.bin.src') -Target $stamp | Out-Null
    [IO.File]::WriteAllText((Join-Path $dir 'registered.txt'), [DateTime]::UtcNow.ToString('o') + "`n", $utf8)
    $script:newSnapshots += $id
    return $id
}
$newSnapshots = @()
$currentIds = @(Register-Snapshot $en $uk $enInfo $ukInfo)
foreach ($variant in $variants) { $currentIds += Register-Snapshot $en (Join-Path $variant.Dir 'dl_uk_UA.bin') $enInfo $variant.Info }

$registered = @(Get-ChildItem -LiteralPath $snapshotsRoot -Directory | Sort-Object {
    $file = Join-Path $_.FullName 'registered.txt'
    if (Test-Path -LiteralPath $file) { (Get-Content -LiteralPath $file -Raw).Trim() } else { '0' }
})
$selected = @($registered | Where-Object { $currentIds -contains $_.Name })
$older = @($registered | Where-Object { $currentIds -notcontains $_.Name })
if ($older.Count -gt ($MaxProfiles - $selected.Count)) { $older = @($older | Select-Object -Last ([math]::Max(0, $MaxProfiles - $selected.Count))) }
$certifyDir = Join-Path $work 'certify'
if (Test-Path -LiteralPath $certifyDir) { Remove-Item -LiteralPath $certifyDir -Recurse -Force }
New-Item -ItemType Directory -Path $certifyDir | Out-Null

# Keep only the history variants that some certified game version can still use; otherwise every
# Ukrainian hint change adds a variant and the catalog grows past the signed-update caps.
$keepKeys = Join-Path $certifyDir 'keep-keys.tsv'
foreach ($entry in @($older + $selected)) {
    $entryPairs = Join-Path $certifyDir 'pairs.private.jsonl'
    RuCli jobs --english (Join-Path $entry.FullName 'dl_en_US.bin') --ukrainian (Join-Path $entry.FullName 'dl_uk_UA.bin') --translations $plain `
        --output $entryPairs --include-translated --per-id --include-sensitive --max-chars 100000 | Out-Null
    RuPy keep-keys --pairs $entryPairs --output $keepKeys | Out-Null
    Remove-Item -LiteralPath $entryPairs
}
$pruned = Join-Path $work 'ru_RU.enriched.pruned.jsonl'
if (Test-Path -LiteralPath $pruned) { Remove-Item -LiteralPath $pruned }
$pruneReport = (RuPy prune-history --catalog $enriched --keep $keepKeys --output $pruned) | ConvertFrom-Json
Remove-Item -LiteralPath $keepKeys, $enriched
Move-Item -LiteralPath $pruned -Destination $enriched
$enrichedSha = Hash $enriched
Say ("История: оставлено вариантов $($pruneReport.variants_kept), убрано устаревших $($pruneReport.variants_dropped); " +
    "размер каталога $([math]::Round($pruneReport.bytes / 1MB, 1)) МБ (предел 128 МБ).")
$profiles = @()
$profileSummary = @()
foreach ($entry in @($older + $selected)) {
    $id = $entry.Name
    $dir = $entry.FullName
    $base = Join-Path $certifyDir $id
    $runtime = "$base.runtime-profile.json"; $built = "$base.ru.bin"; $report = "$base.build-report.json"; $compat = "$base.compatibility.json"
    try {
        RuCli cache-profile --cache-root $certifyDir --english (Join-Path $dir 'dl_en_US.bin') --base (Join-Path $dir 'dl_uk_UA.bin') --stamp (Join-Path $dir 'uk_UA.bin.src') --id $id --output $runtime | Out-Null
        RuCli build --english (Join-Path $dir 'dl_en_US.bin') --base (Join-Path $dir 'dl_uk_UA.bin') --translations $enriched --output $built --report $report --include-draft --per-locale-content-version --raw | Out-Null
        $buildReport = Read-Json $report
        if ($buildReport.validation.errors -ne 0 -or $buildReport.composition.rejected_catalog -ne 0 -or $buildReport.source.translations_sha256 -cne $enrichedSha) {
            throw 'validation errors or rejected rows in the composed file'
        }
        & (Join-Path $repo 'scripts\update-channel\New-SignedUpdateCompatibilityProfile.ps1') -RuntimeProfile $runtime -EnglishLoc1 (Join-Path $dir 'dl_en_US.bin') `
            -BaseLoc1 (Join-Path $dir 'dl_uk_UA.bin') -Stamp (Join-Path $dir 'uk_UA.bin.src') -Catalog $enriched -BuiltLoc1 $built -BuildReport $report -Output $compat 2>&1 | Out-Null
        if (-not (Test-Path -LiteralPath $compat)) { throw 'compatibility profile was not produced' }
        foreach ($item in (Read-Json $compat)) { $profiles += $item }
        $profileSummary += [pscustomobject]@{ Profile = $id; Russian = $buildReport.composition.applied_ru; English = $buildReport.composition.english_fallback; Stale = $buildReport.composition.stale_catalog }
    } catch {
        Write-Warning "Профиль $id пропущен: $($_.Exception.Message)"
        if ($newSnapshots -contains $id) { Remove-Item -LiteralPath $dir -Recurse -Force }
    } finally {
        if (Test-Path -LiteralPath $built) { Remove-Item -LiteralPath $built }
    }
}
$profileSummary | Format-Table -AutoSize | Out-String | Write-Host
if (@($profileSummary | Where-Object { $currentIds -contains $_.Profile }).Count -eq 0) {
    $sameFamily = @($profiles | Where-Object { $_.content_guid -ceq $enInfo.content_guid })
    if ($sameFamily.Count -eq 0) {
        Stop-WithAdvice ("Не удалось сертифицировать ни одного профиля для версии $($enInfo.content_guid).`n" +
            "Патчер не сможет установить перевод на эту версию. Скорее всего изменился формат файлов: нужна доработка патчера (подробности выше).")
    }
    Write-Warning 'Точный профиль для текущих файлов не создан; установка пойдёт в совместимом режиме по профилю той же версии.'
}
$compatibility = Join-Path $work 'compatibility.json'
[IO.File]::WriteAllText($compatibility, (ConvertTo-Json -InputObject @($profiles) -Depth 20) + "`n", $utf8)

# 8. Notes and plan. Nothing is published here.
$failedJobs = [int]$translated.failed_jobs
$current = @($profileSummary | Where-Object { $currentIds -contains $_.Profile }) | Select-Object -Last 1
if (-not $current) { $current = [pscustomobject]@{ Russian = '?' } }
$notesFile = Join-Path $work 'notes.ru.txt'
$notes = "Перевод обновлён для версии игры $($enInfo.content_guid) (EN $($enInfo.content_version), UK $($ukInfo.content_version)). " +
    "Переведено новых и изменённых текстов: $($translated.accepted). " +
    $(if ($failedJobs -gt 0) { "Пока на английском: $failedJobs. " } else { '' }) +
    "Всего русских строк в игре: $($current.Russian). Нажмите «Проверить» в патчере, затем «Обновить русский язык»."
[IO.File]::WriteAllText($notesFile, $notes + "`n", $utf8)
$plan = [ordered]@{
    run = (Split-Path $work -Leaf)
    english_version = $enInfo.content_version; ukrainian_version = $ukInfo.content_version
    baseline_sha256 = $baselineSha
    plain_catalog = $plain; plain_sha256 = (Hash $plain)
    enriched_catalog = $enriched; enriched_sha256 = $enrichedSha
    compatibility = $compatibility; profiles = @($profileSummary | ForEach-Object Profile)
    previous_sequence = $head.sequence; previous_envelope_sha256 = $head.envelope_sha256
    minimum_patcher_version = $head.minimum_patcher_version; latest_patcher_version = $head.latest_patcher_version
    translated_ids = $merge.imported_ids; translated_jobs = $translated.accepted; failed_jobs = $failedJobs
    flagged_for_review = $merge.flagged_results
    notes_file = $notesFile
}
Write-Json (Join-Path $work 'release-plan.json') $plan
Remove-Paths @($rebound)
Step 'Готово к публикации'
Say "Переведено текстов: $($translated.accepted); осталось на английском: $failedJobs; помечено «проверить человеком»: $($merge.flagged_results)."
Say "Текст для игроков (можно отредактировать): $notesFile"
Say "Посмотреть изменения: git diff --no-index translations\ru_RU.jsonl `"$plain`""
Say 'Опубликовать:  powershell -ExecutionPolicy Bypass -File scripts\translation-update\Update-Translation.ps1 -Action Publish'
