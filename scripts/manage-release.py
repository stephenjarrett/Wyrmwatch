"""Prepare verified master artifacts as a draft; publish only an approved matching tag.

Uses the runner's normal gh session. Downloaded artifacts are data, never executed.
Release writers share a non-cancelling concurrency group. Published releases are immutable.
"""
import argparse
import base64
import hashlib
import io
import json
import os
import re
import stat
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

MARKER = "wyrmwatch-release-receipt-v1"
CHECKS = {"build (windows-latest, win-x64)", "build (ubuntu-latest, linux-x64)"}
PACKAGES = {"package (windows-latest, win-x64)", "package (ubuntu-latest, linux-x64)"}
MAX_ASSET = 256 * 1024 * 1024
MAX_ARTIFACT = 512 * 1024 * 1024
HOLDS_FILE = Path(__file__).resolve().parents[1] / "docs/releases/publication-holds.json"


class ReleaseError(RuntimeError):
    pass


def require(condition, message):
    if not condition:
        raise ReleaseError(message)


def ensure_release_allowed(version):
    # Always use policy beside the trusted orchestration, never the older tag's
    # source checkout or receipt. A prior approval cannot override a later hold.
    def unique_object(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, "Duplicate key in publication hold policy")
            result[key] = value
        return result
    try:
        require(HOLDS_FILE.stat().st_size <= 64 * 1024, "Oversized publication hold policy")
        data = HOLDS_FILE.read_bytes()
        require(len(data) <= 64 * 1024, "Oversized publication hold policy")
        policy = json.loads(data.decode("utf-8"), object_pairs_hook=unique_object)
    except (OSError, UnicodeError, json.JSONDecodeError) as error:
        raise ReleaseError("Cannot read publication hold policy; all release writes are blocked") from error
    require(isinstance(policy, dict) and set(policy) == {"schema", "held_versions"}
            and type(policy["schema"]) is int and policy["schema"] == 1
            and isinstance(policy["held_versions"], dict), "Invalid publication hold policy")
    for held, entry in policy["held_versions"].items():
        require(re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", held)
                and isinstance(entry, dict) and set(entry) == {"reason", "superseded_by"}
                and isinstance(entry["reason"], str) and 0 < len(entry["reason"].strip()) <= 2000
                and isinstance(entry["superseded_by"], str)
                and re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", entry["superseded_by"]),
                "Invalid held-version entry")
        require(tuple(map(int, entry["superseded_by"].split("."))) > tuple(map(int, held.split("."))),
                "Held version must name a newer immutable candidate")
    hold = policy["held_versions"].get(version)
    if hold is not None:
        raise ReleaseError(f"v{version} is held: {hold['reason']} Use a new immutable v{hold['superseded_by']} candidate.")


def sha(data):
    return hashlib.sha256(data).hexdigest()


def expected_files(version, runtime=None):
    names = {
        "win-x64": {"Wyrmwatch-win-x64.zip", f"Wyrmwatch-{version}-win-x64-setup.exe"},
        "linux-x64": {"Wyrmwatch-linux-x64.tar.gz", f"Wyrmwatch-{version}-linux-amd64.deb"},
    }
    if tuple(map(int, version.split('.'))) >= (0, 2, 8):
        names['win-x64'] |= {'Wyrmwatch-update.json', 'Wyrmwatch-update.json.sig'}
    files = names[runtime] if runtime else set.union(*names.values())
    return files | {name + ".sha256" for name in files}


def verify_update_catalog(files, version, source, public_key=None):
    if tuple(map(int, version.split('.'))) < (0, 2, 8):
        return
    from cryptography.exceptions import InvalidSignature
    from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PublicKey
    try:
        content, signature = files['Wyrmwatch-update.json'], files['Wyrmwatch-update.json.sig']
        require(0 < len(content) <= 65536 and 0 < len(signature) <= 1024, 'Invalid signed catalog size')
        if public_key is None:
            public_key = base64.b64decode((Path(__file__).resolve().parents[1] /
                'src/Wyrmwatch.Desktop/Assets/UpdateSigning.pub').read_text().strip(), validate=True)
        Ed25519PublicKey.from_public_bytes(public_key).verify(base64.b64decode(signature.strip(), validate=True), content)
        catalog = json.loads(content)
        require(type(catalog) is dict and set(catalog) == {'Schema', 'Version', 'SourceCommit', 'Artifacts'}
                and type(catalog['Schema']) is int and catalog['Schema'] == 1
                and catalog['Version'] == version and catalog['SourceCommit'] == source,
                'Signed catalog does not match the approved version and source')
        names = {'Wyrmwatch-win-x64.zip', f'Wyrmwatch-{version}-win-x64-setup.exe'}
        require(type(catalog['Artifacts']) is list and len(catalog['Artifacts']) == 2,
                'Signed catalog must describe both exact Windows packages')
        require({item.get('Name') for item in catalog['Artifacts']} == names, 'Signed catalog package inventory mismatch')
        for item in catalog['Artifacts']:
            data = files[item['Name']]
            require(set(item) == {'Name', 'Bytes', 'Sha256'} and type(item['Bytes']) is int
                    and item['Bytes'] == len(data) and item['Sha256'] == sha(data),
                    'Signed catalog package bytes do not match the tested candidate')
    except (KeyError, ValueError, TypeError, OSError, InvalidSignature) as error:
        raise ReleaseError('Missing or invalid update signature; publication is blocked') from error


