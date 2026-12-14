"""Disrupt only the disposable local flagwise-release Compose project."""

import subprocess
import time
import uuid
from urllib.error import HTTPError
from urllib.request import urlopen

APIS = ("accounts", "posts", "reports", "moderation")


def compose(*args):
    return subprocess.check_output(["docker", "compose", "-p", "flagwise-release", *args], timeout=120)


def health(probe, expected):
    for port in range(5101, 5105):
        try:
            with urlopen(f"http://127.0.0.1:{port}/health/{probe}", timeout=5) as response:
                status = response.status
        except HTTPError as error:
            status = error.code
        except OSError:
            return False
        if status != expected:
            return False
    return True


def await_ready(status):
    deadline = time.monotonic() + 120
    while time.monotonic() < deadline:
        if health("ready", status) and health("live", 200):
            return
        time.sleep(1)
    raise RuntimeError(f"Expected all APIs live with readiness {status}")


def postgres(*args):
    return compose("exec", "-T", "postgres", *args)


def fingerprint(database):
    # Compare every row of each application table, independent of physical row order.
    def query(statement):
        return postgres("psql", "-U", "forum", "-At", "-d", database, "-c", statement).decode().strip()

    tables = query("""SELECT quote_ident("tablename") FROM "pg_tables"
                      WHERE "schemaname" = 'public' ORDER BY "tablename" """).splitlines()
    if not tables:
        raise RuntimeError(f"No tables in {database}")
    return {table: query(f"""SELECT count(*), md5(string_agg(row_to_json(t)::text, ''
                            ORDER BY row_to_json(t)::text)) FROM "public".{table} t""") for table in tables}


def restore(database):
    target = "restore_" + uuid.uuid4().hex
    archive = "/tmp/" + target
    postgres("createdb", "-U", "forum", "-O", database, target)
    try:
        postgres("pg_dump", "-U", "forum", "-Fc", "-f", archive, database)
        postgres("pg_restore", "-U", "forum", "--exit-on-error", "-d", target, archive)
        if fingerprint(target) != fingerprint(database):
            raise RuntimeError(f"Restore mismatch for {database}")
        print(f"Restored {database} and verified public tables")
    finally:
        postgres("dropdb", "-U", "forum", target)
        postgres("rm", "-f", archive)


if __name__ == "__main__":
    await_ready(200)
    try:
        compose("stop", "rabbitmq")
        await_ready(503)
    finally:
        compose("start", "rabbitmq")
    await_ready(200)
    subprocess.run(["pwsh", "-NoProfile", "-File", "./demo.ps1"], check=True, timeout=180)
    try:
        compose("stop", *APIS)
        for service in APIS:
            restore(service)
    finally:
        compose("start", *APIS)
    await_ready(200)
