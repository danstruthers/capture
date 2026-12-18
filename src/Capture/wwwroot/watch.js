// What this window watches, and how: the streams ticked under Watch, those popped out into windows
// of their own, and this window's own video method; and the select message that tells the capture
// client, so that it sends (and has to encode) nothing else.

import { sentence } from './format.js';
import { el, log } from './dom.js';
import { muted } from './playback.js';
import { selectMessage, SOURCE_KIND, STOPPED } from './protocol.js';
import { invalidate } from './render-scheduler.js';
import { role } from './role.js';
import { send, session, sourceById, sourceName } from './session.js';
import { selectionTalkBack } from './talk-back-panel.js';

/** Streams the person has chosen not to watch in this window. */
export const deselected = new Set();

/** Streams shown in windows of their own, by stream id. */
export const popouts = new Map();

/**
 * How this window gets its video, whatever the capture client sends other viewers: "h264", "vp8"
 * or "jpeg", or null to follow the capture client's video method. Set by ?video=, and by the window
 * itself when WebRTC does not work here (see webrtcFailed) or the browser cannot play H.264 (see
 * chooseOwnVideoMode). Changed only by setOwnVideoMode.
 */
export let ownVideoMode = null;

/** How long between looks for pop-out windows that have been closed. */
const POPOUT_POLL_MS = 500;

// A pop-out window's size: at most 1280 wide or 60% of the screen, the picture's shape, and room
// for the window's title.
const POPOUT_MAX_WIDTH = 1280;
const POPOUT_SHARE_OF_SCREEN = 0.6;
const POPOUT_TITLE_HEIGHT = 40;

/** The key of what the list under Watch shows, so that it is rebuilt only when it would look different. */
let screenListKey = '';

/** How this window gets its video now: its own choice, or the capture client's method. */
export function videoMode(state) {
  return ownVideoMode ?? state?.video.mode ?? null;
}

/**
 * Sets this window's own video method ("h264", "vp8", "jpeg", or null to follow the capture client's),
 * and tells the capture client.
 */
export function setOwnVideoMode(mode) {
  ownVideoMode = mode;
  resendSelection();
  invalidate();
}

/** The streams this window shows now: none while streaming is stopped. */
export function shownSources(state) {
  return state && state.streaming.state !== STOPPED ? role.wantedSources(state.sources) : [];
}

/**
 * Tells the capture client which streams this window shows, so it is sent (and has to encode)
 * nothing else; only when that has changed since it was last told, unless <resend>.
 */
export function syncSelection(resend = false) {
  const s = session;
  if (!s?.state || s.socket.readyState !== WebSocket.OPEN) {
    return;
  }
  // A muted page asks for no audio, so that the capture client can close its audio devices.
  const ids = shownSources(s.state).map((source) => source.id).sort();
  // The main window may also send back its camera and microphone (talk-back-panel.js).
  const message = selectMessage(ids, role.playsAudio && !muted, ownVideoMode, null, role.hasControls ? selectionTalkBack() : null);
  const key = JSON.stringify(message);
  if (resend || key !== s.lastSelection) {
    s.lastSelection = key;
    send(message);
  }
}

/** Tells the capture client this window's selection again, even if it has been told it already. */
export function resendSelection() {
  syncSelection(true);
}

