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


def compose(refs):
    return {"services": {name + suffix: {"image": ref, "pull_policy": "missing"}
                         for name, ref in refs.items() for suffix in ("", "-migrate")}}


if __name__ == "__main__":
    command, registry, *updates = sys.argv[1:]
    if command == "prepare":
        previous = json.loads(Path("previous.json").read_text())
        changes = dict(item.split("=", 1) for item in updates)
        manifest = release(previous, changes)
        Path("release.json").write_text(json.dumps(manifest, indent=2))
        Path("release.compose.json").write_text(json.dumps(compose(images(registry, manifest))))
    elif command == "verify":
        manifest = json.loads(Path("release.json").read_text())
        expected = sorted(images(registry, manifest).values())
        running = sorted(sys.stdin.read().splitlines())
        if running != expected:
            raise SystemExit(f"Running image mismatch. Expected {expected}, found {running}")
    else:
        raise SystemExit("Expected prepare or verify")
