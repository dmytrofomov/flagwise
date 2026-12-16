"""Promote a complete set of container digests or update one deployed API."""

import json
import re
import sys
from pathlib import Path

SERVICES = ("accounts", "posts", "reports", "moderation")


def release(previous, changes):
    if set(changes) != set(SERVICES) and (len(changes) != 1 or set(previous) != set(SERVICES)):
        raise ValueError("First release requires all four images. Later releases can replace one or all.")
    result = previous | changes
    if set(result) != set(SERVICES) or not all(
        re.fullmatch(r"sha256:[0-9a-f]{64}", digest) for digest in result.values()
    ):
        raise ValueError("Invalid service or digest")
    return result


def images(registry, manifest):
    return {name: f"{registry}/{name}@{digest}" for name, digest in manifest.items()}


def compose(refs, pgbouncer):
    services = {name + suffix: {"image": ref, "pull_policy": "missing"}
                for name, ref in refs.items() for suffix in ("", "-migrate")}
    services["pgbouncer"] = {"image": pgbouncer, "pull_policy": "missing"}
    return {"services": services}


def healthy_backends(backends, expected):
    """Match the exact stable MIG membership across all get-health results."""
    if not expected or not backends:
        return False
    actual = []
    for backend in backends:
        rows = (backend.get("status") or {}).get("healthStatus")
        if not rows:
            return False
        for row in rows:
            if row.get("healthState") != "HEALTHY" or not row.get("instance"):
                return False
            actual.append(row["instance"].rsplit("/", 1)[-1])
    return sorted(actual) == sorted(expected)


if __name__ == "__main__":
    if sys.argv[1] == "health":
        sys.exit(0 if healthy_backends(json.load(sys.stdin), sys.argv[2:]) else 1)
    command, registry, *updates = sys.argv[1:]
    if command == "prepare":
        previous = json.loads(Path("previous.json").read_text())
        changes = dict(item.split("=", 1) for item in updates)
        manifest = release(previous, changes)
        Path("release.json").write_text(json.dumps(manifest, indent=2))
        digest = Path("pgbouncer.txt").read_text().strip()
        candidate = compose(images(registry, manifest), f"{registry}/pgbouncer@{digest}")
        Path("release.compose.json").write_text(json.dumps(candidate))
    elif command == "verify":
        manifest = json.loads(Path("release.json").read_text())
        expected = sorted(images(registry, manifest).values())
        running = sorted(sys.stdin.read().splitlines())
        if running != expected:
            raise SystemExit(f"Running image mismatch. Expected {expected}, found {running}")
    else:
        raise SystemExit("Expected prepare, verify or health")
