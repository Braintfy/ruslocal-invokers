#!/usr/bin/env python3
"""Helper steps for scripts/translation-update/Update-Translation.ps1.

The PowerShell script owns the order of steps and all game files. This helper only
works on JSONL produced by InvokersRu.Cli:

  rebind     keep Russian text whose English source did not change and bind it to the
             current Ukrainian hint (hint-only game updates need no retranslation)
  chunk      split the delta jobs into prompt-sized chunks for Codex
  translate  ask a model per chunk (--engine codex | opencode | deepseek) for strict JSON,
             validate every answer with the CLI importer and retry the rejected jobs
  merge      write the new plain catalog, keeping untouched lines byte-identical

Network access: the local `codex` or `opencode` CLI, or the DeepSeek API (key from DEEPSEEK_API_KEY).
"""
from __future__ import annotations

import argparse
import concurrent.futures
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import urllib.error
import urllib.request
from datetime import datetime, timezone
from pathlib import Path

FIELD_ORDER = [
    "id", "source_sha256", "hint_sha256", "translation", "status", "model", "prompt_version",
    "confidence", "needs_review", "issue_codes", "risk_flags", "review_stage", "reviewer_ids",
    "reviewed_at", "review_revision", "screenshot_qa", "legal_approved", "updated_at", "notes",
]
JOB_ID = re.compile(r"ru-[a-f0-9]{24}")
ANSI = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")


class QuotaExhausted(RuntimeError):
    """The engine refused for account reasons (quota, balance, missing key); retrying now will not help."""


def extract_json_object(text: str) -> dict:
    """Returns the first JSON object in free text that has a "results" key (models may add prose or fences)."""
    decoder = json.JSONDecoder()
    for start in (index for index, char in enumerate(text) if char == "{"):
        try:
            value, _ = decoder.raw_decode(text, start)
        except json.JSONDecodeError:
            continue
        if isinstance(value, dict) and "results" in value:
            return value
    raise ValueError("no JSON object with results in the answer")


def answer_problem(answer: dict) -> str | None:
    """Describes why one result item cannot be used, or None if its fields have the expected types."""
    if not isinstance(answer.get("translation"), str) or not answer["translation"].strip():
        return "result item has no translation string"
    if answer.get("confidence") not in ("high", "medium", "low"):
        return "result item confidence must be high, medium or low"
    if not isinstance(answer.get("needs_review"), bool):
        return "result item has no boolean needs_review"
    if not isinstance(answer.get("issue_codes", []), (list, type(None))):
        return "result item issue_codes is not a list"
    return None


ALLOWED_ISSUES = {"ambiguous_context", "terminology", "lore", "ui_length", "grammar", "mechanics"}
RESULT_SCHEMA = {
    "type": "object",
    "additionalProperties": False,
    "required": ["results"],
    "properties": {
        "results": {
            "type": "array",
            "items": {
                "type": "object",
                "additionalProperties": False,
                "required": ["job_id", "translation", "confidence", "needs_review", "issue_codes"],
                "properties": {
                    "job_id": {"type": "string"},
                    "translation": {"type": "string"},
                    "confidence": {"type": "string", "enum": ["high", "medium", "low"]},
                    "needs_review": {"type": "boolean"},
                    "issue_codes": {"type": "array", "items": {"type": "string", "enum": sorted(ALLOWED_ISSUES)}},
                },
            },
        }
    },
}
print_lock = threading.Lock()


def log(message: str) -> None:
    with print_lock:
        print(message, flush=True)


def read_jsonl(path: Path) -> list[dict]:
    rows = []
    with path.open(encoding="utf-8") as handle:
        for line in handle:
            if line.strip():
                rows.append(json.loads(line))
    return rows