def unpack_artifact(blob, digest, expected):
    require(len(blob) <= MAX_ARTIFACT, "Artifact exceeds the size bound")
    require(digest == "sha256:" + sha(blob), "Artifact archive digest mismatch or missing digest")
    with zipfile.ZipFile(io.BytesIO(blob)) as archive:
        entries = archive.infolist()
        require(len(entries) == len(expected) and {entry.filename for entry in entries} == expected,
                "Artifact contains missing, duplicate or unexpected paths")
        require(sum(entry.file_size for entry in entries) <= MAX_ARTIFACT, "Expanded artifact too large")
        require(all(entry.file_size <= MAX_ASSET and not stat.S_ISLNK(entry.external_attr >> 16)
                    for entry in entries), "Oversized or linked artifact entry")
        files = {entry.filename: archive.read(entry) for entry in entries}
    for name, data in files.items():
        if not name.endswith(".sha256"):
            checksum = files[name + ".sha256"].decode("utf-8").strip()
            require(re.fullmatch(re.escape(sha(data)) + r"[ \t]+\*?" + re.escape(name), checksum),
                    f"Package checksum mismatch: {name}")
    return files


def receipt(body, repository, version):
    matches = re.findall(r"<!-- " + MARKER + r" (.*?) -->", body or "")
    require(len(matches) == 1, "Draft is not owned by this release workflow")
    result = json.loads(matches[0])
    require(result.get("repository") == repository and result.get("version") == version,
            "Draft ownership/version does not match")
    require(re.fullmatch(r"[0-9a-f]{40}", result.get("sha", "")), "Invalid receipt source revision")
    require(result.get("phase") in {"preparing", "ready", "published"}, "Invalid draft phase")
    require(set(result.get("assets", {})) == expected_files(version), "Invalid receipt asset inventory")
    for inventory in (result["assets"], result.get("previous_assets", {})):
        require(set(inventory) <= expected_files(version) and all(re.fullmatch(r"[0-9a-f]{64}", value)
                for value in inventory.values()), "Invalid receipt digest inventory")
    if "control_sha" in result:
        require(result["phase"] == "published" and re.fullmatch(r"[0-9a-f]{40}", result["control_sha"]),
                "Invalid verified orchestration receipt")
    return result


def validate_assets(release, metadata, complete=True):
    assets = release.get("assets", [])
    names = [asset["name"] for asset in assets]
    require(len(names) == len(set(names)), "Duplicate release asset")
    require(set(names) <= set(metadata["assets"]), "Unknown release asset; refuse to alter it")
    if complete:
        require(set(names) == set(metadata["assets"]), "Draft asset inventory is incomplete")
    for asset in assets:
        allowed = {metadata["assets"][asset["name"]]}
        if not complete:
            allowed.add(metadata.get("previous_assets", {}).get(asset["name"]))
        require(asset.get("digest") in {"sha256:" + value for value in allowed if value},
                f"Release asset changed or has no digest: {asset['name']}")


def release_body(notes, metadata):
    status = {"preparing": "Asset preparation is incomplete; publication is blocked.",
              "ready": "Verified draft ready. Publication requires the matching approved version tag.",
              "published": "Downloads verified against source CI artifacts and package checksums."}[metadata["phase"]]
    return (notes.rstrip() + "\n\n" + status + f"\n\nPrepared from `{metadata['sha']}` after "
            f"[master checks](https://github.com/{metadata['repository']}/actions/runs/{metadata['run_id']})."
            f"\n\n<!-- {MARKER} {json.dumps(metadata, sort_keys=True)} -->\n")


