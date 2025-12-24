import datetime as dt
import os
import zipfile

import pytest

from autokit import files, sample


def test_render_placeholders(tmp_path):
    p = tmp_path / "orders_20250314.csv"
    p.write_text("x")
    ts = dt.datetime(2024, 11, 2, 10, 0).timestamp()
    os.utime(p, (ts, ts))
    assert files.render("orders/{name_date:%Y/%m}", p) == "orders/2025/03"
    assert files.render("{mtime:%Y-%m}/{stem}{ext}", p) == "2024-11/orders_20250314.csv"
    with pytest.raises(ValueError):
        files.render("{nope}", p)


def test_first_matching_rule_wins_and_default_catches_the_rest(tmp_path):
    for name in ["a.log", "b.LOG", "c.txt"]:
        (tmp_path / name).write_text(name)
    rules = [files.Rule("*.log", "logs"), files.Rule("a.*", "never")]
    planned = {f.name: (r.to if r else None) for f, r in files.plan(tmp_path, rules, default="misc")}
    assert planned == {"a.log": "logs", "b.LOG": "logs", "c.txt": "misc"}


def test_dry_run_moves_nothing(workdir):
    root, _ = workdir
    rules, default = files.load_rules("config/organise.rules.json")
    before = sorted(p.name for p in (root / "inbox").iterdir())
    actions = files.organise(root / "inbox", root / "sorted", rules, default, dry_run=True)
    assert all(a.status == "would-move" for a in actions)
    assert sorted(p.name for p in (root / "inbox").iterdir()) == before
    assert not (root / "sorted").exists()


def test_organise_sorts_orders_by_date_in_name(workdir):
    root, info = workdir
    rules, default = files.load_rules("config/organise.rules.json")
    files.organise(root / "inbox", root / "sorted", rules, default, dry_run=False)
    orders = list((root / "sorted" / "orders" / "2025" / "06").glob("*.csv"))
    assert len(orders) == info["order_files"]
    assert not any((root / "inbox").iterdir())


def test_same_name_different_content_gets_suffix_and_identical_is_duplicate(tmp_path):
    src, dest = tmp_path / "in", tmp_path / "out"
    (dest / "logs").mkdir(parents=True)
    src.mkdir()
    (src / "a.log").write_text("new")
    (dest / "logs" / "a.log").write_text("old")
    (src / "b.log").write_text("same")
    (dest / "logs" / "b.log").write_text("same")
    actions = {a.source.name: a for a in files.organise(src, dest, [files.Rule("*.log", "logs")], dry_run=False)}
    assert actions["a.log"].status == "conflict-renamed"
    assert actions["a.log"].target.name == "a_1.log"
    assert actions["b.log"].status == "duplicate"
    assert (src / "b.log").exists()  # duplicates are left for a person to look at


def test_duplicates_found_and_oldest_kept(workdir):
    root, info = workdir
    groups = files.find_duplicates(root / "inbox")
    assert sum(len(g) - 1 for g in groups) == info["duplicate_documents"]
    removed = files.remove_duplicates(groups, dry_run=False)
    assert len(removed) == info["duplicate_documents"]
    assert files.find_duplicates(root / "inbox") == []


def test_archive_old_zips_then_deletes(workdir):
    root, _ = workdir
    zip_path = root / "archive" / "old.zip"
    planned = files.archive_old(root / "inbox", zip_path, 30, now=sample.REFERENCE_TIME, dry_run=True)
    assert planned and zip_path.exists() is False
    done = files.archive_old(root / "inbox", zip_path, 30, now=sample.REFERENCE_TIME, dry_run=False)
    assert done == planned
    with zipfile.ZipFile(zip_path) as z:
        assert sorted(z.namelist()) == sorted(p.name for p in planned)
    assert not any(p.exists() for p in planned)
