"""Measure committed saves on an existing disposable stage 11 dataset."""

import argparse
from getpass import getpass
import json
from pathlib import Path

from stage4_http import Mars, load_target, sql
from stage11_dataset import verify_dataset
from stage11_http import fingerprint, measure, saved_fields


def run(args):
    if args.samples < 20:
        raise ValueError("Use at least 20 samples")
    mars = Mars(args.url, args.login, args.password, timeout=120)
    target = load_target(mars)
    original = mars.request("GET", f"/api/PostJson/{target['id']}")
    dataset = verify_dataset(lambda statement: sql(args, statement), args.posts, original["meta"]["price"])
    assert sql(args, "SHOW pg_stat_statements.track") == "top"
    assert sql(args, "SHOW synchronous_commit") == "on"
    sql(args, "ANALYZE")
    version = original["version"]

    def save(index):
        nonlocal version
        body = target | {"meta": target["meta"] | {"price": 110 + index % 2}, "expectedVersion": version}
        elapsed, data = mars.request("PUT", "/api/PostJson", body, capture_response=True)
        saved = json.loads(data)
        assert saved["version"] > version
        version = saved["version"]
        return elapsed, data

    metrics, saves = measure(args, "save", save)
    for index, saved in enumerate(saves):
        assert saved_fields(saved)["meta"] == target["meta"] | {"price": 110 + index % 2}
    # A new HTTP connection and new psql connections observe committed values.
    observer = Mars(args.url, args.login, args.password, timeout=120)
    persisted = saved_fields(observer.request("GET", f"/api/PostJson/{target['id']}"))
    assert persisted == saved_fields(saves[-1])
    saved_dataset = verify_dataset(lambda statement: sql(args, statement), args.posts, persisted["meta"]["price"])
    digest = fingerprint(persisted)
    if args.reference:
        reference = json.loads(Path(args.reference).read_text(encoding="utf-8-sig"))
        assert digest == reference["verification"]["saved_post"]
        assert saved_dataset == reference["verification"]["saved_dataset"]
    return {
        "posts": args.posts, "samples": args.samples,
        "verification": {"dataset": dataset, "saved_dataset": saved_dataset, "saved_post": digest},
        "result": metrics,
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("url")
    parser.add_argument("container")
    parser.add_argument("database")
    parser.add_argument("--db-user", default="postgres")
    parser.add_argument("--login", required=True)
    parser.add_argument("--posts", type=int, required=True)
    parser.add_argument("--samples", type=int, default=100)
    parser.add_argument("--reference")
    args = parser.parse_args()
    args.password = getpass("Benchmark administrator password: ")
    print(json.dumps(run(args), ensure_ascii=False))
