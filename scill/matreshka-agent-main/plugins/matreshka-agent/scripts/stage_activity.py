#!/usr/bin/env python3
"""Record a reported model-call usage or a real skill invocation for one run."""
import argparse
import hashlib
import json
import re
import sqlite3
import sys
from contextlib import closing
from pathlib import Path

DB = "stage-activity.sqlite3"
LIMIT = 2**53 - 1
PROVIDERS = ("openai", "anthropic", "codex")
SCHEMA = """CREATE TABLE IF NOT EXISTS events (
    run TEXT, kind TEXT, event TEXT, stage TEXT, source TEXT, amount INTEGER,
    scope TEXT, lo INTEGER, hi INTEGER, PRIMARY KEY (run, kind, event))"""


def count(n):
    if type(n) is not int or not 0 <= n <= LIMIT:
        raise ValueError("Expected a non-negative integer token count")
    return n


def fingerprint(value):
    if not isinstance(value, str) or not value.strip() or len(value) > 500:
        raise ValueError("Missing or invalid event/counter identity")
    return hashlib.sha256(value.encode()).hexdigest()


def measurement(source, usage):
    if not isinstance(usage, dict):
        raise ValueError("Provide usage metadata only")
    if source == "openai":
        return count(usage.get("total_tokens")), None, None, None
    if source == "anthropic":
        total = sum(count(usage.get(k, 0)) for k in ("cache_creation_input_tokens", "cache_read_input_tokens"))
        return count(total + count(usage.get("input_tokens")) + count(usage.get("output_tokens"))), None, None, None
    if source == "codex":
        # Paired thread counters. The controller supplies an exclusive interval.
        lo, hi = count(usage.get("start")), count(usage.get("end"))
        if hi < lo:
            raise ValueError("Counter reset; start a new interval")
        return hi - lo, fingerprint(usage.get("counterId")), lo, hi
    raise ValueError("Unknown measurement source")


def record(directory, run, stage, event_id, source, usage=None):
    kind = "skill" if usage is None else "usage"
    if kind == "skill":
        if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.:_/-]{0,119}", source):
            raise ValueError("Use a skill identifier, not a path or free text")
        amount, scope, lo, hi = None, None, None, None
    else:
        amount, scope, lo, hi = measurement(source, usage)
    key = (run, kind, fingerprint(event_id))
    row = (stage, source, amount, scope, lo, hi)
    db = directory / DB
    if db.is_symlink():
        raise ValueError("Expected a local activity database")
    with closing(sqlite3.connect(db)) as conn, conn:
        conn.execute("BEGIN IMMEDIATE")
        conn.execute(SCHEMA)
        existing = conn.execute("SELECT stage,source,amount,scope,lo,hi FROM events "
                                "WHERE run=? AND kind=? AND event=?", key).fetchone()
        if existing is not None:
            if existing != row:
                raise ValueError("This event already has different data")
            return
        if scope and hi > lo and conn.execute("SELECT 1 FROM events WHERE run=? AND scope=? "
                                              "AND lo < ? AND hi > ? AND hi > lo", (run, scope, hi, lo)).fetchone():
            raise ValueError("Counter intervals overlap")
        conn.execute("INSERT INTO events VALUES (?,?,?,?,?,?,?,?,?)", key + row)


def project(directory, run):
    db = directory / DB
    if not db.exists():
        return None
    if db.is_symlink():
        raise ValueError("Expected a local activity database")
    rows = {}
    with closing(sqlite3.connect(db.resolve().as_uri() + "?mode=ro", uri=True)) as conn:
        for stage, kind, source, calls, tokens in conn.execute(
            "SELECT stage,kind,source,COUNT(*),SUM(amount) FROM events WHERE run=? "
            "GROUP BY stage,kind,source ORDER BY stage,kind,source", (run,)
        ):
            row = rows.setdefault(stage, {"stageId": stage, "observedTokens": None, "sources": [], "skills": []})
            if kind == "usage":
                row["observedTokens"] = count((row["observedTokens"] or 0) + tokens)
                row["sources"].append(source)
            else:
                row["skills"].append({"name": source, "uses": calls})
    return list(rows.values())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run_dir", type=Path)
    parser.add_argument("--stage", required=True)
    parser.add_argument("--event-id", required=True)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--usage", choices=PROVIDERS, help="read one final usage metadata object on stdin")
    group.add_argument("--skill", help="identifier of a skill actually invoked")
    args = parser.parse_args()
    from sync_run_state import load_state, STATE_FILE
    try:
        _, state = load_state(args.run_dir / STATE_FILE)
        known = set(state.get("stageOrder", [])) | {s["id"] for s in state.get("stages", [])}
        if args.stage not in known:
            raise ValueError("Unknown stage for this run")
        payload = None
        if args.usage:
            data = sys.stdin.buffer.read(16385)
            if len(data) > 16384:
                raise ValueError("Provide only compact usage metadata")
            payload = json.loads(data)
            if not isinstance(payload, dict):
                raise ValueError("Expected a usage object")
        record(args.run_dir, state["runId"], args.stage, args.event_id, args.usage or args.skill, payload)
    except (ValueError, OSError, KeyError, sqlite3.Error) as exc:
        parser.exit(1, f"Activity was not recorded: {exc}\n")
    print("Activity recorded. Synchronize the dashboard at the next checkpoint.")


if __name__ == "__main__":
    main()