def read_catalog(path: Path) -> tuple[dict[str, dict], dict[str, str]]:
    records: dict[str, dict] = {}
    lines: dict[str, str] = {}
    with path.open(encoding="utf-8", newline="") as handle:
        for line in handle:
            if not line.strip():
                continue
            record = json.loads(line)
            key = record["id"].upper()
            if key in records:
                raise SystemExit(f"Duplicate catalog id: {key}")
            records[key] = record
            lines[key] = line.rstrip("\n")
    return records, lines


def write_catalog(path: Path, records: dict[str, dict], original_lines: dict[str, str], original: dict[str, dict]) -> str:
    out = []
    for key in sorted(records):
        record = records[key]
        if key in original_lines and record == original[key]:
            out.append(original_lines[key])
        else:
            ordered = {name: record.get(name) for name in FIELD_ORDER}
            extra = [name for name in record if name not in ordered]
            if extra:
                raise SystemExit(f"Unexpected catalog fields for {key}: {extra}")
            out.append(json.dumps(ordered, ensure_ascii=False))
    data = ("\n".join(out) + "\n").encode("utf-8")
    if path.exists():
        raise SystemExit(f"Output already exists: {path}")
    path.write_bytes(data)
    return hashlib.sha256(data).hexdigest().upper()


def now_iso() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


# --------------------------------------------------------------------------- rebind
def cmd_rebind(args: argparse.Namespace) -> None:
    catalog, lines = read_catalog(args.catalog)
    original = json.loads(json.dumps(catalog))
    pairs = {}
    for job in read_jsonl(args.pairs):
        for identifier in job["ids"]:
            pairs[identifier.upper()] = job
    counts = {"fresh": 0, "hint_rebound": 0, "stale_source": 0, "absent_from_game": 0, "new_in_game": 0}
    for key, record in catalog.items():
        pair = pairs.get(key)
        if pair is None:
            counts["absent_from_game"] += 1
            continue
        if record["source_sha256"].upper() != pair["source_sha256"].upper():
            counts["stale_source"] += 1
            continue
        if (record.get("hint_sha256") or None) != (pair.get("hint_sha256") or None):
            record["hint_sha256"] = pair.get("hint_sha256")
            counts["hint_rebound"] += 1
        else:
            counts["fresh"] += 1
    counts["new_in_game"] = len(pairs.keys() - catalog.keys())
    counts["sha256"] = write_catalog(args.output, catalog, lines, original)
    print(json.dumps(counts, ensure_ascii=False))


# --------------------------------------------------------------------------- history pruning
def pair_key(identifier: str, source: str, hint) -> tuple[str, str, str]:
    return identifier.upper(), source.upper(), (hint or "").upper()


def cmd_keep_keys(args: argparse.Namespace) -> None:
    """Append the compact (id, source, hint) keys of one game snapshot's pairs file."""
    count = 0
    with args.pairs.open(encoding="utf-8") as source, args.output.open("a", encoding="utf-8", newline="\n") as out:
        for line in source:
            if not line.strip():
                continue
            job = json.loads(line)
            for identifier in job["ids"]:
                out.write("\t".join(pair_key(identifier, job["source_sha256"], job.get("hint_sha256"))) + "\n")
                count += 1
    print(json.dumps({"keys": count}))


def cmd_prune_history(args: argparse.Namespace) -> None:
    """Drop historical variants whose English original no retained game snapshot contains.

    Primary rows are never touched. A variant survives when its (id, source) pair occurs in one of the
    snapshots the release still certifies. The hint is deliberately ignored: the resolver may pick a
    same-source variant whose Ukrainian hint differs when that choice is unambiguous, so only variants
    for English text that no certified game version has any more are removed.
    """
    keep = set()
    with args.keep.open(encoding="utf-8") as handle:
        for line in handle:
            parts = line.rstrip("\n").split("\t")
            if len(parts) == 3:
                keep.add((parts[0], parts[1]))
    if not keep:
        raise SystemExit("Empty keep-key set; refusing to prune.")
    if args.output.exists():
        raise SystemExit(f"Output already exists: {args.output}")
    kept = dropped = 0
    digest = hashlib.sha256()
    with args.catalog.open(encoding="utf-8", newline="") as source, args.output.open("xb") as out:
        for line in source:
            if not line.strip():
                continue
            record = json.loads(line)
            variants = record.get("variants")
            if variants:
                survivors = [v for v in variants if pair_key(record["id"], v["source_sha256"], None)[:2] in keep]
                kept += len(survivors)
                dropped += len(variants) - len(survivors)
                if len(survivors) != len(variants):
                    if survivors:
                        record["variants"] = survivors
                    else:
                        del record["variants"]
                    line = json.dumps(record, ensure_ascii=False, allow_nan=False) + "\n"
            raw = line.encode("utf-8")
            digest.update(raw)
            out.write(raw)
    print(json.dumps({"variants_kept": kept, "variants_dropped": dropped, "bytes": args.output.stat().st_size,
                      "sha256": digest.hexdigest().upper()}))


