"""Verify and time the stage 11 HTTP workload against a disposable PostgreSQL database."""

import argparse
from getpass import getpass
from hashlib import sha256
import json
import math
from time import perf_counter
from urllib.parse import urlencode

from stage4_http import HttpError, Mars, command_rate, load_target, seed, sql, stats
from stage11_dataset import seed_products, verify_dataset


def measure(args, name, execute):
    for index in range(-5, 0):
        execute(index)
    sql(args, "SELECT pg_stat_statements_reset()")
    responses = [execute(index) for index in range(args.samples)]
    commands = stats(args)
    timings = sorted(elapsed for elapsed, _ in responses)
    metrics = {
        "operation": name,
        "p95_ms": round(timings[math.ceil(.95 * len(timings)) - 1], 2),
        "sql_per_request": sum(command["calls"] for command in commands) / len(timings),
        "commit_per_request": command_rate(commands, len(timings), "COMMIT"),
        "discard_per_request": command_rate(commands, len(timings), "DISCARD ALL"),
        "slowest_sql": [
            {"query": " ".join(command["query"].split()),
             "mean_ms_per_request": round(command["milliseconds"] / len(timings), 3)}
            for command in sorted(commands, key=lambda command: command["milliseconds"], reverse=True)[:3]
        ],
        "commands": sorted(commands, key=lambda command: command["milliseconds"], reverse=True),
    }
    return metrics, [json.loads(data) for _, data in responses]


def post_fields(post):
    return {key: post[key] for key in ("id", "title", "slug", "type", "tags", "categories")} | {
        "author": {key: post["author"][key] for key in ("userName", "displayName")},
    }


def card_fields(post):
    return post_fields(post) | {
        "content": post["content"],
        "metaValues": {
            key: [{name: value[name] for name in ("index", "value", "metaField")} for value in values]
            for key, values in post["metaValues"].items()
        },
    }


def grid_fields(result):
    return {
        "totalCount": result["totalCount"],
        "items": [post_fields(post) | {key: post[key] for key in ("status", "metaColumns")}
                  for post in result["items"]],
    }


def saved_fields(post):
    meta = post["meta"].copy()
    if isinstance(meta["manufacturer"], dict):
        meta["manufacturer"] = meta["manufacturer"]["id"]
    return post_fields(post) | {key: post[key] for key in ("content", "excerpt", "langCode")} | {"meta": meta}


def fingerprint(value):
    return sha256(json.dumps(value, sort_keys=True, ensure_ascii=False, separators=(",", ":")).encode()).hexdigest()


def measure_grid(args, mars, path, target):
    sql(args, "SELECT pg_stat_statements_reset()")
    start = perf_counter()
    try:
        grid = grid_fields(mars.request("GET", path))
    except (HttpError, TimeoutError) as error:
        elapsed = (perf_counter() - start) * 1000
        return {
            "operation": "grid", "samples": 0, "p95_ms": None,
            "failed_preflight_ms": round(elapsed, 2),
            "status": getattr(error, "status", None), "error": str(error),
            "completed_sql": stats(args),
        }, None

    expected = [f"item-{index:06}" for index in range(0, args.posts, 10)
                if 200 <= 100 + (index * 37) % 900 <= 500]
    assert grid["totalCount"] == len(expected), grid["totalCount"]
    assert [post["slug"] for post in grid["items"]] == expected[:20]
    assert all(post["metaColumns"].keys() == target["meta"].keys() for post in grid["items"])
    metrics, grids = measure(args, "grid", lambda _: mars.request("GET", path, capture_response=True))
    assert all(grid_fields(result) == grid for result in grids)
    metrics.update({
        "total_count": grid["totalCount"], "page_size": len(grid["items"]),
        "meta_fields": sorted(target["meta"]),
    })
    return metrics, fingerprint(grid)


