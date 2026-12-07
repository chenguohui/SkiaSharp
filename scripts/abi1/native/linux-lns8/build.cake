// LoongArch ABI1.0 (lns8, old-world) cross build.
//
// This file is copied into the *target source tree* (e.g. release/3.119.4) as
// native/linux-lns8/build.cake. It loads the target tree's Cake helpers and
// calls the target tree's native/linux/build.cake, so the GN arguments stay
// version-specific while the lns8 toolchain plumbing lives here.
//
// HarfBuzzSharp is NOT built with Skia's GN "HarfBuzzSharp" target: that target
// produces a tiny/invalid ELF (mono/SkiaSharp#2117). The existing ABI1.0 feed
// packages were built from the upstream HarfBuzz autotools build, so we do the
// same here and copy libharfbuzz.so.0.<soname> as libHarfBuzzSharp.so.
//
// The environment comes from /etc/skia-env in the
// azurelinux-3.0-llvm-22.1.8-cross-loongarch64-lns8-skiasharp prereqs image:
//   TOOLCHAIN_ARCH / TOOLCHAIN_ARCH_TARGET, SYSROOT_PATH, SYSROOT_ROOT,
//   GCC_LIB_DIR.

DirectoryPath ROOT_PATH = MakeAbsolute(Directory("../.."));
DirectoryPath SKIA_PATH = MakeAbsolute(ROOT_PATH.Combine("externals/skia"));
DirectoryPath OUTPUT_PATH = MakeAbsolute(ROOT_PATH.Combine("output/native"));

#load "../../scripts/cake/shared.cake"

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

Information("LoongArch ABI1.0 / lns8 toolchain:");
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
    var target = $"'--target={TOOLCHAIN_ARCH_TARGET}'";
    var sysroot = $"'--sysroot={SYSROOT_ROOT}'";
    var stdlib = "'-stdlib=libstdc++'";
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
    var includes =
        $"'-I{SYSROOT_PATH}/include/', " +
        $"'-I{SYSROOT_PATH}/include/{TOOLCHAIN_ARCH}/', " +
        $"'-I{SYSROOT_PATH}/include/c++/current/', " +
        $"'-I{SYSROOT_PATH}/include/c++/current/{TOOLCHAIN_ARCH}/' ";

    return
        $"extra_asmflags+=[ {target}, {sysroot} ] " +
        $"extra_cflags+=[ {target}, {sysroot}, {stdlib}, {includes} ] " +
        $"extra_ldflags+=[ {target}, {sysroot}, {stdlib}, {bin}, {libs}, {dynamicLinker}, {linker} ] " +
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

        var common = $"--target={TOOLCHAIN_ARCH_TARGET} --sysroot={SYSROOT_ROOT} -O2 -fPIC";
        var includePaths =
            $"-I{SYSROOT_PATH}/include " +
            $"-I{SYSROOT_PATH}/include/{TOOLCHAIN_ARCH} " +
            $"-I{SYSROOT_PATH}/include/c++/current " +
            $"-I{SYSROOT_PATH}/include/c++/current/{TOOLCHAIN_ARCH}";
        var libPaths =
            $"-B{SYSROOT_PATH}/lib -B{SYSROOT_PATH}/lib64 -B{GCC_LIB_DIR} " +
            $"-L{SYSROOT_PATH}/lib -L{SYSROOT_PATH}/lib64 " +
            $"-L{SYSROOT_PATH}/lib/{TOOLCHAIN_ARCH} -L{GCC_LIB_DIR}";
        var cflags = $"{common} {includePaths} {libPaths}";
        var cxxflags = $"{cflags} -stdlib=libstdc++";
        var ldflags = $"{common} -stdlib=libstdc++ -fuse-ld=lld " +
            $"--gcc-install-dir={GCC_LIB_DIR} " +
            $"-Wl,-dynamic-linker,/lib64/ld.so.1 {libPaths}";

        var outDir = OUTPUT_PATH.Combine($"{VARIANT}/{arch}");
        EnsureDirectoryExists(outDir);

        var script =
            "set -e\n" +
            // libtool sometimes drops --gcc-install-dir from LDFLAGS; make the
            // compiler driver itself carry the GCC install dir so the CRT
            // (crtbeginS.o/crtendS.o) is found.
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
            // HarfBuzz 8.3.1 has no --with-fontconfig/--disable-introspection
            // options; --with-gobject=no is enough to skip introspection.
            "./autogen.sh --host='" + TOOLCHAIN_ARCH_TARGET + "' " +
            "--disable-gtk-doc " +
            "--with-glib=no --with-gobject=no --with-cairo=no --with-icu=no " +
            "--with-graphite2=no --with-freetype=yes\n" +
            "make -j\"$(nproc)\"\n" +
            "HB_SO=$(ls src/.libs/libharfbuzz.so.0.* | head -1)\n" +
            "STRIP=$(command -v llvm-strip || command -v strip)\n" +
            "\"$STRIP\" --strip-unneeded \"$HB_SO\"\n" +
            "mkdir -p \"$HBS_OUT\"\n" +
            "cp \"$HB_SO\" \"$HBS_OUT/libHarfBuzzSharp.so\"\n";

        var env = new Dictionary<string, string> {
            { "CC", "/tmp/lns8-cc" },
            { "CXX", "/tmp/lns8-cxx" },
            { "CFLAGS", cflags },
            { "CXXFLAGS", cxxflags },
            { "LDFLAGS", ldflags },
            { "PKG_CONFIG_PATH", EnvironmentVariable("PKG_CONFIG_PATH") ?? "" },
            { "PKG_CONFIG_SYSROOT_DIR", EnvironmentVariable("PKG_CONFIG_SYSROOT_DIR") ?? "" },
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
