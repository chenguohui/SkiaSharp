// LoongArch ABI1.0 (lns8, old-world) cross build for SkiaSharp 4.x.
//
// This file is copied into the *target source tree* (e.g. release/4.159.0) as
// native/linux-lns8/build.cake. It loads the target tree's Cake helpers and
// calls the target tree's native/linux/build.cake, so the GN arguments stay
// version-specific while the lns8 toolchain plumbing lives here.
//
// 4.x differences handled here:
//   - the Cake helpers moved to scripts/infra/ (the 3.x
//     scripts/cake/shared.cake path no longer exists);
//   - HarfBuzz 9.0.0 dropped autotools, so HarfBuzzSharp is built with Meson;
//   - upstream native/linux/build.cake uses -stdlib=libc++. The lns8 sysroot
//     ships libc++ headers and libc++.a but no libc++abi.a/libunwind.a; its
//     libc++ is built against the libstdc++ C++ ABI. Keep libc++ (m159 uses
//     C++20 library facilities) and link the shared libstdc++.so.6 for the
//     ABI runtime; GLIBCXX stays within the ABI1.0 gate.
//
// HarfBuzzSharp is NOT built with Skia's GN "HarfBuzzSharp" target: that target
// produces a tiny/invalid ELF (mono/SkiaSharp#2117). We build the upstream
// HarfBuzz source from third_party/externals/harfbuzz and copy
// libharfbuzz.so.0.<soname> as libHarfBuzzSharp.so.
//
// The environment comes from /etc/skia-env in the
// azurelinux-3.0-llvm-22.1.8-cross-loongarch64-lns8-skiasharp prereqs image:
//   TOOLCHAIN_ARCH / TOOLCHAIN_ARCH_TARGET, SYSROOT_PATH, SYSROOT_ROOT,
//   GCC_LIB_DIR.

DirectoryPath ROOT_PATH = MakeAbsolute(Directory("../.."));
DirectoryPath SKIA_PATH = MakeAbsolute(ROOT_PATH.Combine("externals/skia"));
DirectoryPath OUTPUT_PATH = MakeAbsolute(ROOT_PATH.Combine("output/native"));

#load "../../scripts/infra/shared/shared.cake"

string TOOLCHAIN_ARCH = Argument("toolchainArch", EnvironmentVariable("TOOLCHAIN_ARCH"));
string TOOLCHAIN_ARCH_TARGET = Argument("toolchainArchTarget", EnvironmentVariable("TOOLCHAIN_ARCH_TARGET"));
string SYSROOT_PATH = Argument("sysrootPath", EnvironmentVariable("SYSROOT_PATH"));
string SYSROOT_ROOT = Argument("sysrootRoot", EnvironmentVariable("SYSROOT_ROOT"));
string GCC_LIB_DIR = Argument("gccLibDir", EnvironmentVariable("GCC_LIB_DIR"));

if (string.IsNullOrEmpty(TOOLCHAIN_ARCH))
    TOOLCHAIN_ARCH = "loongarch64-linux-gnu";
if (string.IsNullOrEmpty(TOOLCHAIN_ARCH_TARGET))
    TOOLCHAIN_ARCH_TARGET = "loongarch64-linux-gnu";

if (string.IsNullOrEmpty(SYSROOT_PATH))
    throw new Exception("FATAL: SYSROOT_PATH is not set. Source /etc/skia-env first.");
if (string.IsNullOrEmpty(SYSROOT_ROOT))
    throw new Exception("FATAL: SYSROOT_ROOT is not set. Source /etc/skia-env first.");
if (string.IsNullOrEmpty(GCC_LIB_DIR))
    throw new Exception("FATAL: GCC_LIB_DIR is not set. Source /etc/skia-env first.");

string VARIANT = string.IsNullOrEmpty(BUILD_VARIANT) ? "lns8" : BUILD_VARIANT.Trim();

