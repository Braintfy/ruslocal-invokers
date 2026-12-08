---
id: translation/update-pipeline
title: Translation update after a game patch — Codex pipeline, signing, publishing, renewal
read_when: game updated, new translation release, signature renewal, catalog size or profile certification errors
owns: [scripts/translation-update/**, prompts/translation-update.ru-v5.md, scripts/update-channel/merge_translation_history.py, tools/InvokersRu.UpdateReleaseTool/ChannelFetcher.cs, tools/InvokersRu.UpdateReleaseTool/CompatibilityProfileBuilder.cs]
sources: [scripts/translation-update/README.md, scripts/translation-update/Update-Translation.ps1, scripts/translation-update/translation_update.py]
updated: 2026-12-08
---
- **Owner entry point:** the control panel `Пульт InvokersRu.cmd` (`kb/workflow/control-panel.md`) or
  `scripts\translation-update\Обновить перевод.cmd` = `Update-Translation.ps1` (Prepare). Then
  `-Action Publish`; `-Action Renew` re-signs the current head; `-Action Status`; `-DryRun` signs with a throwaway TEMP key
  (deleted afterwards) and touches neither git nor GitHub. Owner guide (Russian): `scripts/translation-update/README.md`.
- **Inputs:** game folder `%USERPROFILE%\AppData\LocalLow\Hit_Zone\Invokers\i18n` (`dl_en_US.bin`, `dl_uk_UA.bin`,
  `uk_UA.bin.src`, `prefetched_*_uk_UA.bin`). The game downloads only the selected language: after a patch the owner
  must open the game once in English, then in «Українська». Mixed content_guid → the script stops with that advice.
- **Prepare steps:** snapshot → `fetch-channel` (verifies the published envelope) → `jobs --per-id` pairs → `rebind`
  (unchanged English keeps its Russian, hint rebound) → delta jobs → `chunk` → `translate` (Codex `exec --output-schema`,
  effort medium, 3 parallel, CLI `import-results` validates, rejected ids retried twice with the reason) → `merge`
  (plain catalog, byte-identical untouched lines) → `validate` → history chain (`merge_translation_history.py`) →
  register snapshot (hard links in `work\translation-pipeline\snapshots`) → **prune-history** → certify exact profiles
  for up to `-MaxProfiles` (12) snapshots → `release-plan.json`, `notes.ru.txt`.
- **Engines** (`-Engine`, Prepare only): `codex` (default; needs `codex login`, ChatGPT subscription), `opencode`
  (OpenCode CLI from PATH or `%LOCALAPPDATA%\Programs\OpenCode\resources\opencode-cli.exe`, read-only `plan` agent,
  default model `opencode/deepseek-v4.1-flash-free`; free models share a daily quota, "usage limit" stops the chunk),
  `deepseek` (HTTPS API, key only from the user variable `DEEPSEEK_API_KEY`, default `deepseek-chat`). Non-Codex answers
  are parsed from free text (`extract_json_object`) and validated by the same CLI importer. `-Action Status -Json`
  reports `engines.{codex,opencode,deepseek}.ready/detail` and OpenCode free models. `opencode run` needs stdin closed.
- **Resume:** rerun the same command; the newest run without `release-plan.json` continues (`-Run <name>` to force).
  Codex answers are cached per chunk and in `work\translation-pipeline\codex-cache.jsonl` (keyed by source SHA).
- **Caps** (`src/InvokersRu.Core/Updates/SignedUpdateModels.cs`): compressed 64 MB, uncompressed 128 MB, 100k records,
  ratio 200. The profile builder verifies against the Brotli transport (a raw 73 MB catalog is ~5 MB Brotli).
  `prune-history` drops variants whose (id, English source) no certified snapshot contains; it ignores the hint on
  purpose (the resolver may use an unambiguous same-source variant). Watch the "размер каталога" line in Prepare.
- **Signing:** key `%LOCALAPPDATA%\InvokersRuReleaseKeys\update-signing-v1` — never read/print/copy it. State is
  append-only (`highest_reserved_sequence`); sequence = reserved + 1. Manifest lifetime ≤ 45 days (script uses 40).
  Expired head = new players cannot install; run `-Action Renew` or publish a new release before `expires_utc`.
- **Publish** needs branch `main`, clean tree except `translations/ru_RU.jsonl`, unchanged channel head; it commits
  the plain catalog, pushes, signs, uploads 4 assets to `invokersru-data-NNNNNNNN`, archives the old pointer and
  renames the staged envelope to `update-envelope.v1.json` (`github-release.ps1`, token from `git credential fill`).
- **Disk:** a prepared run ≈ 200 MB in `work\translation-pipeline\runs\<date>`; Publish/Renew shrink it to ~10 MB.
  Never delete `snapshots\` or `codex-cache.jsonl`.
- **Pitfalls:** Windows PowerShell 5.1 — the `cli` alias shadows functions (helpers are `RuCli/RuTool/RuPy`),
  JSON args lose quotes, function output leaks into return values (`| Out-Host`), `.ps1` with Russian needs a BOM.
  UK packages with extra keys (e.g. EN _33 / UK _42) cannot get exact profiles; certification warns and skips them.
