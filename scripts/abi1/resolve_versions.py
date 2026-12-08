#!/usr/bin/env python3
"""Resolve SkiaSharp versions into GitHub Actions matrices for the LoongArch ABI1.0 workflow.

Inputs (environment):
  VERSIONS         comma/space separated version list (takes precedence)
  VERSION          single version when VERSIONS is empty
  SOURCE_COMMIT    optional source commit for a single version
  AUTO_SYNC        "true" to select stable versions missing from the ABI1.0 feed
  MIN_VERSION      minimum version for AUTO_SYNC (default 4.148.0)
  MILESTONES       optional comma-separated milestone filter (e.g. m148,m150)
  PUBLISH          pass-through output
  CREATE_RELEASE   pass-through output

Outputs (written to $GITHUB_OUTPUT and stdout):
  build_matrix     JSON {"include":[ ... ]} for the per-milestone Skia build matrix
  harfbuzz_matrix  JSON {"include":[ ... ]} for the per-native-HarfBuzz build matrix
  version_matrix   JSON {"include":[ ... ]} for the per-version package/release matrices
  versions         space separated resolved versions
  has_work         "true" when at least one version was resolved
  publish          pass-through
  create_release   pass-through
"""

import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.error
import urllib.request
import zipfile

NUGET_BASE = "https://api.nuget.org/v3-flatcontainer"
FEED_BASE = "https://nuget.loongnix.cn/v3/package"
SOURCE_REPO = os.environ.get(
    "SOURCE_REPO", "https://github.com/mono/SkiaSharp.git"
).strip()
DEFAULT_MIN_VERSION = "4.148.0"
STABLE_RE = re.compile(r"^\d+\.\d+\.\d+$")
COMMIT_RE = re.compile(r'commit="([0-9a-f]{40})"')


def log(message):
    print(message, flush=True)


def warning(message):
    log(f"::warning::{message}")


def fail(message):
    log(f"::error::{message}")
    sys.exit(1)


def env(name, default=""):
    return (os.environ.get(name) or default).strip()


def version_key(version):
    return tuple(int(part) for part in version.split("."))


def emit_output(name, value):
    value = str(value)
    if "\n" in value:
        fail(f"output {name} contains a newline")
    log(f"{name}={value}")
    path = os.environ.get("GITHUB_OUTPUT")
    if path:
        with open(path, "a", encoding="utf-8") as handle:
            handle.write(f"{name}={value}\n")


def http_json(url, timeout=60):
    request = urllib.request.Request(url, headers={"User-Agent": "skiasharp-abi1-ci"})
    with urllib.request.urlopen(request, timeout=timeout) as response:
        return json.loads(response.read().decode("utf-8"))


def nuget_versions(package_id):
    return set(http_json(f"{NUGET_BASE}/{package_id.lower()}/index.json").get("versions", []))


def feed_versions(package_id):
    return set(http_json(f"{FEED_BASE}/{package_id.lower()}/index.json").get("versions", []))


def parse_version_list(raw):
    if not raw:
        return []
    raw = re.sub(r"[\[\]\"'`,]", " ", raw)
    versions = []
    seen = set()
    for token in raw.split():
        if not STABLE_RE.match(token):
            warning(f"ignoring non-stable version '{token}'")
            continue
        if token not in seen:
            seen.add(token)
            versions.append(token)
    return sorted(versions, key=version_key)


def parse_milestone_list(raw):
    if not raw:
        return set()
    milestones = set()
    for token in re.split(r"[\s,]+", raw.strip()):
        if not token:
            continue
        match = re.fullmatch(r"[mM]?(\d+)", token)
        if match:
            milestones.add(f"m{int(match.group(1))}")
        else:
            warning(f"ignoring invalid milestone '{token}'")
    return milestones


