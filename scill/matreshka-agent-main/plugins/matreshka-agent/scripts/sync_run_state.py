#!/usr/bin/env python3
"""Validate and atomically synchronize a Matreshka dashboard projection.

This helper is intentionally narrower than a runtime/dashboard server:

- it never opens a browser;
- it never starts/stops/kills a process;
- it never binds a port or uses the network;
- it never changes the ledger, product code, DESIGN.md, Git, or remote state.

It validates ``dashboard-state.js``, enforces deterministic projection
invariants, atomically rewrites the normalized state, and embeds the same
last-known-good snapshot into ``dashboard.html``.  If validation fails, neither
file is changed, so a bad state update cannot destroy the last usable dashboard.

Usage from a resolved Matreshka package path::

    python3 -B <plugin-root>/scripts/sync_run_state.py \
      .matreshka/runs/<run-id>

The command itself still requires the run-state write/local-command authority
already granted to the controller.  It grants no authority of its own.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sqlite3
import sys
import tempfile
from datetime import datetime, timezone
from html import escape
from pathlib import Path
from typing import Any

sys.dont_write_bytecode = True

from stage_activity import project as project_activity

STATE_FILE = "dashboard-state.js"
HTML_FILE = "dashboard.html"
SNAPSHOT_START = "/*MATRESHKA_SNAPSHOT_START*/"
SNAPSHOT_END = "/*MATRESHKA_SNAPSHOT_END*/"
SUMMARY_START = "<!--MATRESHKA_SUMMARY_START-->"
SUMMARY_END = "<!--MATRESHKA_SUMMARY_END-->"
ASSIGNMENT = "window.MATRESHKA_RUN_STATE"
SNAPSHOT_ASSIGNMENT = "window.MATRESHKA_RUN_STATE_SNAPSHOT"

TEMPLATE = (Path(__file__).resolve().parent.parent / "skills" / "building-end-to-end"
            / "assets" / "dashboard-template.html")
# Fingerprints of the unmodified legacy templates outside the two generated blocks.
LEGACY_LAYOUTS = {
    "30b23c465c6a1565e816b38006638c2cbf4c212e63ed09fb5c83f68c3db66df2",
    "e5f1ac6e344d28dc9163e4e121ac64780979376449e3a9b7af475dc5e6630eef",
    "c0b17c400a9de16741b766949259fcf2c4d3a92840f82969448597218193d376",
    "7b0d4b5ff0c857616e389c34b3c51e37a1c6c2467a65c5a878e3effe6b8d41de",
    "42af85770df266ba5a3946b8f6f727e39d29fd6efe74e479b2f881438cd59b1c",
    "c713d6c01c8cbb35ee461b9273a71890816f983c27891ca123d5f17e04208fce",
    "ebf1b9e4ece6ce9bd484a73527d9bb9541a4c57c0b9a2efa5c09922555490764",
    "1690a7025fcec526c1f19d000a2a74ddffef687fc68584f193ef3811be310eeb",
}

DEFAULT_STAGE_ORDER = [
    "source",
    "g1",
    "spec",
    "g2",
    "plan",
    "implementation",
    "review",
    "technical",
    "g4",
    "finish",
]

ACTIVE = {"ACTIVE", "IN_PROGRESS"}
PENDING = {"PENDING", "NOT_STARTED"}
TERMINAL = {
    "PASS",
    "COMPLETE",
    "VERIFIED",
    "APPROVED",
    "PARTIAL",
    "PARTIALLY_VERIFIED",
    "FAILED",
    "FAIL",
    "BLOCKED",
    "HANDOFF_REQUIRED",
    "NOT_RUN",
    "NOT_APPLICABLE",
    "SKIPPED",
}
KNOWN = ACTIVE | PENDING | TERMINAL


class StateError(ValueError):
    pass


def now_iso() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds").replace("+00:00", "Z")


def parse_iso(value: Any) -> datetime | None:
    if not isinstance(value, str) or not value:
        return None
    try:
        return datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return None


def atomic_write(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    mode = path.stat().st_mode if path.exists() else None
    fd, tmp_name = tempfile.mkstemp(prefix=f".{path.name}.", suffix=".tmp", dir=path.parent)
    tmp = Path(tmp_name)
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)
            handle.flush()
            os.fsync(handle.fileno())
        if mode is not None:
            os.chmod(tmp, mode)
        os.replace(tmp, path)
    finally:
        try:
            tmp.unlink()
        except FileNotFoundError:
            pass


def load_state(path: Path) -> tuple[str, dict[str, Any]]:
    try:
        text = path.read_text(encoding="utf-8")
    except OSError as exc:
        raise StateError(f"cannot read {path}: {exc}") from exc

    marker = re.search(r"window\.MATRESHKA_RUN_STATE\s*=", text)
    if not marker:
        raise StateError(f"{path}: missing {ASSIGNMENT} assignment")
    prefix = text[: marker.start()]
    body = text[marker.end() :].strip()
    if body.endswith(";"):
        body = body[:-1].rstrip()
    try:
        payload = json.loads(body)
    except json.JSONDecodeError as exc:
        raise StateError(
            f"{path}: invalid state JSON at line {exc.lineno}, column {exc.colno}: {exc.msg}"
        ) from exc
    if not isinstance(payload, dict):
        raise StateError(f"{path}: state must be a JSON object")
    return prefix, payload


def allowed_pairs(state: dict[str, Any]) -> set[frozenset[str]]:
    integrity = state.get("stateIntegrity")
    raw = integrity.get("allowedConcurrentStagePairs", []) if isinstance(integrity, dict) else []
    pairs: set[frozenset[str]] = set()
    if not isinstance(raw, list):
        raise StateError("stateIntegrity.allowedConcurrentStagePairs must be a list")
    for item in raw:
        if not isinstance(item, list) or len(item) != 2 or not all(isinstance(v, str) for v in item):
            raise StateError("every allowedConcurrentStagePairs entry must be [stageA, stageB]")
        pairs.add(frozenset(item))
    return pairs


def nearest_later_started(
    stage_id: str,
    stages_by_id: dict[str, dict[str, Any]],
    order: list[str],
) -> str | None:
    try:
        start = order.index(stage_id)
    except ValueError:
        return None
    candidates: list[tuple[datetime, str]] = []
    for later_id in order[start + 1 :]:
        later = stages_by_id.get(later_id)
        if not later:
            continue
        value = later.get("startedAt")
        parsed = parse_iso(value)
        if parsed:
            candidates.append((parsed, value))
    candidates.sort(key=lambda item: item[0])
    return candidates[0][1] if candidates else None


def normalize_and_validate(state: dict[str, Any]) -> tuple[dict[str, Any], list[str]]:
    """Return normalized projection or raise without mutating caller state.

    The helper may derive only *mechanical* facts.  It can fill a missing
    ``finishedAt`` for a stage that is already semantically terminal, using the
    next stage's exact ``startedAt`` (or the run's exact finished timestamp).
    It never upgrades ACTIVE/PARTIAL/BLOCKED/etc. to PASS.
    """

    data = json.loads(json.dumps(state))
    warnings: list[str] = []

    order = data.get("stageOrder", DEFAULT_STAGE_ORDER)
    if not isinstance(order, list) or not order or not all(isinstance(v, str) and v for v in order):
        raise StateError("stageOrder must be a non-empty list of stage IDs")
    if len(order) != len(set(order)):
        raise StateError("stageOrder contains duplicate stage IDs")

    stages = data.get("stages", [])
    if not isinstance(stages, list):
        raise StateError("stages must be a list")

    by_id: dict[str, dict[str, Any]] = {}
    for index, stage in enumerate(stages):
        if not isinstance(stage, dict):
            raise StateError(f"stages[{index}] must be an object")
        stage_id = stage.get("id")
        if not isinstance(stage_id, str) or not stage_id:
            raise StateError(f"stages[{index}] is missing a string id")
        if stage_id in by_id:
            raise StateError(f"duplicate stage id: {stage_id}")
        by_id[stage_id] = stage
        status = str(stage.get("status", "PENDING")).upper()
        if status not in KNOWN:
            raise StateError(f"stage {stage_id}: unknown status {status!r}")
        stage["status"] = status
        if stage_id not in order:
            warnings.append(f"stage {stage_id} is not declared in stageOrder")

    clarification = data.get("clarifications")
    if clarification is not None:
        if not isinstance(clarification, dict):
            raise StateError("clarifications must be a count pair")
        answered, total = clarification.get("answered"), clarification.get("total")
        if type(answered) is not int or type(total) is not int or not 0 <= answered <= total <= 2**53-1:
            raise StateError("clarifications require 0 <= answered <= total")

    version = data.get("skillUpdate")
    if version is not None:
        if not isinstance(version, dict) or version.get("status") not in {"UNKNOWN", "CURRENT", "AVAILABLE"}:
            raise StateError("invalid skill update status")
        if version["status"] != "UNKNOWN":
            installed, upstream = version.get("installedRevision"), version.get("upstreamRevision")
            valid_refs = all(isinstance(ref, str) and re.fullmatch(r"[0-9a-f]{40}", ref) for ref in (installed, upstream))
            if not valid_refs or not parse_iso(version.get("checkedAt")):
                raise StateError("skill update requires verified revision metadata")
            if version["status"] == "CURRENT" and installed != upstream:
                raise StateError("CURRENT requires matching revisions")
            if version["status"] == "AVAILABLE" and (installed == upstream or version.get("relation") != "behind"):
                raise StateError("AVAILABLE requires confirmed upstream ancestry")

    activity = data.get("stageActivity", [])
    if not isinstance(activity, list):
        raise StateError("stageActivity requires a list")
    seen = set()
    for row in activity:
        if not isinstance(row, dict) or not isinstance(row.get("stageId"), str):
            raise StateError("stageActivity requires a stage ID")
        sid = row["stageId"]
        if sid in seen or sid not in set(order) | set(by_id):
            raise StateError("unknown or duplicate activity stage")
        seen.add(sid)
        value = row.get("observedTokens")
        if value is not None and (type(value) is not int or not 0 <= value < 2**53):
            raise StateError("invalid observed token count")
        skills = row.get("skills", [])
        if not isinstance(skills, list) or any(not isinstance(v, dict) or not isinstance(v.get("name"), str)
                or not v["name"].strip() or type(v.get("uses")) is not int or v["uses"] < 1 for v in skills):
            raise StateError("invalid recorded skill")
        row.update(observedTokens=value, skills=skills)
        for skill in skills:
            label = SKILL_TITLES.get(skill["name"].split(":")[-1])
            if label:
                skill["title"] = label
    requirements = data.get("requirements") or {}
    if not isinstance(requirements, dict) or not isinstance(requirements.get("items", []), list):
        raise StateError("requirements must contain a list of items")
    for item in requirements.get("items", []):
        if not isinstance(item, dict) or not all(isinstance(item.get(k), str) and item[k].strip() for k in ("title", "status")):
            raise StateError("invalid requirement item")

    waiting = data.get("waitingForUser")
    if waiting is not None and (not isinstance(waiting, dict) or not isinstance(waiting.get("question"), str)
                                or not waiting["question"].strip()):
        raise StateError("waitingForUser requires a question")
    # Catch contradictory completion claims before replacing the last valid view.
    # The controller still owns the evidence and decides whether to close the run.
    if data.get("deliveryStatus") == "COMPLETE":
        if waiting:
            raise StateError("COMPLETE conflicts with a pending user decision")
        passed = {"PASS", "VERIFIED", "APPROVED", "COMPLETE"}
        for key in ("verification", "blindAcceptance"):
            if not isinstance(data.get(key), str) or data[key] not in passed:
                raise StateError(f"COMPLETE requires successful {key}")
        for gate in ("g1", "g2", "g4"):
            if by_id.get(gate, {}).get("status") not in passed:
                raise StateError(f"COMPLETE requires successful {gate}")
        if not any(by_id.get(gate, {}).get("status") in passed for gate in ("plan", "g3")):
            raise StateError("COMPLETE requires successful plan/G3")
        for stage in stages:
            if stage["id"] != "finish" and stage["status"] not in passed | {"SKIPPED", "NOT_APPLICABLE"}:
                raise StateError("COMPLETE conflicts with an unfinished stage")
        tasks = data.get("tasks", [])
        if not isinstance(tasks, list) or any(
            not isinstance(t, dict) or not isinstance(t.get("status"), str)
            or t["status"] not in passed | {"SKIPPED", "NOT_APPLICABLE"}
            for t in tasks
        ):
            raise StateError("COMPLETE conflicts with unfinished tasks")

    concurrency = allowed_pairs(data)
    active = [stage for stage in stages if stage.get("status") in ACTIVE]
    if len(active) > 1:
        active_ids = [str(stage["id"]) for stage in active]
        for i, left in enumerate(active_ids):
            for right in active_ids[i + 1 :]:
                if frozenset((left, right)) not in concurrency:
                    raise StateError(
                        "concurrent active stages are not allowed: " + ", ".join(active_ids)
                    )

    rank = {stage_id: index for index, stage_id in enumerate(order)}
    progressed = {
        stage_id
        for stage_id, stage in by_id.items()
        if stage.get("status") not in PENDING or stage.get("startedAt")
    }
    for stage in active:
        stage_id = str(stage["id"])
        if not parse_iso(stage.get("startedAt")):
            raise StateError(f"active stage {stage_id} has no valid startedAt")
        if stage_id not in rank:
            continue
        later = [sid for sid in progressed if sid in rank and rank[sid] > rank[stage_id]]
        for later_id in later:
            if frozenset((stage_id, later_id)) not in concurrency:
                raise StateError(
                    f"stage invariant violated: {stage_id} is still active after {later_id} started"
                )

    run_finished = None
    timing = data.get("timing")
    if isinstance(timing, dict):
        run_finished = timing.get("finishedAt")

    for stage_id in order:
        stage = by_id.get(stage_id)
        if not stage or stage.get("status") not in TERMINAL:
            continue
        started = parse_iso(stage.get("startedAt"))
        finished_value = stage.get("finishedAt")
        finished = parse_iso(finished_value)
        if finished_value and not finished:
            raise StateError(f"stage {stage_id}: invalid finishedAt")
        if not finished:
            inferred = nearest_later_started(stage_id, by_id, order) or run_finished
            if inferred and parse_iso(inferred):
                stage["finishedAt"] = inferred
                finished = parse_iso(inferred)
                warnings.append(f"filled {stage_id}.finishedAt from exact later transition")
        if started and finished and finished < started:
            raise StateError(f"stage {stage_id}: finishedAt precedes startedAt")

    integrity = data.get("stateIntegrity")
    if not isinstance(integrity, dict):
        integrity = {}
        data["stateIntegrity"] = integrity
    integrity.setdefault("allowedConcurrentStagePairs", [])
    stamp = now_iso()
    integrity["status"] = "PARTIAL" if warnings else "PASS"
    integrity["findingsCount"] = len(warnings)
    integrity["lastSyncedAt"] = stamp
    integrity["snapshotUpdatedAt"] = stamp
    integrity["normalizations"] = warnings[:8]
    integrity["source"] = "sync_run_state.py"
    return data, warnings


def render_state(prefix: str, state: dict[str, Any]) -> str:
    clean_prefix = prefix.rstrip() + "\n" if prefix.strip() else ""
    return clean_prefix + f"{ASSIGNMENT} = " + json.dumps(
        state, ensure_ascii=False, indent=2, sort_keys=False
    ) + ";\n"


SKILL_TITLES = {
    "building-end-to-end": "Ведение проекта", "debugging-systematically": "Поиск причины ошибки",
    "designing-product-experience": "Проектирование интерфейса", "finishing-development-work": "Передача результата",
    "implementing-with-tests": "Разработка с тестами", "orchestrating-subagent-work": "Координация исполнителей",
    "planning-software-work": "Планирование разработки", "reviewing-agent-work": "Проверка реализации",
    "specifying-software-work": "Подготовка спецификации", "verifying-development-work": "Проверка результата",
    "writing-portable-agent-prompt": "Инструкции для агента",
}

STAGE_NAMES = {"source": "Задача", "g1": "Уточнения", "spec": "Описание", "g2": "Сверка",
               "plan": "План", "g3": "План", "implementation": "Разработка", "review": "Ревью",
               "technical": "Тестирование", "g4": "Приёмка", "finish": "Передача"}


def phase(status):
    if status in ACTIVE:
        return "doing", "В работе"
    if status in {"PASS", "COMPLETE", "APPROVED", "VERIFIED"}:
        return "done", "Готово"
    if status in {"SKIPPED", "NOT_APPLICABLE"}:
        return "skipped", "Пропущено" if status == "SKIPPED" else "Не требуется"
    if status in {"PARTIAL", "PARTIALLY_VERIFIED"}:
        return "some", "Частично"
    if status in {"FAILED", "FAIL", "BLOCKED", "HANDOFF_REQUIRED"}:
        return "stopped", {"FAILED": "Ошибка", "FAIL": "Ошибка", "BLOCKED": "Заблокировано",
                            "HANDOFF_REQUIRED": "Нужна передача"}[status]
    return "ahead", "Не запускалось" if status == "NOT_RUN" else "Впереди"


def bilingual(ru, en):
    if ru == en:
        return escape(str(ru))
    return (f'<span class="ru-copy" lang="ru">{escape(str(ru))}</span>'
            f'<span class="en-copy" lang="en">{escape(str(en))}</span>')


def render_summary(state: dict[str, Any]) -> str:
    """Render an offline, script-independent dashboard using the same UI catalog."""
    source = TEMPLATE.read_text(encoding="utf-8")
    marker = '<script type="application/json" id="dashboard-en">'
    catalog = json.loads(source.split(marker, 1)[1].split("</script>", 1)[0])

    def label(key):
        return bilingual(key, catalog.get(key, key))

    def field(row, key, fallback=""):
        value = row.get(key)
        if not value:
            return label(fallback)
        return bilingual(value, row.get(key + "En") or value)

    stages = {x["id"]: x for x in state.get("stages", [])}
    order = list(dict.fromkeys([*state.get("stageOrder", []), *stages]))
    titles, steps, active, blocked = {}, [], [], []
    complete = applicable = 0
    for sid in order:
        stage = stages.get(sid, {})
        title = field(stage, "title", STAGE_NAMES.get(sid, sid))
        titles[sid] = title
        kind, status = phase(stage.get("status"))
        complete += kind == "done"
        applicable += kind != "skipped"
        if kind == "doing":
            active.append(title)
        if kind == "stopped":
            blocked.append(title)
        current = ' aria-current="step"' if kind == "doing" else ""
        duration = stage.get("durationSeconds")
        if duration is None:
            start, end = parse_iso(stage.get("startedAt")), parse_iso(stage.get("finishedAt"))
            if start and end and start.utcoffset() is not None and end.utcoffset() is not None and end >= start:
                duration = (end-start).total_seconds()
        time = f' · {int(duration)} {label("с")}' if isinstance(duration, (float, int)) else ""
        steps.append(f'<li class="{kind}"{current}><i class="node" aria-hidden="true"></i><strong>{title}</strong>'
                     f'<small>{label(status)}{time}</small></li>')
    current = " · ".join(active or blocked)
    if not current:
        current = label("Этап ещё не указан" if not stages or not applicable else
                        "Этапы пройдены" if complete == applicable else "Ожидаем следующий этап")
    pct = int(100 * complete / applicable + .5) if applicable else None
    waiting = state.get("waitingForUser") or {}
    action = field(waiting, "question") if waiting else field(state, "nextAction", "Пока не определён")
    checkpoint = field(state, "lastVerifiedCheckpoint", "Первый результат появится после проверки.")
    progress_note = bilingual(f"Пройдено этапов: {complete} из {applicable}", f"Stages complete: {complete} of {applicable}")
    clarification = state.get("clarifications") or {}
    show_questions = waiting or any(key in stages and stages[key].get("status") in ACTIVE for key in ("source", "g1"))
    question_progress = ""
    if clarification.get("total") and show_questions:
        answered, total = clarification["answered"], clarification["total"]
        question_progress = (f'<div class="question-progress">{label("Уточнения")} · {answered} {label("из")} {total}'
                             f'<progress value="{answered}" max="{total}"></progress></div>')
    instrument = (f'<div class="console" id="overview"><section class="instrument"><div class="instrument-top">'
                  f'<div class="dial" style="--angle:{(pct or 0)*3.6:.1f}deg"><div class="progress-num">'
                  f'{str(pct)+"%" if pct is not None else "—"}</div></div><div><div class="eyebrow">{label("Сейчас в проекте")}</div>'
                  f'<h2>{current}</h2><div class="metric-note">{progress_note}</div></div></div><div class="action-line">'
                  f'<div class="metric-label">{label("Нужен ваш ответ" if waiting else "Следующий шаг")}</div><p class="next">{action}</p></div>'
                  f'<div class="checkline"><div class="metric-label">{label("Уже подтверждено")}</div><p class="checkpoint">{checkpoint}</p></div>{question_progress}</section>'
                  f'<section class="itinerary" id="stages"><h2>{label("Маршрут проекта")}</h2><ol class="route">{"".join(steps)}</ol></section></div>')
    req, sec = state.get("requirements") or {}, state.get("security") or {}
    confirmed = (f'{req.get("verified",0)} {label("из")} {req["total"]} · {int(req.get("verified",0)*100/req["total"]+.5)}%'
                 if req.get("total") else label("Ещё не записаны"))
    checks = (f'{sec.get("proved",0)} {label("из")} {sec["required"]}' if sec.get("required") else
              label("Не требуются" if sec.get("status") == "NOT_APPLICABLE" else "Ещё не назначены"))
    def metric(name, value, note):
        return f'<section class="card"><div class="metric-label">{label(name)}</div><div class="metric-value compact">{value}</div><div class="metric-note">{label(note)}</div></section>'
    tasks = state.get("tasks", [])
    task_count = sum(phase(row.get("status"))[0] == "done" for row in tasks)
    cards = ('<div class="dash-cards">'+metric("Подтверждённые требования", confirmed,
             "Требования — то, что вы попросили сделать. Подтверждаем каждое после проверки результата.")
             +metric("Проверки безопасности", checks, "Здесь появятся проверки, например доступ к личным данным или хранение ключей.")
             +metric("Задачи разработки", f'{task_count} {label("из")} {len(tasks)}' if tasks else label("План составляется"),
                     "Завершённые задачи из текущего плана.")+'</div>')
    statuses = {"VERIFIED":"Проверено", "IMPLEMENTED":"Реализовано", "DEFERRED":"Отложено", "DROPPED":"Снято", "PENDING":"Ожидает"}
    requests = "".join(f'<div class="row"><span>{field(item,"title")}</span><span>{label(statuses.get(item["status"], phase(item["status"])[1]))}</span></div>' for item in req.get("items", []))
    board = {}
    for task in tasks:
        kind, status = phase(task.get("status"))
        kind = "doing" if kind == "some" else kind
        board.setdefault(kind, []).append('<div class="work-item">'
                                         f'<strong>{field(task,"title")}</strong><p>{label(status)}</p></div>')
    lanes = "".join(f'<section class="board-lane"><h3>{label(name)}<small>{len(board[kind])}</small></h3>{"".join(board[kind])}</section>'
                    for kind, name in [("doing","В работе"),("stopped","Требуют внимания"),("ahead","В очереди"),("done","Готово"),("skipped","Пропущено")] if kind in board)
    board_html = f'<div class="task-board">{lanes}</div>' if lanes else f'<p class="card">{label("Задачи появятся после согласования плана.")}</p>'
    activity = state.get("stageActivity", [])
    measured = [row for row in activity if row["observedTokens"] is not None]
    peak = max([1] + [row["observedTokens"] for row in measured])
    spent, skills = [], {}
    for row in sorted(activity, key=lambda x: order.index(x["stageId"])):
        title, tokens = titles[row["stageId"]], row["observedTokens"]
        if tokens is not None:
            amount = f"{tokens:,}".replace(",", " ")
            spent.append(f'<div class="chart-row"><span>{title}</span><b>{amount}</b><div class="meter"><i style="width:{tokens*100/peak:.3f}%"></i></div></div>')
        for skill in row["skills"]:
            name = skill.get("title") or re.sub(r"[-_]+", " ", skill["name"].split(":")[-1])
            skills.setdefault((skill["name"], name), []).append(title + (f' × {skill["uses"]}' if skill["uses"] > 1 else ""))
    listed = "".join(f'<div class="skill-item"><b>{label(name)}</b><span class="metric-note">{" · ".join(places)}</span></div>'
                     for (_,name),places in skills.items())
    usage = state.get("usage") or {}
    total_key = {"EXACT":"totalTokens","PARTIAL":"observedTokens"}.get(usage.get("status"))
    total = usage.get(total_key)
    note = (label("Всего за запуск:" if total_key=="totalTokens" else "Учтено за запуск:")+f" {total}. ") if type(total) is int else ""
    note += (label("По этапам учтено")+f' {sum(row["observedTokens"] for row in measured)} '+label("токенов. Показаны этапы с замерами.")) if measured else label("Расход по этапам пока не измерен.")
    panels = (f'<div class="activity-grid" id="activity"><section class="card"><h2>{label("Токены по этапам")}</h2>'
              f'<p class="metric-note">{note}</p>{"".join(spent)}</section><section class="card">'
              f'<h2>{label("Задействованные навыки")}</h2>{listed or label("Пока нет записанных вызовов навыков.")}</section></div>')
    def row_item(name, value):
        return f'<div class="row"><span>{label(name)}</span><span>{value}</span></div>'
    auth = state.get("authority") or {}
    auth_labels = {"localWrites":"Локальные изменения:", "designDocWrite":"Правила дизайна", "prototypeWrite":"Прототипы:",
                   "gitHistory":"История изменений","gitRemote":"Отправка изменений","network":"Сеть:","secrets":"Секреты:",
                   "deploy":"Публикация проекта","browserInteraction":"Браузер:","localProcess":"Запуск процессов:"}
    perm = "".join(row_item(name,label("Разрешено" if auth.get(key) else "Нет")) for key,name in auth_labels.items())
    tests = state.get("tests") or {}
    checks_rows = [row_item("Тесты",label("Ещё не запускались") if tests.get("status","PENDING")=="PENDING" and not (tests.get("passed") or tests.get("failed")) else f'{tests.get("passed",0)} {label("пройдено")} · {label("Ошибок:")} {tests.get("failed",0)}')]
    for key,name in [("deliveryStatus","Готовность результата"),("verification","Техническая проверка"),("blindAcceptance","Независимая приёмка")]:
        status=state.get(key) or "PENDING"
        checks_rows.append(row_item(name,label(statuses.get(status,phase(status)[1]))))
    stamp = parse_iso(state.get("updatedAt")) or parse_iso(state["stateIntegrity"].get("snapshotUpdatedAt"))
    time_note = ""
    if stamp:
        utc = stamp.replace(tzinfo=timezone.utc) if stamp.tzinfo is None else stamp.astimezone(timezone.utc)
        date = bilingual(utc.strftime("%d.%m.%Y"), utc.strftime("%Y-%m-%d"))
        time_note = f'<span class="updated">{label("Данные на")} <time datetime="{utc.isoformat()}">{date} · {utc:%H:%M} UTC</time></span>'
    version = ('<a href="https://github.com/GeneralAi360/matreshka-agent/commits/main/">'+label("Доступно обновление навыка")+'</a>') if (state.get("skillUpdate") or {}).get("status")=="AVAILABLE" else ""
    return (f'<div class="header"><h1>{field(state,"title","Прогресс проекта")}</h1><div class="metadata">{time_note}{version}</div></div>'
            + instrument + cards + (f'<section class="card"><h2>{label("Что вы попросили сделать")}</h2>{requests}</section>' if requests else '')
            + f'<h2 id="build-flow" class="section-title">{label("Текущий план")}</h2>'+board_html+panels
            + f'<section class="check-group" id="engineering"><h2>{label("Проверки и разрешения")}</h2>{"".join(checks_rows)}<h3>{label("Разрешения")}</h3>{perm}</section>')


def embed_snapshot(html: str, state: dict[str, Any]) -> str:
    # Upgrade the exact loading slot in runs created with the previous template.
    legacy = '<div id="app">Загрузка состояния Matreshka…</div>'
    html = html.replace(legacy, f'<div id="app">{SUMMARY_START}{SUMMARY_END}</div>', 1)
    before, opening, rest = html.partition(SUMMARY_START)
    if opening:
        _, closing, rest = rest.partition(SUMMARY_END)
        if not closing:
            raise StateError(f"{HTML_FILE}: incomplete summary block")
        before += opening + "\n" + render_summary(state) + "\n" + closing
    else:
        # Older/custom templates with only a JS snapshot still synchronize.
        before, rest = "", html
    start = rest.find(SNAPSHOT_START)
    script_end = rest.lower().find("</script", start)
    end = rest.rfind(SNAPSHOT_END, start, script_end if script_end >= 0 else len(rest))
    if start < 0 or end <= start:
        raise StateError(
            f"{HTML_FILE}: missing ordered {SNAPSHOT_START}/{SNAPSHOT_END} markers"
        )
    payload = json.dumps(state, ensure_ascii=False, separators=(",", ":")).replace("<", "\\u003c")
    replacement = (
        SNAPSHOT_START
        + "\n"
        + f"{SNAPSHOT_ASSIGNMENT}={payload};\n"
        + SNAPSHOT_END
    )
    return before + rest[:start] + replacement + rest[end + len(SNAPSHOT_END) :]


def sync(run_dir: Path) -> tuple[list[str], dict[str, Any]]:
    state_path = run_dir / STATE_FILE
    html_path = run_dir / HTML_FILE
    prefix, original = load_state(state_path)
    try:
        activity = project_activity(run_dir, original.get("runId"))
    except (sqlite3.Error, OSError, ValueError) as exc:
        raise StateError("cannot read stage activity") from exc
    if activity is not None:
        original["stageActivity"] = activity
    normalized, warnings = normalize_and_validate(original)
    try:
        html = html_path.read_text(encoding="utf-8")
    except OSError as exc:
        raise StateError(f"cannot read {html_path}: {exc}") from exc
    layout = re.sub(
        rf"{re.escape(SUMMARY_START)}.*?{re.escape(SUMMARY_END)}|"
        rf"{re.escape(SNAPSHOT_START)}.*?{re.escape(SNAPSHOT_END)}",
        "", html, flags=re.DOTALL,
    )
    if hashlib.sha256(layout.encode("utf-8")).hexdigest() in LEGACY_LAYOUTS and TEMPLATE.is_file():
        html = TEMPLATE.read_text(encoding="utf-8")
    next_html = embed_snapshot(html, normalized)

    # Both prospective contents are built before either replace. Validation
    # failure therefore leaves the previous pair untouched.
    atomic_write(state_path, render_state(prefix, normalized))
    atomic_write(html_path, next_html)
    return warnings, normalized


def self_test() -> int:
    from tempfile import TemporaryDirectory

    def base_state() -> dict[str, Any]:
        return {
            "runId": "self-test",
            "stageOrder": ["source", "spec", "plan"],
            "stateIntegrity": {"allowedConcurrentStagePairs": []},
            "timing": {"finishedAt": None},
            "stages": [
                {
                    "id": "source",
                    "status": "PASS",
                    "startedAt": "2026-08-21T10:00:00Z",
                    "finishedAt": None,
                },
                {
                    "id": "spec",
                    "status": "ACTIVE",
                    "startedAt": "2026-08-21T10:01:00Z",
                    "finishedAt": None,
                },
                {"id": "plan", "status": "PENDING", "startedAt": None, "finishedAt": None},
            ],
        }

    html_template = (
        "<html><script>\n"
        + SNAPSHOT_START
        + "\nwindow.MATRESHKA_RUN_STATE_SNAPSHOT=null;\n"
        + SNAPSHOT_END
        + "\n</script></html>"
    )

    checks: list[tuple[str, bool]] = []
    template = TEMPLATE.read_text(encoding="utf-8")
    with TemporaryDirectory() as tmp:
        run = Path(tmp)
        state_path = run / STATE_FILE
        html_path = run / HTML_FILE
        state_path.write_text(
            f"{ASSIGNMENT} = " + json.dumps(base_state(), ensure_ascii=False) + ";\n",
            encoding="utf-8",
        )
        html_path.write_text(html_template, encoding="utf-8")
        warnings, normalized = sync(run)
        checks.append(("terminal timestamp normalized", normalized["stages"][0]["finishedAt"] == "2026-08-21T10:01:00Z"))
        checks.append(("integrity recorded", normalized["stateIntegrity"]["status"] == "PARTIAL"))
        checks.append(("snapshot embedded", "self-test" in html_path.read_text(encoding="utf-8")))
        _, reparsed = load_state(state_path)
        checks.append(("state remains parseable", reparsed["runId"] == "self-test"))
        checks.append(("normalization warning present", bool(warnings)))

        # Render a current template and an existing run from the prior release.
        normalized["title"] = "Клуб <друзей> & команда"
        normalized["nextAction"] = "Уточнить аудиторию"
        legacy_slot = '<div id="app">Загрузка состояния Matreshka…</div>'
        legacy_template = html_template.replace("<script>", legacy_slot + "<script>")
        for layout, source in (("current", template), ("legacy", legacy_template)):
            first = embed_snapshot(source, normalized)
            summary = first.split(SUMMARY_START, 1)[1].split(SUMMARY_END, 1)[0]
            checks.append((f"{layout} plain HTML progress", "Пройдено этапов: 1 из 3" in summary))
            checks.append((f"{layout} readable next action", "Уточнить аудиторию" in summary))
            checks.append((f"{layout} escaped title", "Клуб &lt;друзей&gt; &amp; команда" in summary))
            checks.append((f"{layout} repeatable snapshot", embed_snapshot(first, normalized) == first))

        done = {**base_state(), "deliveryStatus": "COMPLETE", "verification": "VERIFIED",
                "blindAcceptance": "PASS", "tasks": [{"status": "COMPLETE"}],
                "stageOrder": ["g1", "g2", "plan", "g4"],
                "stages": [{"id": g, "status": "PASS"} for g in ("g1", "g2", "plan", "g4")]}
        for label, update in (
            ("missing acceptance", {"blindAcceptance": None}),
            ("failed verification", {"verification": "FAIL"}),
            ("unfinished task", {"tasks": [{"status": "IN_PROGRESS"}]}),
            ("missing gates", {"stages": []}),
            ("pending user decision", {"waitingForUser": {"question": "Дата?"}}),
            ("failed G2", {"stages": [{**g, "status": "FAIL"} if g["id"] == "g2" else g for g in done["stages"]]}),
        ):
            try:
                normalize_and_validate({**done, **update})
            except StateError:
                checks.append((label, True))
            else:
                checks.append((label, False))
        checks.append(("delivery allowed without Git", normalize_and_validate(done)[0]["deliveryStatus"] == "COMPLETE"))

        from stage_activity import record
        with TemporaryDirectory() as journal:
            directory = Path(journal)
            def capture(stage, event, source, value=None):
                record(directory, "self-test", stage, event, source, value)
            capture("source", "r1", "openai", {"total_tokens": 0})
            for _ in range(2):
                capture("spec", "r2", "anthropic", {"input_tokens": 2, "output_tokens": 3,
                        "cache_creation_input_tokens": 5, "cache_read_input_tokens": 7})
                capture("plan", "span1", "codex", {"start": 100, "end": 180, "counterId": "thread"})
                capture("spec", "skill1", "specifying-software-work")
            observed = {row["stageId"]: row for row in project_activity(directory, "self-test")}
            checks.append(("measured zero", observed["source"]["observedTokens"] == 0))
            checks.append(("cache and repeated callback counted once", observed["spec"]["observedTokens"] == 17))
            checks.append(("exclusive counter difference", observed["plan"]["observedTokens"] == 80))
            checks.append(("skill replay counted once", observed["spec"]["skills"][0]["uses"] == 1))
            checks.append(("different run isolated", not project_activity(directory, "different-run")))
            for label, args in [
                ("overlap rejected", ("spec", "span2", "codex", {"start":150,"end":190,"counterId":"thread"})),
                ("reset rejected", ("spec", "span3", "codex", {"start":150,"end":5,"counterId":"thread"})),
                ("same event cannot move", ("plan", "r2", "openai", {"total_tokens":12})),
                ("unknown is not zero", ("spec", "bad", "openai", {"total_tokens":None})),
            ]:
                try:
                    capture(*args)
                except ValueError:
                    checks.append((label, True))
                else:
                    checks.append((label, False))
            with_activity = {**normalized, "stageActivity": list(observed.values())}
            summary = render_summary(normalize_and_validate(with_activity)[0])
            checks.append(("graphic offline stage and usage", 'class="chart-row"' in summary and 'aria-current="step"' in summary))
            checks.append(("human readable skill", "Подготовка спецификации" in summary))
            checks.append(("no event IDs in export", "span1" not in summary))
        for label, change in [
            ("clarification count rejected", {"clarifications":{"answered":4,"total":3}}),
            ("unverified release notice rejected", {"skillUpdate":{"status":"AVAILABLE"}}),
            ("diverged revision rejected", {"skillUpdate":{"status":"AVAILABLE","relation":"diverged",
              "installedRevision":"1"*40,"upstreamRevision":"2"*40,"checkedAt":"2026-12-07T12:00:00Z"}}),
        ]:
            try:
                normalize_and_validate({**base_state(), **change})
            except StateError:
                checks.append((label, True))
            else:
                checks.append((label, False))
        offline = render_summary(normalized)
        checks.append(("always visible checks", 'id="engineering"' in offline and "<details" not in offline))
        checks.append(("dated public summary", "Данные на" in offline and "As of" in offline))
        checks.append(("no snapshot labels in the summary", not any(
            label in offline for label in ("Сохранённый снимок", "Saved snapshot"))))
        checks.append(("offline English timeline", "Project timeline" in offline and "Текущий план" in offline))
        broken = base_state()
        broken["stages"][2] = {
            "id": "plan",
            "status": "ACTIVE",
            "startedAt": "2026-08-21T10:02:00Z",
            "finishedAt": None,
        }
        state_path.write_text(
            f"{ASSIGNMENT} = " + json.dumps(broken) + ";\n", encoding="utf-8"
        )
        before_html = html_path.read_text(encoding="utf-8")
        failed = False
        try:
            sync(run)
        except StateError:
            failed = True
        checks.append(("conflicting active stages rejected", failed))
        checks.append(("bad sync preserves last dashboard", html_path.read_text(encoding="utf-8") == before_html))

    failed_checks = [name for name, ok in checks if not ok]
    if failed_checks:
        print(f"sync_run_state self-test: FAIL ({len(failed_checks)})")
        for name in failed_checks:
            print(f"- {name}")
        return 1
    print(f"sync_run_state self-test: PASS ({len(checks)} checks)")
    return 0


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Synchronize Matreshka local dashboard state safely.")
    parser.add_argument("run_dir", nargs="?", help=".matreshka/runs/<run-id> directory")
    parser.add_argument("--self-test", action="store_true")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    if args.self_test:
        return self_test()
    if not args.run_dir:
        print("run_dir is required unless --self-test is used", file=sys.stderr)
        return 2
    run_dir = Path(args.run_dir).expanduser().resolve()
    try:
        warnings, state = sync(run_dir)
    except StateError as exc:
        print(f"Matreshka run-state sync: BLOCKED — {exc}", file=sys.stderr)
        return 1
    status = state.get("stateIntegrity", {}).get("status", "PASS")
    print(f"Matreshka run-state sync: {status}")
    print(f"- run: {state.get('runId', run_dir.name)}")
    print(f"- snapshot: embedded in {run_dir / HTML_FILE}")
    print(f"- local browser link: [Открыть прогресс проекта]({(run_dir / HTML_FILE).as_uri()})")
    if warnings:
        for warning in warnings:
            print(f"- note: {warning}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
