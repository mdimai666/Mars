"""Compare Mars HTTP operations on equivalent data in disposable PostgreSQL databases."""

import argparse
from getpass import getpass
from http.client import HTTPConnection
import json
import math
import subprocess
from time import perf_counter
from urllib.parse import urlencode, urlsplit
from uuid import NAMESPACE_URL, uuid5


def identifier(name):
    return str(uuid5(NAMESPACE_URL, f"mars-stage4/{name}"))


class HttpError(RuntimeError):
    def __init__(self, method, path, status, data):
        super().__init__(f"{method} {path}: {status} {data[:500]!r}")
        self.status = status


class Mars:
    def __init__(self, url, login, password, timeout=30):
        address = urlsplit(url)
        self.http = HTTPConnection(address.hostname, address.port, timeout=timeout)
        self.headers = {"Content-Type": "application/json"}
        token = self.request("POST", "/api/Account/Login", {"login": login, "password": password})["token"]
        self.headers["Authorization"] = f"Bearer {token}"

    def request(self, method, path, body=None, status=200, timed=False, capture_response=False):
        payload = json.dumps(body) if body is not None else None
        started = perf_counter()
        self.http.request(method, path, payload, self.headers)
        response = self.http.getresponse()
        data = response.read()
        elapsed = (perf_counter() - started) * 1000
        if response.status != status:
            raise HttpError(method, path, response.status, data)
        if capture_response:
            return elapsed, data
        return elapsed if timed else json.loads(data)

    def create_type(self, name, fields):
        self.request("POST", "/api/PostType", {
            "id": identifier(name), "title": name, "typeName": name, "tags": [],
            "postStatusList": [], "enabledFeatures": [], "disabled": False, "visibility": 0,
            "metaFields": fields,
        }, status=201)

    def create_post(self, name, kind, meta):
        return self.request("POST", "/api/PostJson", {
            "id": identifier(name), "title": name, "type": kind, "slug": name, "meta": meta,
        }, status=201)


def field(key, kind, model=None):
    return {
        "id": identifier(key), "title": key, "key": key, "type": kind, "maxValue": None,
        "minValue": None, "description": "", "isNullable": True, "isMultiple": False,
        "default": None, "options": None, "order": 0, "tags": [], "hidden": False,
        "disabled": False, "modelName": model, "variants": None,
    }


def seed(mars, count):
    mars.create_type("manufacturer", [])
    mars.create_type("product", [field("price", 15), field("sku", 18),
                                 field("manufacturer", 100, "Post.manufacturer")])
    manufacturers = [mars.create_post(f"maker-{index}", "manufacturer", {})["id"] for index in range(10)]
    for index in range(count):
        title = f"item-{index:06}"
        meta = {"price": 100 + (index * 37) % 900, "sku": title, "manufacturer": manufacturers[index % 10]}
        mars.create_post(title, "product", meta)


def load_target(mars):
    post = mars.request("GET", "/api/PostJson/by-type/product/item/item-000000")
    maker = mars.request("GET", "/api/PostJson/by-type/manufacturer/item/maker-0")
    return {
        "id": post["id"], "title": post["title"], "slug": post["slug"], "type": "product",
        "tags": [], "status": None, "content": None, "excerpt": None, "langCode": None,
        "meta": {"price": 100, "sku": post["slug"], "manufacturer": maker["id"]},
    }


def sql(args, statement):
    return subprocess.check_output([
        "docker", "exec", args.container, "psql", "-U", args.db_user, "-d", args.database,
        "-At", "-v", "ON_ERROR_STOP=1", "-c", statement,
    ], text=True).strip()


def stats(args):
    return json.loads(sql(args, """
        SELECT coalesce(json_agg(row_to_json(commands)), '[]')
        FROM (
            SELECT query, sum(calls) AS calls, sum(total_exec_time) AS milliseconds
            FROM pg_stat_statements
            WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND query NOT LIKE '%pg_stat_statements%'
            GROUP BY query
        ) commands
        """))


def measure(args, name, execute):
    for index in range(5):
        execute(index)
    sql(args, "SELECT pg_stat_statements_reset()")
    timings = [execute(index) for index in range(args.samples)]
    commands = stats(args)
    timings.sort()
    return {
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
    }


def command_rate(commands, sample_count, query):
    return sum(command["calls"] for command in commands
               if command["query"].strip().rstrip(";").upper() == query) / sample_count


def run(args):
    if args.posts < 100 or args.samples < 20:
        raise ValueError("Use at least 100 posts and 20 samples")
    mars = Mars(args.url, args.login, args.password)
    if not args.reuse:
        seed(mars, args.posts)
    target = load_target(mars)
    sql(args, "CREATE EXTENSION IF NOT EXISTS pg_stat_statements")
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
    assert mars.request("GET", card)["id"] == target["id"]
    assert mars.request("GET", "/api/Post/by-type/product/list/offset?Take=1")["totalCount"] == args.posts
    grid_result = mars.request("GET", grid)
    expected = sum(200 <= 100 + (index * 37) % 900 <= 500 for index in range(0, args.posts, 10))
    assert grid_result["totalCount"] == expected, grid_result["totalCount"]
    assert len(grid_result["items"]) == min(20, expected)

    def save(index):
        body = target | {"meta": target["meta"] | {"price": 110 + index % 2}}
        return mars.request("PUT", "/api/PostJson", body, timed=True)

    results = [
        measure(args, "card", lambda _: mars.request("GET", card, timed=True)),
        measure(args, "grid", lambda _: mars.request("GET", grid, timed=True)),
        measure(args, "save", save),
    ]
    # Read back through a separate HTTP connection after all measured saves.
    observer = Mars(args.url, args.login, args.password)
    assert observer.request("GET", f"/api/PostJson/{target['id']}")["meta"]["price"] == 110 + (args.samples - 1) % 2
    return {"postgres": sql(args, "SHOW server_version"), "posts": args.posts, "samples": args.samples, "results": results}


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
    parser.add_argument("--reuse", action="store_true", help="Reuse the existing dataset with the same --posts count.")
    args = parser.parse_args()
    if args.password is None:
        args.password = getpass()
    print(json.dumps(run(args), indent=2))
