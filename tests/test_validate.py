import csv

import pytest

from autokit import validate


@pytest.fixture
def rules(workdir):
    root, _ = workdir
    return validate.RuleSet.load("config/orders.rules.json", base_dir=root)


def test_every_injected_error_is_caught_and_nothing_else(workdir, rules):
    root, info = workdir
    results = validate.validate_files(sorted((root / "inbox").glob("orders_*.csv")), rules)
    assert sum(r.rows for r in results) == info["order_rows"]
    assert sum(len(r.bad_rows) for r in results) == info["broken_rows"]


@pytest.mark.parametrize("column,value,rule", [
    ("quantity", "0", "min"),
    ("quantity", "abc", "type"),
    ("unit_price", "10000.01", "max"),
    ("order_date", "31/12/2025", "type"),
    ("order_date", "2019-12-31", "min"),
    ("status", "shipped", "allowed"),
    ("email", "x at example.com", "pattern"),
    ("customer_id", "", "required"),
    ("customer_id", "C99999", "in_file"),
])
def test_single_value_rules(rules, column, value, rule):
    assert rule in [r for r, _ in validate.check_value(rules, column, value)]


def test_optional_empty_value_is_fine(rules):
    assert validate.check_value(rules, "email", "") == []


def test_uniqueness_spans_files(tmp_path):
    spec = {"columns": {"id": {"required": True, "unique": True}}}
    for name, ids in [("a.csv", ["1", "2"]), ("b.csv", ["3", "1"])]:
        with (tmp_path / name).open("w", newline="") as f:
            csv.writer(f).writerows([["id"], *[[i] for i in ids]])
    res = validate.validate_files([tmp_path / "a.csv", tmp_path / "b.csv"], validate.RuleSet(spec))
    issue = res[1].issues[0]
    assert (issue.rule, issue.line, issue.message) == ("unique", 3, "duplicate of a.csv line 2")


def test_strict_columns_and_unknown_rule_keys(tmp_path):
    (tmp_path / "x.csv").write_text("id,extra\n1,2\n")
    spec = {"strict_columns": True, "columns": {"id": {}, "name": {}}}
    res = validate.validate_files([tmp_path / "x.csv"], validate.RuleSet(spec))
    assert {(i.column, i.message) for i in res[0].issues} == {("name", "column is missing"), ("extra", "unexpected column")}
    with pytest.raises(ValueError, match="unknown rule keys"):
        validate.RuleSet({"columns": {"id": {"requird": True}}})


def test_split_valid_keeps_every_row_once(workdir, rules):
    root, _ = workdir
    path = sorted((root / "inbox").glob("orders_*.csv"))[0]
    res = validate.validate_files([path], rules)[0]
    good, bad = validate.split_valid(path, res, root / "good", root / "bad")
    good_rows = list(csv.DictReader(good.open()))
    bad_rows = list(csv.DictReader(bad.open()))
    assert len(good_rows) + len(bad_rows) == res.rows
    assert len(bad_rows) == len(res.bad_rows)
    assert all(r["errors"] for r in bad_rows)
