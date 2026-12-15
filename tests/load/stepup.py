"""Step-up capacity test: raise the report rate until a gate fails and print one JSON row per step.

Each author gets one post and five reports from five shared reporters, so the fifth valid report
blocks the author, as in baseline.py. Submitters only POST. One poller thread walks pending authors
in turn, so polling stays bounded when a verdict backlog builds up. Names are unique per run, so the
test can repeat against a populated database.

Environment:
  STEPS         comma-separated reports per second (default 5,10,15,20,30,40,50,60,80,100,130,160,200)
  DURATION      seconds per step (default 30)
  DRAIN         seconds to wait for verdicts after each step (default 90)
  HOST          API host or load balancer address (default 127.0.0.1)
  BASE_PORT     Accounts port; Posts, Reports and Moderation follow (default 5101)
  PREP_WORKERS  concurrent requests while creating users and posts (default 8)
  STATS         command prefix for container stats, for example "docker" or "sudo docker" (default off)
"""

import http.client
import json
import os
import shlex
import subprocess
import threading
import time
from concurrent.futures import ThreadPoolExecutor

HOST = os.getenv("HOST", "127.0.0.1")
BASE_PORT = int(os.getenv("BASE_PORT", "5101"))
PORTS = {service: BASE_PORT + service - 1 for service in range(1, 5)}
STEPS = [int(x) for x in os.getenv("STEPS", "5,10,15,20,30,40,50,60,80,100,130,160,200").split(",")]
DURATION = int(os.getenv("DURATION", "30"))
DRAIN = int(os.getenv("DRAIN", "90"))
PREP_WORKERS = int(os.getenv("PREP_WORKERS", "8"))
STATS = shlex.split(os.getenv("STATS", ""))
RUN = os.getenv("RUN_ID", str(int(time.time())))
FLOOD = " ".join(["https://example.org"] * 3)
local = threading.local()


def api(service, method, path, body=None, user=None):
    """Keep-alive HTTP per thread and service, with one reconnect."""
    conns = getattr(local, "conns", None)
    if conns is None:
        conns = local.conns = {}
    headers = {"Content-Type": "application/json", "X-Role": "Support"}
    if user:
        headers["X-User-Id"] = user
    data = json.dumps(body).encode() if body is not None else None
    for attempt in (1, 2):
        conn = conns.get(service)
        if conn is None:
            conn = conns[service] = http.client.HTTPConnection(HOST, PORTS[service], timeout=10)
        try:
            conn.request(method, "/" + path, data, headers)
            response = conn.getresponse()
            payload = response.read()
            return response.status, (json.loads(payload) if payload else None)
        except (http.client.HTTPException, OSError):
            conn.close()
            conns.pop(service, None)
            if attempt == 2:
                raise


def create_user(name):
    status, body = api(1, "POST", "users", {"userName": name})
    if status != 201:
        raise RuntimeError(f"create user returned {status}")
    return body["id"]


def create_post(author):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        status, body = api(2, "POST", "posts", {"content": FLOOD}, author)
        if status == 201:
            return body["id"]
        if status != 401:  # 401 until Posts has received UserCreated
            raise RuntimeError(f"create post returned {status}")
        time.sleep(0.1)
    raise TimeoutError("author never reached Posts")


def prepare(prefix, count):
    names = [f"{prefix}-{n}" for n in range(count)]
    with ThreadPoolExecutor(max_workers=PREP_WORKERS) as prep:
        authors = list(prep.map(create_user, names))
        posts = list(prep.map(create_post, authors))
    return list(zip(authors, posts))


class Sampler(threading.Thread):
    """Average container CPU, last memory and peak load average while a step runs."""

    def __init__(self):
        super().__init__(daemon=True)
        self.stop = threading.Event()
        self.cpu, self.mem, self.load = {}, {}, []

    def run(self):
        while not self.stop.is_set():
            if STATS:
                out = subprocess.run([*STATS, "stats", "--no-stream", "--format",
                                      "{{.Name}} {{.CPUPerc}} {{.MemUsage}}"],
                                     capture_output=True, text=True).stdout
                for line in out.splitlines():
                    name, cpu, mem = line.split(" ", 2)
                    self.cpu.setdefault(name, []).append(float(cpu.rstrip("%")))
                    self.mem[name] = mem.split(" /")[0]
            if hasattr(os, "getloadavg"):
                self.load.append(os.getloadavg()[0])
            self.stop.wait(2)


