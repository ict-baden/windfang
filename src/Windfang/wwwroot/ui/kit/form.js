// SPDX-License-Identifier: MIT
// Formular aus Feldbeschreibungen: prüft, zeigt Fehler am Feld (auch die des Servers), kennt ungespeicherte Änderungen.
// Beschreibung mit allen Feldarten: ui/KIT.md.

import { t, fmt, getLanguage } from '../i18n.js';
import { icon } from '../icons.js';
import { mergeList, parseNumber, parseDay, sameValue } from '../util.js';
import { h, replace } from './dom.js';
import { button } from './controls.js';
import { chipsInput, personPicker } from './pickers.js';

let formUid = 0;

const REQUIRED = { error: { key: 'ui.form.errRequired' } };

/**
 * Formular. Feld: { name, type, label, labelArgs, help, placeholder, example, optional, default, options, min, max, minLength,
 *   maxLength, pattern, patternError, unit, width, mono, rows, locked, lockedHint, lockedArgs, secretSet, validate, visibleIf, wide (ganze Zeile), newRow (beginnt eine neue Zeile), … }.
 * multi: Gesetzte Werte, die nicht in options stehen, bleiben erhalten und erscheinen mit dem Text aus textOf(wert).
 * rebase(values) übernimmt einen neueren Stand und behält die eigenen Änderungen; raw() und setRaw() sichern Eingaben, auch
 * ungültige und Kennwörter, über ein Neuzeichnen hinweg.
 * settle(sent) nach dem Speichern: Als gespeichert gilt, was abgeschickt wurde (sent = raw() von da). Was jemand tippte, während die Anfrage
 * unterwegs war, bleibt eine eigene Änderung; danach rebase mit der Antwort aufrufen.
 * Arten: text, email, url, password, textarea, number, int, bool, select, radio, multi, chips, people, date, datetime, color,
 *   custom (eigener Baustein) und heading (Zwischenüberschrift).
 * @param {{fields: object[], values?: Record<string, any>, onChange?: (name: string, values: object) => void,
 *   columns?: 1|2, compact?: boolean, disabled?: boolean}} o
 * @returns {HTMLElement & {getValues: (opts?: {quiet?: boolean, focus?: boolean}) => {ok: boolean, values: object, errors: object},
 *   changes: () => object, isDirty: () => boolean, markSaved: (values?: object) => void, reset: () => void,
 *   rebase: (values: object) => void, settle: (sent: object) => void, raw: () => object, setRaw: (v: object) => void,
 *   setValues: (v: object) => void, setDisabled: (b: boolean) => void, focusFirst: () => void,
 *   input: (name: string) => HTMLElement|null, setError: (name: string, text: string|null) => void, setErrors: (err: any) => string[]}}
 */
