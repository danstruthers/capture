// Capture Overview
//
// One page for watching several PCs at once: a tile for each PC with a small live picture, whether
// it is recording (and if paused, why), what is kept private there, its problems and free space,
// and a link to its own viewer page. It is served by every capture client at /overview, and
// connects to each PC it lists, the one that served it or any other.
//
// The parts:
//   overview-list.js    the list of PCs: from the page's address (?pc=), the form, and this browser's storage
//   pc-connection.js    one PC's connection: one stream as JPEG pictures, its state, its status
//   overview-status.js  the words on a PC's tile
//   connection-status.js, protocol.js, format.js, render-scheduler.js: shared with the viewer
//
// Each PC's tile is drawn from its connection by render() below, whenever something has called
// invalidate().

import { entryParameter, loadEntries, overviewLink, parseEntry, readOverviewPage, saveEntries, viewerLink } from './overview-list.js';
import { describePc } from './overview-status.js';
import { PcConnection } from './pc-connection.js';
import { invalidate, setRenderer } from './render-scheduler.js';

const byId = (id) => document.getElementById(id);

/** JavaScript errors nothing handled, since the page opened: kept for checks, and shown under the form. */
const pageErrors = [];

/** The PCs listed, in order, each with its tile and connection. */
const pcs = [];

/** localStorage, or null where the browser does not offer it (reaching it can throw). */
function browserStorage() {
  try {
    return window.localStorage ?? null;
  } catch {
    return null;
  }
}

/** Whether the list came from the page's address: the address is then kept in step with it. */
let listInAddress = false;

/** One PC's tile and connection. */
class PcTile {
  constructor(entry) {
    this.entry = entry;
    this.element = byId('pc-template').content.firstElementChild.cloneNode(true);
    const part = (selector) => this.element.querySelector(selector);
    this.label = part('.pc-label');
    this.dot = part('.pc-dot');
    this.open = part('.pc-open');
    this.canvas = part('canvas');
    this.wait = part('.pc-wait');
    this.headline = part('.pc-headline');
    this.problems = part('.pc-problems');
    this.privacy = part('.pc-privacy');
    this.details = part('.pc-details');
    this.retry = part('.pc-retry');
    this.description = null;

    this.label.textContent = entry.label;
    this.label.title = new URL(entry.address).host;
    this.open.href = viewerLink(entry);
    part('.pc-remove').addEventListener('click', () => removePc(this));
    this.retry.addEventListener('click', () => this.connection.start());

    this.connection = new PcConnection(entry, {
      changed: invalidate,
      draw: (bitmap) => this.draw(bitmap),
      clear: () => {
        this.canvas.hidden = true;
        invalidate();
      },
    }, location);
  }

  draw(bitmap) {
    if (this.canvas.width !== bitmap.width || this.canvas.height !== bitmap.height) {
      this.canvas.width = bitmap.width;
      this.canvas.height = bitmap.height;
    }
    this.canvas.getContext('2d').drawImage(bitmap, 0, 0);
    this.canvas.hidden = false;
  }

  render() {
    const d = describePc(this.connection.facts);
    this.description = d;
    this.element.dataset.status = d.status;
    this.dot.hidden = !d.recording;
    setText(this.headline, d.headline);
    setText(this.wait, d.wait);
    this.wait.hidden = d.wait === '';
    setItems(this.problems, d.problems);
    setItems(this.privacy, d.privacy);
    setItems(this.details, d.details);
    this.retry.hidden = d.status !== 'refused';
  }
}

function setText(element, text) {
  if (element.textContent !== text) {
    element.textContent = text;
  }
}

/** Fills a list with one item per line, changing it only when the lines changed. */
function setItems(list, lines) {
  const joined = lines.join('\n');
  if (list.dataset.lines === joined) {
    return;
  }
  list.dataset.lines = joined;
  list.replaceChildren(...lines.map((line) => {
    const item = document.createElement('li');
    item.textContent = line;
    return item;
  }));
  list.hidden = lines.length === 0;
}

/** Draws every tile, the summary line and the link to the list. */
function render() {
  for (const pc of pcs) {
    pc.render();
  }
  byId('empty').hidden = pcs.length > 0;

  const count = (status) => pcs.filter((pc) => pc.description?.status === status).length;
  const troubled = pcs.filter((pc) => pc.description?.problems.length > 0).length;
  const unreachable = pcs.length - count('recording') - count('paused') - count('stopped') - count('connecting');
  const parts = [`${pcs.length} PC${pcs.length === 1 ? '' : 's'}`];
  for (const [n, text] of [[count('recording'), 'recording'], [count('paused'), 'paused'], [troubled, 'with problems'], [unreachable, 'not connected']]) {
    if (n > 0) {
      parts.push(`${n} ${text}`);
    }
  }
  const summary = byId('summary');
  setText(summary, pcs.length === 0 ? 'No PCs listed' : parts.join(' · '));
  summary.dataset.state = troubled > 0 || unreachable > 0 ? 'error' : count('connecting') > 0 ? 'connecting' : pcs.length > 0 ? 'live' : 'idle';

  const entries = pcs.map((pc) => pc.entry);
  byId('list-link').href = overviewLink(location, entries);
}

