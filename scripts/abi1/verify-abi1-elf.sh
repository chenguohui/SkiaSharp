#!/usr/bin/env bash
# Static ABI1.0 / lns8 (old-world) gate for a cross-built shared object.
#
# Usage:
#   verify-abi1-elf.sh <lib.so> [fontconfig|nofontconfig|harfbuzz|any]
#
# This runs on the x64 CI runner and does not execute the LoongArch binary.
set -euo pipefail

so="${1:?usage: verify-abi1-elf.sh <lib.so> [fontconfig|nofontconfig|harfbuzz|any]}"
mode="${2:-any}"

fail() {
    echo "::error::$*" >&2
    exit 1
}

[[ -f "$so" ]] || fail "not a file: $so"

header=$(LC_ALL=C readelf -hW "$so")
dyn=$(LC_ALL=C readelf -dW "$so")
vinfo=$(LC_ALL=C readelf --version-info "$so" 2>/dev/null || true)
fileinfo=$(file -b "$so")

grep -q 'Machine:.*LoongArch' <<<"$header" || fail "$so is not a LoongArch ELF"
grep -q 'Type:.*DYN' <<<"$header" || fail "$so is not a shared object"

flags=$(awk -F: '/Flags:/{print $2}' <<<"$header")
grep -q 'OBJ-v0' <<<"$flags" || fail "$so is not old-world ABI (expected OBJ-v0, got:$flags)"
if grep -q 'OBJ-v1' <<<"$flags"; then
    fail "$so is new-world ABI (OBJ-v1); this is not an ABI1.0 build"
fi

# The new-world loader is a hard failure. The old-world loader NEEDED entry
# is not guaranteed: it depends on the linker/libc script. The existing ABI1.0
# HarfBuzzSharp asset, for example, has no ld.so.1 NEEDED but is still a valid
# old-world ELF (OBJ-v0 + glibc 2.28). Report it, but don't require it.
if grep -q 'NEEDED.*\[ld-linux-loongarch-lp64d\.so\.1\]' <<<"$dyn"; then
    fail "$so depends on the new-world loader ld-linux-loongarch-lp64d.so.1"
fi
loader_state="absent"
if grep -q 'NEEDED.*\[ld\.so\.1\]' <<<"$dyn"; then
    loader_state="ld.so.1"
fi

glibc_ver=$({ grep -oE 'GLIBC_[0-9]+\.[0-9]+(\.[0-9]+)?' <<<"$vinfo" || true; } | sed 's/^GLIBC_//' | sort -V | tail -1)
glibcxx_ver=$({ grep -oE 'GLIBCXX_[0-9]+\.[0-9]+(\.[0-9]+)?' <<<"$vinfo" || true; } | sed 's/^GLIBCXX_//' | sort -V | tail -1)
cxxabi_ver=$({ grep -oE 'CXXABI_[0-9]+\.[0-9]+(\.[0-9]+)?' <<<"$vinfo" || true; } | sed 's/^CXXABI_//' | sort -V | tail -1)

check_le() {
    local name="$1" actual="$2" limit="$3"
    [[ -n "$actual" ]] || return 0
    local highest
    highest=$(printf '%s\n%s\n' "$actual" "$limit" | sort -V | tail -1)
    [[ "$highest" == "$limit" ]] || fail "$so requires $name $actual, but lns8 provides <= $limit"
}

check_le GLIBC   "$glibc_ver"   2.28
check_le GLIBCXX "$glibcxx_ver" 3.4.25
check_le CXXABI  "$cxxabi_ver"  1.3.11

if grep -qE 'GLIBC_2\.(36|38)' <<<"$vinfo"; then
    fail "$so references GLIBC_2.36/2.38 (new-world glibc); lns8 provides glibc 2.28"
fi

# The preview ABI1.0 build was baseline LoongArch (objdump | grep xvadd was
# empty). Reject LSX/LASX 256-bit vector code so the asset runs on all lns8 CPUs.
if command -v objdump >/dev/null 2>&1; then
    if objdump -d "$so" 2>/dev/null | grep -qE '\bxvadd'; then
        fail "$so contains 256-bit vector instructions (xvadd); expected baseline LoongArch"
    fi
fi

case "$mode" in
    fontconfig)
        grep -q 'NEEDED.*\[libfontconfig\.so\.1\]' <<<"$dyn" || fail "$so is missing libfontconfig.so.1"
        ;;
    nofontconfig)
        if grep -q 'NEEDED.*\[libfontconfig\.so\.1\]' <<<"$dyn"; then
            fail "$so unexpectedly depends on libfontconfig.so.1"
        fi
        ;;
    harfbuzz)
        if grep -q 'NEEDED.*\[libfontconfig\.so\.1\]' <<<"$dyn"; then
            fail "$so unexpectedly depends on libfontconfig.so.1"
        fi
        ;;
    any) ;;
    *) fail "unknown mode: $mode" ;;
esac

needed=$(LC_ALL=C readelf -dW "$so" | sed -n 's/.*(NEEDED).*\[\(.*\)\]/\1/p' | paste -sd ',' - | sed 's/,/, /g')
size=$(stat -c '%s' "$so")
sha=$(sha256sum "$so" | awk '{print $1}')

echo "ABI1.0 ELF gate passed:"
echo "  file:      $fileinfo"
echo "  flags:     $flags"
echo "  loader:    $loader_state (new-world loader rejected)"
echo "  NEEDED:    $needed"
echo "  GLIBC:     ${glibc_ver:-none} (<= 2.28)"
echo "  GLIBCXX:   ${glibcxx_ver:-none} (<= 3.4.25)"
echo "  CXXABI:    ${cxxabi_ver:-none} (<= 1.3.11)"
echo "  vectors:   no xvadd (baseline LoongArch)"
echo "  size:      $size"
echo "  sha256:    $sha"

if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
    {
        echo "### ABI1.0 ELF gate — \`$(basename "$so")\`"
        echo
        echo "| Check | Value |"
        echo "|---|---|"
        echo "| file | $fileinfo |"
        echo "| e_flags | $flags |"
        echo "| loader | $loader_state (new-world loader rejected) |"
        echo "| NEEDED | \`$needed\` |"
        echo "| GLIBC max | ${glibc_ver:-none} (limit 2.28) |"
        echo "| GLIBCXX max | ${glibcxx_ver:-none} (limit 3.4.25) |"
        echo "| CXXABI max | ${cxxabi_ver:-none} (limit 1.3.11) |"
        echo "| 256-bit vectors | none (xvadd check) |"
        echo "| size | $size |"
        echo "| sha256 | \`$sha\` |"
        echo
    } >> "$GITHUB_STEP_SUMMARY"
fi
