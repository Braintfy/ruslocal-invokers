---
id: workflow/control-panel
title: Owner control panel (Пульт InvokersRu) and the one-command patcher release
read_when: Changing the owner's control panel, the release scripts it calls, or their -Json status contracts.
owns: [tools/InvokersRu.ControlPanel/**, scripts/release-patcher/**, Пульт InvokersRu.cmd]
sources: [tools/InvokersRu.ControlPanel/MainForm.cs, tools/InvokersRu.ControlPanel/ScriptRunner.cs, scripts/release-patcher/Release-Patcher.ps1, scripts/translation-update/Update-Translation.ps1]
updated: 2026-12-08
---
- **What it is:** a WinForms window for the owner only (never shipped to players). `Пульт InvokersRu.cmd` in the repo
  root builds `tools/InvokersRu.ControlPanel` with `work\dotnet-sdk-10.0.302` and starts it; a desktop shortcut points
  to that .cmd. Every action runs an existing script through `ScriptRunner.PowerShell` (powershell.exe -Command, UTF-8
  console, **BOM-less `$OutputEncoding`**: a BOM breaks `git credential fill` piping).
- **Status contracts** (parsed by the panel; keep in sync): `Update-Translation.ps1 -Action Status -Json` →
  `{sequence, release_id, record_count, expires_utc, game:{dl_en_US.bin, dl_uk_UA.bin}, pending_run|null, engines}`;
  `Release-Patcher.ps1 -Action Status -Json` → `{published_version, published_sequence, source_version, installer|null,
  notes_file, notes_present, newer_in_source}`. The panel reads the last stdout line starting with `{`.
- **Actions:** translation Prepare (engine + model picker, see `kb/translation/update-pipeline.md`), Publish, Renew,
  players' notes in Notepad; patcher Build, notes, Publish. Confirmation dialogs default to **No** (an automation click
  once confirmed a Renew by accident). Publish/Renew cannot be stopped from the panel; Prepare/Build can (kills the tree).
  Logs: `work\control-panel-logs` (pruned after 14 days). DeepSeek key dialog writes only the user variable `DEEPSEEK_API_KEY`.
- **DPI:** `AutoScaleMode.None`, all pixel sizes go through `Px/Sz/Pad` (WinForms auto-scaling skipped nested tables
  on the owner's 150 % monitor). Verify visually: start the exe, capture with `PrintWindow` (`kb/infra/quirks.md`).
- **Release-Patcher.ps1:** version from the GUI/CLI csproj. `Build` needs a clean, pushed HEAD; rebuilds the bootstrap
  catalog byte-exact from commit `cf144f0` (`git archive`, SHA 78D129B1…), publishes the payload, runs packaging tests
  and installer VerifyOnly, builds `work\installer-<v>-preview-final`, writes `work\patcher-<v>\build.json`, deletes the
  stage. `Publish` refuses unless the code version is newer than the channel; needs `work\patcher-<v>\notes.ru.txt`;
  signs sequence = channel + 1 (`New-PatcherUpdate.ps1`, history enforces the chain), uploads exe/.sha256/envelope/payload
  to `v3.1.4-preview`, renames the old aliases in `v3.1.4-preview` and `v3.1.2-preview` to `.archived-<old>` and uploads
  the new ones, rewrites the release page, then switches `patcher-update.v1.json` last. Rerunnable: finished steps are
  skipped. Crash recovery: Build stages the installer and moves it into place only with `build.json` written; a missing
  pointer falls back to the newest `patcher-update.v1.sequence-<n>.archived.json`; a failed alias upload renames the
  archived alias back; a signing run that reserved the sequence but wrote no envelope stops with advice to copy
  `patcher-history-v1\sequence-<n>.json` into `work\patcher-<v>\channel\patcher-update.v1.json` (the script never reads
  the key folder; the payload file is rebuilt from the envelope). The panel's translation Publish passes `-Run` of the
  shown pending run; log files are named `<time>-<translation|patcher>-<action>.log`. `-DryRun` checks preconditions and GitHub access only — a throwaway key cannot sign (the tool verifies
  against the players' pinned public key).
- unverified: a real Publish through Release-Patcher.ps1 (first use will be 3.1.18); Prepare through OpenCode/DeepSeek
  end to end (free OpenCode quota was exhausted and no DeepSeek key existed on 2026-12-08).