def parse_targets(raw):
    """Split a VERSIONS value into (auto, versions, milestones).

    Accepts explicit versions (4.148.0,4.150.7), milestones (m148,m150), and
    the `auto` sentinel in one comma/space separated string.
    """
    if not raw:
        return False, [], set()
    auto = False
    versions = []
    milestones = set()
    raw = re.sub(r"[\[\]\"'`,]", " ", raw)
    for token in raw.split():
        lower = token.lower()
        if lower == "auto":
            auto = True
        elif re.fullmatch(r"[mM](\d+)", token):
            milestones.add(f"m{int(token[1:])}")
        elif STABLE_RE.match(token):
            if token not in versions:
                versions.append(token)
        else:
            warning(f"ignoring unknown target '{token}'")
    return auto, sorted(versions, key=version_key), milestones


def git(args, cwd=None):
    result = subprocess.run(
        ["git"] + args,
        cwd=cwd,
        check=True,
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    return result.stdout


def git_fetch(repo_dir, ref):
    git(["fetch", "--no-tags", "--depth=1", "origin", ref], cwd=repo_dir)


def ls_remote_tag(repo_url, tag):
    output = git(["ls-remote", "--tags", repo_url, f"refs/tags/{tag}"])
    peeled = None
    direct = None
    for line in output.splitlines():
        sha, ref = line.split(maxsplit=1)
        if ref == f"refs/tags/{tag}^{{}}":
            peeled = sha
        elif ref == f"refs/tags/{tag}":
            direct = sha
    return peeled or direct


def nupkg_source_commit(version, timeout=180):
    url = (
        f"{NUGET_BASE}/skiasharp.nativeassets.linux/{version}/"
        f"skiasharp.nativeassets.linux.{version}.nupkg"
    )
    log(f"  falling back to the nupkg nuspec for {version}")
    request = urllib.request.Request(url, headers={"User-Agent": "skiasharp-abi1-ci"})
    with urllib.request.urlopen(request, timeout=timeout) as response:
        data = response.read()
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        nuspec = next(
            name for name in archive.namelist() if name.lower().endswith(".nuspec")
        )
        text = archive.read(nuspec).decode("utf-8", "replace")
    match = COMMIT_RE.search(text)
    return match.group(1) if match else None


def read_source_file(repo_dir, commit, path):
    return git(["show", f"{commit}:{path}"], cwd=repo_dir)


def versions_field(text, name, key):
    for line in text.splitlines():
        parts = line.split()
        if len(parts) >= 3 and parts[0] == name and parts[1] == key:
            return parts[2]
    return None


def resolve_one(repo_dir, version, source_commit_input):
    if source_commit_input:
        git_fetch(repo_dir, source_commit_input)
        commit = git(["rev-parse", "FETCH_HEAD^{commit}"], cwd=repo_dir).strip()
    else:
        commit = ls_remote_tag(SOURCE_REPO, f"v{version}")
        if commit:
            git_fetch(repo_dir, f"refs/tags/v{version}")
        else:
            try:
                git_fetch(repo_dir, f"release/{version}")
                commit = git(["rev-parse", "FETCH_HEAD^{commit}"], cwd=repo_dir).strip()
            except subprocess.CalledProcessError:
                commit = nupkg_source_commit(version)
                if not commit:
                    fail(f"could not resolve a source commit for {version}")
                git_fetch(repo_dir, commit)

    commit = git(["rev-parse", f"{commit}^{{commit}}"], cwd=repo_dir).strip()

    versions_text = read_source_file(repo_dir, commit, "scripts/VERSIONS.txt")
    global_json = json.loads(read_source_file(repo_dir, commit, "global.json"))

    milestone = versions_field(versions_text, "libSkiaSharp", "milestone")
    increment = versions_field(versions_text, "libSkiaSharp", "increment")
    soname = versions_field(versions_text, "libSkiaSharp", "soname")
    harfbuzz_package = versions_field(
        versions_text, "HarfBuzzSharp.NativeAssets.Linux", "nuget"
    )
    harfbuzz_native = versions_field(versions_text, "harfbuzz", "release")
    sdk = (global_json.get("sdk") or {}).get("version")

    missing = [
        name
        for name, value in [
            ("libSkiaSharp milestone", milestone),
            ("libSkiaSharp increment", increment),
            ("libSkiaSharp soname", soname),
            ("HarfBuzzSharp.NativeAssets.Linux", harfbuzz_package),
            ("harfbuzz release", harfbuzz_native),
            ("global.json sdk.version", sdk),
        ]
        if not value
    ]
    if missing:
        fail(f"{version} ({commit}): missing {', '.join(missing)}")

    return {
        "version": version,
        "source_commit": commit,
        "milestone": f"m{int(milestone)}",
        "soname": soname,
        "harfbuzz_package": harfbuzz_package,
        "harfbuzz_native": harfbuzz_native,
        "dotnet_sdk_version": sdk,
    }


def stable_candidates(min_version):
    nuget_skia = nuget_versions("skiasharp")
    nuget_skia_native = nuget_versions("skiasharp.nativeassets.linux")
    nuget_nodeps = nuget_versions("skiasharp.nativeassets.linux.nodependencies")

    minimum = version_key(min_version)
    candidates = sorted(
        (
            version
            for version in nuget_skia
            if STABLE_RE.match(version) and version_key(version) >= minimum
        ),
        key=version_key,
    )
    return [
        version
        for version in candidates
        if version in nuget_skia_native and version in nuget_nodeps
    ]


def auto_sync_candidates(min_version, skia_versions, nodeps_versions):
    candidates = stable_candidates(min_version)
    missing = [
        version
        for version in candidates
        if version not in skia_versions or version not in nodeps_versions
    ]
    return candidates, missing


def github_release_versions(repo, token):
    if not repo or not token:
        warning("GITHUB_REPOSITORY/GH_TOKEN not set; skipping release detection")
        return set()
    url = f"https://api.github.com/repos/{repo}/releases?per_page=100"
    request = urllib.request.Request(
        url,
        headers={
            "User-Agent": "skiasharp-abi1-ci",
            "Accept": "application/vnd.github+json",
            "Authorization": f"Bearer {token}",
        },
    )
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            data = json.loads(response.read().decode("utf-8"))
    except (urllib.error.URLError, TimeoutError) as error:
        warning(f"could not list GitHub releases: {error}")
        return set()
    return {
        item["tag_name"][1:] if item["tag_name"].startswith("v") else item["tag_name"]
        for item in data
        if item.get("tag_name")
    }


def main():
    raw_targets = env("VERSIONS")
    target_auto, explicit_versions, target_milestones = parse_targets(raw_targets)
    single_version = env("VERSION")
    source_commit_input = env("SOURCE_COMMIT")
    auto_sync = target_auto or env("AUTO_SYNC").lower() == "true"
    min_version = env("MIN_VERSION", DEFAULT_MIN_VERSION)
    selected_milestones = target_milestones | parse_milestone_list(env("MILESTONES"))
    publish = env("PUBLISH", "false")
    create_release = env("CREATE_RELEASE", "false")

    if target_auto and explicit_versions:
        fail("VERSIONS cannot mix 'auto' with explicit versions")
    if not STABLE_RE.match(min_version):
        fail(f"invalid MIN_VERSION='{min_version}'")

    auto_sync_missing = set()
    if explicit_versions:
        requested = explicit_versions
        log(f"explicit versions: {' '.join(requested)}")
    elif auto_sync:
        log(f"auto sync: stable versions >= {min_version} missing from the ABI1.0 feed")
        try:
            feed_skia = feed_versions("skiasharp.nativeassets.linux")
            feed_nodeps = feed_versions("skiasharp.nativeassets.linux.nodependencies")
        except (urllib.error.URLError, TimeoutError) as error:
            fail(f"could not query the ABI1.0 feed: {error}")
        candidates, missing = auto_sync_candidates(min_version, feed_skia, feed_nodeps)
        if not candidates:
            warning(f"no stable SkiaSharp versions >= {min_version} found on nuget.org")
        auto_sync_missing = set(missing)
        # In release mode also select versions whose GitHub Release is missing,
        # so one `auto` run can finish a batch whose feed packages already exist.
        if create_release == "true":
            existing_releases = github_release_versions(
                env("GITHUB_REPOSITORY"),
                env("GH_TOKEN") or env("GITHUB_TOKEN"),
            )
            if existing_releases:
                missing_releases = [
                    version for version in candidates if version not in existing_releases
                ]
                auto_sync_missing |= set(missing_releases)
                log(
                    "missing releases: "
                    + (
                        " ".join(missing_releases)
                        if missing_releases
                        else "(none)"
                    )
                )
        # Resolve every candidate so HarfBuzz-only gaps are detected too; filter
        # down to the actual work after the metadata is known.
        requested = candidates
        log(f"auto sync candidates: {' '.join(candidates) if candidates else '(none)'}")
        log(f"SkiaSharp gaps: {' '.join(sorted(missing, key=version_key)) if missing else '(none)'}")
    elif selected_milestones:
        # Milestone groups select every stable version of those milestones, not
        # just the feed-missing ones, so a group can be re-made/released.
        log(
            "milestone groups: "
            f"{','.join(sorted(selected_milestones))} "
            f"(all stable versions >= {min_version})"
        )
        requested = stable_candidates(min_version)
        if not requested:
            warning(f"no stable SkiaSharp versions >= {min_version} found on nuget.org")
        log(f"milestone candidates: {' '.join(requested) if requested else '(none)'}")
    elif single_version:
        if not STABLE_RE.match(single_version):
            fail(f"VERSION='{single_version}' is not a stable version")
        requested = [single_version]
    else:
        fail("no targets requested: set VERSIONS to versions, m<num> milestones, or auto")

    if source_commit_input and len(requested) > 1:
        fail("SOURCE_COMMIT can only be used with a single version")

    if not requested:
        emit_output("build_matrix", json.dumps({"include": []}, separators=(",", ":")))
        emit_output("harfbuzz_matrix", json.dumps({"include": []}, separators=(",", ":")))
        emit_output("version_matrix", json.dumps({"include": []}, separators=(",", ":")))
        emit_output("versions", "")
        emit_output("has_work", "false")
        emit_output("publish", publish)
        emit_output("create_release", create_release)
        log("nothing to do")
        return

    repo_dir = tempfile.mkdtemp(prefix="abi1-resolve-")
    try:
        git(["init", "-q", repo_dir])
        git(["remote", "add", "origin", SOURCE_REPO], cwd=repo_dir)

        resolved = []
        for version in requested:
            log(f"resolving {version}")
            try:
                resolved.append(resolve_one(repo_dir, version, source_commit_input))
            except subprocess.CalledProcessError as error:
                stderr = (error.stderr or "").strip()
                fail(f"{version}: git failed: {stderr or error}")

        if auto_sync:
            try:
                feed_harfbuzz = feed_versions("harfbuzzsharp.nativeassets.linux")
            except (urllib.error.URLError, TimeoutError) as error:
                fail(f"could not query the ABI1.0 HarfBuzz feed: {error}")
            resolved = [
                item
                for item in resolved
                if item["version"] in auto_sync_missing
                or item["harfbuzz_package"] not in feed_harfbuzz
            ]
            log(
                "missing from feed: "
                + (" ".join(item["version"] for item in resolved) if resolved else "(none)")
            )

        if selected_milestones:
            before = len(resolved)
            resolved = [
                item for item in resolved if item["milestone"] in selected_milestones
            ]
            log(
                "milestone filter "
                f"{','.join(sorted(selected_milestones))}: "
                f"{len(resolved)} of {before} versions"
            )
            if not resolved:
                warning("no versions match the MILESTONES filter")

        if not resolved:
            emit_output("build_matrix", json.dumps({"include": []}, separators=(",", ":")))
            emit_output("harfbuzz_matrix", json.dumps({"include": []}, separators=(",", ":")))
            emit_output("version_matrix", json.dumps({"include": []}, separators=(",", ":")))
            emit_output("versions", "")
            emit_output("has_work", "false")
            emit_output("publish", publish)
            emit_output("create_release", create_release)
            log("nothing to do")
            return

        by_milestone = {}
        for item in resolved:
            by_milestone.setdefault(item["milestone"], []).append(item)

        build_entries = []
        for milestone in sorted(by_milestone, key=lambda value: int(value[1:])):
            latest = max(by_milestone[milestone], key=lambda item: version_key(item["version"]))
            for variant, verify_args, gn_args in [
                ("lns8", "--verifyIncluded=fontconfig", ""),
                (
                    "lns8nodeps",
                    "--verifyExcluded=fontconfig",
                    "--gnArgs=skia_use_fontconfig=false",
                ),
            ]:
                build_entries.append(
                    {
                        "milestone": milestone,
                        "build_version": latest["version"],
                        "source_commit": latest["source_commit"],
                        "soname": latest["soname"],
                        "dotnet_sdk_version": latest["dotnet_sdk_version"],
                        "variant": variant,
                        "target": "libSkiaSharp",
                        "verify_args": verify_args,
                        "gn_args": gn_args,
                        "artifact": f"abi1-{milestone}-{variant}",
                    }
                )

        by_harfbuzz = {}
        for item in resolved:
            by_harfbuzz.setdefault(item["harfbuzz_native"], []).append(item)

        harfbuzz_entries = []
        for harfbuzz_native in sorted(by_harfbuzz, key=version_key):
            latest = max(
                by_harfbuzz[harfbuzz_native], key=lambda item: version_key(item["version"])
            )
            harfbuzz_entries.append(
                {
                    "harfbuzz_native": harfbuzz_native,
                    "build_version": latest["version"],
                    "source_commit": latest["source_commit"],
                    "dotnet_sdk_version": latest["dotnet_sdk_version"],
                    "artifact": f"abi1-hb-{harfbuzz_native}",
                }
            )

        version_entries = []
        for item in resolved:
            milestone_latest = max(
                by_milestone[item["milestone"]],
                key=lambda candidate: version_key(candidate["version"]),
            )
            version_entries.append(
                {
                    "version": item["version"],
                    "source_commit": item["source_commit"],
                    "milestone": item["milestone"],
                    "build_version": milestone_latest["version"],
                    "harfbuzz_native": item["harfbuzz_native"],
                    "harfbuzz_package": item["harfbuzz_package"],
                    "dotnet_sdk_version": item["dotnet_sdk_version"],
                }
            )

        log("")
        log("milestone builds:")
        for entry in build_entries:
            log(
                "  {milestone} {variant}: build {build_version} ({source_commit})".format(
                    **entry
                )
            )
        log("harfbuzz builds:")
        for entry in harfbuzz_entries:
            log(
                "  {harfbuzz_native}: build {build_version} ({source_commit})".format(
                    **entry
                )
            )
        log("versions:")
        for entry in version_entries:
            log(
                "  {version}: {milestone}, HarfBuzzSharp {harfbuzz_package} "
                "(native {harfbuzz_native})".format(**entry)
            )

        emit_output(
            "build_matrix", json.dumps({"include": build_entries}, separators=(",", ":"))
        )
        emit_output(
            "harfbuzz_matrix",
            json.dumps({"include": harfbuzz_entries}, separators=(",", ":")),
        )
        emit_output(
            "version_matrix",
            json.dumps({"include": version_entries}, separators=(",", ":")),
        )
        emit_output("versions", " ".join(item["version"] for item in resolved))
        emit_output("has_work", "true")
        emit_output("publish", publish)
        emit_output("create_release", create_release)
    finally:
        shutil.rmtree(repo_dir, ignore_errors=True)


if __name__ == "__main__":
    try:
        main()
    except (urllib.error.URLError, TimeoutError) as error:
        fail(f"network error: {error}")
