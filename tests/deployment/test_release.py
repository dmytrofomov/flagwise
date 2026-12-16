import unittest

from terraform.release import SERVICES, compose, healthy_backends, images, release


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.before = {name: "sha256:" + str(index) * 64 for index, name in enumerate(SERVICES)}
        self.digest = "sha256:" + "f" * 64

    def test_backend_health_requires_every_expected_vm_exactly_once(self):
        def health(*rows):
            return [{"status": {"healthStatus": [
                {"instance": "zones/z/instances/" + vm, "healthState": state} for vm, state in rows]}}]

        a, b = ("a", "HEALTHY"), ("b", "HEALTHY")
        self.assertTrue(healthy_backends(health(b, a), ["a", "b"]))
        for result in [[], [{}], health(), health(a), health(a, a), health(a, ("b", "UNKNOWN")),
                       health(a, ("b", "UNHEALTHY")), health(a, ("c", "HEALTHY")), health(a, b, b)]:
            with self.subTest(result=result):
                self.assertFalse(healthy_backends(result, ["a", "b"]))

    def test_api_and_migration_use_the_same_digest(self):
        refs = images("registry/staging", release({}, self.before))
        pooler = f"registry/staging/pgbouncer@{self.digest}"
        services = compose(refs, pooler)["services"]
        self.assertEqual({"image": pooler, "pull_policy": "missing"}, services["pgbouncer"])
        self.assertNotIn("pgbouncer-migrate", services)
        for name in SERVICES:
            self.assertEqual(f"registry/staging/{name}@{self.before[name]}", services[name]["image"])
            self.assertEqual(services[name], services[name + "-migrate"])

    def test_single_release_and_rollback_preserve_peers(self):
        after = release(self.before, {"reports": self.digest})
        self.assertEqual(["reports"], [name for name in SERVICES if after[name] != self.before[name]])
        self.assertEqual(self.before, release(after, {"reports": self.before["reports"]}))

    def test_reject_incomplete_first_release_and_invalid_updates(self):
        for previous, change in [
            ({}, {"posts": self.digest}),
            (self.before, {"posts": "latest"}),
            (self.before, {"unknown": self.digest}),
            (self.before, {"posts": self.digest, "reports": self.digest}),
        ]:
            with self.subTest(change=change), self.assertRaises(ValueError):
                release(previous, change)
