---
id: workflow/codex-delegation
title: Which work goes to Codex (or a cheaper model) and how to brief and review it
read_when: planning work, splitting a task, routine edits, independent review
owns: [scripts/agents/Invoke-CodexTask.ps1, .claude/skills/codex-routine/SKILL.md]
sources: [~/.claude/CLAUDE.md "Agent orchestration", AGENTS.md]
updated: 2026-12-08
---
- **The orchestrator** (the session the owner talks to) plans, writes briefs, reviews and commits. Workers never push.
  Agent-to-agent text is English; only owner reports are Russian (≤ 10 lines).
- **Routine → Codex** with `scripts/agents/Invoke-CodexTask.ps1 -Name <slug> -Brief <file|text> -Mode Review|Write`:
  - `Review` (read-only, this checkout): independent review of a diff, audit, "where is X" answers.
  - `Write` (own worktree `..\russlocal-invokers-wt\codex-<slug>`, branch `codex/<slug>-<date>`): mechanical multi-file
    edits, kb card drafts, test additions, text rewrites, doc updates, translation batches outside the pipeline.
  - The wrapper prepends the standing rules (secrets, no git writes, disk, style, report format) and saves
    `.local\codex\<slug>\{brief.md,last.md,codex.log}`. Review the worktree diff, copy what is right, then
    `git worktree remove` and `git branch -D`.
- **Keep in the orchestrator:** signing, publishing, Core/CLI safety logic (patch transactions, profiles, verifier),
  anything touching the player's game folder, final visual checks of the GUI.
- **Typical split:**
  | Work | Who |
  |---|---|
  | Translating new game strings | the pipeline (`translation_update.py translate`, Codex effort medium) |
  | Independent review of a risky diff | Codex `Review`, effort high |
  | kb/doc/README updates, CHANGELOG, test scaffolding | Codex `Write`, effort medium |
  | Mechanical renames, repetitive edits across files | Codex `Write` or Cursor Agent |
  | Fresh web research (game patch notes, community reports) | Grok |
  | Huge logs, screenshots, video | Antigravity (Gemini) |
- **Brief = self-contained:** goal, files, constraints, tests to run, what "done" looks like, report format. Point at kb
  cards instead of retelling them. Never hand a worker your hypothesis as fact; ask it to check.
- **Cost:** one Codex call costs ~20k tokens of overhead; batch small edits into one brief.
