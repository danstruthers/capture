// The overview's list of PCs: read from the page's own address, remembered in this browser, and
// the addresses worked out from each entry (its WebSocket, its viewer page, its status). Nothing
// here touches the page, so it can be tested without one.
//
//   /overview?pc=<label>,<address>&pc=...   one PC for each pc=; the label and its comma may be left out
//
// <address> is what the capture client shows at startup (http://192.168.1.20:8081/?token=...), or
// its WebSocket address (ws://192.168.1.20:8081/?token=...), or just host:port, which then gets the
// page's own kind of address (ws:// for a page opened over http://, wss:// over https://) and port
// 8081 if none is given. The token is the address's ?token=; the view-only token (--view-token) is
// the one to use, since the overview only watches. In a link typed by hand, an address may carry
// nothing but its token: a second & would start the next parameter of the overview's own address.

/** Where the list is remembered in this browser (localStorage). */
export const STORAGE_KEY = 'capture-overview-pcs';

/** The capture client's port unless it was given another (--port). */
export const DEFAULT_PORT = 8081;

/**
 * One PC in the overview.
 * @typedef {object} PcEntry
 * @property {string} label    what the overview calls it: the label given, or else its host name
 * @property {string} address  its WebSocket, without the token: "ws://192.168.1.20:8081/" (or wss://)
 * @property {string} token    the token it is watched with; '' for none
 */

const SCHEME = /(?:wss?|https?):\/\//i;

/**
 * Reads one entry, as given in pc= or typed into the page's form: "[label,]address". Null for one
 * that is not an address of a capture client.
 * @param {string} text
 * @param {string} [pageProtocol] the overview page's own protocol ('http:' or 'https:'), for an address given without one
 * @returns {PcEntry|null}
 */
export function parseEntry(text, pageProtocol = 'http:') {
  const given = String(text ?? '').trim();
  let label = '';
  let rest = given;
  const scheme = SCHEME.exec(given);
  if (scheme) {
    // Whatever comes before the address is the label, less the comma (or space) after it.
    label = given.slice(0, scheme.index).replace(/[\s,|]+$/, '');
    rest = given.slice(scheme.index);
  } else {
    const comma = given.indexOf(',');
    if (comma >= 0) {
      label = given.slice(0, comma);
      rest = given.slice(comma + 1);
    }
    rest = rest.trim();
    if (!rest || rest.includes('://')) {
      return null; // nothing, or an address of another kind (ftp://)
    }
    rest = `${pageProtocol === 'https:' ? 'wss' : 'ws'}://${rest}`;
  }

  let url;
  try {
    url = new URL(rest);
  } catch {
    return null;
  }
  const socketScheme = { 'ws:': 'ws', 'http:': 'ws', 'wss:': 'wss', 'https:': 'wss' }[url.protocol];
  if (!socketScheme || !url.hostname) {
    return null;
  }

  const host = !scheme && !url.port ? `${url.host}:${DEFAULT_PORT}` : url.host;
  return {
    label: label.trim() || url.hostname,
    address: `${socketScheme}://${host}/`,
    token: url.searchParams.get('token') ?? '',
  };
}

/**
 * What the page's own address lists.
 * @param {{protocol: string, search: string}} location the page's location
 * @returns {{entries: PcEntry[], unreadable: string[], given: boolean}}
 *   entries: the PCs, an entry given twice (the same address and token) once; unreadable: the pc= values
 *   that are not addresses; given: whether there was any pc=
 */
export function readOverviewPage(location) {
  const values = new URLSearchParams(location.search).getAll('pc');
  const entries = [];
  const unreadable = [];
  for (const value of values) {
    const entry = parseEntry(value, location.protocol);
    if (!entry) {
      unreadable.push(value);
    } else if (!entries.some((other) => other.address === entry.address && other.token === entry.token)) {
      entries.push(entry);
    }
  }
  return { entries, unreadable, given: values.length > 0 };
}

/** One entry as pc= gives it: "label,ws://host:port/?token=..." (no label when it is the host name). */
export function entryParameter(entry) {
  const address = new URL(entry.address);
  if (entry.token) {
    address.searchParams.set('token', entry.token);
  }
  return entry.label === address.hostname ? address.href : `${entry.label},${address.href}`;
}

