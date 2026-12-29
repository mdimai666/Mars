"""Measure cards on an existing, disposable stage 11 dataset; never write products."""

import argparse
from getpass import getpass
import json
from pathlib import Path

from stage4_http import Mars, load_target, sql
from stage11_http import card_fields, fingerprint, measure


def run(args):
    if args.samples < 20:
        raise ValueError("Use at least 20 samples")
    mars = Mars(args.url, args.login, args.password, timeout=120)
    target = load_target(mars)
    path = f"/api/Post/{target['id']}"
    card = card_fields(mars.request("GET", path))
    assert card["id"] == target["id"]
    assert {key: values[0]["value"] for key, values in card["metaValues"].items()} == target["meta"]
    digest = fingerprint(card)
    if args.reference:
        reference = json.loads(Path(args.reference).read_text(encoding="utf-8-sig"))
        assert digest == reference["verification"]["card"]
    assert sql(args, "SHOW pg_stat_statements.track") == "top"
    sql(args, "ANALYZE")
    metrics, responses = measure(args, "card", lambda _: mars.request("GET", path, capture_response=True))
    assert all(card_fields(response) == card for response in responses)
    return {"samples": args.samples, "verification": {"card": digest}, "result": metrics}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("url")
    parser.add_argument("container")
    parser.add_argument("database")
    parser.add_argument("--db-user", default="postgres")
    parser.add_argument("--login", required=True)
    parser.add_argument("--samples", type=int, default=100)
    parser.add_argument("--reference")
    args = parser.parse_args()
    args.password = getpass("Benchmark administrator password: ")
    print(json.dumps(run(args), ensure_ascii=False))
