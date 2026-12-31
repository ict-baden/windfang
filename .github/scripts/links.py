# SPDX-License-Identifier: MIT
"""Prüft, dass Verweise zwischen den Anleitungen, auf Bilder und auf Abschnitte irgendwohin führen: python3 links.py

Liest README.md, CHANGELOG.md und die übrigen Markdown-Dateien im Hauptordner und in docs/. Adressen im Netz fragt es nicht ab.
"""
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


def text_of(path):
    with open(path, encoding='utf-8') as file:
        return file.read()


def anchors(text):
    """Anker, wie GitHub sie aus Überschriften macht, dazu eigene mit id=."""
    found, seen = set(re.findall(r'<a id="([^"]+)"', text)), {}
    for title in re.findall(r'^#{1,6} +(.+?) *$', re.sub(r'^```.*?^```', '', text, flags=re.M | re.S), flags=re.M):
        title = re.sub(r'\[([^\]]*)\]\([^)]*\)', r'\1', title).lower()
        slug = re.sub(r'[^\w\- ]', '', title).replace(' ', '-')
        count = seen.get(slug, 0)
        seen[slug] = count + 1
        found.add(f'{slug}-{count}' if count else slug)
    return found


def main():
    pages = [name for name in sorted(os.listdir(ROOT)) if name.endswith('.md')]
    pages += ['docs/' + name for name in sorted(os.listdir(os.path.join(ROOT, 'docs'))) if name.endswith('.md')]
    wrong = []
    for page in pages:
        text = re.sub(r'^```.*?^```', '', text_of(os.path.join(ROOT, page)), flags=re.M | re.S)
        text = re.sub(r'`[^`\n]*`', '', text)
        targets = re.findall(r'\]\(([^)\s]+)\)', text) + re.findall(r'(?:href|src|srcset)="([^"]+)"', text)
        for target in targets:
            if re.match(r'[a-z]+:', target):
                continue
            path, _, anchor = target.partition('#')
            file = os.path.normpath(os.path.join(ROOT, os.path.dirname(page), path)) if path else os.path.join(ROOT, page)
            if not os.path.exists(file):
                wrong.append(f'{page}: {target} gibt es nicht')
            elif anchor and file.endswith('.md') and anchor not in anchors(text_of(file)):
                wrong.append(f'{page}: In {os.path.relpath(file, ROOT)} fehlt der Abschnitt #{anchor}')
    print('\n'.join(dict.fromkeys(wrong)) or f'Alle Verweise in {len(pages)} Dateien führen irgendwohin.')
    return 1 if wrong else 0


if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8')
    sys.exit(main())
