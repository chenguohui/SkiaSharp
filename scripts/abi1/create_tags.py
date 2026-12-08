#!/usr/bin/env python3
"""Create and push the release tags for a batch of SkiaSharp versions.

VERSION_MATRIX is the resolve job's version matrix JSON. The repository must be
checked out with full history and tags (the workflow does this); tags already
present on origin are verified and skipped, so reruns are idempotent.
"""

import json
import os
import subprocess
import sys

UPSTREAM = os.environ.get(
    "UPSTREAM", "https://github.com/mono/SkiaSharp.git"
).strip()


def run(args, check=True):
    result = subprocess.run(
        args,
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    if check and result.returncode != 0:
        sys.stderr.write(result.stderr)
        raise SystemExit(result.returncode)
    return result


def remote_tag(tag):
    # An annotated tag exposes a peeled ^{} ref; lightweight tags only expose
    # the direct ref. Try the peeled ref first so the comparison uses a commit.
    for peeled in (True, False):
        ref = f"refs/tags/{tag}^{{}}" if peeled else f"refs/tags/{tag}"
        output = run(["git", "ls-remote", "origin", ref]).stdout.split()
        if output:
            return output[0]
    return None


def local_tag(tag):
    result = run(
        ["git", "rev-parse", "-q", "--verify", f"refs/tags/{tag}^{{commit}}"],
        check=False,
    )
    return result.stdout.strip() or None


def main():
    raw = os.environ.get("VERSION_MATRIX", "{}")
    entries = json.loads(raw).get("include", [])
    if not entries:
        print("no versions in VERSION_MATRIX; nothing to tag")
        return

    for entry in entries:
        version = entry["version"]
        source = entry["source_commit"]
        tag = f"v{version}"

        existing = remote_tag(tag)
        if existing:
            if existing != source:
                print(f"::error::{tag} points to {existing}, expected {source}")
                raise SystemExit(1)
            print(f"{tag} already exists at {existing}")
            continue

        local = local_tag(tag)
        if local:
            if local != source:
                print(f"::error::local {tag} points to {local}, expected {source}")
                raise SystemExit(1)
            run(["git", "push", "origin", f"refs/tags/{tag}"])
            print(f"pushed existing {tag} -> {source}")
            continue

        # The fork's full clone usually has the commit. If not, fetch it from
        # the upstream repository WITHOUT --depth: pushing a tag whose commit
        # sits behind a shallow boundary fails with "shallow update not
        # allowed".
        run(["git", "fetch", "--no-tags", UPSTREAM, source])
        run(["git", "tag", tag, source])
        run(["git", "push", "origin", f"refs/tags/{tag}"])
        print(f"created {tag} -> {source}")


if __name__ == "__main__":
    main()