# --------------------------------------------------------------------------- chunk
def cmd_chunk(args: argparse.Namespace) -> None:
    catalog, _ = read_catalog(args.catalog)
    raw_lines = [line for line in args.jobs.read_text(encoding="utf-8").splitlines() if line.strip()]
    args.out_dir.mkdir(parents=True, exist_ok=True)
    chunk, chars, index = [], 0, 0

    def flush():
        nonlocal chunk, chars, index
        if not chunk:
            return
        index += 1
        folder = args.out_dir / f"chunk-{index:04d}"
        folder.mkdir(exist_ok=False)
        (folder / "jobs.jsonl").write_text("\n".join(line for line, _ in chunk) + "\n", encoding="utf-8", newline="\n")
        chunk, chars = [], 0

    for line in raw_lines:
        job = json.loads(line)
        size = len(job["english"]) + len(job.get("ukrainian_hint") or "")
        if chunk and (len(chunk) >= args.max_jobs or chars + size > args.max_chars):
            flush()
        chunk.append((line, job))
        chars += size
    flush()
    print(json.dumps({"jobs": len(raw_lines), "chunks": index}))


# --------------------------------------------------------------------------- translate
def prompt_input(job: dict, catalog: dict[str, dict]) -> dict:
    item = {
        "job_id": job["job_id"],
        "english": job["english"],
        "ukrainian_hint": job.get("ukrainian_hint"),
        "protected_tokens": job.get("protected_tokens", []),
        "risk_flags": job.get("risk_flags", []),
        "used_in_places": len(job["ids"]),
    }
    previous = [catalog[i.upper()]["translation"] for i in job["ids"] if i.upper() in catalog]
    if previous:
        item["previous_russian_for_old_english"] = previous[0]
    return item


