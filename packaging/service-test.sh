#!/bin/bash
# SPDX-License-Identifier: MIT
# Richtet den Server aus dem Archiv in einem Container mit systemd als Dienst ein, auf allen Wegen aus docs/installation.md, und wartet, bis er läuft.
#   service-test.sh <abbild> <archiv>      z. B. service-test.sh debian:13 publish/windfang-linux-x64.tar.gz
# Abbilder: Debian, Ubuntu, Fedora und Verwandte. Braucht podman; anderer Aufruf mit PODMAN="sudo podman".
set -euo pipefail

if [ $# -ne 2 ]; then sed -n '3,5s/^# \?//p' "$0" >&2; exit 2; fi
image=$1 archive=$(realpath "$2")
read -ra podman <<<"${PODMAN:-podman}"
name=${NAME:-windfang-dienst-$$}
data=/var/lib/ictbaden/windfang
unit=ictbaden-windfang
program=/opt/ictbaden/windfang/windfang

# shellcheck disable=SC2329 # läuft über trap
finish() {
    code=$?
    if [ "$code" -ne 0 ]; then "${podman[@]}" exec "$name" journalctl -u $unit -o cat --no-pager -n 60 >&2 || true; fi
    "${podman[@]}" stop -t 5 "$name" >/dev/null 2>&1 || true # --rm räumt ihn weg
    exit "$code"
}
trap finish EXIT

run() { "${podman[@]}" exec "$name" "$@"; }
sh() { run sh -c "$1"; }
step() { echo "== $image: $*"; }
fail() { echo "FEHLER ($image): $*" >&2; exit 1; }
refuse() { local text=$1; shift; if "$@" >/dev/null 2>&1; then fail "$text"; fi; }

ready() {
    for _ in $(seq 60); do
        if run curl -kfsS http://127.0.0.1:9340/health/ready >/dev/null 2>&1; then return; fi
        sleep 1
    done
    fail "Der Server wird nicht bereit (${1:-http://127.0.0.1:9340})."
}
running() { # läuft, ohne zwischendurch gestorben zu sein, und nicht als root
    [ "$(run systemctl show -P ActiveState $unit)" = active ] || fail "Der Dienst läuft nicht."
    [ "$(run systemctl show -P NRestarts $unit)" = 0 ] || fail "Der Dienst wurde nach einem Abbruch neu gestartet."
    [ "$(run stat -c %u "/proc/$(run systemctl show -P MainPID $unit)")" != 0 ] || fail "Der Dienst läuft als root."
}
owned() { # owned <ordner>: root hat darin nichts hinterlassen, was der Dienst nicht lesen könnte
    [ -z "$(run find "$1/" -user 0)" ] || fail "Ein Befehl als root hinterlässt Dateien, die der Dienst nicht lesen kann: $(run find "$1/" -user 0 | head -n 3 | tr '\n' ' ')"
}
side() { # side <port> <seite>: antwortet verschlüsselt und nennt sich selbst so
    sh "curl -kfsS https://127.0.0.1:$1/api/v1/info" | grep -q "\"side\":\"$2\"" || fail "Auf Port $1 antwortet nicht die Seite $2."
}
instance() { run curl -fsS http://127.0.0.1:9340/api/v1/info; }

step "Container mit systemd"
# shellcheck disable=SC2016 # läuft erst im Container
setup='if command -v apt-get >/dev/null; then
    apt-get update -q && apt-get install -y -q --no-install-recommends systemd systemd-sysv dbus curl ca-certificates openssl tzdata "$(apt-cache pkgnames libicu | grep -E "^libicu[0-9]+$" | sort -V | tail -n 1)"
else
    dnf install -y -q systemd ca-certificates openssl tzdata libicu && { command -v curl >/dev/null || dnf install -y -q curl; }
fi'
"${podman[@]}" run -d --rm --name "$name" --privileged --systemd=always -v "$archive":/windfang.tar.gz:ro,z \
    "$image" bash -c "($setup) >/setup.log 2>&1 || { cat /setup.log; exit 1; }; exec /sbin/init" >/dev/null
state=
for _ in $(seq 300); do
    state=$(run systemctl is-system-running 2>/dev/null || true)
    case "$state" in running | degraded) break ;; esac
    sleep 1
done
case "$state" in running | degraded) ;; *) fail "systemd wird nicht fertig: $state" ;; esac
sh 'mkdir -p /opt/ictbaden && tar -xzf /windfang.tar.gz -C /opt/ictbaden'

