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

- `native/linux-lns8/build.cake` — copied into the target source tree;
  loads that tree's `scripts/cake/shared.cake` and calls its
  `native/linux/build.cake` with the lns8 sysroot, `-stdlib=libstdc++`,
  `lld`, and `ld.so.1`. SkiaSharp is built with GN; HarfBuzzSharp is built
  out-of-tree with upstream `autogen.sh` + `make` because Skia's
  `HarfBuzzSharp` GN target produces an invalid/small ELF
  (mono/SkiaSharp#2117). Both `.so`s are stripped.
- `verify-abi1-elf.sh` — static gate (OBJ-v0, ld.so.1, GLIBC <= 2.28,
  GLIBCXX <= 3.4.25, CXXABI <= 1.3.11, no `xvadd` 256-bit vectors).
- `repack-abi1.ps1` — replaces the `runtimes/linux-loongarch64/native/*`
  asset in an official nupkg and removes the invalidated signature.
- `.github/workflows/loongarch-abi1.yml` — build matrix, package, push, release.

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
the version from the target source's `global.json` inside the container.

## Version mapping (3.119.4)

| Package | Version |
|---|---|
| `SkiaSharp.NativeAssets.Linux` | 3.119.4 |
| `SkiaSharp.NativeAssets.Linux.NoDependencies` | 3.119.4 |
| `HarfBuzzSharp.NativeAssets.Linux` | 8.3.1.5 (native HarfBuzz 8.3.1, SONAME `libharfbuzz.so.0`) |

The workflow resolves the SkiaSharp source commit from the official nupkg's
nuspec (`repository commit`), so the ABI1.0 ELF matches the managed package's
C API. It does not build from the fork's `main`.

## Build variants

- `lns8` — fontconfig-enabled SkiaSharp + HarfBuzzSharp.
- `lns8nodeps` — `skia_use_fontconfig=false` SkiaSharp (`NoDependencies`).

The two variants run as parallel matrix jobs. The regular job builds
`libSkiaSharp.so` and `libHarfBuzzSharp.so`; the nodeps job builds only
`libSkiaSharp.so`. HarfBuzzSharp comes from the upstream HarfBuzz autotools
build (`third_party/externals/harfbuzz`), not Skia's GN target; its 40 MB
debug build is stripped to roughly 1.5 MB.

## Release

Tag `v<version>` (e.g. `v3.119.4`) points at the official source commit. The
GitHub Release in `chenguohui/SkiaSharp` is titled
`SkiaSharp <version> — LoongArch ABI1.0 (lns8)` and includes the nupkgs plus
the build/ELF/package report.

## Caveats

- The build image downloads `fontconfig`/`freetype`/`expat` RPMs from
  `pkg.loongnix.cn` at image build time (in the prereqs repository). If that
  host is unreachable from CI, pre-bake the RPMs into a local image.
- The published package is unsigned because modifying the asset invalidates
  the official NuGet signature. Confirm with the feed owner if signing is
  required.
- Consumers must use package source mapping: the same package ID/version also
  exists on nuget.org (ABI2.0). Without mapping, NuGet may pick nuget.org.
