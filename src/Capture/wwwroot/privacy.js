// Privacy: redactions drawn over the screens (with the redaction layers of redaction.js), the
// Privacy section that lists them, and screens, the cameras and the sound paused on their own.

import { camerasOf } from './cameras.js';
import { clearControlError, REMOTE_CONTROL_OFF, sendCommand } from './controls.js';
import { el, log } from './dom.js';
import { PAUSE_REASON_LABEL, redactionsDrawnOn, redactMessage, REDACTION_AUDIO, REDACTION_COLOR, REDACTION_KIND, REDACTION_KIND_LABEL, REDACTION_VIDEO, SOURCE_KIND } from './protocol.js';
import { MIN_REDACTION_SIZE, pointOnDesktop } from './redaction.js';
import { invalidate } from './render-scheduler.js';
import { role } from './role.js';
import { sendRequest, session } from './session.js';
import { tiles } from './tiles.js';

/** How long a redaction moved here is shown where it was moved to before the state confirms it. */
const MOVE_CONFIRM_MS = 3000;

/**
 * This window's part in redacting. The redactions themselves are the capture client's
 * (state.privacy.redactions); these are what the person is doing to them.
 */
const redacting = {
  drawing: false,  // dragging over a screen draws a new box
  draft: null,     // the box drawn, not yet sent: {left, top, width, height} in desktop pixels
  selected: null,  // the id of the redaction clicked
  moved: null,     // {id, rect, dragging, until}: shown in place of the state's while it is moved, and until the state has it
};

/** The key of what the Privacy section shows, so that it is rebuilt only when it would look different. */
let privacyKey = '';

/** What the redactions do to the sound now, for people; null when they leave it alone. */
export function describeSoundPrivacy(audio) {
  return audio === REDACTION_AUDIO.mute ? 'The sound is muted while card details or other sensitive data are redacted.'
    : audio === REDACTION_AUDIO.garble ? 'The sound is garbled while card details or other sensitive data are redacted.'
    : null;
}

/** Whether this window may change redactions and pauses. */
function canControlPrivacy(state) {
  return role.hasControls && !!state?.remoteControl;
}

function redactionById(state, id) {
  return state?.privacy?.redactions.find((redaction) => redaction.id === id) ?? null;
}

function sameRect(a, b) {
  return a.left === b.left && a.top === b.top && a.width === b.width && a.height === b.height;
}

function describeRect(rect) {
  return `${rect.width} × ${rect.height} at ${rect.left}, ${rect.top}`;
}

/**
 * How a new redaction is to be, from the choices above the screens: what it hides, how it looks
 * (blank in a colour, or blurred) and, for the kinds that do anything to the sound, what.
 */
function chosenStyle() {
  const kind = el.redactKind.value;
  const look = el.redactLook.value;
  const style = look === REDACTION_VIDEO.blur ? { kind, video: REDACTION_VIDEO.blur } : { kind, video: REDACTION_VIDEO.blank, color: look };
  return kind === REDACTION_KIND.display ? style : { ...style, audio: el.redactSound.value };
}

/** "black", "white", "gray" or "blur": how a redaction (or a style) looks. */
function lookOf(redaction) {
  return redaction.video === REDACTION_VIDEO.blur ? REDACTION_VIDEO.blur : redaction.color ?? REDACTION_COLOR.black;
}

/** "PCI · blur · garbled": what a redaction (or a style) is, for people. One a privacy rule keeps over a window says so. */
function describeStyle(redaction) {
  const sound = { mute: 'muted', garble: 'garbled' }[redaction.audio];
  const kind = REDACTION_KIND_LABEL[redaction.kind] ?? redaction.kind;
  const what = redaction.rule ? `${kind} (rule)` : redaction.fixed ? 'Always' : kind;
  return [what, lookOf(redaction), sound].filter(Boolean).join(' · ');
}

/** Why a redaction cannot be changed from here: where it comes from. */
function fixedBecause(redaction) {
  return redaction.rule
    ? `Kept over a window by the privacy rule "${redaction.rule}": it cannot be changed from here`
    : 'Set in the capture client\'s options: it cannot be removed from here';
}

