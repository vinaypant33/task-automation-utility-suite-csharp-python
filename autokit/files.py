"""File processing: rule-based sorting, duplicate detection, archiving."""
from __future__ import annotations

import datetime as dt
import fnmatch
import hashlib
import json
import re
import shutil
import zipfile
from dataclasses import dataclass
from pathlib import Path

DATE_IN_NAME = re.compile(r"(?<!\d)(\d{4})(\d{2})(\d{2})(?!\d)")
PLACEHOLDER = re.compile(r"\{(\w+)(?::([^}]*))?\}")


@dataclass(frozen=True)
class Rule:
    match: str            # glob on the file name, case-insensitive
    to: str               # target folder template
    rename: str = "{name}"


@dataclass
class Action:
    source: Path
    target: Path | None
    status: str           # moved, copied, duplicate, conflict-renamed, unmatched, would-move
    rule: str = ""


def load_rules(path: Path | str) -> tuple[list[Rule], str | None]:
    data = json.loads(Path(path).read_text(encoding="utf-8"))
    rules = [Rule(**r) for r in data["rules"]]
    return rules, data.get("default")


def sha256(path: Path, chunk: int = 1 << 16) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while block := f.read(chunk):
            h.update(block)
    return h.hexdigest()


def render(template: str, path: Path) -> str:
    """Fill {name}, {stem}, {ext}, {mtime:%Y-%m} and {name_date:%Y/%m} placeholders."""
    mtime = dt.datetime.fromtimestamp(path.stat().st_mtime)
    m = DATE_IN_NAME.search(path.stem)
    name_date = dt.date(int(m[1]), int(m[2]), int(m[3])) if m else None

    def sub(match: re.Match) -> str:
        key, fmt = match[1], match[2]
        if key == "name":
            return path.name
        if key == "stem":
            return path.stem
        if key == "ext":
            return path.suffix.lower()
        if key == "mtime":
            return mtime.strftime(fmt or "%Y-%m-%d")
        if key == "name_date":
            if name_date is None:
                raise ValueError(f"{path.name} has no YYYYMMDD date in its name")
            return name_date.strftime(fmt or "%Y-%m-%d")
        raise ValueError(f"unknown placeholder {{{key}}} in '{template}'")

    return PLACEHOLDER.sub(sub, template)


def plan(source: Path, rules: list[Rule], default: str | None = None) -> list[tuple[Path, Rule | None]]:
    """Which rule (first match wins) applies to each file directly in source."""
    out = []
    for f in sorted(p for p in Path(source).iterdir() if p.is_file()):
        rule = next((r for r in rules if fnmatch.fnmatch(f.name.lower(), r.match.lower())), None)
        if rule is None and default:
            rule = Rule(match="*", to=default)
        out.append((f, rule))
    return out


def organise(source: Path | str, dest: Path | str, rules: list[Rule], default: str | None = None,
             dry_run: bool = True, copy: bool = False) -> list[Action]:
    """Sort files from source into dest according to rules.

    An identical file already at the target is reported as a duplicate and left
    in place; a different file with the same name gets a numeric suffix.
    """
    source, dest = Path(source), Path(dest)
    actions = []
    for f, rule in plan(source, rules, default):
        if rule is None:
            actions.append(Action(f, None, "unmatched"))
            continue
        target = dest / render(rule.to, f) / render(rule.rename, f)
        status = "copied" if copy else "moved"
        if target.exists():
            if sha256(target) == sha256(f):
                actions.append(Action(f, target, "duplicate", rule.match))
                continue
            target = _free_name(target)
            status = "conflict-renamed"
        if dry_run:
            actions.append(Action(f, target, "would-" + ("copy" if copy else "move"), rule.match))
            continue
        target.parent.mkdir(parents=True, exist_ok=True)
        (shutil.copy2 if copy else shutil.move)(str(f), str(target))
        actions.append(Action(f, target, status, rule.match))
    return actions


def archive_old(folder: Path | str, zip_path: Path | str, older_than_days: int,
                now: dt.datetime | None = None, dry_run: bool = True) -> list[Path]:
    """Zip files (recursively) not modified for N days, then delete the originals."""
    folder, zip_path = Path(folder), Path(zip_path)
    cutoff = (now or dt.datetime.now()).timestamp() - older_than_days * 86400
    old = sorted(p for p in folder.rglob("*") if p.is_file() and p.stat().st_mtime < cutoff
                 and p.resolve() != zip_path.resolve())
    if dry_run or not old:
        return old
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(zip_path, "a", compression=zipfile.ZIP_DEFLATED) as z:
        for p in old:
            z.write(p, p.relative_to(folder).as_posix())
    with zipfile.ZipFile(zip_path) as z:  # only delete what is verifiably in the archive
        bad = z.testzip()
        if bad is not None:
            raise IOError(f"archive check failed at {bad}; nothing deleted")
    for p in old:
        p.unlink()
    return old


def _free_name(target: Path) -> Path:
    n = 1
    while True:
        candidate = target.with_name(f"{target.stem}_{n}{target.suffix}")
        if not candidate.exists():
            return candidate
        n += 1