class Gh:
    def command(self, arguments, data=None):
        env = os.environ.copy()
        env.pop("GH_DEBUG", None)
        result = subprocess.run(["gh", *arguments], input=data, capture_output=True, env=env, check=False)
        require(result.returncode == 0, result.stderr.decode("utf-8", errors="replace").strip())
        return result.stdout

    def api(self, path, method="GET", payload=None):
        args = ["api", "--method", method, path]
        data = None
        if payload is not None:
            args += ["--input", "-"]
            data = json.dumps(payload).encode("utf-8")
        output = self.command(args, data)
        return json.loads(output) if output else None

    def download(self, path):
        return self.command(["api", "--method", "GET", path])

    def upload(self, repository, tag, path):
        self.command(["release", "upload", tag, str(path), "--repo", repository])


class Manager:
    def __init__(self, api, repository, version, head, notes, control_head=None):
        require(re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repository), "Invalid repository")
        require(re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version), "Invalid release version")
        require(re.fullmatch(r"[0-9a-f]{40}", head), "Invalid source revision")
        require(notes.strip(), "Release notes are required")
        self.api, self.repository, self.version, self.head, self.notes = api, repository, version, head, notes
        self.root = f"repos/{repository}"
        self.tag = "v" + version
        self.control_head = control_head or head
        require(re.fullmatch(r"[0-9a-f]{40}", self.control_head), "Invalid trusted orchestration revision")
        self.cover_control = False

    def package_title(self):
        return f"Package {self.tag} at {self.head}"

    def trusted_run(self, run, packages=False):
        branch = self.tag if packages else "master"
        path = ".github/workflows/release.yml" if packages else ".github/workflows/build.yml"
        source = run.get("head_sha") == self.head
        provenance = run.get("event") == "push" and run.get("head_branch") == branch and source
        if run.get("event") == "workflow_dispatch" and run.get("head_branch") == "master":
            if packages:
                provenance = (run.get("head_sha") == self.control_head
                              and run.get("display_title") == self.package_title())
            else:
                provenance = source
        return (provenance and run.get("path") == path
                and (run.get("head_repository") or {}).get("full_name") == self.repository)

    def ensure_release_allowed(self):
        ensure_release_allowed(self.version)

    def checked_run(self, run_id, packages=False):
        run = self.api.api(f"{self.root}/actions/runs/{int(run_id)}")
        require(self.trusted_run(run, packages),
                "Only exact source checks or pinned packages from trusted master are accepted")
        require(run["status"] == "completed", "Verification run is not complete")
        inventory = self.api.api(f"{self.root}/actions/runs/{int(run_id)}/jobs?per_page=100")
        jobs = inventory["jobs"]
        require(inventory["total_count"] == len(jobs) <= 100, "Incomplete verification job inventory")
        required = PACKAGES if packages else CHECKS
        matches = [job for job in jobs if job["name"] in required]
        require(len(matches) == 2 and {job["name"] for job in matches} == required
                and all(job["status"] == "completed" and job["conclusion"] == "success" for job in matches),
                "Both platform jobs must pass")
        # A historical tag push could fail in its publisher alone. No other
        # failed guard, pending rerun or failed dispatch may authorize a release.
        failed = [(job["name"], job.get("conclusion")) for job in jobs
                  if job.get("conclusion") not in {"success", "skipped"}]
        legacy = (packages and run["event"] == "push" and run["conclusion"] == "failure"
                  and failed == [("publish", "failure")])
        require((run["conclusion"] == "success" and not failed) or legacy,
                "Verification run or an additional guard failed")

    def current_master(self):
        require(self.api.api(f"{self.root}/branches/master")["commit"]["sha"] == self.head,
                "Master advanced; a newer successful run must prepare the draft")

    def find_release(self):
        # Include drafts with the normal authorized workflow token, without masking API errors as 404.
        results = self.api.api(f"{self.root}/releases?per_page=100")
        require(len(results) < 100, "Release listing requires pagination; refuse ambiguous lookup")
        matches = [release for release in results if release["tag_name"] == self.tag]
        # GitHub can return an untagged draft after a body-only readiness update.
        # Recover only our exact version's receipt, never an arbitrary user draft.
        for release in results:
            if not release.get("draft") or not re.fullmatch(r"untagged-[0-9a-f]+", release.get("tag_name", "")):
                continue
            body = release.get("body") or ""
            if MARKER not in body and release.get("name") != "Wyrmwatch " + self.tag:
                continue
            markers = re.findall(r"<!-- " + MARKER + r" (.*?) -->", body)
            if release.get("name") != "Wyrmwatch " + self.tag and len(markers) == 1:
                candidate = json.loads(markers[0])
                if candidate.get("repository") != self.repository or candidate.get("version") != self.version:
                    continue
            metadata = receipt(body, self.repository, self.version)
            require(release.get("target_commitish") == metadata["sha"], "Untagged draft target differs from receipt")
            matches.append(release)
        require(len(matches) <= 1, "Duplicate release tag")
        return matches[0] if matches else None

    def owned_draft(self, release_id, metadata):
        release = self.api.api(f"{self.root}/releases/{release_id}")
        actual = receipt(release.get("body"), self.repository, self.version)
        tag_matches = release["tag_name"] == self.tag or (
            re.fullmatch(r"untagged-[0-9a-f]+", release["tag_name"])
            and release.get("target_commitish") == metadata["sha"])
        require(release["draft"] and tag_matches and actual == metadata,
                "Draft state changed; refuse to mutate or publish")
        return release

    def tag_commit(self):
        ref = self.api.api(f"{self.root}/git/ref/tags/{self.tag}")["object"]
        for _ in range(4):
            if ref["type"] != "tag":
                break
            ref = self.api.api(f"{self.root}/git/tags/{ref['sha']}")["object"]
        require(ref["type"] == "commit", "Approved tag does not resolve to a commit")
        return ref["sha"]

    def approved_commit(self):
        require(self.tag_commit() == self.head, "Approved tag does not point at the tested commit")

    def prepare(self, run_id, _source_guard=None):
        self.ensure_release_allowed()
        def guard():
            self.ensure_release_allowed()
            if _source_guard is None:
                self.current_master()
            else:
                _source_guard()
                self.approved_commit()
        self.checked_run(run_id)
        guard()
        existing = self.find_release()
        if existing and not existing["draft"]:
            return "Version already published; bump the version for a new candidate"
        old = receipt(existing.get("body"), self.repository, self.version) if existing else None
        if old:
            validate_assets(existing, old, complete=old["phase"] != "preparing")
        refs = self.api.api(f"{self.root}/git/matching-refs/tags/{self.tag}")
        if any(ref["ref"] == "refs/tags/" + self.tag for ref in refs):
            approved = self.tag_commit()
            if approved != self.head:
                return f"{self.tag} already approved at {approved}; preserve its candidate and bump the version"
        artifacts = self.api.api(f"{self.root}/actions/runs/{int(run_id)}/artifacts?per_page=100")
        require(artifacts["total_count"] == len(artifacts["artifacts"]) <= 100, "Incomplete artifact inventory")
        files = {}
        for runtime in ("win-x64", "linux-x64"):
            matches = [item for item in artifacts["artifacts"] if item["name"] == "downloads-" + runtime]
            require(len(matches) == 1 and not matches[0]["expired"], "Missing/duplicate/expired platform artifact")
            artifact = matches[0]
            require(artifact["size_in_bytes"] <= MAX_ARTIFACT, "Artifact exceeds size bound")
            blob = self.api.download(f"{self.root}/actions/artifacts/{artifact['id']}/zip")
            files.update(unpack_artifact(blob, artifact.get("digest"), expected_files(self.version, runtime)))
        verify_update_catalog(files, self.version, self.head)
        hashes = {name: sha(data) for name, data in files.items()}
        if old and old["phase"] == "ready" and old["sha"] == self.head and old["assets"] == hashes \
                and existing["tag_name"] == self.tag:
            return "Matching draft already ready; no changes"
        previous = {asset["name"]: asset["digest"].removeprefix("sha256:")
                    for asset in existing.get("assets", [])} if existing else {}
        metadata = dict(repository=self.repository, version=self.version, sha=self.head, run_id=int(run_id),
                        phase="preparing", assets=hashes, previous_assets=previous)
        guard()
        values = dict(tag_name=self.tag, target_commitish=self.head, name="Wyrmwatch " + self.tag,
                      body=release_body(self.notes, metadata), draft=True, prerelease=False)
        if existing:
            self.owned_draft(existing["id"], old)
            release = self.api.api(f"{self.root}/releases/{existing['id']}", "PATCH", values)
        else:
            release = self.api.api(f"{self.root}/releases", "POST", values)
        with tempfile.TemporaryDirectory(prefix="wyrmwatch-release-") as directory:
            for name, data in sorted(files.items()):
                current = self.owned_draft(release["id"], metadata)
                validate_assets(current, metadata, complete=False)
                asset = next((asset for asset in current["assets"] if asset["name"] == name), None)
                if asset and asset["digest"] == "sha256:" + hashes[name]:
                    continue
                if asset:
                    self.api.api(f"{self.root}/releases/assets/{asset['id']}", "DELETE")
                path = Path(directory) / name
                path.write_bytes(data)
                self.owned_draft(release["id"], metadata)
                self.api.upload(self.repository, self.tag, path)
        current = self.owned_draft(release["id"], metadata)
        validate_assets(current, metadata)
        guard()
        metadata = dict(metadata, phase="ready", previous_assets={})
        self.api.api(f"{self.root}/releases/{release['id']}", "PATCH",
                     {"tag_name": self.tag, "target_commitish": self.head,
                      "draft": True, "body": release_body(self.notes, metadata)})
        confirmed = self.owned_draft(release["id"], metadata)
        require(confirmed["tag_name"] == self.tag, "GitHub did not preserve the ready draft's version tag")
        validate_assets(confirmed, metadata)
        guard()
        return f"Verified draft {release['id']} ready at {self.head}; approve its exact commit with {self.tag}"

    def publish(self, run_id, approved_tag, _before_publish=None):
        self.ensure_release_allowed()
        require(approved_tag == self.tag, "Approved tag must match the project version")
        self.checked_run(run_id, packages=True)
        self.approved_commit()
        release = self.find_release()
        require(release is not None, "Wait for the verified master draft before publishing this tag")
        metadata = receipt(release.get("body"), self.repository, self.version)
        require(metadata["sha"] == self.head, "Draft and approved tag have different source revisions")
        validate_assets(release, metadata)
        self.checked_run(metadata["run_id"])
        if not release["draft"]:
            require(metadata["phase"] == "published", "Unknown published release; refuse to alter it")
            return "Matching release already published; no changes"
        require(metadata["phase"] == "ready", "Draft is incomplete; refuse to publish")
        self.owned_draft(release["id"], metadata)
        if _before_publish is not None:
            _before_publish()
        self.ensure_release_allowed()
        metadata = dict(metadata, phase="published")
        if self.cover_control:
            metadata["control_sha"] = self.control_head
        published = self.api.api(f"{self.root}/releases/{release['id']}", "PATCH",
                                {"tag_name": self.tag, "target_commitish": self.head,
                                 "body": release_body(self.notes, metadata), "draft": False, "make_latest": "true"})
        require(not published["draft"] and published["tag_name"] == self.tag
                and receipt(published.get("body"), self.repository, self.version) == metadata,
                "GitHub did not confirm publication")
        validate_assets(published, metadata)
        return "Published verified " + self.tag + " from " + self.head

    def recover(self, run_id, approved_tag, verification_run_id, verified_head):
        self.ensure_release_allowed()
        # Recovery runs reviewed orchestration from current green master, but the
        # release source/assets remain pinned to the original approved tag.
        verifier = Manager(self.api, self.repository, self.version, verified_head, self.notes)
        verifier.checked_run(verification_run_id)
        verifier.current_master()
        return self.publish(run_id, approved_tag)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=("prepare", "publish", "recover"))
    parser.add_argument("--run-id", type=int, required=True)
    parser.add_argument("--verification-run-id", type=int)
    parser.add_argument("--source-directory", choices=("release-source",))
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    source = root / "release-source" if args.mode == "recover" else root
    if args.mode == "recover":
        require(args.source_directory == "release-source" and args.verification_run_id is not None,
                "Recovery requires its pinned source checkout and successful current master run")
        require(os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
                and os.environ.get("GITHUB_REF") == "refs/heads/master",
                "Recovery requires explicit dispatch from trusted master")
    else:
        require(args.source_directory is None and args.verification_run_id is None,
                "Source overrides are restricted to explicit approved-tag recovery")
    version = ET.parse(source / "Directory.Build.props").findtext("PropertyGroup/Version")
    require(version is not None and re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version), "Invalid project version")
    head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip()
    manager = Manager(Gh(), os.environ["GITHUB_REPOSITORY"], version, head,
                      (source / "docs/releases" / ("v" + version + ".md")).read_text(encoding="utf-8"))
    if args.mode == "prepare":
        require(os.environ.get("GITHUB_EVENT_NAME") == "workflow_run", "Draft preparation requires workflow_run")
        result = manager.prepare(args.run_id)
    elif args.mode == "publish":
        require(os.environ.get("GITHUB_EVENT_NAME") == "push" and os.environ.get("GITHUB_REF_TYPE") == "tag",
                "Public publication requires an explicitly pushed version tag")
        result = manager.publish(args.run_id, os.environ["GITHUB_REF_NAME"])
    else:
        verified_head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
        result = manager.recover(args.run_id, os.environ["SOURCE_TAG"], args.verification_run_id, verified_head)
    print(result)


if __name__ == "__main__":
    main()
