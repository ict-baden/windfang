#!/bin/bash
# SPDX-License-Identifier: MIT
# Baut das deb- und das rpm-Paket einer Architektur aus einem veröffentlichten Programm:
#   build.sh <x64|arm64> <ordner mit windfang> <ausgabeordner> [<version>]
# Das Programm ist eine Einzeldatei, die native Bibliothek von SQLite liegt daneben (-p:IncludeNativeLibrariesForSelfExtract=false): Als Dienst
# dürfte das Programm sie nicht aus seinem Zwischenspeicher laden, weil systemd ihn bei DynamicUser ohne Ausführrecht (noexec) einhängt.
# Ohne Version gilt die aus Directory.Build.props. nfpm wird in fester Fassung geladen und geprüft; ein eigenes mit NFPM=<programm>.
set -euo pipefail

nfpm_version=2.49.2
nfpm_x86_64=494554fc9105c0bcea5c5e8e6cb9b4ac155ff5b22f27501c9e9e8d8803ca1c15
nfpm_arm64=c8fbda66464c76d0dff238ac6edbca5d818c14b333a10611f7dd9a492b7cefde

if [ $# -lt 3 ]; then sed -n '3,4s/^# \?//p' "$0" >&2; exit 2; fi
name=$1
case "$name" in
    x64) ARCH=amd64 ;;
    arm64) ARCH=arm64 ;;
    *) echo "Unbekannte Architektur: $name" >&2; exit 2 ;;
esac
PROGRAM=$(realpath "$2")
mkdir -p "$3"
out=$(realpath "$3")
cd "$(dirname "$0")"
VERSION=${4:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' ../../Directory.Build.props)}
# Gleicher Stand, gleiche Pakete: Zeitangaben kommen vom Commit
SOURCE_DATE_EPOCH=${SOURCE_DATE_EPOCH:-$(git log -1 --format=%ct 2>/dev/null || date +%s)}
export ARCH PROGRAM VERSION SOURCE_DATE_EPOCH

for file in windfang libe_sqlite3.so LICENSE.txt THIRD-PARTY-NOTICES.txt; do
    if [ ! -f "$PROGRAM/$file" ]; then echo "Es fehlt: $PROGRAM/$file" >&2; exit 1; fi
done

if [ -z "${NFPM:-}" ]; then
    work=$(mktemp -d)
    trap 'rm -rf "$work"' EXIT
    case "$(uname -m)" in
        x86_64) machine=x86_64 sum=$nfpm_x86_64 ;;
        aarch64) machine=arm64 sum=$nfpm_arm64 ;;
        *) echo "Für $(uname -m) ist kein nfpm hinterlegt; bitte NFPM setzen." >&2; exit 1 ;;
    esac
    curl -fsSL --retry 3 -o "$work/nfpm.tar.gz" "https://github.com/goreleaser/nfpm/releases/download/v$nfpm_version/nfpm_${nfpm_version}_Linux_$machine.tar.gz"
    echo "$sum  $work/nfpm.tar.gz" | sha256sum --check --quiet
    tar -xzf "$work/nfpm.tar.gz" -C "$work" nfpm
    NFPM=$work/nfpm
fi

for kind in deb rpm; do
    "$NFPM" package --config nfpm.yaml --packager "$kind" --target "$out/windfang-linux-$name.$kind"
done
