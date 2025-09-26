"""Turn results into tables and export them as CSV, HTML or Excel.

A table is a list of dicts with the same keys. Excel export needs openpyxl;
CSV and HTML use only the standard library.
"""
from __future__ import annotations

import csv
import html
from collections import Counter, defaultdict
from decimal import Decimal
from pathlib import Path

from .validate import FileResult

Table = list[dict]


def validation_summary(results: list[FileResult]) -> Table:
    rows = []
    for r in results:
        top = Counter(i.rule for i in r.issues).most_common(1)
        rows.append({
            "file": r.file, "rows": r.rows, "valid": r.valid_rows, "rejected": len(r.bad_rows),
            "issues": len(r.issues), "most_common_issue": top[0][0] if top else "",
        })
    return rows


def issues_table(results: list[FileResult]) -> Table:
    return [{"file": i.file, "line": i.line, "column": i.column, "rule": i.rule, "value": i.value,
             "message": i.message} for r in results for i in r.issues]


def issues_by_rule(results: list[FileResult]) -> Table:
    counts = Counter((i.column, i.rule) for r in results for i in r.issues)
    return [{"column": c, "rule": rule, "count": n} for (c, rule), n in counts.most_common()]


def orders_summary(paths: list[Path | str]) -> Table:
    """Daily orders, units and revenue from validated order files."""
    days: dict[str, dict] = defaultdict(lambda: {"orders": 0, "units": 0, "revenue": Decimal("0"), "cancelled": 0})
    for p in paths:
        with Path(p).open(newline="", encoding="utf-8") as f:
            for row in csv.DictReader(f):
                d = days[row["order_date"]]
                d["orders"] += 1
                if row["status"] == "CANCELLED":
                    d["cancelled"] += 1
                    continue
                d["units"] += int(row["quantity"])
                d["revenue"] += int(row["quantity"]) * Decimal(row["unit_price"])
    return [{"date": day, **v, "revenue": float(v["revenue"])} for day, v in sorted(days.items())]


def write_csv(table: Table, path: Path | str) -> Path:
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", newline="", encoding="utf-8") as f:
        if table:
            w = csv.DictWriter(f, fieldnames=list(table[0]))
            w.writeheader()
            w.writerows(table)
    return path


def write_html(title: str, sections: dict[str, Table], path: Path | str) -> Path:
    """One self-contained HTML page, one table per section."""
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    parts = [f"<!DOCTYPE html><html><head><meta charset='utf-8'><title>{html.escape(title)}</title>",
             "<style>body{font-family:Segoe UI,Arial,sans-serif;margin:24px;color:#222}"
             "table{border-collapse:collapse;margin:8px 0 24px}th,td{border:1px solid #ccc;padding:4px 8px}"
             "th{background:#f0f3f7;text-align:left}td.n{text-align:right}</style></head><body>",
             f"<h1>{html.escape(title)}</h1>"]
    for name, table in sections.items():
        parts.append(f"<h2>{html.escape(name)}</h2>")
        if not table:
            parts.append("<p>None.</p>")
            continue
        parts.append("<table><tr>" + "".join(f"<th>{html.escape(str(k))}</th>" for k in table[0]) + "</tr>")
        for row in table:
            cells = []
            for v in row.values():
                cls = " class='n'" if isinstance(v, (int, float)) else ""
                text = f"{v:,.2f}" if isinstance(v, float) else str(v)
                cells.append(f"<td{cls}>{html.escape(text)}</td>")
            parts.append("<tr>" + "".join(cells) + "</tr>")
        parts.append("</table>")
    parts.append("</body></html>")
    path.write_text("\n".join(parts), encoding="utf-8")
    return path


def write_xlsx(sheets: dict[str, Table], path: Path | str) -> Path:
    try:
        from openpyxl import Workbook
        from openpyxl.styles import Font
    except ImportError as e:  # pragma: no cover - depends on the environment
        raise RuntimeError("Excel export needs openpyxl (pip install openpyxl); use CSV or HTML instead") from e
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    wb = Workbook()
    wb.remove(wb.active)
    for name, table in sheets.items():
        ws = wb.create_sheet(name[:31])
        if not table:
            continue
        ws.append(list(table[0]))
        for cell in ws[1]:
            cell.font = Font(bold=True)
        for row in table:
            ws.append(list(row.values()))
        for col in ws.columns:
            width = max(len(str(c.value)) if c.value is not None else 0 for c in col)
            ws.column_dimensions[col[0].column_letter].width = min(60, width + 2)
    wb.save(path)
    return path
