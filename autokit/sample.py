"""Synthetic inbox: order CSVs with realistic mistakes, plus assorted files.

Everything is generated from a seed, and file modification times are set
relative to a fixed reference time, so tests and the demo are repeatable.
"""
from __future__ import annotations

import csv
import datetime as dt
import os
import random
from pathlib import Path

STATUSES = ["NEW", "PAID", "SHIPPED", "DELIVERED", "CANCELLED"]
DOMAINS = ["example.com", "example.org", "mail.example.net"]
REFERENCE_TIME = dt.datetime(2025, 7, 1, 9, 0, 0)


def catalogue(rng: random.Random, n: int = 40) -> list[tuple[str, float]]:
    return [(f"SKU-{i:04d}", round(rng.uniform(49, 2499), 2)) for i in range(1, n + 1)]


def write_customers(path: Path, rng: random.Random, n: int = 120) -> list[str]:
    ids = [f"C{10000 + i}" for i in range(n)]
    with path.open("w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["customer_id", "segment", "city"])
        for cid in ids:
            w.writerow([cid, rng.choice(["retail", "wholesale", "online"]),
                        rng.choice(["Pune", "Jaipur", "Kochi", "Indore", "Mysuru"])])
    return ids


def write_orders(path: Path, day: dt.date, rng: random.Random, customers: list[str],
                 skus: list[tuple[str, float]], rows: int, error_rate: float) -> int:
    """Write one day's orders; returns how many rows were deliberately broken."""
    broken = 0
    seen: list[str] = []
    with path.open("w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["order_id", "order_date", "customer_id", "sku", "quantity", "unit_price", "status", "email"])
        for i in range(rows):
            sku, price = rng.choice(skus)
            cust = rng.choice(customers)
            row = {
                "order_id": f"O{day:%y%m%d}{i:04d}",
                "order_date": day.isoformat(),
                "customer_id": cust,
                "sku": sku,
                "quantity": str(rng.randint(1, 12)),
                "unit_price": f"{price:.2f}",
                "status": rng.choice(STATUSES),
                "email": f"{cust.lower()}@{rng.choice(DOMAINS)}",
            }
            if rng.random() < error_rate:
                broken += 1
                kind = rng.choice(["missing_customer", "negative_qty", "date_format", "bad_email",
                                   "duplicate_id", "unknown_status", "unknown_sku", "price_range"])
                if kind == "missing_customer":
                    row["customer_id"] = ""
                elif kind == "negative_qty":
                    row["quantity"] = str(-rng.randint(1, 5))
                elif kind == "date_format":
                    row["order_date"] = day.strftime("%d/%m/%Y")
                elif kind == "bad_email":
                    row["email"] = row["email"].replace("@", " at ")
                elif kind == "duplicate_id" and seen:
                    row["order_id"] = rng.choice(seen)
                elif kind == "unknown_status":
                    row["status"] = rng.choice(["PENDING", "shipped", "LOST"])
                elif kind == "unknown_sku":
                    row["sku"] = f"SKU-9{rng.randint(100, 999)}"
                else:
                    row["unit_price"] = f"{rng.uniform(50000, 90000):.2f}"
            seen.append(row["order_id"])
            w.writerow(row.values())
    return broken


def generate_inbox(root: Path | str, seed: int = 3, days: int = 5, rows: int = 200,
                   error_rate: float = 0.04) -> dict:
    """Create an inbox folder full of work; returns counts of what was generated."""
    rng = random.Random(seed)
    root = Path(root)
    inbox = root / "inbox"
    ref = root / "reference"
    inbox.mkdir(parents=True, exist_ok=True)
    ref.mkdir(parents=True, exist_ok=True)

    customers = write_customers(ref / "customers.csv", rng)
    skus = catalogue(rng)
    with (ref / "catalogue.csv").open("w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["sku", "list_price"])
        w.writerows(skus)

    broken = 0
    first = REFERENCE_TIME.date() - dt.timedelta(days=days)
    for d in range(days):
        day = first + dt.timedelta(days=d)
        broken += write_orders(inbox / f"orders_{day:%Y%m%d}.csv", day, rng, customers, skus, rows, error_rate)

    # assorted documents, some duplicated under another name, some old
    made, dupes = [], 0
    kinds = [("invoice", ".pdf"), ("scan", ".jpg"), ("delivery_note", ".pdf"), ("app", ".log"), ("export", ".txt")]
    for i in range(36):
        name, ext = rng.choice(kinds)
        p = inbox / f"{name}_{i:03d}{ext}"
        if made and rng.random() < 0.25:
            p.write_bytes(rng.choice(made).read_bytes())  # same content, different name
            dupes += 1
        else:
            p.write_bytes(bytes(rng.getrandbits(8) for _ in range(rng.randint(200, 4000))))
        made.append(p)
        age_days = rng.choice([0, 1, 3, 10, 45, 120])
        ts = (REFERENCE_TIME - dt.timedelta(days=age_days)).timestamp()
        os.utime(p, (ts, ts))

    return {"order_files": days, "order_rows": days * rows, "broken_rows": broken,
            "documents": len(made), "duplicate_documents": dupes}
