"""Offline fault/ownership tests: never call GitHub or publish anything."""
import copy
import importlib.util
import io
import json
import os
import stat
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

import yaml

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("manage_release", ROOT / "scripts/manage-release.py")
release = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(release)
REPOSITORY, HEAD, VERSION = "fixture/Wyrmwatch", "a" * 40, "0.2.4"


def archive(files):
    stream = io.BytesIO()
    with zipfile.ZipFile(stream, "w") as zipped:
        for name, data in files.items():
            zipped.writestr(name, data)
    return stream.getvalue()


class FakeGh:
    def __init__(self):
        self.head = self.master = self.tag_sha = HEAD
        self.release = None
        self.mutations = []
        self.uploads = 0
        self.fail_upload = None
        self.advance_during_upload = False
        self.publish_on_read = False
        self.artifacts, self.blobs = [], {}
        for artifact_id, runtime in enumerate(("win-x64", "linux-x64"), 1):
            files = {}
            for name in release.expected_files(VERSION, runtime):
                if not name.endswith(".sha256"):
                    data = ("disposable " + name).encode()
                    files[name] = data
                    files[name + ".sha256"] = f"{release.sha(data)}  {name}\n".encode()
            blob = archive(files)
            self.blobs[artifact_id] = blob
            self.artifacts.append(dict(id=artifact_id, name="downloads-" + runtime, expired=False,
                                       size_in_bytes=len(blob), digest="sha256:" + release.sha(blob)))
        self.failed_master = self.failed_packages = False
        self.master_event = "push"
        self.foreign_repository = False
        self.tag_exists = False
        self.lose_tag_on_body_update = False
        self.lose_tag_on_every_update = False
        self.damage_ready_update = False
        self.verification_head = HEAD
        self.extra_releases = []

    def api(self, path, method="GET", payload=None):
        prefix = "repos/" + REPOSITORY
        path = path.removeprefix(prefix)
        if method != "GET":
            self.mutations.append((path, method, copy.deepcopy(payload)))
        if path == "/branches/master":
            return {"commit": {"sha": self.master}}
        if path == "/releases?per_page=100":
            return ([copy.deepcopy(self.release)] if self.release else []) + copy.deepcopy(self.extra_releases)
        if path == "/releases" and method == "POST":
            self.release = dict(payload, id=10, assets=[])
            return copy.deepcopy(self.release)
        if path == "/releases/10":
            if method == "PATCH":
                self.release.update(payload)
                if self.lose_tag_on_every_update or (self.lose_tag_on_body_update and "tag_name" not in payload):
                    self.release["tag_name"] = "untagged-e544df8a98720da5ed9b"
                if self.damage_ready_update and '"phase": "ready"' in payload.get("body", ""):
                    self.release["assets"][0]["digest"] = "sha256:" + "0" * 64
            elif self.publish_on_read:
                self.release["draft"] = False
            return copy.deepcopy(self.release)
        if path.startswith("/releases/assets/") and method == "DELETE":
            asset_id = int(path.rsplit("/", 1)[1])
            self.release["assets"] = [asset for asset in self.release["assets"] if asset["id"] != asset_id]
            return None
        if path == "/git/ref/tags/v" + VERSION:
            return {"object": {"type": "commit", "sha": self.tag_sha}}
        if path == "/git/matching-refs/tags/v" + VERSION:
            return [{"ref": "refs/tags/v" + VERSION}] if self.tag_exists else []
        if path in ("/actions/runs/1", "/actions/runs/2", "/actions/runs/3"):
            package = path.endswith("2")
            return dict(event="push" if package else self.master_event,
                        head_sha=self.verification_head if path.endswith("3") else self.head,
                        head_branch="v" + VERSION if package else "master",
                        head_repository={"full_name": "foreign/repo" if self.foreign_repository else REPOSITORY},
                        path=".github/workflows/release.yml" if package else ".github/workflows/build.yml",
                        status="completed",
                        conclusion="failure" if (self.failed_packages if package else self.failed_master) else "success")
        if path in ("/actions/runs/1/jobs?per_page=100", "/actions/runs/2/jobs?per_page=100",
                    "/actions/runs/3/jobs?per_page=100"):
            package = "/2/" in path
            return {"total_count": 2, "jobs": [dict(name=name, status="completed",
                    conclusion="failure" if (self.failed_packages if package else self.failed_master) else "success")
                    for name in (release.PACKAGES if package else release.CHECKS)]}
        if path == "/actions/runs/1/artifacts?per_page=100":
            return {"total_count": len(self.artifacts), "artifacts": self.artifacts}
        raise AssertionError("Unexpected API call: " + path + " " + method)

    def download(self, path):
        return self.blobs[int(path.split("/")[-2])]

    def upload(self, repository, tag, path):
        assert repository == REPOSITORY and tag == "v" + VERSION and self.release["draft"]
        self.uploads += 1
        if self.uploads == self.fail_upload:
            raise release.ReleaseError("Simulated interrupted upload")
        self.release["assets"].append(dict(id=100 + self.uploads, name=path.name,
                                           digest="sha256:" + release.sha(path.read_bytes())))
        if self.advance_during_upload:
            self.master = "b" * 40


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.api = FakeGh()
        self.manager = release.Manager(self.api, REPOSITORY, VERSION, HEAD, "# Fixture release notes")

    def ready(self):
        self.manager.prepare(1)
        return release.receipt(self.api.release["body"], REPOSITORY, VERSION)

    def test_prepare_is_draft_only_and_idempotent(self):
        metadata = self.ready()
        self.assertTrue(self.api.release["draft"])
        self.assertEqual("ready", metadata["phase"])
        self.assertEqual(HEAD, metadata["sha"])
        self.assertEqual(8, len(self.api.release["assets"]))
        writes = len(self.api.mutations)
        self.manager.prepare(1)
        self.assertEqual(writes, len(self.api.mutations))
        self.assertEqual(8, self.api.uploads)

    def test_readiness_patch_preserves_tag_and_verifies_final_state(self):
        self.api.lose_tag_on_body_update = True
        result = self.manager.prepare(1)
        self.assertEqual("v" + VERSION, self.api.release["tag_name"])
        self.assertIn("draft 10 ready at " + HEAD, result)
        self.manager.publish(2, "v" + VERSION)
        self.assertEqual("v" + VERSION, self.api.release["tag_name"])
        self.assertFalse(self.api.release["draft"])

    def test_invalid_readiness_update_is_not_reported_as_ready(self):
        for attribute in ("lose_tag_on_every_update", "damage_ready_update"):
            with self.subTest(attribute=attribute):
                self.setUp()
                setattr(self.api, attribute, True)
                with self.assertRaises(release.ReleaseError):
                    self.manager.prepare(1)
                self.assertTrue(self.api.release["draft"])

    def test_owned_untagged_ready_draft_publishes_only_verified_original_assets(self):
        self.ready()
        self.api.release["tag_name"] = "untagged-e544df8a98720da5ed9b"
        assets = copy.deepcopy(self.api.release["assets"])
        writes = len(self.api.mutations)
        self.manager.publish(2, "v" + VERSION)
        self.assertEqual(assets, self.api.release["assets"])
        self.assertEqual("v" + VERSION, self.api.release["tag_name"])
        self.assertEqual(writes + 1, len(self.api.mutations))
        self.assertEqual("PATCH", self.api.mutations[-1][1])

    def test_owned_untagged_draft_can_be_prepared_without_duplicates(self):
        self.ready()
        self.api.release["tag_name"] = "untagged-e544df8a98720da5ed9b"
        self.manager.prepare(1)
        self.assertEqual("v" + VERSION, self.api.release["tag_name"])
        self.assertEqual(8, self.api.uploads)
        self.assertEqual(1, sum(method == "POST" for _, method, _ in self.api.mutations))

    def test_unknown_or_changed_untagged_draft_is_never_published(self):
        for alteration in ("body", "target", "sha", "assets", "phase"):
            with self.subTest(alteration=alteration):
                self.setUp(); self.ready()
                self.api.release["tag_name"] = "untagged-e544df8a98720da5ed9b"
                if alteration == "body": self.api.release["body"] = "User draft"
                elif alteration == "target": self.api.release["target_commitish"] = "b" * 40
                elif alteration == "sha":
                    self.api.release["target_commitish"] = "b" * 40
                    self.api.release["body"] = self.api.release["body"].replace(HEAD, "b" * 40)
                elif alteration == "assets": self.api.release["assets"].pop()
                else: self.api.release["body"] = self.api.release["body"].replace('"ready"', '"preparing"')
                writes = len(self.api.mutations)
                with self.assertRaises(release.ReleaseError): self.manager.publish(2, "v" + VERSION)
                self.assertEqual(writes, len(self.api.mutations))

    def test_preparation_never_overwrites_an_already_approved_different_source(self):
        self.ready()
        self.api.tag_exists = True
        self.api.master = self.api.head = "b" * 40
        writes = len(self.api.mutations)
        result = release.Manager(self.api, REPOSITORY, VERSION, "b" * 40, "Notes").prepare(1)
        self.assertIn("preserve its candidate", result)
        self.assertEqual(writes, len(self.api.mutations))

    def test_explicit_recovery_uses_green_master_code_but_original_tag_source(self):
        self.ready()
        self.api.release["tag_name"] = "untagged-e544df8a98720da5ed9b"
        self.api.master = self.api.verification_head = "b" * 40
        self.manager.recover(2, "v" + VERSION, 3, "b" * 40)
        self.assertFalse(self.api.release["draft"])
        metadata = release.receipt(self.api.release["body"], REPOSITORY, VERSION)
        self.assertEqual(HEAD, metadata["sha"])
        self.assertEqual(1, metadata["run_id"])

    def test_recovery_refuses_failed_or_stale_or_foreign_master_verification(self):
        for alteration in ("failed", "stale", "foreign", "wrong_tag"):
            with self.subTest(alteration=alteration):
                self.setUp(); self.ready()
                self.api.master = self.api.verification_head = "b" * 40
                if alteration == "failed": self.api.failed_master = True
                elif alteration == "stale": self.api.master = "c" * 40
                elif alteration == "foreign": self.api.foreign_repository = True
                else: self.api.tag_sha = "c" * 40
                writes = len(self.api.mutations)
                with self.assertRaises(release.ReleaseError):
                    self.manager.recover(2, "v" + VERSION, 3, "b" * 40)
                self.assertEqual(writes, len(self.api.mutations))

    def test_duplicate_owned_candidate_is_refused(self):
        self.ready()
        duplicate = copy.deepcopy(self.api.release)
        duplicate["tag_name"] = "untagged-e544df8a98720da5ed9b"
        duplicate["id"] = 11
        self.api.extra_releases.append(duplicate)
        writes = len(self.api.mutations)
        with self.assertRaises(release.ReleaseError): self.manager.publish(2, "v" + VERSION)
        self.assertEqual(writes, len(self.api.mutations))

    def test_unrelated_untagged_candidate_is_not_adopted(self):
        self.ready()
        unrelated = copy.deepcopy(self.api.release)
        unrelated["tag_name"] = "untagged-e544df8a98720da5ed9b"
        unrelated["name"] = "Wyrmwatch v9.9.9"
        unrelated["body"] = unrelated["body"].replace(f'"version": "{VERSION}"', '"version": "9.9.9"')
        unrelated["id"] = 11
        self.api.extra_releases.append(unrelated)
        self.manager.publish(2, "v" + VERSION)
        self.assertEqual(unrelated, self.api.extra_releases[0])

    def test_approved_tag_publishes_prepared_assets_once(self):
        self.ready()
        original_assets = copy.deepcopy(self.api.release["assets"])
        self.manager.publish(2, "v" + VERSION)
        self.assertFalse(self.api.release["draft"])
        self.assertEqual(original_assets, self.api.release["assets"])
        writes = len(self.api.mutations)
        self.manager.publish(2, "v" + VERSION)
        self.assertEqual(writes, len(self.api.mutations))

    def test_interrupted_upload_stays_unpublishable_and_resumes(self):
        self.api.fail_upload = 3
        with self.assertRaises(release.ReleaseError):
            self.manager.prepare(1)
        self.assertEqual("preparing", release.receipt(self.api.release["body"], REPOSITORY, VERSION)["phase"])
        with self.assertRaises(release.ReleaseError):
            self.manager.publish(2, "v" + VERSION)
        self.assertTrue(self.api.release["draft"])
        self.api.fail_upload = None
        self.ready()
        self.assertEqual(8, len(self.api.release["assets"]))
        self.manager.publish(2, "v" + VERSION)
        self.assertFalse(self.api.release["draft"])

    def test_stale_master_refuses_all_mutations(self):
        self.api.master = "b" * 40
        with self.assertRaises(release.ReleaseError):
            self.manager.prepare(1)
        self.assertEqual([], self.api.mutations)

    def test_master_advance_during_upload_leaves_incomplete_draft(self):
        self.api.advance_during_upload = True
        with self.assertRaises(release.ReleaseError):
            self.manager.prepare(1)
        self.assertTrue(self.api.release["draft"])
        self.assertEqual("preparing", release.receipt(self.api.release["body"], REPOSITORY, VERSION)["phase"])

    def test_failure_pr_or_foreign_run_cannot_prepare(self):
        for attribute, value in (("failed_master", True), ("master_event", "pull_request"), ("foreign_repository", True)):
            with self.subTest(attribute=attribute):
                api = FakeGh(); setattr(api, attribute, value)
                with self.assertRaises(release.ReleaseError):
                    release.Manager(api, REPOSITORY, VERSION, HEAD, "Notes").prepare(1)
                self.assertEqual([], api.mutations)

    def test_archive_digest_or_expiry_blocks_draft_creation(self):
        for alteration in ("digest", "expiry", "duplicate"):
            with self.subTest(alteration=alteration):
                api = FakeGh()
                if alteration == "digest": api.artifacts[0]["digest"] = "sha256:" + "0" * 64
                elif alteration == "expiry": api.artifacts[0]["expired"] = True
                else: api.artifacts.append(copy.deepcopy(api.artifacts[0]))
                with self.assertRaises(release.ReleaseError):
                    release.Manager(api, REPOSITORY, VERSION, HEAD, "Notes").prepare(1)
                self.assertEqual([], api.mutations)

    def test_truncated_artifact_inventory_cannot_prepare_draft(self):
        original = self.api.api
        def truncated(path, *args):
            result = original(path, *args)
            if "/artifacts?" in path:
                result["total_count"] += 1
            return result
        with patch.object(self.api, "api", side_effect=truncated):
            with self.assertRaisesRegex(release.ReleaseError, "Incomplete artifact"):
                self.manager.prepare(1)
        self.assertEqual([], self.api.mutations)

    def test_package_checksum_mismatch_blocks_mutation(self):
        blob = self.api.blobs[1]
        with zipfile.ZipFile(io.BytesIO(blob)) as zipped:
            files = {name: zipped.read(name) for name in zipped.namelist()}
        files["Wyrmwatch-win-x64.zip"] += b"damaged"
        blob = archive(files); self.api.blobs[1] = blob
        self.api.artifacts[0]["digest"] = "sha256:" + release.sha(blob)
        with self.assertRaises(release.ReleaseError): self.manager.prepare(1)
        self.assertEqual([], self.api.mutations)

    def test_unknown_draft_is_never_adopted(self):
        self.api.release = dict(id=10, tag_name="v" + VERSION, draft=True, body="User draft", assets=[])
        with self.assertRaises(release.ReleaseError): self.manager.prepare(1)
        self.assertEqual([], self.api.mutations)

    def test_unknown_or_modified_assets_block_prepare_and_publish(self):
        for alteration in ("unknown", "digest", "missing"):
            with self.subTest(alteration=alteration):
                self.setUp(); self.ready()
                if alteration == "unknown": self.api.release["assets"][0]["name"] = "user-file.txt"
                elif alteration == "digest": self.api.release["assets"][0]["digest"] = "sha256:" + "0" * 64
                else: self.api.release["assets"].pop()
                writes = len(self.api.mutations)
                with self.assertRaises(release.ReleaseError): self.manager.publish(2, "v" + VERSION)
                with self.assertRaises(release.ReleaseError): self.manager.prepare(1)
                self.assertEqual(writes, len(self.api.mutations))

    def test_failed_release_checks_or_wrong_tag_cannot_publish(self):
        self.ready()
        for alteration in ("packages", "tag", "revision"):
            with self.subTest(alteration=alteration):
                self.api.failed_packages = alteration == "packages"
                self.api.tag_sha = "b" * 40 if alteration == "revision" else HEAD
                with self.assertRaises(release.ReleaseError):
                    self.manager.publish(2, "v9.9.9" if alteration == "tag" else "v" + VERSION)
                self.assertTrue(self.api.release["draft"])

    def test_published_version_is_not_overwritten_by_new_master(self):
        self.ready(); self.manager.publish(2, "v" + VERSION)
        previous = copy.deepcopy(self.api.release)
        self.api.head = self.api.master = "b" * 40
        release.Manager(self.api, REPOSITORY, VERSION, "b" * 40, "New notes").prepare(1)
        self.assertEqual(previous, self.api.release)

    def test_new_verified_master_updates_only_owned_draft(self):
        self.ready()
        old_digest = next(asset["digest"] for asset in self.api.release["assets"]
                          if asset["name"] == "Wyrmwatch-win-x64.zip")
        with zipfile.ZipFile(io.BytesIO(self.api.blobs[1])) as zipped:
            files = {name: zipped.read(name) for name in zipped.namelist()}
        name = "Wyrmwatch-win-x64.zip"
        files[name] = b"new verified disposable build"
        files[name + ".sha256"] = f"{release.sha(files[name])}  {name}\n".encode()
        self.api.blobs[1] = archive(files)
        self.api.artifacts[0]["digest"] = "sha256:" + release.sha(self.api.blobs[1])
        self.api.head = self.api.master = "b" * 40
        release.Manager(self.api, REPOSITORY, VERSION, "b" * 40, "New approved notes").prepare(1)
        metadata = release.receipt(self.api.release["body"], REPOSITORY, VERSION)
        self.assertEqual("b" * 40, metadata["sha"])
        self.assertEqual("ready", metadata["phase"])
        self.assertTrue(self.api.release["draft"])
        self.assertEqual(8, len(self.api.release["assets"]))
        self.assertNotEqual(old_digest, next(asset["digest"] for asset in self.api.release["assets"] if asset["name"] == name))

    def test_remote_draft_state_change_blocks_publication_mutation(self):
        self.ready()
        writes = len(self.api.mutations)
        self.api.publish_on_read = True
        with self.assertRaises(release.ReleaseError): self.manager.publish(2, "v" + VERSION)
        self.assertEqual(writes, len(self.api.mutations))

    def test_unsafe_zip_paths_duplicates_and_links_are_refused(self):
        for alteration in ("path", "duplicate", "link"):
            with self.subTest(alteration=alteration):
                stream = io.BytesIO()
                with zipfile.ZipFile(stream, "w") as zipped:
                    if alteration == "path": zipped.writestr("../fixture.txt", b"fixture")
                    elif alteration == "duplicate":
                        zipped.writestr("fixture.txt", b"one"); zipped.writestr("fixture.txt", b"two")
                    else:
                        info = zipfile.ZipInfo("fixture.txt"); info.external_attr = (stat.S_IFLNK | 0o777) << 16
                        zipped.writestr(info, b"target")
                blob = stream.getvalue()
                with self.assertRaises(release.ReleaseError):
                    release.unpack_artifact(blob, "sha256:" + release.sha(blob), {"fixture.txt"})


