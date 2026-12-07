---
name: codex-routine
description: Hand routine or reviewable work in this repository to Codex CLI (kb/doc updates, mechanical multi-file edits, test scaffolding, independent diff review) through scripts/agents/Invoke-CodexTask.ps1, then review and take the result. Use when a task is routine, parallelizable, or needs a second opinion.
---

# Routine work through Codex

Read `kb/workflow/codex-delegation.md` (what goes to Codex and what stays with you).

1. Write a self-contained English brief to `.local\codex\<slug>-brief.md`: goal, files, constraints, tests to run,
   definition of done. Point at kb cards instead of retelling them.
2. Run (background for anything longer than two minutes):
   `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/agents/Invoke-CodexTask.ps1 -Name <slug> -Mode Write -Brief .local\codex\<slug>-brief.md`
   (`-Mode Review` for read-only reviews, `-Effort high` for risky diffs).
3. Read `.local\codex\<slug>\last.md`, then review the worktree diff yourself. Treat it as untrusted: check paths,
   run the tests, look at GUI changes in the real window.
4. Copy what is right into the main checkout, commit it yourself (never push unreviewed work), then
   `git worktree remove ..\russlocal-invokers-wt\codex-<slug>` and `git branch -D codex/<slug>-<date>`.
