#!/usr/bin/env bash
# Replaces the vendored public suffix list with today's and stamps the date PublicSuffixListTests reads.
set -euo pipefail
list="$(dirname "$0")/../src/Equibles.Core/Domains/public_suffix_list.dat"
fresh="$(mktemp)"
trap 'rm -f "$fresh"' EXIT
curl -fsSL https://publicsuffix.org/list/public_suffix_list.dat -o "$fresh"
grep -q '===BEGIN ICANN DOMAINS===' "$fresh"
grep -q '===END PRIVATE DOMAINS===' "$fresh"
{
    echo "// Copied on $(date -u +%F) by scripts/update-public-suffix-list.sh"
    cat "$fresh"
} > "$list"