class WorkflowPolicyTests(unittest.TestCase):
    def load(self, name):
        return yaml.load((ROOT / ".github/workflows" / name).read_text(), Loader=yaml.BaseLoader)

    def test_actions_are_pinned_and_checkout_drops_credentials(self):
        for name in ("build.yml", "release.yml", "release-handoff.yml"):
            for job in self.load(name)["jobs"].values():
                for step in job["steps"]:
                    if "uses" in step:
                        self.assertRegex(step["uses"], r"^actions/[a-z-]+@[0-9a-f]{40}$")
                        if step["uses"].startswith("actions/checkout@"):
                            self.assertEqual("false", step["with"]["persist-credentials"])

    def test_only_trusted_master_build_can_sign_downloads(self):
        key = "WYRM_WATCH_UPDATE_SIGNING_KEY"
        for name in ("release.yml", "release-handoff.yml"):
            self.assertNotIn(key, str(self.load(name)))
        workflow = self.load("build.yml")
        self.assertEqual(1, str(workflow).count(key))
        signer, = (s for s in workflow["jobs"]["build"]["steps"] if key in str(s))
        self.assertIn("sign-update-catalog.ps1", signer["run"])
        self.assertEqual("runner.os == 'Windows' && github.ref == 'refs/heads/master' && "
                         "github.event_name != 'pull_request'", signer["if"])

    def test_writer_and_packages_use_separate_non_cancelling_locks(self):
        draft = self.load("release-handoff.yml"); public = self.load("release.yml")
        trigger = draft["on"]["workflow_run"]
        self.assertNotIn("branches", trigger)
        self.assertEqual(["completed"], trigger["types"])
        self.assertEqual(["Release portable builds"], trigger["workflows"])
        self.assertNotEqual(draft["concurrency"]["group"], public["concurrency"]["group"])
        self.assertEqual("false", draft["concurrency"]["cancel-in-progress"])
        self.assertEqual("false", public["concurrency"]["cancel-in-progress"])
        self.assertIn("inputs.approved_tag || github.ref_name", public["concurrency"]["group"])
        job = draft["jobs"]["handoff"]
        for guard in ("conclusion == 'success'", "event == 'push'", "head_branch, 'v'",
                      "head_repository.full_name == github.repository"):
            self.assertIn(guard, job["if"])
        self.assertEqual({"contents": "write", "actions": "write"}, job["permissions"])
        self.assertEqual("master", job["steps"][0]["with"]["ref"])
        self.assertEqual("false", job["steps"][0]["with"]["persist-credentials"])

    def test_publication_requires_tag_and_both_package_jobs(self):
        workflow = self.load("release.yml")
        self.assertEqual({"tags": ["v*"]}, workflow["on"]["push"])
        self.assertEqual("true", workflow["on"]["workflow_dispatch"]["inputs"]["approved_tag"]["required"])
        step = next(s for s in workflow["jobs"]["package"]["steps"] if s.get("name") == "Validate release version")
        self.assertIn("$env:APPROVED_SHA", step["run"])
        self.assertIn("inputs.source_sha", step["env"]["APPROVED_SHA"])
        self.assertIn("inputs.source_sha", workflow["run-name"])
        self.assertIs(step, workflow["jobs"]["package"]["steps"][1])
        self.assertEqual({"contents": "read"}, workflow["permissions"])
        self.assertNotIn("publish", workflow["jobs"])
        self.assertEqual(["package", "notify-handoff"], list(workflow["jobs"]))
        self.assertNotIn("gh release create", str(workflow))

    def test_recovery_requires_explicit_master_dispatch_and_green_run(self):
        workflow = self.load("release-handoff.yml")
        self.assertEqual({"workflow_dispatch", "workflow_run", "schedule"}, set(workflow["on"]))
        callback = workflow["on"]["workflow_dispatch"]["inputs"]
        self.assertEqual({"completed_run_id"}, set(callback))
        self.assertEqual("false", callback["completed_run_id"]["required"])
        self.assertEqual("", callback["completed_run_id"]["default"])
        self.assertNotEqual(self.load("release.yml")["concurrency"]["group"], workflow["concurrency"]["group"])
        job = workflow["jobs"]["handoff"]
        self.assertIn("github.ref == 'refs/heads/master'", job["if"])
        self.assertEqual({"contents": "write", "actions": "write"}, job["permissions"])
        self.assertEqual("false", job["steps"][0]["with"]["persist-credentials"])
        self.assertEqual("python scripts/release-handoff.py", job["steps"][-1]["run"])
        self.assertIn("inputs.completed_run_id", job["steps"][-1]["env"]["COMPLETED_RUN_ID"])

    def test_recovery_cli_refuses_untrusted_event_or_branch_before_reads(self):
        for event, ref in (("push", "refs/heads/master"),
                           ("workflow_dispatch", "refs/heads/sjarrett/fixture")):
            with self.subTest(event=event, ref=ref), \
                    patch("sys.argv", ["manage-release.py", "recover", "--run-id", "2",
                         "--verification-run-id", "3", "--source-directory", "release-source"]), \
                    patch.dict(os.environ, GITHUB_EVENT_NAME=event, GITHUB_REF=ref), \
                    patch.object(release.subprocess, "check_output") as git, \
                    patch.object(release.Gh, "api") as api:
                with self.assertRaises(release.ReleaseError): release.main()
                git.assert_not_called()
                api.assert_not_called()

    def test_normal_modes_refuse_recovery_source_override_before_reads(self):
        for mode in ("prepare", "publish"):
            with self.subTest(mode=mode), \
                    patch("sys.argv", ["manage-release.py", mode, "--run-id", "1",
                                       "--source-directory", "release-source"]), \
                    patch.object(release.subprocess, "check_output") as git, \
                    patch.object(release.Gh, "api") as api:
                with self.assertRaises(release.ReleaseError): release.main()
                git.assert_not_called()
                api.assert_not_called()


if __name__ == "__main__":
    unittest.main()