def pct(values, p):
    if not values:
        return None
    values = sorted(values)
    return round(values[min(len(values) - 1, int(len(values) * p / 100))] * 1000)


def step(rate, reporters, pool):
    authors = prepare(f"step-{RUN}-{rate}", max(1, rate * DURATION // 5))
    rows = [(author, post, reporter) for author, post in authors for reporter in reporters][: rate * DURATION]

    lock = threading.Lock()
    pending = {}  # author -> {report id: scheduled time}
    verdicts, errors, latency = [], [], []
    done_submitting = threading.Event()
    drain_deadline = [float("inf")]

    def submit(due, author, post, reporter):
        try:
            status, body = api(3, "POST", "reports", {"postId": post, "reason": "spam"}, reporter)
        except Exception as error:  # noqa: BLE001 - every failure counts against the step
            errors.append(type(error).__name__)
            return
        latency.append(time.monotonic() - due)
        if status != 201:
            errors.append(f"HTTP {status}")
            return
        with lock:
            pending.setdefault(author, {})[body["id"]] = due

    def poll():
        while True:
            with lock:
                todo = [(author, dict(reports)) for author, reports in pending.items()]
            if not todo and done_submitting.is_set():
                return
            for author, reports in todo:
                status, body = api(3, "GET", f"users/{author}/reports")
                now = time.monotonic()
                if status != 200:
                    continue
                valid = {r["id"] for r in body["reports"] if r["status"] == "valid"}
                with lock:
                    for report in valid & reports.keys():
                        verdicts.append(now - pending[author].pop(report))
                    if not pending[author]:
                        del pending[author]
            if time.monotonic() > drain_deadline[0]:
                return
            time.sleep(0.05)

    sampler = Sampler()
    sampler.start()
    poller = threading.Thread(target=poll, daemon=True)
    poller.start()
    start = time.monotonic()
    futures = []
    for index, row in enumerate(rows):
        due = start + index / rate
        time.sleep(max(0, due - time.monotonic()))
        futures.append(pool.submit(submit, due, *row))
    for future in futures:
        future.result()
    window = time.monotonic() - start
    done_submitting.set()
    drain_deadline[0] = time.monotonic() + DRAIN
    poller.join()
    sampler.stop.set()
    sampler.join()
    with lock:
        stuck = sum(len(reports) for reports in pending.values())

    achieved = (len(rows) - len(errors)) / window
    result = dict(
        target=rate, achieved=round(achieved, 1), errors=len(errors), stuck=stuck,
        http_p50=pct(latency, 50), http_p95=pct(latency, 95), http_p99=pct(latency, 99),
        verdict_p50=pct(verdicts, 50), verdict_p99=pct(verdicts, 99), verdict_max=pct(verdicts, 100),
        late_over_30s=sum(v > 30 for v in verdicts),
        load_avg=round(max(sampler.load or [0]), 2),
        cpu_avg_pct={n: round(sum(v) / len(v)) for n, v in sampler.cpu.items()}, mem=sampler.mem,
        error_kinds=sorted(set(errors))[:5],
    )
    result["failed"] = [reason for reason, bad in [
        ("rate", achieved < 0.95 * rate), ("errors", errors), ("stuck", stuck),
        ("http_p95>250", (result["http_p95"] or 0) > 250),
        ("verdict_p99>2000", (result["verdict_p99"] or 0) > 2000),
        ("late>1%", result["late_over_30s"] > 0.01 * len(rows)),
    ] if bad]
    return result


def main():
    with ThreadPoolExecutor(max_workers=128) as pool:
        reporters = [create_user(f"step-{RUN}-reporter-{n}") for n in range(5)]
        print(f"run {RUN}: {DURATION}s per step, steps {STEPS}", flush=True)
        for rate in STEPS:
            result = step(rate, reporters, pool)
            print(json.dumps(result), flush=True)
            if result["failed"]:
                print(f"FIRST FAILING STEP: {rate}/s {result['failed']}", flush=True)
                return
            time.sleep(5)
        print("all steps passed", flush=True)


if __name__ == "__main__":
    main()