/** What each tile's layer draws: the capture client's redactions (one being moved where it is being moved to), then the box being drawn. */
function redactionBoxes(state) {
  const boxes = (state?.privacy?.redactions ?? []).map((redaction) => ({
    key: String(redaction.id),
    rect: redacting.moved?.id === redaction.id ? redacting.moved.rect : redaction,
    kind: redaction.kind,
    look: lookOf(redaction),
    label: describeStyle(redaction),
    fixed: redaction.fixed,
    fixedBecause: redaction.fixed ? fixedBecause(redaction) : null,
    selected: redacting.selected === redaction.id,
    draft: false,
  }));
  if (redacting.draft) {
    const style = chosenStyle();
    boxes.push({ key: 'draft', rect: redacting.draft, kind: style.kind, look: lookOf(style), label: describeStyle(style), fixed: false, selected: true, draft: true });
  }
  return boxes;
}

/**
 * Forgets what no longer applies: the drawing, once this window may no longer change redactions;
 * the selection, once its redaction has gone (removed here or elsewhere); and a redaction moved
 * here, once the state has it where it was moved to (or it was refused). Called before the page
 * is drawn, with the state it is drawn from.
 */
export function settleRedacting(state) {
  if (!canControlPrivacy(state)) {
    redacting.drawing = false;
    redacting.draft = null;
  }
  if (redacting.selected !== null && !redactionById(state, redacting.selected)) {
    redacting.selected = null;
  }
  const moved = redacting.moved;
  if (moved && !moved.dragging) {
    const redaction = redactionById(state, moved.id);
    if (!redaction || sameRect(redaction, moved.rect) || performance.now() > moved.until) {
      redacting.moved = null;
    }
  }
}

/** Draws the redactions over every screen tile, and the draw button. */
export function renderRedactions() {
  const state = session?.state ?? null;
  const editable = canControlPrivacy(state);
  const boxes = redactionBoxes(state);
  for (const tile of tiles.values()) {
    if (tile.layer) {
      tile.layer.render(boxes, editable, redacting.drawing);
      tile.zoom.panEnabled = !redacting.drawing;
    }
  }
  el.redactDraw.hidden = !role.hasControls;
  for (const control of [el.redactKind, el.redactLook, el.redactSound]) {
    control.hidden = !role.hasControls;
    control.disabled = !editable;
  }
  el.redactSound.disabled = !editable || el.redactKind.value === REDACTION_KIND.display; // a display redaction leaves the sound alone
  el.redactDraw.disabled = !editable;
  el.redactDraw.setAttribute('aria-pressed', String(redacting.drawing));
  el.redactDraw.textContent = redacting.drawing ? 'Done redacting' : 'Redact an area';
}

/** What the layers report: see RedactionLayer. */
export const redactionHandlers = {
  draw(rect) {
    redacting.draft = rect;
    redacting.selected = null;
    renderRedactions();
  },
  change(key, rect) {
    if (key === 'draft') {
      redacting.draft = rect;
    } else {
      redacting.moved = { id: Number(key), rect, dragging: true, until: 0 };
    }
    renderRedactions();
  },
  done(key) {
    if (key === 'draft') {
      const draft = redacting.draft;
      if (draft && (draft.width < MIN_REDACTION_SIZE || draft.height < MIN_REDACTION_SIZE)) {
        redacting.draft = null; // a click, not a box
      }
    } else if (redacting.moved?.id === Number(key)) {
      const moved = redacting.moved;
      moved.dragging = false;
      moved.until = performance.now() + MOVE_CONFIRM_MS;
      const redaction = redactionById(session?.state, moved.id);
      if (redaction && !sameRect(redaction, moved.rect) && moved.rect.width >= MIN_REDACTION_SIZE && moved.rect.height >= MIN_REDACTION_SIZE) {
        const { left, top, width, height } = moved.rect;
        sendRedact('update', { redaction: moved.id, left, top, width, height }, `move redaction ${moved.id} to ${describeRect(moved.rect)}`);
      } else {
        redacting.moved = null;
      }
    }
    renderRedactions();
  },
  select(key) {
    const id = key === null || key === 'draft' ? null : Number(key);
    redacting.selected = id !== null && redactionById(session?.state, id)?.fixed ? null : id;
    renderRedactions();
  },
  remove(key) {
    if (key === 'draft') {
      redacting.draft = null;
      renderRedactions();
    } else {
      removeRedaction(Number(key));
    }
  },
  apply: applyDraft,
  cancel() {
    redacting.draft = null;
    renderRedactions();
  },
  rectOf(key) {
    if (key === 'draft') {
      return redacting.draft;
    }
    const id = Number(key);
    return redacting.moved?.id === id ? redacting.moved.rect : redactionById(session?.state, id);
  },
  // A drag goes on over whichever screen's tile the pointer is over.
  locate: (event) => pointOnDesktop([...tiles.values()].map((tile) => tile.layer).filter(Boolean), event),
  bounds: () => desktopBounds(session?.state),
};