class Translator:
    def __init__(self, args: argparse.Namespace):
        self.args = args
        self.catalog, _ = read_catalog(args.catalog)
        self.system_prompt = args.prompt.read_text(encoding="utf-8")
        self.glossary = args.glossary.read_text(encoding="utf-8")
        self.style = args.style.read_text(encoding="utf-8")
        self.cache_path = args.cache
        self.cache_lock = threading.Lock()
        self.cache: dict[str, dict] = {}
        if self.cache_path.exists():
            for row in read_jsonl(self.cache_path):
                self.cache[row["source_sha256"]] = row
        self.model_label = args.model_label

    def cache_put(self, job: dict, result: dict) -> None:
        row = {"source_sha256": job["source_sha256"].upper(), "translation": result["translation"],
               "confidence": result["confidence"], "needs_review": result["needs_review"],
               "issue_codes": result["issue_codes"], "model": result["model"], "cached_at": now_iso()}
        with self.cache_lock:
            self.cache[row["source_sha256"]] = row
            with self.cache_path.open("a", encoding="utf-8", newline="\n") as handle:
                handle.write(json.dumps(row, ensure_ascii=False) + "\n")

    def build_prompt(self, jobs: list[dict], feedback: dict[str, str]) -> str:
        items = []
        for job in jobs:
            item = prompt_input(job, self.catalog)
            if job["job_id"] in feedback:
                item["previous_attempt_rejected_because"] = feedback[job["job_id"]]
            items.append(item)
        return (
            self.system_prompt
            + "\n\n## Глоссарий (обязателен)\n\n```json\n" + self.glossary + "\n```\n"
            + "\n## Стиль\n\n" + self.style + "\n"
            + "\n## Задания\n\nВерни объект {\"results\": [...]} ровно с одним результатом на каждый job_id ниже.\n\n```json\n"
            + json.dumps(items, ensure_ascii=False, indent=1) + "\n```\n"
        )

    def run_codex(self, folder: Path, prompt: str, attempt: int) -> list[dict]:
        schema = folder / "result.schema.json"
        schema.write_text(json.dumps(RESULT_SCHEMA), encoding="utf-8")
        last = folder / f"codex-answer.{attempt}.json"
        log_path = folder / f"codex.{attempt}.log"
        command = [self.args.codex, "exec", "--ephemeral", "--skip-git-repo-check", "-s", "read-only",
                   "-C", str(folder), "--output-schema", str(schema), "-o", str(last)]
        if self.args.model:
            command += ["-m", self.args.model]
        if self.args.effort:
            command += ["-c", f'model_reasoning_effort="{self.args.effort}"']
        command.append("-")
        with log_path.open("w", encoding="utf-8") as log_handle:
            completed = subprocess.run(command, input=prompt, text=True, encoding="utf-8",
                                       stdout=log_handle, stderr=subprocess.STDOUT, timeout=self.args.timeout)
        if completed.returncode != 0 or not last.exists():
            raise RuntimeError(f"codex exec failed (exit {completed.returncode}); see {log_path}")
        answer = json.loads(last.read_text(encoding="utf-8"))
        return answer["results"]

    def run_model(self, folder: Path, prompt: str, attempt: int) -> list[dict]:
        engine = self.args.engine
        if engine == "codex":
            return self.run_codex(folder, prompt, attempt)
        prompt = prompt + "\n\nОтветь только JSON-объектом по этой схеме, без пояснений и markdown:\n" + json.dumps(RESULT_SCHEMA, ensure_ascii=False)
        if engine == "opencode":
            text = self.run_opencode(folder, prompt, attempt)
        else:
            text = self.run_deepseek(folder, prompt, attempt)
        answer = extract_json_object(text)
        if not isinstance(answer.get("results"), list):
            raise ValueError(f"{engine}: answer has no results list (attempt {attempt})")
        return answer["results"]

    def run_opencode(self, folder: Path, prompt: str, attempt: int) -> str:
        # The read-only "plan" agent in a private server; the prompt goes in as an attached file.
        prompt_path = folder / f"opencode-prompt.{attempt}.md"
        prompt_path.write_text(prompt, encoding="utf-8")
        log_path = folder / f"opencode.{attempt}.log"
        command = [self.args.opencode, "run", "--standalone", "--archived", "--agent", "plan",
                   "-m", self.args.model or "opencode/deepseek-v4.1-flash-free", "-f", str(prompt_path),
                   "Выполни задание из приложенного файла. Ответь только JSON-объектом {\"results\": [...]}."]
        # stdin must be closed: with an inherited stdin `opencode run` waits for more input and never answers.
        completed = subprocess.run(command, cwd=folder, stdin=subprocess.DEVNULL, capture_output=True, text=True,
                                   encoding="utf-8", errors="replace", timeout=self.args.timeout)
        output = ANSI.sub("", completed.stdout + "\n" + completed.stderr)
        log_path.write_text(output, encoding="utf-8")
        if "usage limit" in output.lower():
            raise QuotaExhausted("OpenCode: бесплатный лимит модели исчерпан. Продолжите позже или выберите другой движок.")
        if completed.returncode != 0:
            raise RuntimeError(f"opencode run failed (exit {completed.returncode}); see {log_path}")
        return output

    def run_deepseek(self, folder: Path, prompt: str, attempt: int) -> str:
        key = os.environ.get("DEEPSEEK_API_KEY", "")
        if not key:
            raise QuotaExhausted("DeepSeek: не задан ключ DEEPSEEK_API_KEY.")
        body = json.dumps({"model": self.args.model or "deepseek-chat", "temperature": 0.3, "max_tokens": 8192,
                           "response_format": {"type": "json_object"},
                           "messages": [{"role": "user", "content": prompt}]}).encode("utf-8")
        request = urllib.request.Request("https://api.deepseek.com/chat/completions", data=body, method="POST",
                                         headers={"Content-Type": "application/json", "Authorization": "Bearer " + key})
        try:
            with urllib.request.urlopen(request, timeout=self.args.timeout) as response:
                payload = json.loads(response.read().decode("utf-8"))
        except urllib.error.HTTPError as error:
            if error.code in (401, 402, 429):
                raise QuotaExhausted(f"DeepSeek: HTTP {error.code} (ключ, баланс или лимит запросов).") from None
            raise RuntimeError(f"DeepSeek HTTP {error.code}") from None
        text = payload["choices"][0]["message"]["content"]
        (folder / f"deepseek.{attempt}.log").write_text(text, encoding="utf-8")
        return text

    def validate(self, folder: Path, jobs_path: Path, results: list[dict]) -> dict[str, str]:
        """Runs the CLI importer on the chunk and returns {job_id: error} for rejected rows."""
        with tempfile.TemporaryDirectory(dir=folder) as temp:
            results_path = Path(temp) / "results.jsonl"
            results_path.write_text("".join(json.dumps(r, ensure_ascii=False) + "\n" for r in results),
                                    encoding="utf-8", newline="\n")
            command = [*self.args.cli, "import-results", "--english", str(self.args.english), "--jobs", str(jobs_path),
                       "--results", str(results_path), "--output", str(Path(temp) / "probe.jsonl"), "--allow-partial"]
            completed = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if completed.returncode == 0:
            return {}
        errors: dict[str, str] = {}
        for line in (completed.stdout + "\n" + completed.stderr).splitlines():
            match = JOB_ID.search(line)
            if match:
                errors.setdefault(match.group(0), line.strip()[:400])
        if not errors:
            raise RuntimeError("CLI import check failed without a job id:\n" + completed.stdout + completed.stderr)
        return errors

    def translate_chunk(self, folder: Path) -> dict:
        done = folder / "results.jsonl"
        if done.exists():
            return json.loads((folder / "status.json").read_text(encoding="utf-8"))
        jobs_path = folder / "jobs.jsonl"
        jobs = read_jsonl(jobs_path)
        by_id = {job["job_id"]: job for job in jobs}
        accepted: dict[str, dict] = {}
        for job in jobs:
            cached = self.cache.get(job["source_sha256"].upper())
            if cached:
                accepted[job["job_id"]] = {
                    "job_id": job["job_id"], "translation": cached["translation"], "model": cached["model"],
                    "prompt_version": self.args.prompt_version, "confidence": cached["confidence"],
                    "needs_review": cached["needs_review"], "issue_codes": cached["issue_codes"]}
        if accepted:
            rejected = self.validate(folder, jobs_path, list(accepted.values()))
            for job_id in rejected:
                accepted.pop(job_id, None)
        pending = [job for job in jobs if job["job_id"] not in accepted]
        feedback: dict[str, str] = {}
        attempt = 0
        while pending and attempt <= self.args.retries:
            attempt += 1
            log(f"  {folder.name}: {self.args.engine}, попытка {attempt}, строк {len(pending)}")
            try:
                answers = self.run_model(folder, self.build_prompt(pending, feedback), attempt)
            except (ValueError, KeyError) as error:  # unreadable answer: retry; process/network failures propagate
                log(f"  {folder.name}: ответ не разобран ({error}); повтор")
                answers = []
            candidates = []
            malformed: dict[str, str] = {}
            for answer in answers:
                job_id = answer.get("job_id") if isinstance(answer, dict) else None
                if not isinstance(job_id, str) or job_id not in by_id or job_id in accepted \
                        or any(c["job_id"] == job_id for c in candidates):
                    continue
                # One broken item (null, missing field, wrong type) is retried alone instead of failing the chunk.
                problem = answer_problem(answer)
                if problem:
                    malformed[job_id] = problem
                    continue
                codes = sorted({c for c in answer.get("issue_codes") or [] if c in ALLOWED_ISSUES})
                candidates.append({"job_id": job_id, "translation": answer["translation"], "model": self.model_label,
                                   "prompt_version": self.args.prompt_version, "confidence": answer["confidence"],
                                   "needs_review": bool(answer["needs_review"]), "issue_codes": codes})
            rejected = self.validate(folder, jobs_path, candidates) if candidates else {}
            for candidate in candidates:
                if candidate["job_id"] in rejected:
                    continue
                accepted[candidate["job_id"]] = candidate
                self.cache_put(by_id[candidate["job_id"]], candidate)
            feedback = {**malformed, **rejected}
            pending = [job for job in jobs if job["job_id"] not in accepted]
            for job in pending:
                feedback.setdefault(job["job_id"], "missing from the previous answer")
        failed = {job["job_id"]: feedback.get(job["job_id"], "no answer") for job in pending}
        ordered = [accepted[job["job_id"]] for job in jobs if job["job_id"] in accepted]
        status = {"chunk": folder.name, "jobs": len(jobs), "accepted": len(ordered), "failed": failed,
                  "codex_calls": attempt}
        (folder / "status.json").write_text(json.dumps(status, ensure_ascii=False, indent=1), encoding="utf-8")
        done.write_text("".join(json.dumps(r, ensure_ascii=False) + "\n" for r in ordered), encoding="utf-8", newline="\n")
        log(f"  {folder.name}: готово {len(ordered)}/{len(jobs)}" + (f", осталось на английском {len(failed)}" if failed else ""))
        return status