/**
 * The overview's own address listing these PCs, as a link to keep or pass on. It holds the
 * tokens. Only what would end or change a parameter is escaped, so that it stays readable.
 * @param {{origin: string, pathname: string}} location the page's location
 * @param {PcEntry[]} entries
 */
export function overviewLink(location, entries) {
  const escape = (text) => text.replace(/[%&#+\s]/g, (character) => encodeURIComponent(character));
  const query = entries.map((entry) => `pc=${escape(entryParameter(entry))}`).join('&');
  return `${location.origin}${location.pathname}${query ? `?${query}` : ''}`;
}

/** The PC's address over HTTP (http:// for ws://, https:// for wss://), at <path>, with its token if <withToken>. */
function httpAddress(entry, path, withToken) {
  const socket = new URL(entry.address);
  const address = new URL(`${socket.protocol === 'wss:' ? 'https' : 'http'}://${socket.host}${path}`);
  if (withToken && entry.token) {
    address.searchParams.set('token', entry.token);
  }
  return address.href;
}

/**
 * Where the overview connects to the PC: its WebSocket with the token, asking up front for no
 * stream and no sound, as JPEG pictures, so that nothing is sent before the overview has chosen
 * the one stream it shows (with its select message).
 * @param {PcEntry} entry
 */
export function socketAddress(entry) {
  const address = new URL(entry.address);
  if (entry.token) {
    address.searchParams.set('token', entry.token);
  }
  address.searchParams.set('select', '');
  address.searchParams.set('audio', '0');
  address.searchParams.set('video', 'jpeg');
  return address.href;
}

/** The PC's own viewer page, with the token: the overview's "Open viewer" link. */
export function viewerLink(entry) {
  return httpAddress(entry, '/', true);
}

/** The PC's status (GET /health, for the free space), with the token. */
export function healthAddress(entry) {
  return httpAddress(entry, '/health', true);
}

/** The PC's page, without the token: asked for to tell a PC that turned the overview away from one that cannot be reached. */
export function probeAddress(entry) {
  return httpAddress(entry, '/', false);
}

/**
 * Why a page opened at <pageProtocol> cannot connect to this PC at all, or null if it can: a page
 * opened over https:// may not open a ws:// connection (browsers block it as mixed content).
 * @param {PcEntry} entry
 * @param {string} pageProtocol
 */
export function connectionBlocked(entry, pageProtocol) {
  return pageProtocol === 'https:' && entry.address.startsWith('ws:')
    ? 'This overview was opened over https://, and browsers do not let such a page connect to a ws:// address. '
      + 'Open the overview over http://, or give this PC a certificate (--cert) and its wss:// address.'
    : null;
}

/** Whether <value> is a list of entries as saveEntries writes them. */
function isEntryList(value) {
  return Array.isArray(value) && value.every((entry) => entry !== null && typeof entry === 'object'
    && typeof entry.label === 'string' && typeof entry.address === 'string' && typeof entry.token === 'string');
}

/**
 * The list remembered in this browser; empty if there is none, or it cannot be read.
 * @param {Storage|null} storage localStorage, or null where the browser does not offer it
 * @returns {PcEntry[]}
 */
export function loadEntries(storage) {
  try {
    const saved = JSON.parse(storage?.getItem(STORAGE_KEY) ?? '[]');
    return isEntryList(saved) ? saved.filter((entry) => parseEntry(entry.address) !== null) : [];
  } catch {
    return []; // storage refused (private window, blocked site data) or not JSON
  }
}

/**
 * Remembers the list in this browser; false if the browser would not keep it.
 * @param {Storage|null} storage
 * @param {PcEntry[]} entries
 */
export function saveEntries(storage, entries) {
  try {
    if (!storage) {
      return false;
    }
    storage.setItem(STORAGE_KEY, JSON.stringify(entries.map(({ label, address, token }) => ({ label, address, token }))));
    return true;
  } catch {
    return false;
  }
}
