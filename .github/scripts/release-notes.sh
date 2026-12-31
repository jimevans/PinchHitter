#!/usr/bin/env bash
# Writes the section of the changelog for a version to standard output, without its heading.
# Fails if there is no such section, or if it is empty.
# Usage: release-notes.sh <version> [<changelog>]
set -euo pipefail

version="${1:?A version is required}"
changelog="${2:-CHANGELOG.md}"

# Headings are not recognized within code blocks, where the same characters can be a comment.
notes="$(awk -v version="$version" '
    /^```/ { in_code = !in_code }
    !in_code && $1 == "##" { in_section = ($2 "" == version ""); next }
    in_section { print }
' "$changelog")"

if [[ -z "${notes//[[:space:]]/}" ]]; then
    echo "$changelog has no release notes for version $version. Add them in a section with the heading '## $version'." >&2
    exit 1
fi

printf '%s\n' "$notes"
