"""Disrupts the local cluster under traffic and checks that nothing accepted is lost.

Run after deploy/kind/up.ps1. It acts only on the kind-flagwise context.
"""
import json
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
import uuid
from concurrent.futures import ThreadPoolExecutor

ACCOUNTS, POSTS = "http://127.0.0.1:5201", "http://127.0.0.1:5202"
APIS = ("accounts", "posts", "reports", "moderation")


def kubectl(*args, check=True):
    result = subprocess.run(["kubectl", "--context", "kind-flagwise", "-n", "flagwise", *args],
                            capture_output=True, text=True, timeout=400)
    if check and result.returncode:
        raise RuntimeError(f"kubectl {' '.join(args)}: {result.stderr.strip()}")
    return result


def pods(name):
    selector = f"app.kubernetes.io/name={name}"
    return json.loads(kubectl("get", "pods", "-l", selector, "-o", "json").stdout)["items"]


def post(url, body, user=None):
    """Returns the status and body; status 0 means that no response arrived. Each call opens a new connection."""
    headers = {"Content-Type": "application/json", **({"X-User-Id": user} if user else {})}
    request = urllib.request.Request(url, json.dumps(body).encode(), headers)
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            return response.status, json.load(response)
    except urllib.error.HTTPError as error:
        return error.code, None
    except OSError:
        return 0, None


class Traffic:
    """Registers users at a steady rate while a disruption runs."""

    def __init__(self):
        self.accepted, self.failed = [], []
        self._stop = threading.Event()
        self._threads = [threading.Thread(target=self._run) for _ in range(4)]

    def _run(self):
        while not self._stop.is_set():
            status, body = post(f"{ACCOUNTS}/users", {"userName": f"k8s-{uuid.uuid4().hex}"})
            if status == 201:
                self.accepted.append(body["id"])
            else:
                self.failed.append(status)
            time.sleep(0.05)

    def __enter__(self):
        for thread in self._threads:
            thread.start()
        time.sleep(2)
        return self

    def __exit__(self, *_):
        time.sleep(2)
        self._stop.set()
        for thread in self._threads:
            thread.join()


def check_delivery(users):
    """Posts accepts an author only after the event about that user arrived from Accounts."""
    def delivered(user):
        deadline = time.monotonic() + 90
        while time.monotonic() < deadline:
            if post(f"{POSTS}/posts", {"content": "hello"}, user)[0] == 201:
                return True
            time.sleep(0.5)
        return False

    with ThreadPoolExecutor(8) as pool:
        lost = [user for user, ok in zip(users, pool.map(delivered, users)) if not ok]
    if lost:
        raise AssertionError(f"{len(lost)} of {len(users)} accepted users never reached Posts")


def wait_ready():
    for name in (*APIS, "pgbouncer"):
        kubectl("rollout", "status", f"deployment/flagwise-{name}", "--timeout=300s")
    # A new release starts with one pod; the autoscaler raises it to the minimum of two.
    deadline = time.monotonic() + 180
    while time.monotonic() < deadline:
        counts = {name: sum(all(c["ready"] for c in pod["status"].get("containerStatuses", [{"ready": False}]))
                            for pod in pods(name) if "deletionTimestamp" not in pod["metadata"]) for name in APIS}
        if min(counts.values()) >= 2:
            return
        time.sleep(2)
    raise AssertionError(f"Expected two ready pods per service, got {counts}")


def check_isolation():
    reports = pods("reports")[0]["metadata"]["name"]

    def reachable(target):
        probe = f"timeout 3 bash -c 'exec 3<>/dev/tcp/{target}'"
        return kubectl("exec", reports, "--", "bash", "-c", probe, check=False).returncode == 0

    if not reachable("flagwise-pgbouncer/6432"):
        raise AssertionError("Reports cannot reach PgBouncer")
    if reachable("flagwise-accounts/80"):
        raise AssertionError("Reports reached Accounts; the network policy should block it")


def rolling_restart():
    for name in (*APIS, "pgbouncer"):
        kubectl("rollout", "restart", f"deployment/flagwise-{name}")
    wait_ready()