def run(args):
    if not 100 <= args.posts <= 1_000_000 or args.samples < 20:
        raise ValueError("Use 100 to 1,000,000 posts and at least 20 samples")
    mars = Mars(args.url, args.login, args.password, timeout=120)
    if not args.reuse:
        seed(mars, 1 if args.bulk else args.posts)
    if args.bulk:
        seed_products(lambda statement: sql(args, statement), args.posts)
    target = load_target(mars)
    original = mars.request("GET", f"/api/PostJson/{target['id']}")
    if original["meta"]["price"] != target["meta"]["price"]:
        body = target | ({"expectedVersion": original["version"]} if "version" in original else {})
        original = mars.request("PUT", "/api/PostJson", body)
    sql(args, "CREATE EXTENSION IF NOT EXISTS pg_stat_statements")
    if sql(args, "SHOW pg_stat_statements.track") != "top":
        raise RuntimeError("The HTTP benchmark requires pg_stat_statements.track=top")
    if sql(args, "SHOW synchronous_commit") != "on":
        raise RuntimeError("The HTTP benchmark requires synchronous_commit=on")
    sql(args, "ANALYZE")
    card = f"/api/Post/{target['id']}"
    grid = "/api/Post/by-type/product/list/offset?" + urlencode([
        ("Take", 20), ("Sort", "Title"), ("IncludeCategory", "true"),
        ("MetaFields", "price"), ("MetaFields", "sku"), ("MetaFields", "manufacturer"),
        ("Filters[0].Key", "price"), ("Filters[0].Op", "gte"), ("Filters[0].Value", 200),
        ("Filters[1].Key", "price"), ("Filters[1].Op", "lte"), ("Filters[1].Value", 500),
        ("Filters[2].Key", "manufacturer"), ("Filters[2].Op", "in"),
        ("Filters[2].Values[0]", target["meta"]["manufacturer"]),
    ])
    card_result = card_fields(mars.request("GET", card))
    assert card_result["id"] == target["id"]
    assert {key: values[0]["value"] for key, values in card_result["metaValues"].items()} == target["meta"]
    assert mars.request("GET", "/api/Post/by-type/product/list/offset?Take=1")["totalCount"] == args.posts
    dataset = verify_dataset(lambda statement: sql(args, statement), args.posts, 100)
    version = original.get("version")

    def save(index):
        nonlocal version
        body = target | {"meta": target["meta"] | {"price": 110 + index % 2}}
        if version is not None:
            body["expectedVersion"] = version
        elapsed, data = mars.request("PUT", "/api/PostJson", body, capture_response=True)
        saved_version = json.loads(data).get("version")
        if version is not None:
            assert saved_version is not None and saved_version > version
        version = saved_version
        return elapsed, data

    card_metrics, cards = measure(args, "card", lambda _: mars.request("GET", card, capture_response=True))
    assert all(card_fields(post) == card_result for post in cards)
    grid_metrics, grid_digest = measure_grid(args, mars, grid, target)
    if grid_digest is None:
        mars.http.close()
    save_metrics, saves = measure(args, "save", save)
    for index, post in enumerate(saves):
        assert saved_fields(post)["meta"] == target["meta"] | {"price": 110 + index % 2}, post
    # Read back through a separate HTTP connection after all measured saves.
    observer = Mars(args.url, args.login, args.password)
    persisted = saved_fields(observer.request("GET", f"/api/PostJson/{target['id']}"))
    assert persisted == saved_fields(saves[-1])
    saved_dataset = verify_dataset(lambda statement: sql(args, statement), args.posts, persisted["meta"]["price"])
    return {
        "postgres": sql(args, "SHOW server_version"), "posts": args.posts, "samples": args.samples,
        "verification": {
            "dataset": dataset, "saved_dataset": saved_dataset,
            "card": fingerprint(card_result), "grid": grid_digest, "saved_post": fingerprint(persisted),
        },
        "results": [card_metrics, grid_metrics, save_metrics],
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("url")
    parser.add_argument("container")
    parser.add_argument("database")
    parser.add_argument("--db-user", default="postgres")
    parser.add_argument("--login", required=True)
    parser.add_argument("--password", help="Prompts if omitted. Pass only disposable credentials on the command line.")
    parser.add_argument("--posts", type=int, default=1000)
    parser.add_argument("--samples", type=int, default=100)
    parser.add_argument("--reuse", action="store_true", help="Keep existing types and products.")
    parser.add_argument("--bulk", action="store_true",
                        help="Insert remaining products with SQL after creating the model and first product via API.")
    args = parser.parse_args()
    if args.password is None:
        args.password = getpass()
    print(json.dumps(run(args), indent=2))