export function form(o) {
  const prefix = 'form' + (++formUid);
  const root = /** @type {any} */ (h('div', { class: ['form', o.compact && 'form-compact', o.columns === 2 && 'form-2'] }));
  const entries = [];
  const values = o.values || {};
  for (const f of o.fields || []) {
    if (!f) continue;
    if (f.type === 'heading') {
      root.append(h('div', { class: 'form-heading' }, h('h3', {}, f.label ? t(f.label, f.labelArgs) : f.text), f.help ? h('p', { class: 'muted small' }, t(f.help)) : null));
      continue;
    }
    const initial = values[f.name] !== undefined ? values[f.name] : f.default;
    const e = buildField(f, prefix, initial, () => {
      setFieldError(e, null);
      applyVisibility();
      o.onChange?.(f.name, rawValues());
    });
    entries.push(e);
    root.append(e.row);
  }
  let saved = null;

  function rawValues() {
    const v = {};
    for (const e of entries) v[e.f.name] = e.raw();
    return v;
  }
  function applyVisibility() {
    if (!entries.some(e => e.f.visibleIf)) return;
    const v = rawValues();
    for (const e of entries) if (e.f.visibleIf) e.row.hidden = !e.f.visibleIf(v);
  }
  root.getValues = (opts = {}) => {
    const out = {};
    const errors = {};
    let firstBad = null;
    const raw = rawValues();
    for (const e of entries) {
      if (e.row.hidden) continue;
      const r = e.read();
      let err = r.error || null;
      if (!err && e.f.validate) {
        const x = e.f.validate(r.value, raw);
        if (x) err = typeof x === 'string' ? { key: x } : x;
      }
      // leise: nur behobene Fehler entfernen, keine neuen zeigen (sonst springt beim Tippen der Fokus)
      if (!opts.quiet || !err) setFieldError(e, err ? t(err.key, err.args) : null);
      if (err) { errors[e.f.name] = err; firstBad ||= e; } else if (r.value !== undefined) out[e.f.name] = r.value;
    }
    if (firstBad && !opts.quiet && opts.focus !== false) firstBad.focus();
    return { ok: !firstBad, values: out, errors };
  };
  root.changes = () => {
    const now = rawValues();
    const v = root.getValues({ quiet: true }).values;
    return Object.fromEntries(Object.entries(v).filter(([k]) => !sameValue(now[k], saved[k])));
  };
  root.isDirty = () => { const now = rawValues(); return entries.some(e => !e.row.hidden && !sameValue(now[e.f.name] || null, saved[e.f.name] || null)); };
  root.markSaved = (v) => { if (v) root.setValues(v); for (const e of entries) e.saved?.(); saved = rawValues(); };
  root.reset = () => { for (const e of entries) { e.restore(saved[e.f.name]); setFieldError(e, null); } applyVisibility(); };
  root.raw = rawValues;
  root.settle = (sent) => {
    const late = rawValues();
    for (const e of entries) {
      const k = e.f.name;
      // Ein gespeichertes Kennwort steht nicht mehr im Feld, ein danach getipptes schon.
      if (sameValue(late[k], sent[k])) e.saved?.();
      saved[k] = e.saved ? '' : sent[k];
    }
  };
  root.setRaw = (v) => { for (const e of entries) if (Object.hasOwn(v, e.f.name)) e.restore(v[e.f.name]); applyVisibility(); };
  root.rebase = (v) => {
    const base = saved;
    const mine = rawValues();
    const at = /** @type {any} */ (document.activeElement);
    // nur Textfelder kennen eine Schreibmarke, andere liefern null
    const caret = root.contains(at) && at.matches('input, textarea') && at.selectionStart != null ? [at.value, at.selectionStart, at.selectionEnd] : null;
    root.markSaved(v);
    for (const e of entries) {
      const k = e.f.name;
      if (e.row.hidden || sameValue(mine[k] || null, base[k] || null)) continue;
      e.restore(Array.isArray(mine[k]) && Array.isArray(saved[k]) ? mergeList(base[k], mine[k], saved[k], x => (typeof x === 'object' ? JSON.stringify(x) : x)) : mine[k]);
    }
    applyVisibility();
    if (caret && at.value === caret[0]) at.setSelectionRange(caret[1], caret[2]);
  };
  root.setValues = (v) => { for (const e of entries) if (Object.hasOwn(v, e.f.name)) e.set(v[e.f.name]); applyVisibility(); };
  root.setDisabled = (b) => { for (const e of entries) e.setDisabled(b || !!e.f.locked); };
  // auf einer Seite, die noch gezeichnet wird, holt app.js den Fokus nach, sobald sie steht
  root.focusFirst = () => { if (root.isConnected) entries.find(e => !e.row.hidden && !e.f.locked)?.focus(); else root.dataset.autofocus = ''; };
  root.input = (name) => entries.find(e => e.f.name === name)?.control || null;
  root.setError = (name, text) => { const e = entries.find(x => x.f.name === name); if (e) setFieldError(e, text); };
  root.setErrors = (err) => {
    // Feldfehler des Servers zuordnen; was kein sichtbares Feld hat, kommt als Text zurück
    const rest = [];
    let first = null;
    for (const [name, list] of Object.entries(err?.fields || {})) {
      const text = [list].flat().filter(Boolean).map(x => t(x.key, x.args)).join(' ');
      const e = entries.find(x => !x.row.hidden && (x.f.field || x.f.name) === name) || entries.find(x => !x.row.hidden && name.startsWith((x.f.field || x.f.name) + '.'));
      if (!e) { rest.push(text); continue; }
      setFieldError(e, text);
      first ||= e;
    }
    first?.focus();
    return rest;
  };
  applyVisibility();
  if (o.disabled) root.setDisabled(true);
  saved = rawValues();
  return root;
}