/** The list under Watch: a tick box and a pop-out button per stream. */
export function renderScreenList() {
  if (!role.hasControls) {
    return;
  }

  const sources = session?.state?.sources ?? [];
  // Everything the list shows, so that it is rebuilt exactly when it would look different.
  const key = JSON.stringify([session !== null, sources.map((s) => [s.id, s.name, s.monitor, s.width, s.height, s.primary, s.screens, s.problem]), [...deselected], [...popouts.keys()]]);
  if (key === screenListKey) {
    return;
  }
  screenListKey = key;

  if (sources.length === 0) {
    const empty = document.createElement('li');
    empty.className = 'empty';
    empty.textContent = session ? 'The capture client offers no screens.' : 'Connect to see the screens.';
    el.screens.replaceChildren(empty);
    return;
  }

  el.screens.replaceChildren(...sources.map((source) => {
    const item = document.createElement('li');
    const poppedOut = popouts.has(source.id);

    const label = document.createElement('label');
    const box = document.createElement('input');
    box.type = 'checkbox';
    box.dataset.source = source.id;
    box.checked = !deselected.has(source.id) && !poppedOut;
    box.disabled = poppedOut;
    box.addEventListener('change', () => {
      if (box.checked) {
        deselected.delete(source.id);
      } else {
        deselected.add(source.id);
      }
      invalidate();
    });
    const name = document.createElement('span');
    name.className = 'screen-name';
    name.textContent = source.name;
    label.append(box, name);

    const button = document.createElement('button');
    button.type = 'button';
    button.dataset.source = source.id;
    button.textContent = poppedOut ? 'Bring back' : 'Pop out';
    button.setAttribute('aria-label', `${button.textContent}: ${source.name}`);
    button.addEventListener('click', () => (poppedOut ? bringBack(source.id) : popOut(source.id)));

    const detail = document.createElement('span');
    detail.className = 'screen-detail';
    const parts = [`${source.width} × ${source.height}`];
    if (source.monitor) {
      parts.push(source.monitor);
    }
    if (source.kind === SOURCE_KIND.camera) {
      parts.push('camera');
    } else if (source.kind === SOURCE_KIND.region) {
      parts.push(`region at ${source.left}, ${source.top}`);
    } else if (source.kind === SOURCE_KIND.window) {
      parts.push('a window, followed as it moves');
    }
    if (source.primary) {
      parts.push('primary');
    }
    if (source.screens.length > 1) {
      parts.push(`screens ${source.screens.join(', ')}`);
    }
    if (poppedOut) {
      parts.push('in its own window');
    }
    detail.textContent = parts.join(' · ');

    item.append(label, button, detail);
    if (source.problem) {
      const problem = document.createElement('span');
      problem.className = 'screen-detail problem';
      problem.textContent = sentence(source.problem);
      item.append(problem);
    }
    return item;
  }));
}

// ---------------------------------------------------------------------------------------------
// Pop-out windows
// ---------------------------------------------------------------------------------------------

export function popOut(id) {
  const s = session;
  const source = sourceById(id);
  if (!s || !source) {
    return;
  }

  const existing = popouts.get(id);
  if (existing && !existing.closed) {
    existing.focus();
    return;
  }

  const width = Math.min(POPOUT_MAX_WIDTH, Math.round(screen.availWidth * POPOUT_SHARE_OF_SCREEN));
  const height = Math.round((width * source.videoHeight) / source.videoWidth) + POPOUT_TITLE_HEIGHT;
  const url = new URL(location.pathname, location.href);
  url.searchParams.set('popout', id);
  url.searchParams.set('url', s.url);
  url.searchParams.set('autoconnect', '');
  if (ownVideoMode) {
    url.searchParams.set('video', ownVideoMode); // a window that fell back to JPEG, or took VP8, opens its pop-outs that way too
  }
  url.hash = location.hash; // the relay, if this window has one (relay.js)

  const win = window.open(url.href, `capture-${id}`, `popup,width=${width},height=${height}`);
  if (!win) {
    log(`The browser blocked the window for ${source.name}. Allow pop-ups for this page and try again.`, 'error');
    return;
  }

  popouts.set(id, win);
  log(`${source.name} is in a window of its own`);
  invalidate();
}

export function closeWindow(win) {
  try {
    win?.close();
  } catch {
    // Already gone.
  }
}

/** Ends a pop-out window: its screen is shown in this window again. */
function bringBack(id) {
  closeWindow(popouts.get(id));
  screensBack([id]);
}

/** Screens whose pop-out windows have gone: they are shown here again. */
function screensBack(ids) {
  for (const id of ids) {
    popouts.delete(id);
    log(`${sourceName(id)} is back in this window`);
  }
  invalidate();
}

export function closePopouts() {
  popouts.forEach(closeWindow);
  popouts.clear();
}

/** A pop-out that is closed (by its own button, the window's close box or anything else) returns its screen here. */
export function watchPopouts() {
  setInterval(() => {
    const closed = [...popouts].filter(([, win]) => win.closed).map(([id]) => id);
    if (closed.length > 0) {
      screensBack(closed);
    }
  }, POPOUT_POLL_MS);
}
