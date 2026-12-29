// The look the viewer pages share with the private phone system's admin UI: theme.css holds it (a
// copy of the admin UI's), viewer.css and overview.css only use it, and theme.js picks dark or light.

import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';

const read = (name) => readFileSync(new URL(`../../src/Capture/wwwroot/${name}`, import.meta.url), 'utf8').replaceAll('\r\n', '\n');
const plain = (css) => css.replace(/\/\*[\s\S]*?\*\//g, '');
const theme = plain(read('theme.css'));
const styles = { 'viewer.css': plain(read('viewer.css')), 'overview.css': plain(read('overview.css')) };

test('colours and sizes of type are written in theme.css alone', () => {
  for (const [name, css] of Object.entries(styles)) {
    // In what is set, not in what it is set for: #add-address is a field's name.
    const set = [...css.matchAll(/\{([^{}]*)\}/g)].map((rule) => rule[1]).join('\n');
    assert.deepEqual(set.match(/#[0-9a-fA-F]{3,8}\b|\b(?:rgb|rgba|hsl|hsla)\(/g) ?? [], [], name);
    assert.deepEqual(css.match(/font-size:\s*[\d.]+\w*/g) ?? [], [], name);
    assert.deepEqual(css.match(/prefers-color-scheme/g) ?? [], [], `${name}: theme.js picks the mode`);
  }
});

test('every value the pages use is there', () => {
  const css = Object.values(styles).join('\n');
  const set = new Set([...`${theme}\n${css}`.matchAll(/(--[\w-]+)\s*:/g)].map((match) => match[1]));
  // --aspect and --columns are set by the page's own code (tiles.js), each with a value to go by until then.
  const used = [...css.matchAll(/var\((--[\w-]+)\)/g)].map((match) => match[1]);
  assert.deepEqual([...new Set(used)].filter((name) => !set.has(name)), []);
});

test('each page has the look, picked before it is drawn, and a button that switches it', () => {
  for (const name of ['index.html', 'overview.html']) {
    const html = read(name);
    const head = html.slice(0, html.indexOf('</head>'));
    assert.match(head, /<script src="theme\.js"><\/script>[\s\S]*href="theme\.css"[\s\S]*href="viewer\.css"/, name);
    assert.match(html, /<button id="theme-switch"/, name);
  }
});

/** Runs theme.js in a page as far as it needs one: what is remembered, what Windows says, and whether the page is in another's frame. */
function open({ saved = null, windows = 'dark', framed = false, storageFails = false } = {}) {
  const listeners = {};
  const kept = new Map(saved ? [['theme', saved]] : []);
  const refuse = () => { throw new Error('refused'); };
  const light = { matches: windows === 'light', addEventListener: (_, tell) => { listeners.system = tell; } };
  const button = { hidden: true, attributes: {}, setAttribute(name, value) { this.attributes[name] = value; }, addEventListener: (_, tell) => { listeners.click = tell; } };
  const document = {
    documentElement: { dataset: {} },
    getElementById: (id) => (id === 'theme-switch' ? button : null),
    addEventListener: (_, tell) => { listeners.ready = tell; },
  };
  const window = {
    localStorage: storageFails ? { getItem: refuse, setItem: refuse } : { getItem: (key) => kept.get(key) ?? null, setItem: (key, value) => kept.set(key, value) },
    matchMedia: () => light,
    addEventListener: (_, tell) => { listeners.storage = tell; },
  };
  window.parent = framed ? {} : window;
  new Function('window', 'document', read('theme.js'))(window, document);
  const before = document.documentElement.dataset.theme;
  listeners.ready();
  return {
    before,
    button,
    kept,
    shown: () => document.documentElement.dataset.theme,
    click: () => listeners.click(),
    windowsTurns: (mode) => { light.matches = mode === 'light'; listeners.system(); },
    elsewhere: (mode) => { kept.set('theme', mode); listeners.storage({ key: 'theme' }); },
  };
}

test('the page has Windows\' own mode until one is picked, which it remembers', () => {
  const page = open({ windows: 'light' });
  assert.equal(page.before, 'light', 'before the page is drawn');
  assert.equal(page.button.hidden, false);
  assert.equal(page.button.attributes['aria-label'], 'Switch to dark mode');
  page.windowsTurns('dark');
  assert.equal(page.shown(), 'dark');

  page.click();
  assert.equal(page.shown(), 'light');
  assert.equal(page.kept.get('theme'), 'light');
  assert.equal(page.button.attributes['aria-label'], 'Switch to dark mode');
  page.windowsTurns('dark');
  assert.equal(page.shown(), 'light', 'the one picked stays');

  assert.equal((open({ windows: 'light', saved: 'dark' })).before, 'dark');
  assert.equal((open({ windows: 'light', saved: 'purple' })).before, 'light');
});

test('inside the admin UI it has the mode picked there, and leaves the switch to it', () => {
  const page = open({ saved: 'light', framed: true });
  assert.equal(page.shown(), 'light');
  assert.equal(page.button.hidden, true);
  page.elsewhere('dark');
  assert.equal(page.shown(), 'dark');
});

test('a browser that remembers nothing still shows the page, and still switches', () => {
  const page = open({ windows: 'dark', storageFails: true });
  assert.equal(page.shown(), 'dark');
  page.click();
  assert.equal(page.shown(), 'light');
});
