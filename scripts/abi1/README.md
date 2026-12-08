# LoongArch ABI1.0 (lns8 / old-world) native assets

This directory builds ABI1.0 `libSkiaSharp.so` / `libHarfBuzzSharp.so` and
repacks them into the official `SkiaSharp.NativeAssets.Linux` packages for
the Loongnix Server 8.4 (lns8) feed.

## What "ABI1.0" means here

| Property | ABI1.0 / lns8 | ABI2.0 / LNS23 |
|---|---|---|
| ELF `e_flags` | `0x3`, `OBJ-v0` | `0x43`, `OBJ-v1` |
| Dynamic loader (OS) | `ld.so.1` | `ld-linux-loongarch-lp64d.so.1` |
| glibc | 2.28 | 2.36+ |
| Toolchain | Loongson LLVM fork | upstream LLVM/GCC |
| Code model | compiler default (preview build did not use `-mcmodel=large`) | normal |

The two ABIs are not interchangeable. LNS23 cannot run an ABI1.0 ELF even
though its glibc is newer. ABI1.0 does not need a musl variant; the official
`linux-musl-loongarch64` asset is left untouched in the repacked package.

## Files

- `native/linux-lns8/build.cake` — 3.x wrapper, copied into the target source
  tree; loads that tree's `scripts/cake/shared.cake` and calls its
  `native/linux/build.cake` with the lns8 sysroot, `-stdlib=libstdc++`,
  `lld`, and `ld.so.1`. HarfBuzzSharp is built out-of-tree with upstream
  `autogen.sh` + `make`.
- `native/linux-lns8/build-4x.cake` — 4.x wrapper. The Cake helpers moved to
  `scripts/infra/`, HarfBuzz 9.0+ has no autotools, and upstream uses
  `-stdlib=libc++`; this wrapper loads `scripts/infra/shared/shared.cake`
  and builds HarfBuzzSharp with upstream Meson. Because the lns8 sysroot has
  libc++ headers/libc++.a but no libc++abi (its libc++ is built against the
  libstdc++ C++ ABI), it also links the shared `libstdc++.so.6` for the ABI
  runtime. The workflow picks 3.x vs 4.x from the target tree
  (`scripts/infra/native/shared/native-shared.cake` exists only in 4.x).
- `verify-abi1-elf.sh` — static gate (OBJ-v0, ld.so.1, GLIBC <= 2.28,
  GLIBCXX <= 3.4.25, CXXABI <= 1.3.11, no `xvadd` 256-bit vectors).
- `repack-abi1.ps1` — replaces the `runtimes/linux-loongarch64/native/*`
  asset in an official nupkg and removes the invalidated signature.
- `resolve_versions.py` — resolves a version list (or the versions missing
  from the ABI1.0 feed) into the per-milestone build matrix, the per-native-
  HarfBuzz build matrix, and the per-version package/release matrix.
- `create_tags.py` — idempotently creates and pushes all `v<version>` tags in
  one job (verifies existing tags, fetches missing commits without `--depth`
  because pushing a tag behind a shallow boundary is rejected).
- `.github/workflows/loongarch-abi1.yml` — version-list matrix, package,
  push, release.

## Build image

The native build runs in
`ghcr.io/chenguohui/dotnet-buildtools-prereqs-docker:azurelinux-3.0-llvm-22.1.8-cross-loongarch64-lns8-skiasharp`,
published from `chenguohui/dotnet-buildtools-prereqs-docker`. It is an
additive tag over the slim LoongArch lns8 toolchain image and adds:

- autotools, ninja, python3, git, curl, ragel, gtk-doc and gettext for the
  Skia/HarfBuzz build;
- fontconfig/freetype/expat in `/crossrootfs/loongarch64`;
- `llvm-strip` (host GNU binutils cannot parse LoongArch ELF);
- `/etc/skia-env` with `TOOLCHAIN_ARCH`, `SYSROOT_PATH`, `SYSROOT_ROOT` and
  `GCC_LIB_DIR`.

The linux-x64 .NET SDK is deliberately not in the image: the workflow installs
the version from the target source's `global.json` inside the container. Meson
is installed the same way by `build-4x.cake` (the image has `python3`,
`ensurepip`, `ninja` and `llvm-strip`).

## Version mapping

The workflow resolves each SkiaSharp version from its release tag (falling
back to the nupkg nuspec), then reads that source tree's `scripts/VERSIONS.txt`
for the Skia milestone and the coupled HarfBuzzSharp version. The ABI1.0 ELF
therefore matches the managed package's C API; nothing is built from the
fork's `main`.

| SkiaSharp line | HarfBuzzSharp | native HarfBuzz | HarfBuzz build |
|---|---|---|---|
| 3.119.4 | 8.3.1.5 | 8.3.1 | autotools |
| 4.148.0 | 14.2.0 | 14.2.0 | Meson |
| 4.150.x-4.154.x | 14.2.1.x | 14.2.1 | Meson |
| 4.155.x-4.157.x | 14.4.0.x | 14.4.0 | Meson |
| 4.158.x-4.159.x | 15.0.0.x | 15.0.0 | Meson |

## Build variants and batching

