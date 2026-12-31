#!/bin/bash
# SPDX-License-Identifier: MIT
# Stückliste (SBOM, CycloneDX) aller Pakete: sbom.sh <ausgabedatei>
# Baut das Programm dafür je Plattform als Ordner in Temp.
set -euo pipefail
out=$(realpath -m "$1")
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
deps=()
for rid in win-x64 linux-x64 linux-arm64; do
    dotnet publish src/Windfang -c Release -r "$rid" --self-contained -p:PublishSingleFile=false -o "$work/$rid" >"$work/log" || { cat "$work/log" >&2; exit 1; }
    deps+=("$work/$rid/windfang.deps.json")
done
python3 packaging/sbom.py "$version" "${deps[@]}" >"$out"
