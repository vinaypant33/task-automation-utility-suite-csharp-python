import json

import openpyxl

from autokit.__main__ import main


def last_json(capsys):
    return json.loads(capsys.readouterr().out.strip().splitlines()[-1])


def test_validate_command_writes_report_and_splits(workdir, capsys):
    root, info = workdir
    code = main([
        "validate", str(root / "inbox" / "orders_*.csv"), "--rules", "config/orders.rules.json",
        "--base", str(root), "--good", str(root / "valid"), "--bad", str(root / "rejected"),
        "--report", str(root / "out" / "validation.xlsx")])
    out = last_json(capsys)
    assert code == 0
    assert out["rejected"] == info["broken_rows"]
    wb = openpyxl.load_workbook(root / "out" / "validation.xlsx")
    assert wb.sheetnames == ["Summary", "Issues by rule", "Issues"]
    assert wb["Issues"].max_row == 1 + info["broken_rows"]  # one issue per broken row in this sample


def test_reject_rate_limit_gives_exit_code_1(workdir, capsys):
    root, _ = workdir
    code = main(["validate", str(root / "inbox" / "orders_*.csv"), "--rules", "config/orders.rules.json",
                 "--base", str(root), "--max-reject-rate", "0.01"])
    assert code == 1
    assert "above the limit" in last_json(capsys)["error"]


def test_missing_input_gives_exit_code_2(capsys):
    assert main(["validate", "nope.csv", "--rules", "config/orders.rules.json"]) == 2
    assert "no such file" in last_json(capsys)["error"]


def test_orders_report_html(workdir, capsys):
    root, _ = workdir
    main(["validate", str(root / "inbox" / "orders_*.csv"), "--rules", "config/orders.rules.json",
          "--base", str(root), "--good", str(root / "valid")])
    capsys.readouterr()
    assert main(["report", str(root / "valid" / "*.csv"), "--out", str(root / "out" / "orders.html")]) == 0
    out = last_json(capsys)
    assert out["days"] == 5
    page = (root / "out" / "orders.html").read_text(encoding="utf-8")
    assert page.count("<tr>") == 6 and "Daily orders" in page