def broker_queues():
    """Empty while the node that answers is starting."""
    result = kubectl("exec", "rabbitmq-0", "-c", "rabbitmq", "--", "rabbitmqctl", "-q", "list_queues",
                     "name", "type", "online", "consumers", "messages", "--formatter", "json", check=False)
    return json.loads(result.stdout) if result.returncode == 0 else []


def wait_broker():
    """Three ready nodes, and every queue back to three online copies."""
    kubectl("rollout", "status", "statefulset/rabbitmq", "--timeout=300s")
    deadline = time.monotonic() + 180
    while time.monotonic() < deadline:
        queues = [queue for queue in broker_queues() if "quorum" in queue["type"]]
        if len(queues) == len(APIS) and all(len(queue["online"]) == 3 for queue in queues):
            return
        time.sleep(3)
    raise AssertionError(f"Queues did not return to three copies: {queues}")


def drain_node():
    """Evicts every pod, including a RabbitMQ node, from a worker that does not run PostgreSQL."""
    data = json.loads(kubectl("get", "pod", "postgres-0", "-o", "json").stdout)["spec"]["nodeName"]
    node = next(n for n in ("flagwise-worker", "flagwise-worker2", "flagwise-worker3") if n != data)
    try:
        kubectl("drain", node, "--ignore-daemonsets", "--delete-emptydir-data", "--timeout=240s",
                "--pod-selector=app!=postgres")
        wait_ready()
    finally:
        kubectl("uncordon", node)
    wait_broker()


def kill_broker_nodes():
    """SIGKILL for each RabbitMQ process in turn, so every queue loses its leader at least once."""
    for index in range(3):
        name = f"rabbitmq-{index}"

        def restarts():
            pod = json.loads(kubectl("get", "pod", name, "-o", "json").stdout)
            return pod["spec"]["nodeName"], pod["status"]["containerStatuses"][0]["restartCount"]

        node, before = restarts()
        # From the worker: deleting the pod would let RabbitMQ close connections and hand over its queues.
        # Each worker runs one RabbitMQ node, so the process name is enough.
        subprocess.run(["docker", "exec", node, "pkill", "-KILL", "beam.smp"], check=True, timeout=30)
        deadline = time.monotonic() + 60
        while restarts()[1] == before:
            if time.monotonic() > deadline:
                raise AssertionError(f"{name} did not restart after SIGKILL")
            time.sleep(1)
        wait_broker()


def check_queues_empty():
    """Every service must resume consuming, not only Posts."""
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        queues = [queue for queue in broker_queues() if "quorum" in queue["type"]]
        if all(queue["consumers"] >= 2 and queue["messages"] == 0 for queue in queues):
            return
        time.sleep(2)
    raise AssertionError(f"Queues are not consumed: {queues}")


def kill_pod():
    """SIGKILL without a grace period: requests in flight on that pod may fail, nothing else may."""
    kubectl("delete", "pod", pods("accounts")[0]["metadata"]["name"], "--grace-period=0", "--force")
    wait_ready()


def run(name, disrupt, max_failed):
    started = time.monotonic()
    with Traffic() as traffic:
        disrupt()
    check_delivery(traffic.accepted)
    check_queues_empty()
    print(f"{name}: {len(traffic.accepted)} accepted, all delivered, {len(traffic.failed)} failed "
          f"{sorted(set(traffic.failed))}, {time.monotonic() - started:.0f} s", flush=True)
    if len(traffic.failed) > max_failed:
        raise AssertionError(f"{name}: at most {max_failed} failed requests allowed")


if __name__ == "__main__":
    wait_ready()
    wait_broker()
    check_isolation()
    print("network isolation: Reports reaches PgBouncer and cannot reach Accounts", flush=True)
    run("rolling restart of everything", rolling_restart, 0)
    run("node drain", drain_node, 0)
    run("killed pod", kill_pod, 10)
    run("every RabbitMQ node killed in turn", kill_broker_nodes, 0)
    sys.exit(0)