function sendRedact(action, fields, description) {
  clearControlError();
  log(`Request: ${description}`);
  sendRequest(redactMessage(action, fields));
}

/** The part of the desktop the screens being captured cover, in desktop pixels (a window, whose place moves, aside); null with none. */
function desktopBounds(state) {
  const screens = (state?.sources ?? []).filter(redactionsDrawnOn);
  if (screens.length === 0) {
    return null;
  }
  const left = Math.min(...screens.map((s) => s.left));
  const top = Math.min(...screens.map((s) => s.top));
  const right = Math.max(...screens.map((s) => s.left + s.width));
  const bottom = Math.max(...screens.map((s) => s.top + s.height));
  return { left, top, width: right - left, height: bottom - top };
}

/** Sends the box drawn: from the capture client's next picture on, it is hidden as chosen. */
function applyDraft() {
  const draft = redacting.draft;
  if (!draft) {
    return;
  }
  const style = chosenStyle();
  sendRedact('add', { ...style, ...draft }, `redact ${describeRect(draft)} (${describeStyle(style)})`);
  redacting.draft = null;
  renderRedactions();
}

function removeRedaction(id) {
  sendRedact('remove', { redaction: id }, `stop redaction ${id}`);
  if (redacting.selected === id) {
    redacting.selected = null;
  }
  renderRedactions();
}

/** The screens the capture client captures, by number, from its sources. */
function screenNumbers(state) {
  const numbers = new Set((state?.sources ?? []).filter((source) => source.kind !== SOURCE_KIND.camera).flatMap((source) => source.screens));
  return [...numbers].sort((a, b) => a - b);
}

/** One row of the Privacy list: a name, how it is, and buttons. */
function privacyRow(name, detail, paused, buttons) {
  const item = document.createElement('li');
  item.dataset.paused = paused;
  const text = document.createElement('span');
  text.className = 'privacy-name';
  text.textContent = name;
  const how = document.createElement('span');
  how.className = 'privacy-detail';
  how.textContent = detail;
  const group = document.createElement('span');
  group.className = 'privacy-buttons';
  group.append(...buttons);
  item.append(text, how, group);
  return item;
}

function privacyButton(text, title, enabled, onClick) {
  const button = document.createElement('button');
  button.type = 'button';
  button.textContent = text;
  button.title = title;
  button.disabled = !enabled;
  button.addEventListener('click', onClick);
  return button;
}

/** A pause/resume button for something paused on its own: a screen, the cameras, the microphones, the speakers. */
function pauseButton(target, what, reason, enabled, fields = {}) {
  return reason
    ? privacyButton('Resume', `Capture ${what} again`, enabled, () => sendCommand(target, 'resume', undefined, fields))
    : privacyButton('Pause', `Stop capturing ${what} until resumed; the rest goes on`, enabled, () => sendCommand(target, 'pause', el.privacy.reason.value, fields));
}

function pausedText(reason, running) {
  return reason ? `Paused (${PAUSE_REASON_LABEL[reason] ?? reason})` : running;
}

