# syntax=docker/dockerfile:1
# SPDX-License-Identifier: MIT
# Container von Windfang (Ubuntu 24.04, ohne root). Bauen im Hauptordner des Repos:
#   docker build -f packaging/Dockerfile --build-arg REVISION=$(git rev-parse HEAD) -t windfang .
# Der Bau läuft immer auf der Architektur des Rechners und übersetzt für das Ziel (linux/amd64, linux/arm64).

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG TARGETARCH
ARG REVISION=
ENV DOTNET_NOLOGO=true DOTNET_CLI_TELEMETRY_OPTOUT=true
WORKDIR /src
COPY . .
# Als Ordner statt als eine Datei: Im Container muss dann nichts entpackt werden, das Dateisystem darf schreibgeschützt sein.
RUN case "$TARGETARCH" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; *) echo "Architektur $TARGETARCH wird nicht unterstützt" >&2; exit 1 ;; esac \
 && dotnet publish src/Windfang -c Release -r "$rid" --self-contained -p:SourceRevisionId="$REVISION" -o /app \
 && mkdir -p /daten

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble
LABEL org.opencontainers.image.title="Windfang" \
      org.opencontainers.image.description="Self-hosted file transfer lock between office and plant networks" \
      org.opencontainers.image.source="https://github.com/ict-baden/windfang" \
      org.opencontainers.image.vendor="ICT Baden GmbH" \
      org.opencontainers.image.licenses="MIT"
COPY --from=build /app /opt/ictbaden/windfang
# Konto „app“ (1654) aus dem Basisabbild; ein neues Volume übernimmt den Besitzer dieses Ordners.
COPY --from=build --chown=1654:1654 --chmod=0700 /daten /var/lib/ictbaden/windfang
ENV WINDFANG_DATA=/var/lib/ictbaden/windfang \
    WINDFANG_URLS=http://*:9340 \
    WINDFANG_LOG_FILE=false
USER 1654:1654
WORKDIR /opt/ictbaden/windfang
VOLUME /var/lib/ictbaden/windfang
# 9340 Verwaltung; 9341 Büro und 9342 Anlage, beide HTTPS und erst offen, wenn es ein Zertifikat gibt (WINDFANG_ACCESS_NAMES oder im Browser)
EXPOSE 9340 9341 9342
# Die lange Anlaufzeit gilt der Aktualisierung einer großen Datenbank: So lange heißt der Container „starting“ statt „unhealthy“, und niemand beendet ihn mittendrin. Bereit ist er trotzdem sofort.
# Ohne curl im Abbild: bash spricht HTTP selbst. Wer WINDFANG_URLS auf HTTPS oder einen anderen Port stellt, setzt eine eigene Prüfung.
HEALTHCHECK --interval=30s --timeout=5s --start-period=1h CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/9340 && printf 'GET /health/ready HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && read -r _ status _ <&3 && [ \"$status\" = 200 ]"]
ENTRYPOINT ["./windfang"]
