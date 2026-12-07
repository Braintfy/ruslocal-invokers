# Hands one routine task to Codex CLI with the project's standing rules, then leaves the result for review.
#   Review: read-only in this checkout (second opinion, audits).
#   Write:  its own git worktree and branch next to the repo; nothing is merged, committed or pushed for you.
# Output: .local\codex\<name>\{brief.md,last.md,codex.log}. Read last.md, then review the worktree diff yourself.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [ValidatePattern('^[a-z0-9][a-z0-9-]{1,40}$')] [string]$Name,
    [Parameter(Mandatory = $true)] [string]$Brief,          # a file path or the brief text itself (English)
    [ValidateSet('Review', 'Write')] [string]$Mode = 'Review',
    [ValidateSet('low', 'medium', 'high')] [string]$Effort = 'medium',
    [string]$Model,
    [int]$TimeoutMinutes = 60
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$out = Join-Path $repo ".local\codex\$Name"
New-Item -ItemType Directory -Path $out -Force | Out-Null
$utf8 = [Text.UTF8Encoding]::new($false)
if (-not (Get-Command codex -ErrorAction SilentlyContinue)) { throw 'Codex CLI is not on PATH.' }
$free = (Get-PSDrive -Name $repo.Substring(0, 1)).Free / 1GB
if ($free -lt 50) { throw ("Only {0:N1} GB free on {1}: (owner rule: stop below 50 GB)." -f $free, $repo.Substring(0, 1)) }

$task = if (Test-Path -LiteralPath $Brief) { [IO.File]::ReadAllText((Resolve-Path -LiteralPath $Brief)) } else { $Brief }
$workDir = $repo
$sandbox = 'read-only'
$branch = $null
if ($Mode -eq 'Write') {
    $wtRoot = Join-Path (Split-Path $repo -Parent) 'russlocal-invokers-wt'
    $workDir = Join-Path $wtRoot "codex-$Name"
    $branch = "codex/$Name-$([DateTime]::Now.ToString('yyyyMMdd'))"
    if (-not (Test-Path -LiteralPath $workDir)) {
        New-Item -ItemType Directory -Path $wtRoot -Force | Out-Null
        git -C $repo worktree add $workDir -b $branch HEAD | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "git worktree add failed for $workDir" }
    }
    $sandbox = 'workspace-write'
}

$header = @"
You are a worker agent for the InvokersRu repository (Windows patcher that installs a Russian translation into the game
Invokers: Titan Legacy). Standing rules, all mandatory:
- Read AGENTS.md and kb/INDEX.md first; open only the kb cards your task needs. Facts in kb/ beat your assumptions.
- Never read, print or copy %LOCALAPPDATA%\InvokersRuReleaseKeys (signing key), tokens or credentials.
- Never commit, push, publish releases, change git remotes, reset/clean/stash, or touch the player's game folder
  (%USERPROFILE%\AppData\LocalLow\Hit_Zone). Leave all changes uncommitted in your working directory.
- Do not create files over 200 MB; put scratch data in a temporary folder and delete it.
- Edit the original function or rule instead of adding an override next to it. Match the surrounding style
  (C# CRLF; PowerShell files with Russian text keep their UTF-8 BOM).
- Run the tests the task names (see kb/workflow/testing.md); say which ones you ran and their result.
- Player-facing text is plain Russian for people who know almost nothing about computers.
Final answer: English, at most 25 lines: what changed (file:line), tests run and results, open questions or risks.

Task:
"@
$prompt = $header + "`n" + $task
[IO.File]::WriteAllText((Join-Path $out 'brief.md'), $prompt, $utf8)
$last = Join-Path $out 'last.md'
if (Test-Path -LiteralPath $last) { Remove-Item -LiteralPath $last }

$arguments = @('exec', '--skip-git-repo-check', '-C', $workDir, '-s', $sandbox, '-c', "model_reasoning_effort=`"$Effort`"", '-o', $last)
if ($Model) { $arguments += @('-m', $Model) }
$arguments += '-'
Write-Host "Codex ($Mode, $Effort) in $workDir ..."
$log = Join-Path $out 'codex.log'
$job = Start-Job -ScriptBlock {
    param($Arguments, $PromptText, $Log)
    $PromptText | & codex @Arguments *> $Log
    $LASTEXITCODE
} -ArgumentList (, $arguments), $prompt, $log
if (-not (Wait-Job $job -Timeout ($TimeoutMinutes * 60))) {
    Stop-Job $job; Remove-Job $job -Force
    throw "Codex did not finish within $TimeoutMinutes minutes; see $log"
}
$exit = Receive-Job $job; Remove-Job $job
Write-Host "Codex exit code: $exit"
if (Test-Path -LiteralPath $last) { Get-Content -LiteralPath $last -Encoding UTF8 | Out-Host } else { Write-Warning "No final answer; see $log" }
if ($Mode -eq 'Write') {
    Write-Host ''
    Write-Host "Review before taking anything:  git -C `"$workDir`" status; git -C `"$workDir`" diff"
    Write-Host "When done:  git worktree remove `"$workDir`"; git branch -D $branch"
}
