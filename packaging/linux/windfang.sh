#!/bin/sh
# SPDX-License-Identifier: MIT
# /usr/bin/windfang im deb- und rpm-Paket: ruft das Programm mit denselben Einstellungen auf, die der Dienst benutzt.
# Der Dienst läuft unter einem eigenen Konto (DynamicUser). Was ein Befehl als root im Datenordner anlegt, zum Beispiel ein Zertifikat oder eine
# Sicherung, könnte er sonst nicht lesen; deshalb bekommt es danach denselben Besitzer wie der Ordner.

program=/opt/ictbaden/windfang/windfang
settings=/etc/ictbaden/windfang/windfang.env
data=/var/lib/ictbaden/windfang

if [ "$1" = service ]; then
    echo "The package has already set up the service: systemctl status ictbaden-windfang" >&2
    exit 1
fi
[ "$(id -u)" -eq 0 ] || exec "$program" "$@"

if [ -r "$settings" ]; then
    # Kein „. datei“: systemd liest Werte mit Semikolon und Leerzeichen auch ohne Anführungszeichen
    while IFS= read -r line || [ -n "$line" ]; do
        case "$line" in WINDFANG_*=*) ;; *) continue ;; esac
        name=${line%%=*} value=${line#*=}
        case "$name" in *[!A-Z0-9_]*) continue ;; esac
        case "$value" in \"*\") value=${value#\"} value=${value%\"} ;; \'*\') value=${value#\'} value=${value%\'} ;; esac
        printenv "$name" >/dev/null || export "$name=$value"
    done <"$settings"
fi

trap : INT TERM # auch nach einem Abbruch noch aufräumen
"$program" "$@"
code=$?
if [ -d "$data" ]; then chown -hR --from=0 --reference="$data/" "$data/" || true; fi
exit "$code"
