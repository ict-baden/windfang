# SPDX-License-Identifier: MIT
"""Text eines Releases (englisch, Markdown): python3 release-notes.py v1.0.0 > notes.md

Nimmt den Abschnitt „## [Version]“ aus CHANGELOG.md und hängt Downloads, Container und Prüfung an. Bricht ab, wenn die Version aus
Directory.Build.props eine andere ist oder der Abschnitt fehlt. Vorabversionen (1.1.0-rc1) dürfen den Abschnitt ihrer Version (1.1.0)
oder „Unreleased“ benutzen.
"""
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


def read(name):
    with open(os.path.join(ROOT, name), encoding='utf-8') as file:
        return file.read()


def section(changelog, version):
    match = re.search(rf'^## \[?{re.escape(version)}\]?[^\n]*\n(.*?)(?=^## |\Z)', changelog, re.M | re.S)
    # Ohne die Verweise am Ende der Datei
    return re.sub(r'^\[[^\]]+\]: .*$', '', match[1], flags=re.M).strip() if match else ''


def main(tag):
    version = tag.removeprefix('v')
    built = re.search(r'<Version>([^<]+)</Version>', read('Directory.Build.props'))[1]
    if built != version:
        sys.exit(f'Der Tag {tag} passt nicht zur Version {built} in Directory.Build.props.')
    names = [version] + ([version.split('-')[0], 'Unreleased'] if '-' in version else [])
    changes = next(filter(None, (section(read('CHANGELOG.md'), name) for name in names)), None)
    if not changes:
        sys.exit(f'CHANGELOG.md hat keinen Abschnitt „## [{version}]“ mit Inhalt.')

    repo = os.environ.get('GITHUB_REPOSITORY', 'ict-baden/windfang')
    files = f'https://github.com/{repo}/releases/download/{tag}'
    docs = f'https://github.com/{repo}/blob/{tag}/docs'
    changes = re.sub(r'\]\((docs/|LICENSE|README)', rf'](https://github.com/{repo}/blob/{tag}/\1', changes)

    def link(name):
        return f'[{name}]({files}/{name})'

    print(f'''{changes}

## Downloads

| | Recommended | Without installation |
|---|---|---|
| **Windows** x64 | {link('windfang-win-x64.msi')} | {link('windfang-win-x64.zip')} |
| **Debian, Ubuntu** x64 | {link('windfang-linux-x64.deb')} | {link('windfang-linux-x64.tar.gz')} |
| **Debian, Ubuntu** arm64 | {link('windfang-linux-arm64.deb')} | {link('windfang-linux-arm64.tar.gz')} |
| **Fedora, RHEL** x64 | {link('windfang-linux-x64.rpm')} | {link('windfang-linux-x64.tar.gz')} |
| **Fedora, RHEL** arm64 | {link('windfang-linux-arm64.rpm')} | {link('windfang-linux-arm64.tar.gz')} |
| **Container** amd64, arm64 | `ghcr.io/{repo}:{version}` | |

The recommended file sets up the service and updates an existing installation; .NET is included. [Step by step]({docs}/installation.md#install) · [Update]({docs}/installation.md#updates). To look around first, unpack the archive and start `windfang --demo`.

The files are not code-signed, so Windows may ask before the installation. Check a download: {link('SHA256SUMS.txt')}, or `gh attestation verify <file> -R {repo}` for proof that it was built here from this source. Contents of the packages: {link('windfang-sbom.cdx.json')} (CycloneDX).''')


if __name__ == '__main__':
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    sys.stdout.reconfigure(encoding='utf-8')
    main(sys.argv[1])
