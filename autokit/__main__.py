"""Command line: python -m autokit <command> ...

Exit codes: 0 success, 1 the task ran but found a problem (e.g. too many
rejected rows), 2 bad arguments or configuration. Every command prints a
one-line JSON summary last, which the C# task runner records.
"""
from __future__ import annotations

import argparse
import glob
import json
import sys
import time
from collections import Counter
from pathlib import Path

from . import files, report, sample, validate


def _paths(patterns: list[str]) -> list[Path]:
    out: list[Path] = []
    for pat in patterns:
        matches = sorted(glob.glob(pat))
        out.extend(Path(m) for m in matches) if matches else out.append(Path(pat))
    missing = [p for p in out if not p.exists()]
    if missing:
        raise FileNotFoundError(f"no such file: {missing[0]}")
    return out


def _export(path: str, sheets: dict) -> None:
    suffix = Path(path).suffix.lower()
    if suffix == ".xlsx":
        report.write_xlsx(sheets, path)
    elif suffix in (".html", ".htm"):
        report.write_html(Path(path).stem.replace("_", " ").title(), sheets, path)
    elif suffix == ".csv":
        report.write_csv(next(iter(sheets.values())), path)
    else:
        raise ValueError(f"unsupported report type {suffix!r}; use .csv, .html or .xlsx")


def cmd_sample(a) -> dict:
    return sample.generate_inbox(a.out, seed=a.seed, days=a.days, rows=a.rows)


def cmd_organise(a) -> dict:
    rules, default = files.load_rules(a.rules)
    actions = files.organise(a.source, a.dest, rules, default, dry_run=not a.apply, copy=a.copy)
    for x in actions:
        print(f"{x.status:16} {x.source.name} -> {x.target or '-'}")
    return dict(Counter(x.status for x in actions))


def cmd_dupes(a) -> dict:
    groups = files.find_duplicates(a.folder)
    for g in groups:
        print("  same content: " + ", ".join(str(p) for p in g))
    removed = files.remove_duplicates(groups, dry_run=not a.delete)
    return {"groups": len(groups), "redundant_files": len(removed), "deleted": a.delete}


def cmd_archive(a) -> dict:
    old = files.archive_old(a.folder, a.zip, a.days, dry_run=not a.apply)
    return {"old_files": len(old), "archived": a.apply}


def cmd_validate(a) -> dict:
    rules = validate.RuleSet.load(a.rules, base_dir=a.base)
    paths = _paths(a.files)
    results = validate.validate_files(paths, rules)
    if a.good or a.bad:
        for p, r in zip(paths, results):
            validate.split_valid(p, r, a.good or "valid", a.bad or "rejected")
    if a.report:
        _export(a.report, {"Summary": report.validation_summary(results),
                           "Issues by rule": report.issues_by_rule(results),
                           "Issues": report.issues_table(results)})
    rows = sum(r.rows for r in results)
    rejected = sum(len(r.bad_rows) for r in results)
    for s in report.validation_summary(results):
        print(f"  {s['file']:28} rows {s['rows']:5}  rejected {s['rejected']:4}  {s['most_common_issue']}")
    rate = rejected / rows if rows else 0.0
    summary = {"files": len(results), "rows": rows, "rejected": rejected, "reject_rate": round(rate, 4)}
    if rate > a.max_reject_rate:
        summary["error"] = f"reject rate {rate:.1%} is above the limit {a.max_reject_rate:.1%}"
    return summary


def cmd_report(a) -> dict:
    table = report.orders_summary(_paths(a.files))
    _export(a.out, {"Daily orders": table})
    return {"days": len(table), "orders": sum(r["orders"] for r in table),
            "revenue": round(sum(r["revenue"] for r in table), 2), "out": a.out}


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog="autokit", description=__doc__.splitlines()[0])
    sub = p.add_subparsers(dest="command", required=True)

    s = sub.add_parser("sample", help="generate a synthetic inbox")
    s.add_argument("--out", default="work")
    s.add_argument("--seed", type=int, default=3)
    s.add_argument("--days", type=int, default=5)
    s.add_argument("--rows", type=int, default=200)
    s.set_defaults(func=cmd_sample)

    s = sub.add_parser("organise", help="sort files into folders by rules (dry run unless --apply)")
    s.add_argument("--source", required=True)
    s.add_argument("--dest", required=True)
    s.add_argument("--rules", default="config/organise.rules.json")
    s.add_argument("--apply", action="store_true")
    s.add_argument("--copy", action="store_true", help="copy instead of move")
    s.set_defaults(func=cmd_organise)

    s = sub.add_parser("dupes", help="find files with identical content")
    s.add_argument("--folder", required=True)
    s.add_argument("--delete", action="store_true", help="delete all but the oldest copy")
    s.set_defaults(func=cmd_dupes)

    s = sub.add_parser("archive", help="zip and remove files older than N days")
    s.add_argument("--folder", required=True)
    s.add_argument("--zip", required=True)
    s.add_argument("--days", type=int, default=30)
    s.add_argument("--apply", action="store_true")
    s.set_defaults(func=cmd_archive)

    s = sub.add_parser("validate", help="check CSV files against a rule set")
    s.add_argument("files", nargs="+")
    s.add_argument("--rules", required=True)
    s.add_argument("--base", default=".", help="folder that in_file paths are relative to")
    s.add_argument("--good", help="write accepted rows here")
    s.add_argument("--bad", help="write rejected rows (with reasons) here")
    s.add_argument("--report", help="summary report: .csv, .html or .xlsx")
    s.add_argument("--max-reject-rate", type=float, default=0.05)
    s.set_defaults(func=cmd_validate)

    s = sub.add_parser("report", help="daily order totals from validated files")
    s.add_argument("files", nargs="+")
    s.add_argument("--out", required=True)
    s.set_defaults(func=cmd_report)
    return p


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    start = time.perf_counter()
    try:
        summary = args.func(args)
    except (FileNotFoundError, ValueError, KeyError, json.JSONDecodeError) as e:
        print(json.dumps({"command": args.command, "error": str(e)}))
        return 2
    summary = {"command": args.command, **summary, "seconds": round(time.perf_counter() - start, 3)}
    print(json.dumps(summary, default=str))
    return 1 if "error" in summary else 0


if __name__ == "__main__":
    sys.exit(main())
