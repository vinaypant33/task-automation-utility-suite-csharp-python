"""Rule-based CSV validation.

A rule set is JSON: per column, any of
  required, type (int | decimal | date), format (for dates), min, max,
  pattern (regex, full match), allowed (list), unique, in_file {path, column}.
"strict_columns": true also reports missing or unexpected columns.

Uniqueness is checked across every file in one run, so an id repeated on a
later day's file is caught too.
"""
from __future__ import annotations

import csv
import datetime as dt
import json
import re
from dataclasses import dataclass, field
from decimal import Decimal, InvalidOperation
from pathlib import Path


@dataclass(frozen=True)
class Issue:
    file: str
    line: int        # line number in the file, header = 1
    column: str
    rule: str
    value: str
    message: str


@dataclass
class FileResult:
    file: str
    rows: int = 0
    bad_rows: set[int] = field(default_factory=set)
    issues: list[Issue] = field(default_factory=list)

    @property
    def valid_rows(self) -> int:
        return self.rows - len(self.bad_rows)


class RuleSet:
    def __init__(self, spec: dict, base_dir: Path | str = "."):
        self.columns: dict[str, dict] = spec["columns"]
        self.strict = bool(spec.get("strict_columns", False))
        self.base_dir = Path(base_dir)
        self._lookups: dict[tuple[str, str], set[str]] = {}
        self._patterns = {c: re.compile(r["pattern"]) for c, r in self.columns.items() if "pattern" in r}
        unknown = {k for r in self.columns.values() for k in r} - {
            "required", "type", "format", "min", "max", "pattern", "allowed", "unique", "in_file"}
        if unknown:
            raise ValueError(f"unknown rule keys: {sorted(unknown)}")

    @classmethod
    def load(cls, path: Path | str, base_dir: Path | str = ".") -> "RuleSet":
        return cls(json.loads(Path(path).read_text(encoding="utf-8")), base_dir)

    def lookup(self, ref: dict) -> set[str]:
        key = (ref["path"], ref["column"])
        if key not in self._lookups:
            with (self.base_dir / ref["path"]).open(newline="", encoding="utf-8") as f:
                self._lookups[key] = {row[ref["column"]] for row in csv.DictReader(f)}
        return self._lookups[key]


def _convert(value: str, rule: dict):
    kind = rule.get("type")
    if kind == "int":
        return int(value)
    if kind == "decimal":
        try:
            return Decimal(value)
        except InvalidOperation:
            raise ValueError(value) from None
    if kind == "date":
        return dt.datetime.strptime(value, rule.get("format", "%Y-%m-%d")).date()
    return value


def check_value(rules: RuleSet, column: str, value: str) -> list[tuple[str, str]]:
    """(rule, message) for every rule this single value breaks (uniqueness excluded)."""
    rule = rules.columns[column]
    value = value.strip()
    if value == "":
        return [("required", "value is required")] if rule.get("required") else []

    problems = []
    try:
        typed = _convert(value, rule)
    except ValueError:
        fmt = f" ({rule['format']})" if "format" in rule else ""
        return [("type", f"not a valid {rule['type']}{fmt}")]

    if "min" in rule and typed < _bound(rule["min"], rule):
        problems.append(("min", f"below minimum {rule['min']}"))
    if "max" in rule and typed > _bound(rule["max"], rule):
        problems.append(("max", f"above maximum {rule['max']}"))
    if column in rules._patterns and not rules._patterns[column].fullmatch(value):
        problems.append(("pattern", "does not match the expected pattern"))
    if "allowed" in rule and value not in rule["allowed"]:
        problems.append(("allowed", f"not one of {', '.join(rule['allowed'])}"))
    if "in_file" in rule and value not in rules.lookup(rule["in_file"]):
        problems.append(("in_file", f"not found in {rule['in_file']['path']}"))
    return problems


def _bound(raw, rule):
    kind = rule.get("type")
    if kind == "decimal":
        return Decimal(str(raw))
    if kind == "date":
        return dt.date.fromisoformat(raw)
    return raw


def validate_files(paths: list[Path | str], rules: RuleSet) -> list[FileResult]:
    results = []
    seen: dict[str, dict[str, tuple[str, int]]] = {c: {} for c, r in rules.columns.items() if r.get("unique")}
    for path in paths:
        path = Path(path)
        res = FileResult(path.name)
        with path.open(newline="", encoding="utf-8") as f:
            reader = csv.DictReader(f)
            header = reader.fieldnames or []
            if rules.strict:
                for missing in [c for c in rules.columns if c not in header]:
                    res.issues.append(Issue(path.name, 1, missing, "columns", "", "column is missing"))
                for extra in [c for c in header if c not in rules.columns]:
                    res.issues.append(Issue(path.name, 1, extra, "columns", "", "unexpected column"))
            for line, row in enumerate(reader, start=2):
                res.rows += 1
                for column in rules.columns:
                    if column not in row:
                        continue
                    value = row[column] or ""
                    for rule, message in check_value(rules, column, value):
                        res.issues.append(Issue(path.name, line, column, rule, value, message))
                        res.bad_rows.add(line)
                    if column in seen and value.strip():
                        first = seen[column].get(value)
                        if first:
                            res.issues.append(Issue(path.name, line, column, "unique", value,
                                                    f"duplicate of {first[0]} line {first[1]}"))
                            res.bad_rows.add(line)
                        else:
                            seen[column][value] = (path.name, line)
        results.append(res)
    return results


def split_valid(path: Path | str, result: FileResult, good_dir: Path | str, bad_dir: Path | str) -> tuple[Path, Path]:
    """Write accepted rows to good_dir and rejected rows (with reasons) to bad_dir."""
    path, good_dir, bad_dir = Path(path), Path(good_dir), Path(bad_dir)
    good_dir.mkdir(parents=True, exist_ok=True)
    bad_dir.mkdir(parents=True, exist_ok=True)
    reasons: dict[int, list[str]] = {}
    for i in result.issues:
        reasons.setdefault(i.line, []).append(f"{i.column}: {i.message}")
    good_path, bad_path = good_dir / path.name, bad_dir / path.name
    with path.open(newline="", encoding="utf-8") as f, \
            good_path.open("w", newline="", encoding="utf-8") as g, \
            bad_path.open("w", newline="", encoding="utf-8") as b:
        reader = csv.reader(f)
        header = next(reader)
        gw, bw = csv.writer(g), csv.writer(b)
        gw.writerow(header)
        bw.writerow(header + ["errors"])
        for line, row in enumerate(reader, start=2):
            if line in result.bad_rows:
                bw.writerow(row + ["; ".join(reasons[line])])
            else:
                gw.writerow(row)
    return good_path, bad_path
