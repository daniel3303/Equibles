#!/usr/bin/env bash
# Replaces the vendored public suffix list with today's and stamps the date PublicSuffixListTests reads.
# A list that is incomplete or damaged leaves the stored copy as it is.
set -euo pipefail
list="$(dirname "$0")/../src/Equibles.Core/Domains/public_suffix_list.dat"
fresh="$(mktemp)"
trap 'rm -f "$fresh"' EXIT
curl -fsSL "${PUBLIC_SUFFIX_LIST_URL:-https://publicsuffix.org/list/public_suffix_list.dat}" -o "$fresh"
# The checks PublicSuffixList.Read makes. Bytes above ASCII are letters of names not yet in punycode.
LC_ALL=C awk '
    BEGIN { split("BEGIN ICANN,END ICANN,BEGIN PRIVATE,END PRIVATE", marks, ",") }
    function refuse(why) {
        print "The new public suffix list is damaged: " why > "/dev/stderr"
        refused = 1
        exit 1
    }
    { sub(/[ \t\r]+$/, "") }
    /^\/\/ ===/ {
        passed++
        if (passed > 4 || $0 != "// ===" marks[passed] " DOMAINS===") refuse("line " NR " is out of place")
        if (passed % 2 == 0 && rules == 0) refuse("the part that ends on line " NR " is empty")
        rules = 0
        next
    }
    /^$/ || /^\/\// { next }
    passed % 2 == 0 || !/^(!|\*\.)?[^][ -,.\/:-@\\^_`{-~]+(\.[^][ -,.\/:-@\\^_`{-~]+)*$/ {
        refuse("line " NR " is no rule of a part")
    }
    { rules++ }
    END { if (!refused && passed != 4) refuse("it ends early") }
' "$fresh"
{
    echo "// Copied on $(date -u +%F) by scripts/update-public-suffix-list.sh"
    cat "$fresh"
} > "$list"