/** Puts a tile for the PC on the overview, and connects to it. */
function addPc(entry) {
  const tile = new PcTile(entry);
  pcs.push(tile);
  byId('pcs').append(tile.element);
  tile.connection.start();
}

/** Takes a PC's tile off the overview. */
function removePc(tile) {
  const index = pcs.indexOf(tile);
  if (index >= 0) {
    const [pc] = pcs.splice(index, 1);
    pc.connection.stop();
    pc.element.remove();
  }
  listChanged();
}

/** Remembers the list, and keeps the page's address in step when the list came from it. */
function listChanged() {
  const entries = pcs.map((pc) => pc.entry);
  saveEntries(browserStorage(), entries);
  if (listInAddress) {
    history.replaceState(null, '', overviewLink(location, entries));
  }
  invalidate();
}

function say(text, kind = 'info') {
  const note = byId('add-note');
  note.textContent = text;
  note.dataset.kind = kind;
}

function wireForm() {
  byId('add-form').addEventListener('submit', (event) => {
    event.preventDefault();
    const parsed = parseEntry(byId('add-address').value, location.protocol);
    if (!parsed) {
      say('That is not the address of a capture client: give http://, https://, ws:// or wss://, the PC and its port, as the capture client shows it at startup.', 'error');
      byId('add-address').focus();
      return;
    }
    const label = byId('add-label').value.trim();
    const token = byId('add-token').value.trim();
    const entry = { label: label || parsed.label, address: parsed.address, token: token || parsed.token };

    const existing = pcs.find((pc) => pc.entry.address === entry.address);
    if (existing) {
      // The same PC again: in place of the old entry (a new label or token, say), connected anew.
      existing.connection.stop();
      const index = pcs.indexOf(existing);
      const tile = new PcTile(entry);
      pcs[index] = tile;
      existing.element.replaceWith(tile.element);
      tile.connection.start();
    } else {
      addPc(entry);
    }
    say(`Added ${entry.label}${entry.token ? '' : ', without a token'}.`);
    byId('add-form').reset();
    listChanged();
  });
}

// For the browser console and automated checks.
window.captureOverview = {
  /** Each PC: its label, address (without the token) and what its tile says. */
  get tiles() {
    return pcs.map((pc) => ({
      label: pc.entry.label,
      address: pc.entry.address,
      link: pc.open.href,
      pictures: pc.connection.pictures.shown,
      ...(pc.description ?? describePc(pc.connection.facts)),
    }));
  },
  /** JavaScript errors nothing handled, since the page opened. */
  get errors() {
    return [...pageErrors];
  },
  /** What each PC is listed as, as pc= gives it (with the tokens). */
  get list() {
    return pcs.map((pc) => entryParameter(pc.entry));
  },
};

function recordPageError(message) {
  pageErrors.push(message);
  say(`Page error: ${message}`, 'error');
}

function start() {
  window.addEventListener('error', (event) => recordPageError(event.error?.message ?? event.message));
  window.addEventListener('unhandledrejection', (event) => recordPageError(event.reason?.message ?? String(event.reason)));
  window.addEventListener('pagehide', () => pcs.forEach((pc) => pc.connection.stop()));

  for (const element of document.querySelectorAll('.page-origin')) {
    element.textContent = location.origin;
  }
  const storage = browserStorage();
  if (!saveEntries(storage, loadEntries(storage))) {
    byId('storage-note').textContent = ', when the browser lets it: this one does not, so keep the link to this list instead';
  }

  setRenderer(render);
  wireForm();

  // The page's address lists the PCs, or else the list remembered in this browser is used. A list
  // from the address replaces the remembered one only once it is changed here.
  const page = readOverviewPage(location);
  listInAddress = page.given;
  const entries = page.given ? page.entries : loadEntries(storage);
  if (page.unreadable.length > 0) {
    say(`Not the address of a capture client, left out: ${page.unreadable.join(', ')}`, 'error');
  }
  for (const entry of entries) {
    addPc(entry);
  }
  invalidate();
}

start();
