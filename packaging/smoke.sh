#!/bin/bash
# SPDX-License-Identifier: MIT
# Kurzprüfung eines gebauten Servers: startet, wird bereit und liefert die eingebettete Oberfläche in allen Sprachen.
#   smoke.sh <programm>            startet das Programm mit einem Datenordner in Temp auf 127.0.0.1
#   smoke.sh --url <adresse>       prüft einen Server, der schon läuft (Container)
set -euo pipefail
dir=$(mktemp -d)
pid=
# shellcheck disable=SC2329 # läuft über trap
finish() {
    if [ -n "$pid" ]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
    rm -rf "$dir"
}
trap finish EXIT

if [ "$1" = --url ]; then
    url=$2
else
    url=http://127.0.0.1:${SMOKE_PORT:-9391}
    "$1" --version
    data=$dir/data
    if command -v cygpath >/dev/null; then data=$(cygpath -w "$data"); fi
    "$1" --data "$data" --urls "$url" >"$dir/log" 2>&1 &
    pid=$!
fi

for _ in $(seq 60); do
    if curl -fs "$url/health/ready" >/dev/null; then ready=1; break; fi
    if [ -n "$pid" ] && ! kill -0 "$pid" 2>/dev/null; then break; fi
    sleep 1
done
if [ -z "${ready:-}" ]; then echo "FEHLER: Der Server wird nicht bereit." >&2; cat "$dir/log" >&2 2>/dev/null || true; exit 1; fi

expect() { # expect <pfad> <text>
    if ! curl -fsS "$url$1" >"$dir/answer" || ! grep -qF -- "$2" "$dir/answer"; then echo "FEHLER: $1 enthält nicht: $2" >&2; exit 1; fi
}
expect /api/v1/info '"setupRequired":true'
expect / '<html'
expect /ui/app.js 'SPDX-License-Identifier'
expect /i18n/index.json '"ui"'
for language in en de es fr zh-Hans; do expect "/i18n/ui.$language.json" '"ui.nav.overview"'; done
echo "Kurzprüfung bestanden: $url"