/** The Privacy section: what can be paused on its own, the redactions, and the badge over the screens. */
export function renderPrivacy(state) {
  const enabled = canControlPrivacy(state);
  const privacy = state?.privacy ?? null;
  el.privacy.reason.disabled = !enabled;
  el.privacy.note.textContent = !state ? 'Connect to keep things out of the capture.'
    : !state.remoteControl ? `${REMOTE_CONTROL_OFF}.`
    : describeSoundPrivacy(privacy?.audio) ?? 'Redact an area over the screens, or pause a screen, the cameras or the sound on its own.';

  // The badge over the screens: whatever is kept out right now.
  const badge = [];
  if (privacy?.audio === REDACTION_AUDIO.mute || privacy?.audio === REDACTION_AUDIO.garble) {
    badge.push(privacy.audio === REDACTION_AUDIO.mute ? 'Sound muted' : 'Sound garbled');
  }
  for (const paused of privacy?.screens ?? []) {
    badge.push(`Screen ${paused.screen} paused`);
  }
  if (privacy?.camera) {
    badge.push(camerasOf(state).streams.length > 1 ? 'Cameras paused' : 'Camera paused');
  }
  if (privacy?.microphone) {
    badge.push('Microphones paused');
  }
  if (privacy?.speakers) {
    badge.push('Speakers paused');
  }
  el.privacyBadge.hidden = badge.length === 0;
  el.privacyBadge.textContent = badge.join(' · ');

  // The style chosen is in it too: the Redact all buttons say which kind, and how.
  const key = JSON.stringify([enabled, privacy, screenNumbers(state), camerasOf(state).streams.map((stream) => stream.selected), state?.audio.enabled ?? false, chosenStyle()]);
  if (key === privacyKey) {
    return;
  }
  privacyKey = key;

  const rows = [];
  if (state) {
    for (const number of screenNumbers(state)) {
      const reason = privacy?.screens.find((paused) => paused.screen === number)?.reason ?? null;
      rows.push(privacyRow(`Screen ${number}`, pausedText(reason, 'Captured'), !!reason, [
        pauseButton('screen', `screen ${number}`, reason, enabled, { screen: number }),
        privacyButton('Redact all', `Hide all of screen ${number}: ${describeStyle(chosenStyle())}, as chosen above the screens`, enabled,
          () => sendRedact('add', { ...chosenStyle(), screen: number }, `redact all of screen ${number} (${describeStyle(chosenStyle())})`)),
      ]));
    }
    // One pause for every camera together.
    const cameras = camerasOf(state).streams;
    if (cameras.some((stream) => stream.selected) || privacy?.camera) {
      const [name, what] = cameras.length > 1 ? ['Cameras', 'every camera'] : ['Camera', 'the camera'];
      rows.push(privacyRow(name, pausedText(privacy?.camera, 'Captured'), !!privacy?.camera, [pauseButton('camera', what, privacy?.camera, enabled)]));
    }
    if (state.audio.enabled) {
      rows.push(privacyRow('Microphones', pausedText(privacy?.microphone, 'Recorded'), !!privacy?.microphone, [pauseButton('microphone', 'the microphones', privacy?.microphone, enabled)]));
      rows.push(privacyRow('Speakers', pausedText(privacy?.speakers, 'Recorded'), !!privacy?.speakers, [pauseButton('speakers', 'the speakers', privacy?.speakers, enabled)]));
    }
  }
  el.privacy.sources.replaceChildren(...rows);

  const redactions = privacy?.redactions ?? [];
  el.privacy.count.textContent = redactions.length ? `(${redactions.length})` : '';
  const items = redactions.map((redaction) => {
    const [label, ...how] = describeStyle(redaction).split(' · ');
    const detail = [...how, describeRect(redaction)].join(' · ');
    const remove = privacyButton('Remove', redaction.fixed ? fixedBecause(redaction) : 'Stop redacting this area', enabled && !redaction.fixed, () => removeRedaction(redaction.id));
    const item = privacyRow(label, detail, false, [remove]);
    item.dataset.id = redaction.id;
    return item;
  });
  if (items.length === 0) {
    const item = document.createElement('li');
    item.className = 'privacy-empty';
    item.textContent = 'None.';
    items.push(item);
  }
  el.privacy.list.replaceChildren(...items);
  el.privacy.clear.disabled = !enabled || !redactions.some((redaction) => !redaction.fixed);
  el.redactEverything.disabled = !enabled;
}

export function wirePrivacy() {
  el.redactDraw.addEventListener('click', () => {
    redacting.drawing = !redacting.drawing;
    if (!redacting.drawing) {
      redacting.draft = null;
    }
    renderRedactions();
  });
  el.privacy.clear.addEventListener('click', () => sendRedact('clear', {}, 'stop every redaction'));
  el.redactEverything.addEventListener('click', () => sendRedact('add', { ...chosenStyle(), screen: 'all' }, `redact every screen (${describeStyle(chosenStyle())})`));
  for (const control of [el.redactKind, el.redactLook, el.redactSound]) {
    control.addEventListener('change', invalidate); // the Redact all buttons say which kind, and how
  }

  // Esc forgets the box drawn, then the selection, then stops drawing; Enter sends the box; Delete
  // removes the redaction selected.
  document.addEventListener('keydown', (event) => {
    if (event.target.closest?.('input, select, textarea') || !role.hasControls) {
      return;
    }
    if (event.key === 'Escape' && (redacting.draft || redacting.selected !== null || redacting.drawing)) {
      if (redacting.draft) {
        redacting.draft = null;
      } else if (redacting.selected !== null) {
        redacting.selected = null;
      } else {
        redacting.drawing = false;
      }
    } else if (event.key === 'Enter' && redacting.draft && !event.target.closest?.('button')) {
      applyDraft();
    } else if ((event.key === 'Delete' || event.key === 'Backspace') && redacting.selected !== null) {
      removeRedaction(redacting.selected);
    } else {
      return;
    }
    event.preventDefault();
    renderRedactions();
  });
}
