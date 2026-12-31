# SPDX-License-Identifier: MIT
"""SBOM (Stückliste) der Pakete von Windfang im Format CycloneDX 1.5 (JSON).

    python sbom.py <version> <deps.json>... > windfang-sbom.cdx.json

Bestandteile sind alle NuGet-Pakete aus den deps.json des Servers (zusammengeführt, mit den Plattformen, auf denen sie mitkommen) und
die .NET-Laufzeit, dazu die Teile von WiX, die in der MSI stecken. Lizenzen kommen aus den .nuspec-Dateien im NuGet-Zwischenspeicher,
soweit vorhanden. Aufruf für alle Pakete: sbom.sh.
"""
import datetime
import json
import os
import re
import sys
import uuid

NUGET = os.environ.get('NUGET_PACKAGES') or os.path.join(os.path.expanduser('~'), '.nuget', 'packages')


def nuspec_license(name, version):
    """Lizenzausdruck aus der .nuspec im NuGet-Zwischenspeicher, sonst die Lizenz-URL, sonst None."""
    folder = os.path.join(NUGET, name.lower(), version.lower())
    try:
        spec = next(f for f in os.listdir(folder) if f.endswith('.nuspec'))
        text = open(os.path.join(folder, spec), encoding='utf-8-sig').read()
    except (OSError, StopIteration):
        return None
    m = re.search(r'<license type="expression">([^<]+)</license>', text)
    if m:
        return {'expression': m.group(1)}
    m = re.search(r'<licenseUrl>([^<]+)</licenseUrl>', text)
    if m and 'deprecateLicenseUrl' not in m.group(1):
        return {'license': {'name': 'see URL', 'url': m.group(1)}}
    return None


def platform_of(rid):
    return 'windows' if rid.startswith('win') else 'linux'


def main(version, deps_files):
    components = {}
    for path in deps_files:
        deps = json.load(open(path, encoding='utf-8-sig'))
        target = deps['runtimeTarget']['name']  # z. B. ".NETCoreApp,Version=v10.0/linux-x64"
        rid = target.split('/')[1] if '/' in target else ''
        for key, lib in deps['libraries'].items():
            name, ver = key.split('/', 1)
            if lib.get('type') == 'project':
                continue
            if name.startswith('runtimepack.'):
                name = name[len('runtimepack.'):]
                if name.startswith('Microsoft.NETCore.App.Runtime'):
                    name = 'Microsoft.NETCore.App.Runtime'  # .NET-Laufzeit, je RID ein Paket
                elif name.startswith('Microsoft.AspNetCore.App.Runtime'):
                    name = 'Microsoft.AspNetCore.App.Runtime'
            comp = components.setdefault((name, ver), {
                'type': 'library' if not name.endswith('.App.Runtime') else 'framework',
                'bom-ref': f'pkg:nuget/{name}@{ver}',
                'name': name,
                'version': ver,
                'purl': f'pkg:nuget/{name}@{ver}',
                'platforms': set(),
            })
            comp['platforms'].add(platform_of(rid))
            if 'licenses' not in comp:
                lic = nuspec_license(name, ver) if not name.endswith('.App.Runtime') else {'license': {'id': 'MIT'}}
                if lic:
                    comp['licenses'] = [lic]

    # Die MSI enthält Hilfsprogramme und Dialoge aus den Erweiterungen von WiX
    installer = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'installer', 'Windfang.Installer.wixproj'), encoding='utf-8').read()
    for name, ver in re.findall(r'<PackageReference Include="([^"]+)" Version="([^"]+)"', installer):
        components[(name, ver)] = {'type': 'library', 'bom-ref': f'pkg:nuget/{name}@{ver}', 'name': name, 'version': ver, 'purl': f'pkg:nuget/{name}@{ver}',
                                   'platforms': {'windows'}, 'licenses': [{'license': {'id': 'MS-RL'}}]}

    out = []
    for comp in sorted(components.values(), key=lambda c: (c['name'].lower(), c['version'])):
        comp = dict(comp)
        comp['properties'] = [{'name': 'windfang:platforms', 'value': ','.join(sorted(comp.pop('platforms')))}]
        out.append(comp)
    bom = {
        'bomFormat': 'CycloneDX',
        'specVersion': '1.5',
        'serialNumber': f'urn:uuid:{uuid.uuid4()}',
        'version': 1,
        'metadata': {
            'timestamp': datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'),
            'component': {'type': 'application', 'bom-ref': 'windfang', 'name': 'Windfang', 'version': version,
                          'licenses': [{'license': {'id': 'MIT'}}],
                          'externalReferences': [{'type': 'vcs', 'url': 'https://github.com/ict-baden/windfang'}]},
        },
        'components': out,
        'dependencies': [{'ref': 'windfang', 'dependsOn': [c['bom-ref'] for c in out]}],
    }
    sys.stdout.reconfigure(encoding='utf-8')
    json.dump(bom, sys.stdout, indent=2, ensure_ascii=False)
    sys.stdout.write('\n')
    return 0


if __name__ == '__main__':
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    sys.exit(main(sys.argv[1], sys.argv[2:]))
