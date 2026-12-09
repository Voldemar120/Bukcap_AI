#!/usr/bin/env python3
"""Read-only structural check of a project's declared bootstrap map.

The optional --check-git probes ignore rules and tracked names. No project commands or real dotenv values.
Exit 0 means structural consistency only, NEVER runtime verification.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import stat
import sys
from pathlib import Path, PurePosixPath

sys.dont_write_bytecode = True
PROFILES = {"split", "fullstack", "managed", "backend", "static"}
STATUSES = {"PLANNED", "NOT_RUN", "BLOCKED", "PASSED", "FAILED", "NOT_APPLICABLE"}
LAYERS = {"unit", "component", "api", "integration", "access", "browser", "visual", "build"}


EXAMPLES = {".env.example", ".env.sample", ".env.template"}
PRIVATE_NAMES = {".envrc", ".npmrc", ".pypirc", ".netrc", "credentials.json", "service-account.json",
                 "id_rsa", "id_ed25519", "master.key"}


def private_name(name):
    name = name.lower()
    return ((name.startswith(".env") and name not in EXAMPLES)
            or name in PRIVATE_NAMES or name.endswith((".pem", ".key", ".p12", ".pfx")))


def safe_path(root: Path, value: str) -> Path:
    if not isinstance(value, str) or not value.strip():
        raise ValueError("path")
    normal = value.replace("\\", "/")
    parts = PurePosixPath(normal).parts
    if normal.startswith("/") or ":" in normal or ".." in parts:
        raise ValueError("path")
    for part in parts:
        name = part.lower()
        if private_name(name) or name in {".git", ".ssh", ".aws", "credentials"}:
            raise ValueError("sensitive-path")
    path = root
    for part in parts:
        path = path / part
        if path.is_symlink():
            raise ValueError("link")
        if path.exists() and getattr(path.lstat(), "st_file_attributes", 0) & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0):
            raise ValueError("reparse-point")
    if not path.resolve().is_relative_to(root):
        raise ValueError("outside-root")
    return path


def read_json(path: Path):
    if path.stat().st_size > 1_000_000:
        raise ValueError("oversized-json")
    return json.loads(path.read_text(encoding="utf-8-sig"))


def check_configuration(root, config, errors):
    if not isinstance(config, dict) or set(config) != {"mode", "examples"}:
        raise ValueError("configuration")
    examples = config["examples"]
    if config["mode"] not in ("none", "dotenv", "external") or not isinstance(examples, list):
        raise ValueError("configuration")
    if (config["mode"] == "dotenv") != bool(examples):
        errors.append("configuration:examples")
    paths = []
    for item in examples:
        path = safe_path(root, item)
        if path.name not in EXAMPLES or not path.is_file() or path.stat().st_size > 65536:
            errors.append("configuration:example-file")
            continue
        paths.append(path)
        names = set()
        for line in path.read_text(encoding="utf-8-sig").splitlines():
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            match = re.fullmatch(r"(?:export\s+)?([A-Za-z_][A-Za-z0-9_]*)=(.*)", line)
            if not match:
                errors.append("configuration:example-syntax")
                break
            name, value = match.groups()
            if name in names:
                errors.append("configuration:duplicate-name")
            names.add(name)
            sensitive = re.search(r"(?:^|_)(?:PASSWORD|PASSWD|TOKEN|SECRET|PRIVATE_KEY|API_KEY|SERVICE_ROLE_KEY|DATABASE_URL)(?:_|$)", name.upper())
            if sensitive and value.strip() not in ("", "''", '""'):
                errors.append("configuration:nonempty-sensitive-default")
            if sensitive and name.startswith(("NEXT_PUBLIC_", "VITE_", "REACT_APP_")):
                errors.append("configuration:public-sensitive-name")
        if not names:
            errors.append("configuration:empty-example")
    return paths


def check_git_env(root, folders, examples, errors):
    def git(*args, input_data=None):
        return subprocess.run(["git", "-C", str(root), "-c", "core.excludesFile=" + os.devnull, *args],
                              input=input_data, capture_output=True, timeout=10)

    try:
        top = git("rev-parse", "--show-toplevel")
        if top.returncode:
            return "UNAVAILABLE"
        scoped = git("ls-files", "--cached", "-z", "--", ".")
        if scoped.returncode:
            return "UNAVAILABLE"
        # Inspect basenames only. A tracked public registry config or certificate
        # can be intentional; flag dotenv/clearly private filenames, not its values.
        tracked = [Path(item.decode("utf-8", "surrogateescape")).name.lower()
                   for item in scoped.stdout.split(b"\0") if item]
        if any(private_name(n) and (n.startswith(".env") or n in {"credentials.json", "service-account.json",
                   "id_rsa", "id_ed25519", ".pypirc", ".netrc", "master.key"} or n.endswith((".p12", ".pfx", ".key"))) for n in tracked):
            errors.append("git:tracked-private-config")
        candidates = [os.fsencode((folder / name).relative_to(root).as_posix())
                      for folder in sorted(folders)
                      for name in (".env", ".env.local", ".env.test", ".env.production", ".env.development.local")]
        probe = git("check-ignore", "--no-index", "-v", "-z", "--non-matching", "--stdin",
                    input_data=b"\0".join(candidates) + b"\0")
        fields = probe.stdout.split(b"\0")
        if probe.returncode not in (0, 1) or len(fields) != 4 * len(candidates) + 1:
            errors.append("git:ignore-check-failed")
        else:
            # The winning rule must be positive and travel with the checkout.
            for index in range(0, len(fields) - 1, 4):
                source, pattern = fields[index], fields[index + 2]
                if source.split(b"/")[-1] != b".gitignore" or pattern.startswith(b"!"):
                    errors.append("git:env-not-ignored")
                    break
        for path in examples:
            if git("check-ignore", "--no-index", "-q", "--", path.relative_to(root).as_posix()).returncode != 1:
                errors.append("git:example-not-trackable")
        return "ISSUES" if any(e.startswith("git:") for e in errors) else "CHECKED"
    except (OSError, subprocess.TimeoutExpired):
        return "UNAVAILABLE"


def validate(project: Path, manifest: str = "docs/bootstrap.json", check_git: bool = False) -> dict:
    errors = []
    root = project.resolve()
    result = {"status": "INVALID", "runtime": "NOT_VERIFIED", "configuration": "NOT_DECLARED", "git_env_checks": "NOT_CHECKED", "errors": errors}

    def exists(value, label, directory=False):
        try:
            p = safe_path(root, value)
            if not (p.is_dir() if directory else p.is_file()):
                errors.append("missing:" + label)
            return p
        except (ValueError, OSError):
            errors.append("unsafe:" + label)
            return None

    try:
        if not root.is_dir():
            raise ValueError("project")
        path = safe_path(root, manifest)
        if path.suffix.lower() != ".json":
            raise ValueError("manifest-extension")
        data = read_json(path)
        if not isinstance(data, dict) or type(data.get("schema_version")) is not int or data["schema_version"] not in (1, 2):
            raise ValueError("schema_version")
        profile = data.get("profile")
        if not isinstance(profile, str) or profile not in PROFILES:
            raise ValueError("profile")
        decisions = data.get("decisions")
        documents = data.get("documents")
        areas = data.get("areas")
        files = data.get("files")
        migrations = data.get("migration_roots")
        checks = data.get("checks")
        if not all(isinstance(x, dict) for x in (decisions, documents, areas)):
            raise ValueError("decisions/documents/areas")
        if not all(isinstance(x, list) for x in (files, migrations, checks)):
            raise ValueError("files/migration_roots/checks")
        for key in ("frontend", "backend", "database", "hosting"):
            if not isinstance(decisions.get(key), str) or not decisions[key].strip():
                errors.append("decision:" + key)
        exists(data.get("source"), "source")
        for role in ("architecture", "testing", "local_development"):
            exists(documents.get(role), "document:" + role)
        if data.get("source") != documents.get("architecture"):
            errors.append("source:architecture")
        mandatory = {"AGENTS.md", "README.md"}
        if not all(isinstance(f, str) for f in files):
            raise ValueError("files")
        if not mandatory.issubset(files):
            errors.append("files:entrypoints")
        for i, name in enumerate(files):
            exists(name, "file-" + str(i))
        required = {"backend"} if profile == "backend" else {"frontend"}
        if profile in {"split", "fullstack", "managed"}:
            required.add("backend")
        for kind in required:
            if not areas.get(kind):
                errors.append("areas:" + kind)
        for kind, paths in areas.items():
            if kind not in {"frontend", "backend", "data"} or not isinstance(paths, list) or not paths:
                raise ValueError("area")
            for i, name in enumerate(paths):
                p = exists(name, kind + str(i), directory=False) if profile == "managed" and kind == "backend" else None
                # Managed boundaries can be an existing directory OR a documented service contract.
                if profile == "managed" and kind == "backend":
                    if p and p.is_dir():
                        errors.remove("missing:" + kind + str(i))
                else:
                    exists(name, kind + str(i), directory=True)
        if profile == "split" and areas.get("frontend") and areas.get("backend"):
            for front in areas["frontend"]:
                for back in areas["backend"]:
                    a, b = safe_path(root, front), safe_path(root, back)
                    if a.is_relative_to(b) or b.is_relative_to(a):
                        errors.append("areas:split-overlap")
        examples = []
        if data["schema_version"] == 2 or "configuration" in data:
            examples = check_configuration(root, data.get("configuration"), errors)
            result["configuration"] = "INVALID" if any(e.startswith("configuration:") for e in errors) else "DECLARED"
        if check_git:
            folders = {root, *(p.parent for p in examples)}
            for paths in areas.values():
                for name in paths:
                    path = safe_path(root, name)
                    if path.is_dir():
                        folders.add(path)
            result["git_env_checks"] = check_git_env(root, folders, examples, errors)
        if data["schema_version"] == 2:
            ignore = safe_path(root, ".gitignore")
            if not ignore.is_file() and result["git_env_checks"] != "CHECKED":
                errors.append("configuration:missing-ignore-rules")
                result["configuration"] = "INVALID"
        normalized_migrations = []
        for i, name in enumerate(migrations):
            p = exists(name, "migration-" + str(i), directory=True)
            if p:
                normalized_migrations.append(str(p.resolve()))
        if len(normalized_migrations) != len(set(normalized_migrations)):
            errors.append("duplicate:migration-root")
        # A row is one test family, never an authorization to execute its command.
        ids, coverage = [], set()
        for row in checks:
            if not isinstance(row, dict):
                raise ValueError("check")
            key, owner, layer, status = (row.get(k) for k in ("id", "owner", "layer", "status"))
            if not all(isinstance(x, str) for x in (key, owner, layer, status)) or not key:
                raise ValueError("check-fields")
            ids.append(key)
            if owner not in areas or layer not in LAYERS or status not in STATUSES:
                errors.append("check:" + key)
            coverage.add((owner, layer))
            exists(row.get("cwd"), "cwd:" + key, directory=True)
            for field in ("scenario", "target", "prerequisites"):
                if not isinstance(row.get(field), str) or not row[field].strip():
                    errors.append(field + ":" + key)
            cmd = row.get("command")
            if not isinstance(cmd, list) or not all(isinstance(x, str) and x for x in cmd):
                raise ValueError("command")
            if status != "PASSED" and (not isinstance(row.get("reason"), str) or not row["reason"].strip()):
                errors.append("reason:" + key)
            if cmd:
                source = exists(row.get("command_source"), "command-source:" + key)
                if cmd[0] in {"npm", "npm.cmd"} and len(cmd) >= 3 and cmd[1] == "run":
                    expected = safe_path(root, row["cwd"]) / "package.json"
                    if not source or source != expected or source.name != "package.json":
                        errors.append("script-source:" + key)
                    elif source.is_file():
                        package = read_json(source)
                        scripts = package.get("scripts", {}) if isinstance(package, dict) else {}
                        if not isinstance(scripts, dict) or not isinstance(scripts.get(cmd[2]), str) or not scripts[cmd[2]].strip():
                            errors.append("script:" + key)
            elif status in {"PASSED", "FAILED"}:
                errors.append("command:" + key)
            if status == "PASSED":
                passed, failed, skipped = (row.get(k) for k in ("passed", "failed", "skipped"))
                if (type(passed) is not int or passed <= 0 or type(failed) is not int or failed != 0
                        or type(skipped) is not int or skipped < 0 or type(row.get("exit")) is not int
                        or row["exit"] != 0 or not isinstance(row.get("baseline"), str) or not row["baseline"]):
                    errors.append("proof:" + key)
                exists(row.get("evidence"), "evidence:" + key)
        if len(ids) != len(set(ids)):
            errors.append("duplicate:check-id")
        for owner in required:
            layers = ("browser",) if owner == "frontend" else ("unit", "integration")
            for layer in layers:
                if (owner, layer) not in coverage:
                    errors.append("coverage:" + owner + ":" + layer)
        if not errors:
            result["status"] = "STRUCTURE_VALID"
    except (OSError, ValueError, TypeError, KeyError, UnicodeError, RecursionError):
        errors.append("invalid-manifest")
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project", type=Path, required=True)
    parser.add_argument("--manifest", default="docs/bootstrap.json")
    parser.add_argument("--check-git", action="store_true", help="Check Git ignore behavior and tracked names without writing")
    args = parser.parse_args()
    result = validate(args.project, args.manifest, args.check_git)
    print(json.dumps(result, ensure_ascii=True))
    return 0 if result["status"] == "STRUCTURE_VALID" else 1


if __name__ == "__main__":
    raise SystemExit(main())
