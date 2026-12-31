# SPDX-License-Identifier: MIT
# Verkleinert Bildschirmfotos auf 1600 px Breite und 256 Farben: python3 shrink.py <quelle> <ziel> [ansicht ...]
# Genannte Ansichten behalten alle Farben: Große Verläufe wie der Nachthimmel bekämen sonst Ringe
import pathlib
import sys

import numpy as np
from PIL import Image


def reduce(image):
    """Bild mit 256 Farben. Die häufigsten Farben bleiben genau; Häufigkeit zählt sonst gedämpft, damit kleine rote und grüne Zeichen nicht verblassen."""
    p = np.asarray(image).astype(np.int64)
    packed = p[..., 0] << 16 | p[..., 1] << 8 | p[..., 2]
    values, inverse, counts = np.unique(packed, return_inverse=True, return_counts=True)
    colors = np.stack([values >> 16, values >> 8 & 255, values & 255], 1)
    top = colors[np.argsort(-counts)[:24]]
    keep = counts > 2
    spread = colors.max(1) - colors.min(1)
    weights = np.ceil(counts ** 0.35 * (1 + spread / 40)).astype(int)
    row = np.repeat(colors[keep], weights[keep], axis=0)[None].astype('uint8')
    learned = Image.fromarray(row).quantize(232, method=Image.Quantize.MEDIANCUT).getpalette()[:232 * 3]
    palette = np.concatenate([top, np.array(learned).reshape(-1, 3)])
    nearest = np.concatenate([((part[:, None] - palette[None]) ** 2).sum(2).argmin(1) for part in np.array_split(colors, len(colors) // 4000 + 1)])
    result = Image.fromarray(nearest[inverse].reshape(packed.shape).astype('uint8'), 'P')
    result.putpalette(palette.reshape(-1).astype('uint8').tolist())
    return result


source, target = map(pathlib.Path, sys.argv[1:3])
full = set(sys.argv[3:])
target.mkdir(parents=True, exist_ok=True)
for path in sorted(source.glob('*.png')):
    image = Image.open(path).convert('RGB')
    image = image.resize((1600, round(image.height * 1600 / image.width)), Image.LANCZOS)
    (image if path.stem.rsplit('-', 1)[0] in full else reduce(image)).save(target / path.name, optimize=True)
    print(path.name, image.size, (target / path.name).stat().st_size // 1024, 'KB', flush=True)