def cmd_translate(args: argparse.Namespace) -> None:
    args.cli = [args.dotnet, args.cli_dll] if args.dotnet else [args.cli_dll]
    translator = Translator(args)
    folders = sorted(p for p in args.chunks_dir.iterdir() if p.is_dir() and p.name.startswith("chunk-"))
    if args.limit:
        folders = folders[: args.limit]
    log(f"Чанков к переводу: {len(folders)} (параллельно: {args.parallel})")
    statuses, errors = [], []
    with concurrent.futures.ThreadPoolExecutor(max_workers=args.parallel) as pool:
        futures = {pool.submit(translator.translate_chunk, folder): folder for folder in folders}
        for future in concurrent.futures.as_completed(futures):
            try:
                statuses.append(future.result())
            except Exception as error:  # keep the other chunks going; rerun resumes
                errors.append(f"{futures[future].name}: {error}")
                log(f"  {futures[future].name}: ОШИБКА {error}")
    summary = {"chunks": len(folders), "done": len(statuses), "chunk_errors": errors,
               "jobs": sum(s["jobs"] for s in statuses), "accepted": sum(s["accepted"] for s in statuses),
               "failed_jobs": sum(len(s["failed"]) for s in statuses)}
    (args.chunks_dir / "translate-summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=1), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False))
    if errors:
        sys.exit(3)


# --------------------------------------------------------------------------- merge
def cmd_merge(args: argparse.Namespace) -> None:
    catalog, lines = read_catalog(args.catalog)
    original = json.loads(json.dumps(catalog))
    timestamp = now_iso()
    imported = flagged = 0
    for folder in sorted(p for p in args.chunks_dir.iterdir() if p.is_dir() and p.name.startswith("chunk-")):
        results_path = folder / "results.jsonl"
        if not results_path.exists():
            raise SystemExit(f"Chunk is not translated yet: {folder}")
        jobs = {job["job_id"]: job for job in read_jsonl(folder / "jobs.jsonl")}
        for result in read_jsonl(results_path):
            job = jobs[result["job_id"]]
            needs_review = (result["needs_review"] or result["confidence"] != "high"
                            or "context_required" in job["risk_flags"] or "long_text" in job["risk_flags"])
            flagged += needs_review
            for identifier in job["ids"]:
                key = identifier.upper()
                catalog[key] = {
                    "id": key, "source_sha256": job["source_sha256"].upper(),
                    "hint_sha256": job["hint_sha256"].upper() if job.get("hint_sha256") else None,
                    "translation": result["translation"], "status": "draft", "model": result["model"],
                    "prompt_version": result["prompt_version"], "confidence": result["confidence"],
                    "needs_review": needs_review, "issue_codes": sorted(result["issue_codes"]),
                    "risk_flags": sorted(set(job["risk_flags"])), "review_stage": "codex_update",
                    "reviewer_ids": [], "reviewed_at": None, "review_revision": args.revision,
                    "screenshot_qa": False, "legal_approved": False, "updated_at": timestamp, "notes": None,
                }
                imported += 1
    digest = write_catalog(args.output, catalog, lines, original)
    print(json.dumps({"records": len(catalog), "imported_ids": imported, "flagged_results": flagged, "sha256": digest}))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    p = sub.add_parser("rebind")
    p.add_argument("--catalog", type=Path, required=True)
    p.add_argument("--pairs", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    p.set_defaults(func=cmd_rebind)

    p = sub.add_parser("keep-keys")
    p.add_argument("--pairs", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    p.set_defaults(func=cmd_keep_keys)

    p = sub.add_parser("prune-history")
    p.add_argument("--catalog", type=Path, required=True)
    p.add_argument("--keep", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    p.set_defaults(func=cmd_prune_history)

    p = sub.add_parser("chunk")
    p.add_argument("--jobs", type=Path, required=True)
    p.add_argument("--catalog", type=Path, required=True)
    p.add_argument("--out-dir", type=Path, required=True)
    p.add_argument("--max-jobs", type=int, default=60)
    p.add_argument("--max-chars", type=int, default=14000)
    p.set_defaults(func=cmd_chunk)

    p = sub.add_parser("translate")
    p.add_argument("--chunks-dir", type=Path, required=True)
    p.add_argument("--catalog", type=Path, required=True)
    p.add_argument("--english", type=Path, required=True)
    p.add_argument("--dotnet", default="", help="dotnet.exe that runs --cli-dll (empty when --cli-dll is an exe)")
    p.add_argument("--cli-dll", required=True, help="InvokersRu.Cli.dll or InvokersRu.Cli.exe")
    p.add_argument("--prompt", type=Path, required=True)
    p.add_argument("--glossary", type=Path, required=True)
    p.add_argument("--style", type=Path, required=True)
    p.add_argument("--cache", type=Path, required=True)
    p.add_argument("--engine", choices=["codex", "opencode", "deepseek"], default="codex")
    p.add_argument("--codex", default=shutil.which("codex") or "codex")
    p.add_argument("--opencode", default=shutil.which("opencode") or "opencode")
    p.add_argument("--model", default="")
    p.add_argument("--model-label", default="codex")
    p.add_argument("--effort", default="medium")
    p.add_argument("--prompt-version", default="ru-v5-update")
    p.add_argument("--parallel", type=int, default=3)
    p.add_argument("--retries", type=int, default=2)
    p.add_argument("--timeout", type=int, default=1800)
    p.add_argument("--limit", type=int, default=0, help="translate only the first N chunks (testing)")
    p.set_defaults(func=cmd_translate)

    p = sub.add_parser("merge")
    p.add_argument("--catalog", type=Path, required=True)
    p.add_argument("--chunks-dir", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--revision", required=True)
    p.set_defaults(func=cmd_merge)

    args = parser.parse_args()
    args.func(args)


if __name__ == "__main__":
    main()