Information("LoongArch ABI1.0 / lns8 toolchain (SkiaSharp 4.x):");
Information($"    Arch:       {TOOLCHAIN_ARCH}");
Information($"    Target:     {TOOLCHAIN_ARCH_TARGET}");
Information($"    Sysroot:    {SYSROOT_ROOT}");
Information($"    GCC libs:   {GCC_LIB_DIR}");

if (BUILD_ARCH.Length == 0)
    BUILD_ARCH = new [] { "loongarch64" };

string GetGnArgs(string arch)
{
    // Old-world ABI: ld.so.1 and the lns8 sysroot. The preview ABI1.0 build did
    // not use -mcmodel=large; leave the compiler at its default code model.
    // No -no-integrated-as: the sysroot's usr/bin contains target binaries, so
    // the host clang/lld integrated assembler is used instead.
    //
    // The 4.x target adds -stdlib=libc++ to extra_cflags/extra_ldflags. The
    // lns8 sysroot's libc++ is built against the libstdc++ C++ ABI and has no
    // libc++abi, so link the shared libstdc++.so.6 for operator new/__cxa_*/
    // std::bad_*. --no-as-needed keeps the dependency in the ELF; the GCC 8.3
    // libstdc++ stays within the ABI1.0 GLIBCXX/CXXABI limits.
    var target = $"'--target={TOOLCHAIN_ARCH_TARGET}'";
    var sysroot = $"'--sysroot={SYSROOT_ROOT}'";
    var linker = "'-fuse-ld=lld'";
    var dynamicLinker = "'-Wl,-dynamic-linker,/lib64/ld.so.1'";

    var bin =
        $"'-B{SYSROOT_PATH}/lib/', " +
        $"'-B{SYSROOT_PATH}/lib64/', " +
        $"'-B{GCC_LIB_DIR}/' ";
    var libs =
        $"'-L{SYSROOT_PATH}/lib/', " +
        $"'-L{SYSROOT_PATH}/lib64/', " +
        $"'-L{SYSROOT_PATH}/lib/{TOOLCHAIN_ARCH}/', " +
        $"'-L{GCC_LIB_DIR}/' ";
    var stdlibAbi =
        "'-Wl,--no-as-needed', " +
        "'-l:libstdc++.so.6', " +
        "'-Wl,--as-needed' ";

    // Skia m148+ reads HWCAP_LOONGARCH_LSX/LASX in SkCpu.cpp, but the lns8
    // glibc 2.28 headers do not define those macros. Define them as 0: the
    // ABI1.0 build must stay baseline and must not select LSX/LASX kernels
    // (the static ELF gate rejects 256-bit xvadd instructions).
    var featureDefines = "'-DHWCAP_LOONGARCH_LSX=0', '-DHWCAP_LOONGARCH_LASX=0'";

    return
        $"extra_asmflags+=[ {target}, {sysroot} ] " +
        $"extra_cflags+=[ {target}, {sysroot}, {featureDefines} ] " +
        $"extra_ldflags+=[ {target}, {sysroot}, {bin}, {libs}, {dynamicLinker}, {linker}, {stdlibAbi} ] " +
        ADDITIONAL_GN_ARGS;
}

void StripIfExists(FilePath file)
{
    if (!FileExists(file))
        return;

    // GNU binutils cannot parse LoongArch ELF, so prefer llvm-strip. The slim
    // -skiasharp image installs it at /usr/bin; the full image ships it under
    // /usr/local/bin.
    var stripExe =
        FileExists("/usr/local/bin/llvm-strip") ? "/usr/local/bin/llvm-strip" :
        FileExists("/usr/bin/llvm-strip") ? "/usr/bin/llvm-strip" :
        "strip";
    var exitCode = StartProcess(stripExe, new ProcessSettings {
        Arguments = new ProcessArgumentBuilder()
            .Append("--strip-unneeded")
            .Append(file.FullPath),
    });
    if (exitCode != 0)
        throw new Exception($"Failed to strip {file}");
}

string MesonQuote(string value) => "'" + value.Replace("'", "\\'") + "'";

string MesonArray(IEnumerable<string> values) =>
    "[" + string.Join(", ", values.Select(MesonQuote)) + "]";

