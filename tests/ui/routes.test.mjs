// SPDX-License-Identifier: MIT
// Karte der Strecken: Büro links, Anlage rechts, jeder Weg führt durch sein eigenes Haus. Dazu die Umwandlung der Regeln zwischen Formular und API.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { layout, trail } from '../../src/Windfang/wwwroot/ui/pages/routes-map.js';
import { endings, flat, nested } from '../../src/Windfang/wwwroot/ui/pages/routes-form.js';

test('jeder Weg beginnt am Büro, führt durch sein Haus und endet an der Anlage', () => {
  for (const width of [312, 480, 899, 900, 1100, 1900]) for (const count of [1, 2, 7]) {
    const m = layout(width, count);
    assert.equal(m.rows.length, count);
    for (const [i, y] of m.rows.entries()) {
      assert.ok(y + 50 <= m.height, `${width}/${count}: Haus ${i} ragt unten hinaus`);
      if (i) assert.ok(y - m.rows[i - 1] >= 100, 'Häuser überdecken sich');
      const pieces = trail(m, y);
      pieces.forEach((p, n) => { if (n) assert.deepEqual(p[0], pieces[n - 1][3], 'Lücke im Weg'); });
      const [start, end] = [pieces[0][0], pieces.at(-1)[3]];
      assert.ok(start[0] < width / 2 && end[0] > width / 2, 'Büro links, Anlage rechts');
      for (const [x] of pieces.flat()) assert.ok(x >= 0 && x <= width, `${width}: Weg verlässt die Karte bei ${x}`);
      // in der Mitte liegt der Weg auf der Höhe seines Hauses
      assert.ok(pieces.some(p => p[0][0] <= width / 2 && p[3][0] >= width / 2 && p[0][1] === y && p[3][1] === y));
    }
    assert.ok(m.gate > 200 && m.gate <= width - 60);
    if (m.wide) assert.ok(width / 2 - m.gate / 2 > m.office + 90 * m.scale, `${width}: Haus steht auf dem Büro`);
  }
});

test('Regeln: Formular und API meinen dasselbe, und was sich nicht ändert, geht mit', () => {
  const policy = { allowedTypes: ['csv'], allowExecutables: false, maxDepth: 5 };
  const route = { name: 'A', approval: 'always', policy };
  assert.deepEqual(nested(flat(route), policy), route);
  assert.deepEqual(nested({ name: 'B' }, policy), { name: 'B' }, 'ohne Regeln bleibt policy weg');
  assert.deepEqual(nested({ 'policy.maxDepth': 3 }, policy), { policy: { ...policy, maxDepth: 3 } }, 'der Server ersetzt die Regeln ganz');
  assert.equal(endings(['csv', 'tsv'], 3), '.csv, .tsv');
  assert.equal(endings(['a', 'b', 'c'], 2), '.a, .b …');
});