- `lns8` — fontconfig-enabled SkiaSharp.
- `lns8nodeps` — `skia_use_fontconfig=false` SkiaSharp (`NoDependencies`).
- HarfBuzzSharp is compiled once per native version from
  `third_party/externals/harfbuzz`, not from Skia's GN target (mono/SkiaSharp#2117).
  Its debug build is stripped to roughly 1.5 MB.
- Skia m148+ ships LASX (256-bit vector) kernels. For ABI1.0 they are compiled
  empty and their runtime dispatch calls are removed; `HWCAP_LOONGARCH_LSX`/
  `LASX` are defined as 0 because the glibc 2.28 sysroot headers do not define
  them. This keeps the library baseline LoongArch (the static gate rejects
  `xvadd`).

Native jobs are deduplicated: every stable version in one Skia milestone has
`libSkiaSharp increment = 0`, so a single build (from the highest requested
patch) covers all patch releases of that milestone. HarfBuzz is built once per
native version. Packages and GitHub Releases are still produced per SkiaSharp
version.

The workflow accepts:

- `versions` — a comma/space separated version list (preview/rc versions are
  ignored);
- `milestones` — an optional comma-separated milestone filter (e.g.
  `m148,m150`). Use it to process a large batch in smaller groups under the
  Actions concurrency limit;
- `version` — a single version when `versions` is empty;
- `auto_sync=true` — select stable versions `>= min_version` whose
  `SkiaSharp.NativeAssets.Linux`, `NoDependencies`, or `HarfBuzzSharp`
  package is missing from the ABI1.0 feed.

For the full 4.x backfill: dispatch with `auto_sync=true`,
`min_version=4.148.0`. For later releases, the same dispatch picks up only the
new versions.

```bash
# Dry run for a subset (no feed push, no releases)
gh workflow run loongarch-abi1.yml --repo chenguohui/SkiaSharp --ref loongarch-ci \
  -f versions=4.148.0,4.150.7,4.159.0 -f publish=false -f create_release=false

# Full 4.x backfill (builds per milestone, packages and releases per version)
gh workflow run loongarch-abi1.yml --repo chenguohui/SkiaSharp --ref loongarch-ci \
  -f auto_sync=true -f min_version=4.148.0 -f publish=true -f create_release=true

# Large batches: dispatch one milestone group at a time and wait for it to
# finish. GitHub keeps only one running and one pending run per concurrency
# group, so dispatching several runs at once cancels the earlier pending ones.
# The fork sees about 12 concurrent jobs; smaller runs finish sooner and
# isolate package/release failures.
#
# Use explicit versions to re-make an existing version (the push overwrites
# the feed package where the feed permits it); use auto_sync + milestones for
# new versions that are missing from the feed.
gh workflow run loongarch-abi1.yml --repo chenguohui/SkiaSharp --ref loongarch-ci \
  -f versions="$G1" -f publish=true -f create_release=true
gh run watch <run-id> --exit-status
gh workflow run loongarch-abi1.yml --repo chenguohui/SkiaSharp --ref loongarch-ci \
  -f versions="$G2" -f publish=true -f create_release=true
# ... repeat for G3 and G4
```

Same-day upstream releases (for example 4.158.2 and 4.159.1) can be
dispatched together with `-f versions=4.158.2,4.159.1`: the build matrix
dedupes by milestone, and packages/releases are still produced per version.

## Release

Tag `v<version>` (e.g. `v3.119.4`) points at the official source commit. The
`prepare-tags` job verifies the tags and pushes any missing ones (idempotent:
existing tags are checked against the source commit; mismatches fail the job).
The GitHub Actions token cannot push tags whose commits include
`.github/workflows/*` (it has no `workflows` permission). The prepare-tags
checkout uses the `RELEASE_TOKEN` secret: create a fine-grained PAT for this
repository with Contents and Workflows read/write (or a classic PAT with `repo`
+ `workflow`) and store it as `RELEASE_TOKEN`. Without the secret, push the
stable tags with a user SSH key before running a release batch; the job then
only verifies them. The per-version release matrix creates one GitHub Release
per version in `chenguohui/SkiaSharp`, titled
`SkiaSharp <version> — LoongArch ABI1.0 (lns8)`, containing the nupkgs plus the
build/ELF/package report.

When `publish=true`, each per-version package job pushes its three nupkgs to
the ABI1.0 feed directly, with up to six attempts per package. This avoids a
single serial job pushing ~8 GB and timing out. The push deliberately does
not use `--skip-duplicate`: re-making a version is expected to overwrite the
existing feed package where the feed permits it. If the feed rejects the
overwrite, the job fails and the run must be adjusted. The release job
likewise retries `gh release create/edit/upload` up to five times; release
assets are uploaded with `--clobber`. Tags are verified before the releases.

## Caveats

- The build image downloads `fontconfig`/`freetype`/`expat` RPMs from
  `pkg.loongnix.cn` at image build time (in the prereqs repository). If that
  host is unreachable from CI, pre-bake the RPMs into a local image.
- The published package is unsigned because modifying the asset invalidates
  the official NuGet signature. Confirm with the feed owner if signing is
  required.
- Consumers must use package source mapping: the same package ID/version also
  exists on nuget.org (ABI2.0). Without mapping, NuGet may pick nuget.org.