function setFieldError(e, text) {
  e.err.textContent = text || '';
  e.err.hidden = !text;
  e.control.toggleAttribute('aria-invalid', !!text);
  if (text) e.control.setAttribute('aria-invalid', 'true');
  e.row.classList.toggle('has-error', !!text);
}

/** Auswahl eines Felds vereinheitlichen: { value, label } (Schlüssel), { value, text } (fertig) oder einfacher Wert. */
export function optionList(options) {
  return (options || []).map(op => (typeof op === 'object' && op !== null
    ? { value: op.value, text: op.label ? t(op.label) : String(op.text ?? op.value), help: op.help ? t(op.help) : op.helpText, icon: op.icon, disabled: op.disabled }
    : { value: op, text: String(op) }));
}

function textControl(f, common, attrs, initial, changed) {
  const c = h('input', { ...common, class: ['input', f.mono && 'mono'], maxlength: f.maxLength, autocomplete: f.autocomplete || 'off', spellcheck: 'false', ...attrs });
  c.value = initial ?? '';
  c.addEventListener('input', changed);
  return c;
}

/** Zwei Stellen fürs Datumsfeld mit Uhrzeit. */
function localDateTime(v) {
  const d = v instanceof Date ? v : new Date(v);
  if (v == null || v === '' || Number.isNaN(d.getTime())) return '';
  const p = (n) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}T${p(d.getHours())}:${p(d.getMinutes())}`;
}

/** Baut die Bedienelemente je Feldart: { control, raw, read, set, box? }. */
const TYPES = {
  text(f, common, initial, changed, required) {
    const type = f.type === 'email' ? 'email' : f.type === 'url' ? 'url' : 'text';
    const control = textControl(f, common, { type }, initial, changed);
    return {
      control,
      raw: () => control.value,
      read: () => {
        const s = control.value.trim();
        if (!s) return required ? REQUIRED : { value: null };
        if (f.type === 'email' && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(s)) return { error: { key: 'ui.form.errEmail' } };
        if (f.type === 'url' && !/^https?:\/\/[^\s/]+/i.test(s)) return { error: { key: 'ui.form.errUrl' } };
        return textChecks(f, s) || { value: s };
      },
      set: (v) => { control.value = v ?? ''; },
    };
  },
  password(f, common, initial, changed, required) {
    const control = textControl(f, common, { type: 'password', autocomplete: f.autocomplete || 'new-password' }, '', changed);
    return {
      control, box: revealable(control),
      raw: () => control.value,
      read: () => {
        const s = control.value;
        if (f.secretSet && !s) return { value: undefined };
        if (!s) return required ? REQUIRED : { value: null };
        return textChecks(f, s) || { value: s };
      },
      set: () => { control.value = ''; },
      restore: (v) => { control.value = v ?? ''; },
      saved: () => { control.value = ''; },
    };
  },
  textarea(f, common, initial, changed, required) {
    const control = h('textarea', { ...common, class: ['input', f.mono && 'mono'], rows: f.rows || 3, maxlength: f.maxLength, spellcheck: f.mono ? 'false' : undefined });
    control.value = initial ?? '';
    control.addEventListener('input', changed);
    return {
      control,
      raw: () => control.value,
      read: () => { const s = control.value.trim(); return !s ? (required ? REQUIRED : { value: null }) : textChecks(f, s) || { value: s }; },
      set: (v) => { control.value = v ?? ''; },
    };
  },
  number(f, common, initial, changed, required) {
    const control = textControl(f, common, { type: 'text', inputmode: f.type === 'int' ? 'numeric' : 'decimal', class: 'input input-num' }, initial == null ? '' : String(initial), changed);
    return {
      control,
      raw: () => control.value,
      read: () => {
        const s = control.value.trim();
        if (!s) return required ? REQUIRED : { value: null };
        const p = parseNumber(s, getLanguage());
        if (!p.ok) return { error: { key: p.error } };
        if (f.type === 'int' && !Number.isInteger(p.value)) return { error: { key: 'ui.form.errInteger' } };
        if (f.min != null && p.value < f.min) return { error: { key: 'ui.form.errMin', args: { min: fmt.number(f.min) } } };
        if (f.max != null && p.value > f.max) return { error: { key: 'ui.form.errMax', args: { max: fmt.number(f.max) } } };
        return { value: p.value };
      },
      set: (v) => { control.value = v == null ? '' : String(v); },
    };
  },
  bool(f, common, initial, changed) {
    const control = h('input', { ...common, type: 'checkbox', class: 'switch', role: 'switch', checked: !!initial });
    control.addEventListener('change', changed);
    return { control, raw: () => control.checked, read: () => ({ value: control.checked }), set: (v) => { control.checked = !!v; } };
  },
  select(f, common, initial, changed, required) {
    const opts = optionList(f.options);
    const find = (v) => opts.findIndex(op => op.value === v || (v != null && String(op.value) === String(v)));
    const start = find(initial);
    const control = h('select', { ...common, class: 'input' },
      f.optional || start < 0 ? h('option', { value: '' }, f.emptyLabel ? t(f.emptyLabel) : f.optional ? t('ui.form.none') : t('ui.form.choose')) : null,
      opts.map((op, i) => h('option', { value: String(i), disabled: op.disabled }, op.text)));
    control.value = start >= 0 ? String(start) : '';
    control.addEventListener('change', changed);
    const raw = () => (control.value === '' ? null : opts[Number(control.value)]?.value ?? null);
    return { control, raw, read: () => (raw() == null && required ? REQUIRED : { value: raw() }), set: (v) => { const i = find(v); control.value = i >= 0 ? String(i) : ''; } };
  },
  radio(f, common, initial, changed, required, id) {
    const opts = optionList(f.options);
    const inputs = opts.map((op, i) => h('input', { type: 'radio', name: id, id: id + '-' + i, checked: op.value === initial, disabled: common.disabled || op.disabled }));
    const control = h('div', { class: ['choices', f.cards && 'choices-cards'], role: 'radiogroup', 'aria-labelledby': id + '-label', 'aria-describedby': common['aria-describedby'] },
      opts.map((op, i) => h('label', { class: 'choice', for: id + '-' + i }, inputs[i], op.icon ? icon(op.icon, { size: 18 }) : null, h('span', { class: 'choice-text' }, h('span', {}, op.text), op.help ? h('span', { class: 'field-help' }, op.help) : null))));
    control.addEventListener('change', changed);
    const raw = () => { const i = inputs.findIndex(x => x.checked); return i < 0 ? null : opts[i].value; };
    return { control, raw, group: true, read: () => (raw() == null && required ? REQUIRED : { value: raw() }), set: (v) => inputs.forEach((x, i) => { x.checked = opts[i].value === v; }) };
  },
  multi(f, common, initial, changed, required, id) {
    const opts = optionList(f.options);
    const inputs = [];
    const row = (op, i) => {
      inputs[i] = h('input', { type: 'checkbox', class: 'check', id: id + '-' + i, checked: (initial || []).includes(op.value), disabled: common.disabled || op.disabled });
      return h('label', { class: 'check-row', for: id + '-' + i }, inputs[i], h('span', { class: 'choice-text' }, h('span', {}, op.text), op.help ? h('span', { class: 'field-help' }, op.help) : null));
    };
    const empty = h('span', { class: 'muted small' }, f.emptyText || t('ui.form.nothingToChoose'));
    const control = h('div', { class: ['check-list', f.scroll && 'check-list-scroll'], role: 'group', 'aria-labelledby': id + '-label', 'aria-describedby': common['aria-describedby'] }, opts.map(row));
    control.addEventListener('change', changed);
    const raw = () => opts.filter((_, i) => inputs[i].checked).map(op => op.value);
    const set = (v) => {
      // Gesetzte Werte, die nicht zur Auswahl stehen (etwa inzwischen angelegt), zeigen und behalten: Sonst gingen sie beim Speichern still verloren.
      for (const x of (v || []).filter(x => !opts.some(op => op.value === x))) { opts.push({ value: x, text: f.textOf?.(x) ?? String(x) }); control.append(row(opts.at(-1), opts.length - 1)); }
      inputs.forEach((x, i) => { x.checked = (v || []).includes(opts[i].value); });
      if (opts.length) empty.remove(); else control.append(empty);
    };
    set(initial);
    return { control, raw, group: true, read: () => (required && !raw().length ? REQUIRED : { value: raw() }), set };
  },
  chips(f, common, initial, changed, required) {
    const c = chipsInput({ ...common, values: initial || [], placeholder: common.placeholder, validate: f.validateItem, suggestions: f.suggestions, separator: f.separator, max: f.max, onChange: changed });
    return { control: c, raw: () => c.getValues(), read: () => { const bad = c.flush(); return bad ? { error: bad } : required && !c.getValues().length ? REQUIRED : { value: c.getValues() }; }, set: (v) => c.setValues(v || []), group: true };
  },
  people(f, common, initial, changed, required, id) {
    const c = personPicker({ id, labelledBy: id + '-label', describedBy: common['aria-describedby'], values: initial || [], kind: f.kind, single: f.single, disabled: common.disabled, onChange: changed });
    return { control: c, raw: () => c.getValues(), read: () => (required && !c.getValues().length ? REQUIRED : { value: c.getValues() }), set: (v) => c.setValues(v || []), group: true };
  },
  date(f, common, initial, changed, required) {
    const control = textControl(f, common, { type: 'date', class: 'input input-date', min: f.min, max: f.max }, initial, changed);
    return { control, raw: () => control.value, read: () => (!control.value ? (control.validity.badInput ? { error: { key: 'ui.form.errDate' } } : required ? REQUIRED : { value: null }) : parseDay(control.value) ? { value: control.value } : { error: { key: 'ui.form.errDate' } }), set: (v) => { control.value = v ?? ''; } };
  },
  datetime(f, common, initial, changed, required) {
    const control = textControl(f, common, { type: 'datetime-local', class: 'input input-date' }, localDateTime(initial), changed);
    return {
      control, raw: () => control.value,
      read: () => {
        if (!control.value) return control.validity.badInput ? { error: { key: 'ui.form.errDate' } } : required ? REQUIRED : { value: null };
        const d = new Date(control.value);
        return Number.isNaN(d.getTime()) ? { error: { key: 'ui.form.errDate' } } : { value: d.toISOString() };
      },
      set: (v) => { control.value = /^\d{4}-\d\d-\d\dT\d\d:\d\d$/.test(v || '') ? v : localDateTime(v); },
    };
  },
  color(f, common, initial, changed, required) {
    // Farbwähler und Textfeld nebeneinander; „keine Farbe“ ist ein leeres Textfeld
    const control = textControl(f, common, { type: 'text', class: 'input mono', placeholder: '#rrggbb' }, initial, () => { sync(); changed(); });
    const pick = h('input', { type: 'color', class: 'color-pick', 'aria-label': t('ui.form.pickColor'), disabled: common.disabled });
    const sync = () => { if (/^#[0-9a-f]{6}$/i.test(control.value)) pick.value = control.value; };
    pick.addEventListener('input', () => { control.value = pick.value; changed(); });
    pick.value = '#35548c';
    sync();
    return {
      control, box: h('div', { class: 'input-color' }, pick, control), extra: [pick], raw: () => control.value,
      read: () => { const s = control.value.trim(); return !s ? (required ? REQUIRED : { value: null }) : /^#[0-9a-f]{6}$/i.test(s) ? { value: s.toLowerCase() } : { error: { key: 'ui.form.errColor' } }; },
      set: (v) => { control.value = v ?? ''; sync(); },
    };
  },
  custom(f, common, initial, changed, required, id) {
    // eigener Baustein: f.control({ id, value, changed, describedBy }) → Element mit getValue(), setValue(v)
    const c = f.control({ id, value: initial, changed, describedBy: common['aria-describedby'], disabled: common.disabled });
    return { control: c, raw: () => c.getValue(), read: () => { const v = c.getValue(); return required && (v == null || v === '' || (Array.isArray(v) && !v.length)) ? REQUIRED : { value: v }; }, set: (v) => c.setValue(v), group: !c.matches('input, select, textarea') };
  },
};
TYPES.email = TYPES.url = TYPES.text;
TYPES.int = TYPES.number;

function buildField(f, prefix, initial, changed) {
  const id = prefix + '-' + f.name.replace(/[^\w-]/g, '_');
  const err = h('div', { class: 'field-error', id: id + '-err', hidden: true, 'aria-live': 'polite' });
  const help = f.help || f.helpText ? h('div', { class: 'field-help', id: id + '-help' }, f.help ? t(f.help, f.helpArgs) : f.helpText) : null;
  const required = !f.optional && f.type !== 'bool';
  const common = {
    id, name: f.name, 'aria-describedby': [help && id + '-help', id + '-err'].filter(Boolean).join(' '), disabled: !!f.locked,
    placeholder: f.placeholder ? t(f.placeholder) : f.secretSet ? t('ui.form.unchanged') : f.example,
  };
  const make = TYPES[f.type || 'text'];
  if (!make) throw new Error('form: unbekannte Feldart ' + f.type);
  const c = make(f, common, initial, changed, required && !(f.type === 'password' && f.secretSet), id);
  if (required && !c.group && f.type !== 'select') c.control.setAttribute('aria-required', 'true');
  const labelText = h('span', {}, f.label ? t(f.label, f.labelArgs) : f.text);
  const locked = f.locked ? h('div', { class: 'field-locked' }, icon('lock', { size: 13 }), t(f.lockedHint || 'ui.form.locked', f.lockedArgs)) : null;
  let row;
  if (f.type === 'bool') {
    row = h('div', { class: ['field', 'field-bool', f.locked && 'is-locked', f.wide && 'field-wide', f.newRow && 'field-start'] },
      h('label', { class: 'switch-row', for: id }, c.control, h('span', { class: 'choice-text' }, labelText, help)), locked, err);
  } else {
    const optional = f.optional && !f.hideOptional ? h('span', { class: 'field-opt' }, t('ui.form.optional')) : null;
    const unit = f.unit ? h('span', { class: 'field-unit' }, f.unit) : null;
    const label = h(c.group ? 'div' : 'label', { class: 'field-label', for: c.group ? undefined : id, id: id + '-label' }, labelText, optional);
    row = h('div', { class: ['field', 'field-' + (f.type || 'text'), f.width && 'field-' + f.width, f.wide && 'field-wide', f.newRow && 'field-start', f.locked && 'is-locked'] },
      label, unit ? h('div', { class: 'input-unit' }, c.box || c.control, unit) : c.box || c.control, locked, help, err);
  }
  return {
    f, row, err, control: c.control, read: c.read, raw: c.raw, set: c.set, restore: c.restore || c.set, saved: c.saved,
    focus: () => (c.control.matches('input, select, textarea') ? c.control : c.control.querySelector('input:not([disabled]), select, textarea, button'))?.focus(),
    setDisabled: (b) => {
      if (c.control.setDisabled) { c.control.setDisabled(b); return; }
      for (const x of [c.control, ...(c.extra || []), ...c.control.querySelectorAll('input, select, textarea, button')]) if ('disabled' in x) x.disabled = b;
    },
  };
}

/** Geheimes Feld mit Knopf „Anzeigen“, damit man lange Kennwörter prüfen kann. */
export function revealable(input) {
  const btn = button({ icon: 'eye', title: 'ui.form.showSecret', kind: 'ghost', size: 'small', className: 'secret-toggle', pressed: false });
  btn.addEventListener('click', () => {
    const show = input.type === 'password';
    input.type = show ? 'text' : 'password';
    btn.setAttribute('aria-pressed', String(show));
    replace(btn, icon(show ? 'eyeOff' : 'eye'));
  });
  return h('div', { class: 'input-secret' }, input, btn);
}

function textChecks(f, s) {
  if (f.minLength && s.length < f.minLength) return { error: { key: 'ui.form.errMinLength', args: { min: f.minLength } } };
  if (f.maxLength && s.length > f.maxLength) return { error: { key: 'ui.form.errMaxLength', args: { max: f.maxLength } } };
  if (f.pattern && !new RegExp('^(?:' + f.pattern + ')$', 'u').test(s)) return { error: { key: f.patternError || 'ui.form.errPattern' } };
  return null;
}