step "Mit der Einheit aus dem Archiv"
sh "cp /opt/ictbaden/windfang/$unit.service /etc/systemd/system/ && systemctl daemon-reload && systemctl enable --now $unit"
ready
running
[ "$(run stat -Lc %a $data)" = 700 ] || fail "Der Datenordner ist nicht geschlossen."
code=$(run cat $data/einrichtungscode.txt)
refuse "Ohne Zertifikat ist die Büroseite zu" run curl -ks -o /dev/null https://127.0.0.1:9341/

step "Eigenes Zertifikat für beide Seiten"
sh "openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj /CN=localhost -keyout $data/seiten.key -out $data/seiten.pem 2>/dev/null && chown --reference=$data/ $data/seiten.key $data/seiten.pem"
sh "mkdir -p /etc/systemd/system/$unit.service.d && printf '[Service]\nEnvironment=WINDFANG_OFFICE_HTTPS_CERTIFICATE=seiten.pem WINDFANG_OFFICE_HTTPS_KEY=seiten.key WINDFANG_PLANT_HTTPS_CERTIFICATE=seiten.pem WINDFANG_PLANT_HTTPS_KEY=seiten.key\n' > /etc/systemd/system/$unit.service.d/https.conf"
sh "systemctl daemon-reload && systemctl restart $unit"
ready
side 9341 office
side 9342 plant
running
sh "systemctl disable --now $unit && mv /etc/systemd/system/$unit.service /root/ && mv /etc/systemd/system/$unit.service.d /root/ && systemctl daemon-reload"

step "Mit service install"
run $program service install
ready
running
[ "$(run cat $data/einrichtungscode.txt)" = "$code" ] || fail "Die vorhandenen Daten werden nicht benutzt."

step "Befehle als root"
run $program backup >/dev/null
run $program certificate access --name transfer.example.com >/dev/null
owned $data
password="Probe-$(head -c 18 /dev/urandom | base64 | tr -d '/+=')"
run curl --fail-with-body -sS -H 'X-Windfang: 1' -H 'Content-Type: application/json' http://127.0.0.1:9340/api/v1/setup \
    -d "{\"code\":\"$code\",\"instanceName\":\"Nach der Sicherung\",\"language\":\"de\",\"timeZone\":\"Europe/Berlin\",\"admin\":{\"userName\":\"admin\",\"displayName\":\"Probe\",\"password\":\"$password\"}}" >/dev/null
instance | grep -q '"setupRequired":false' || fail "Die Einrichtung gelingt nicht."
run systemctl restart $unit
ready
side 9341 office
side 9342 plant
refuse "Bei laufendem Server lässt sich nichts zurückspielen" sh "$program restore \"\$(ls $data/backup/windfang-*.zip | tail -n 1)\""
run systemctl stop $unit
sh "$program restore \"\$(ls $data/backup/windfang-*.zip | tail -n 1)\"" >/dev/null
owned $data
run systemctl start $unit
ready
running
instance | grep -q '"setupRequired":true' || fail "Die Sicherung wurde nicht zurückgespielt."

step "Entfernen"
run $program service uninstall
refuse "Nach dem Entfernen läuft nichts mehr" run systemctl is-active $unit
run test -s $data/windfang.db || fail "Die Daten fehlen nach dem Entfernen."

step "Unter einem eigenen Konto mit eigenem Ordner"
run useradd --system schleuse
refuse "Ein Konto, das es nicht gibt, wird angenommen" run $program service install --data /srv/windfang --user niemand-da
sh 'mkdir /srv/fremd && touch /srv/fremd/bericht.txt'
refuse "Ein Ordner mit fremden Dateien wird übernommen" run $program service install --data /srv/fremd --user schleuse
[ "$(run stat -c %u /srv/fremd/bericht.txt)" = 0 ] || fail "Eine fremde Datei hat den Besitzer gewechselt."
run $program service install --data /srv/windfang --user schleuse
ready
running
owned /srv/windfang
echo "== $image: Dienst bestanden"
