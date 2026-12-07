---
id: workflow/testing
title: Local build and test commands
read_when: Selecting checks for code, GUI, packaging or release-tool changes.
owns: [src/InvokersRu.SmokeTests/**, tests/**, scripts/test.ps1, scripts/test-windows-packaging.ps1, scripts/update-channel/Test-UpdateReleaseTool.ps1]
sources: [global.json, src/InvokersRu.SmokeTests/Program.cs, scripts/test.ps1, scripts/build.ps1, scripts/update-channel/Invoke-UpdateReleaseTool.ps1, tools/InvokersRu.UpdateReleaseTool/Program.cs, docs/windows-self-build.en.md]
updated: 2026-12-08
---
- Run PowerShell from repository root. Owner-specified SDK: `work\dotnet-sdk-10.0.302\dotnet.exe`; `global.json` selects 10.0.302. The SDK lives in the main checkout only (`work/` is ignored), so worktrees must call it by its absolute path.
- Set `$dotnet = (Resolve-Path 'work\dotnet-sdk-10.0.302\dotnet.exe').Path` and `$env:INVOKERSRU_DOTNET = $dotnet`. For scripts using Get-Command dotnet, prepend its directory to PATH for this session: `$env:PATH = (Split-Path $dotnet) + ';' + $env:PATH`.
- Build projects one at a time: `& $dotnet build src/InvokersRu.Core -c Release`, then separately CLI, GUI, SmokeTests under `src/`, `tools/InvokersRu.UpdateReleaseTool`, and `tests/InvokersRu.Gui.LayoutTests`, using the same build command. Do not build the .sln on this PC. `scripts/build.ps1` restores/builds the solution and therefore is not this workflow.
- Core/CLI/GUI contract or mutation-boundary changes: `& $dotnet run --project src/InvokersRu.SmokeTests -c Release -- --fixture-free-only`. Owner-provided expected baseline: `PASS: 40 smoke tests`; `src/InvokersRu.SmokeTests/Program.cs:107` prints the actual dynamic count. Report exit code/count; do not claim a run from source inspection.
- GUI changes: also `& $dotnet run --project tests/InvokersRu.Gui.LayoutTests -c Release`. Perform visible Windows UI checks at normal/narrow sizes and enlarged text; layout assertions alone do not prove rendering or installer handoff.
- Update producer/protocol changes: build the release-tool project, then `& $dotnet tools/InvokersRu.UpdateReleaseTool/bin/Release/net10.0/InvokersRu.UpdateReleaseTool.dll self-test --repository-root (Get-Location).Path`. DLL is generated, not tracked. Expected marker: `SELF-TEST PASS:`. Uses temporary synthetic data/key and removes them; never use the production key.
- Equivalent release-tool wrapper: `./scripts/update-channel/Test-UpdateReleaseTool.ps1`; runner honors INVOKERSRU_DOTNET, otherwise probes a different local SDK path and PATH. Wrapper runs/builds the project; it is not a read-only source check.
- Python/history-merger changes: `python -m unittest discover -s tests -p 'test_*.py'`. Run with `python -I -X utf8`. Suite: `tests/test_merge_translation_history.py`; implementation: `scripts/update-channel/merge_translation_history.py`.
- Packaging changes: `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/test-windows-packaging.ps1 -PayloadDirectory $payload -AppVersion $version`; repeat under pwsh when available. Run installer VerifyOnly as described in `kb/release/patcher-release.md`; actual install/uninstall needs a disposable Windows profile.
- `scripts/test.ps1` remains a fixture-backed wrapper: mandatory `-FixtureDirectory`, dotnet on PATH, Release --no-build. It passes that directory to SmokeTests; it is not the fixture-free command. Full tests need private corpus inputs; do not obtain them from the player's folder.
- Pitfall: docs list specialized `--signed-*-only` switches, but `src/InvokersRu.SmokeTests/Program.cs` currently recognizes only --fixture-free-only; other arguments become fixture paths. Do not copy those stale commands.
- Documentation-only edits: verify cited tracked paths with git ls-files, front matter, byte limits and diff; no build required. Before heavy work obey AGENTS.md disk gate and artifact accounting.
