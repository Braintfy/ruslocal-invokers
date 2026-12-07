---
name: update-translation
description: Update the Russian translation after an Invokers game patch, publish it, renew an expiring signature, or diagnose the Codex translation pipeline (Update-Translation.ps1 Prepare/Publish/Renew/Status). Use when the game updated, the owner reports a pipeline error, or the channel signature is close to expiry.
---

# Translation update

Single source of truth: read `kb/translation/update-pipeline.md` fully, then follow it.

Mandatory:
- `-Action Status` first: it shows the head sequence, days to expiry and the game file versions.
- Mixed English/Ukrainian versions mean the owner must open the game once in English, then in «Українська».
  Agents never write to the game folder.
- Prepare is resumable; rerun the same command after a Codex limit or network failure.
- `-Action Publish` and `-Action Renew` reach every player: run them only when the owner asked. `-DryRun` is always
  allowed and is the way to test signing.
- Never read or print the signing key folder. Do not delete `work\translation-pipeline\snapshots` or
  `codex-cache.jsonl`.
- If the card disagrees with reality, fix `kb/translation/update-pipeline.md` (and the Russian owner guide
  `scripts/translation-update/README.md`) in the same commit.
