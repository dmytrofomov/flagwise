import unittest

from terraform.release import SERVICES, compose, images, release


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.before = {name: "sha256:" + str(index) * 64 for index, name in enumerate(SERVICES)}
        self.digest = "sha256:" + "f" * 64

    def test_api_and_migration_use_the_same_digest(self):
        refs = images("registry/staging", release({}, self.before))
        services = compose(refs)["services"]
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
