"""Fixed local, offline report-to-block workload. Run against tests/load/compose.yml."""

import argparse
import itertools
import json
import os
import math
import random
from concurrent.futures import ThreadPoolExecutor
from time import monotonic, sleep
from urllib.error import HTTPError
from urllib.request import Request, urlopen

SEED, WARMUP, DURATION = 4242, 10, 60
REPLICAS = int(os.getenv("REPLICAS", "1"))
if REPLICAS not in (1, 2):
    raise ValueError("Set REPLICAS to 1 or 2")
PORTS = {service: tuple(15100 + 10 * service + replica for replica in range(1, REPLICAS + 1))
         for service in range(1, 5)}
ROUTES = {service: itertools.cycle(ports) for service, ports in PORTS.items()}
FLOOD = " ".join(["https://example.org"] * 3)


def api(service, path, body=None, user=None):
    headers = {"Content-Type": "application/json", "X-Role": "Support"}
    if user:
        headers["X-User-Id"] = user
    data = json.dumps(body).encode() if body else None
    request = Request(f"http://127.0.0.1:{next(ROUTES[service])}/{path}", data, headers)
    with urlopen(request, timeout=5) as response:
        if response.status != (201 if body else 200):
            raise RuntimeError(f"{path} returned {response.status}")
        return json.load(response)


def wait(read, timeout=15):
    deadline = monotonic() + timeout
    while monotonic() < deadline:
        if result := read():
            return result
        sleep(0.1)
    raise TimeoutError(f"Condition unmet after {timeout} seconds")


def ready(port):
    try:
        with urlopen(f"http://127.0.0.1:{port}/health/ready", timeout=2) as response:
            return response.status == 200
    except OSError:
        return False


def prepare():
    rng = random.Random(SEED)
    users = [api(1, "users", {"userName": f"baseline-{SEED}-{n}"})["id"]
             for n in range(5 + WARMUP + DURATION)]
    for author in users[5:]:
        def create_post():
            try:
                return api(2, "posts", {"content": FLOOD}, author)["id"]
            except HTTPError as error:
                if error.code != 401:
                    raise

        post = wait(create_post)
        for index, reporter in enumerate(rng.sample(users[:5], 5)):
            yield author, post, reporter, index == 4


def submit(due, author, post, reporter, fifth):
    report = api(3, "reports", {"postId": post, "reason": "spam"}, reporter)
    accepted = monotonic()

    def valid():
        summary = api(3, f"users/{author}/reports")
        return any(r["id"] == report["id"] and r["status"] == "valid" for r in summary["reports"])

    wait(valid)
    verdict = monotonic() - due
    block = None
    if fifth:
        wait(lambda: api(1, f"users/{author}")["isBlocked"])
        block = monotonic() - due
    return accepted, verdict, block


def run(rows, duration, burst):
    start = monotonic()
    pending = []
    with ThreadPoolExecutor(max_workers=32) as pool:
        for index, row in enumerate(rows):
            due = start + (index // 25 * 5 if burst else index / 5)
            sleep(max(0, due - monotonic()))
            pending.append((due, pool.submit(submit, due, *row)))

    latency, verdicts, blocks = [], [], []
    last = start + duration
    for due, future in pending:
        accepted, verdict, block = future.result()
        last = max(last, accepted)
        latency.append(accepted - due)
        verdicts.append(verdict)
        if block is not None:
            blocks.append(block)
    for author, _, _, fifth in rows:
        if fifth:
            summary = api(3, f"users/{author}/reports")
            if summary["distinctReporters"] != 5 or len(summary["reports"]) != 5:
                raise RuntimeError("Unexpected report count")

    def percentile(values, p):
        return round(sorted(values)[math.ceil(len(values) * p / 100) - 1] * 1000, 2)

    return dict(reports=len(latency), blocks=len(blocks), reports_per_second=len(rows) / (last - start),
                p95_ms=percentile(latency, 95), p99_ms=percentile(latency, 99),
                verdict_p99_ms=percentile(verdicts, 99), block_p99_ms=percentile(blocks, 99))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--burst", action="store_true", help="Submit 25 reports together every five seconds")
    args = parser.parse_args()
    wait(lambda: all(ready(port) for ports in PORTS.values() for port in ports), timeout=60)
    workload = list(prepare())
    run(workload[:5 * WARMUP], WARMUP, args.burst)
    metrics = run(workload[5 * WARMUP:], DURATION, args.burst)
    print(json.dumps(metrics, indent=2))
    if (metrics["reports_per_second"] < 4.9 or metrics["p95_ms"] > 250 or metrics["p99_ms"] > 500
            or metrics["verdict_p99_ms"] > 2000 or metrics["block_p99_ms"] > 3000):
        raise SystemExit("Baseline target missed")