Task("libSkiaSharp")
    .WithCriteria(IsRunningOnLinux())
    .Does(() =>
{
    foreach (var arch in BUILD_ARCH) {
        RunCake("../linux/build.cake", "libSkiaSharp", new Dictionary<string, string> {
            { "arch", arch },
            { "gnArgs", GetGnArgs(arch) },
        });

        StripIfExists(OUTPUT_PATH.CombineWithFilePath($"{VARIANT}/{arch}/libSkiaSharp.so"));
    }
});

Task("libHarfBuzzSharp")
    .WithCriteria(IsRunningOnLinux())
    .Does(() =>
{
    foreach (var arch in BUILD_ARCH) {
        var harfbuzzPath = SKIA_PATH.Combine("third_party/externals/harfbuzz");

        // The SkiaSharp build's git-sync-deps normally fetches this. If the
        // HarfBuzz task runs by itself, make sure the source is present.
        if (!DirectoryExists(harfbuzzPath)) {
            RunCake("../linux/build.cake", "git-sync-deps");
        }

        if (!DirectoryExists(harfbuzzPath))
            throw new Exception($"HarfBuzz source not found: {harfbuzzPath}");

        var outDir = OUTPUT_PATH.Combine($"{VARIANT}/{arch}");
        EnsureDirectoryExists(outDir);

        var mesonCArgs = new List<string> {
            "-O2", "-fPIC",
            $"-I{SYSROOT_PATH}/include",
            $"-I{SYSROOT_PATH}/include/{TOOLCHAIN_ARCH}",
        };
        var mesonCppArgs = new List<string>(mesonCArgs) {
            "-stdlib=libstdc++",
            $"-I{SYSROOT_PATH}/include/c++/current",
            $"-I{SYSROOT_PATH}/include/c++/current/{TOOLCHAIN_ARCH}",
        };
        var mesonLinkArgs = new List<string> {
            "-fuse-ld=lld",
            "-Wl,-dynamic-linker,/lib64/ld.so.1",
            $"-B{SYSROOT_PATH}/lib",
            $"-B{SYSROOT_PATH}/lib64",
            $"-B{GCC_LIB_DIR}",
            $"-L{SYSROOT_PATH}/lib",
            $"-L{SYSROOT_PATH}/lib64",
            $"-L{SYSROOT_PATH}/lib/{TOOLCHAIN_ARCH}",
            $"-L{GCC_LIB_DIR}",
        };

        var crossFile =
            "[binaries]\n" +
            "c = '/tmp/lns8-cc'\n" +
            "cpp = '/tmp/lns8-cxx'\n" +
            "pkg-config = 'pkg-config'\n" +
            "\n[host_machine]\n" +
            "system = 'linux'\n" +
            "cpu_family = 'loongarch64'\n" +
            "cpu = 'loongarch64'\n" +
            "endian = 'little'\n" +
            "\n[properties]\n" +
            "needs_exe_wrapper = true\n" +
            "\n[built-in options]\n" +
            $"c_args = {MesonArray(mesonCArgs)}\n" +
            $"cpp_args = {MesonArray(mesonCppArgs)}\n" +
            $"c_link_args = {MesonArray(mesonLinkArgs)}\n" +
            $"cpp_link_args = {MesonArray(mesonLinkArgs)}\n";

        var script =
            "set -e\n" +
            // libtool is gone with autotools; these wrappers carry the target,
            // sysroot and GCC install dir for every compiler invocation.
            "cat > /tmp/lns8-cc <<'EOF'\n" +
            "#!/bin/sh\n" +
            "exec clang --target=" + TOOLCHAIN_ARCH_TARGET +
            " --sysroot=" + SYSROOT_ROOT +
            " --gcc-install-dir=" + GCC_LIB_DIR + " \"$@\"\n" +
            "EOF\n" +
            "cat > /tmp/lns8-cxx <<'EOF'\n" +
            "#!/bin/sh\n" +
            "exec clang++ --target=" + TOOLCHAIN_ARCH_TARGET +
            " --sysroot=" + SYSROOT_ROOT +
            " --gcc-install-dir=" + GCC_LIB_DIR + " \"$@\"\n" +
            "EOF\n" +
            "chmod +x /tmp/lns8-cc /tmp/lns8-cxx\n" +
            "cat > /tmp/lns8-cross.txt <<'EOF'\n" +
            crossFile +
            "EOF\n" +
            // Meson is not baked into the slim -skiasharp image (same policy as
            // the .NET SDK); install it once per build container.
            "if ! command -v meson >/dev/null 2>&1; then\n" +
            "  python3 -m ensurepip --upgrade >/dev/null 2>&1 || true\n" +
            "  python3 -m pip install --no-cache-dir --quiet --break-system-packages 'meson>=1.0'\n" +
            "fi\n" +
            "command -v ninja >/dev/null 2>&1 || { echo 'ninja is missing from the build image' >&2; exit 1; }\n" +
            "pkg-config --exists freetype2 || { echo 'freetype2.pc not found; the -skiasharp image is missing freetype in the lns8 sysroot' >&2; exit 1; }\n" +
            "rm -rf build-lns8\n" +
            "meson setup build-lns8 --cross-file /tmp/lns8-cross.txt " +
            "--buildtype=release --default-library=shared " +
            "-Dglib=disabled -Dgobject=disabled -Dcairo=disabled -Dicu=disabled " +
            "-Dgraphite2=disabled -Dfreetype=enabled -Dtests=disabled -Ddocs=disabled " +
            "-Dintrospection=disabled -Dutilities=disabled -Dbenchmark=disabled " +
            "-Dchafa=disabled -Dpng=disabled -Dzlib=disabled " +
            "-Draster=disabled -Dvector=disabled -Dgpu=disabled -Dgpu_demo=disabled\n" +
            "ninja -C build-lns8\n" +
            "HB_SO=$(ls build-lns8/src/libharfbuzz.so.0.* | head -1)\n" +
            "STRIP=$(command -v llvm-strip || command -v strip)\n" +
            "\"$STRIP\" --strip-unneeded \"$HB_SO\"\n" +
            "mkdir -p \"$HBS_OUT\"\n" +
            "cp \"$HB_SO\" \"$HBS_OUT/libHarfBuzzSharp.so\"\n";

        var extraPkgConfigPath =
            $"{SYSROOT_PATH}/lib/pkgconfig:" +
            $"{SYSROOT_PATH}/lib64/pkgconfig:" +
            $"{SYSROOT_PATH}/share/pkgconfig";
        var pkgConfigPath = EnvironmentVariable("PKG_CONFIG_PATH") ?? "";
        var pkgConfigSysroot = EnvironmentVariable("PKG_CONFIG_SYSROOT_DIR") ?? "";
        if (string.IsNullOrEmpty(pkgConfigSysroot))
            pkgConfigSysroot = SYSROOT_ROOT;
        pkgConfigPath = string.IsNullOrEmpty(pkgConfigPath)
            ? extraPkgConfigPath
            : extraPkgConfigPath + ":" + pkgConfigPath;

        var env = new Dictionary<string, string> {
            { "PKG_CONFIG_PATH", pkgConfigPath },
            { "PKG_CONFIG_SYSROOT_DIR", pkgConfigSysroot },
            { "HBS_OUT", outDir.FullPath },
        };

        var exitCode = StartProcess("bash", new ProcessSettings {
            WorkingDirectory = harfbuzzPath,
            Arguments = new ProcessArgumentBuilder()
                .Append("-euo").Append("pipefail").Append("-c").AppendQuoted(script),
            EnvironmentVariables = env,
        });
        if (exitCode != 0)
            throw new Exception($"HarfBuzz build failed for {arch}");

        var hbOut = outDir.CombineWithFilePath("libHarfBuzzSharp.so");
        if (!FileExists(hbOut))
            throw new Exception($"HarfBuzz output not found: {hbOut}");
    }
});

Task("Default")
    .IsDependentOn("libSkiaSharp")
    .IsDependentOn("libHarfBuzzSharp");

RunTarget(TARGET);
