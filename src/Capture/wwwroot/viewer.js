// Capture Viewer
//
// A test client for the capture client. It connects to the capture client's WebSocket, shows what
// the capture client is doing, plays its video streams (one per screen, or one for the whole
// desktop) and lets you control it. Each screen can be zoomed with the mouse wheel and moved into
// a window of its own: a popped-out screen is this same page in a window of its own
// (?popout=<stream id>), with its own connection that asks for that one stream and no audio.
//
// The messages are in protocol.js. The page keeps one Session per connection (session.js), and
// everything on the page is drawn from that session's state by render() below, whenever something
// has called invalidate() (render-scheduler.js). What differs between the main window and a
// pop-out is in one place: the window's role (role.js).
//
// This module only puts the page together and starts it. The parts:
//   page.js              what the page's own address asks for
//   dom.js               the page's elements, and the event log
//   connection.js        the WebSocket: connecting, messages, reconnecting, the status line
//   connection-status.js where the connection stands, for the status line and the placeholder
//   codecs.js            what video this browser plays over WebRTC: VP8 where it cannot play H.264
//   state-changes.js     applying a state from the capture client
//   pending-requests.js  this window's requests, until they are confirmed or refused
//   webrtc.js            H.264 and VP8 mode: the WebRTC session
//   relay.js             the relay those connections may go through, from the page's own address
//   socket-media.js      JPEG mode: pictures and PCM audio over the WebSocket
//   stats.js             what each statistics poll measures
//   stats-panels.js      the statistics panels, and the snapshot the end-to-end test reads
//   tiles.js             one tile per stream shown
//   watch.js             which streams this window shows, and how; telling the capture client
//   playback.js          muting and full screen
//   controls.js          the Remote control panel, and the files recorded
//   devices.js           the cameras and the audio devices
//   cameras.js           the cameras as the page shows them, and the requests that change them
//   privacy.js           redactions, and things paused on their own
//   talk-back.js         talking back: whether the page can, and what it sends where
//   talk-back-panel.js   the Talk back panel: the camera and microphone, sent on the WebRTC session

import { connect, renderConnection, wireConnection } from './connection.js';
import { renderControls, wireControls } from './controls.js';
import { renderAudioDevices, renderCamera, wireDevices } from './devices.js';
import { el, fillChoices, log } from './dom.js';
import { readPage } from './page.js';
import { renderPlayback, wirePlayback } from './playback.js';
import { renderPrivacy, renderRedactions, settleRedacting, wirePrivacy } from './privacy.js';
import {
  LAYOUT_CHOICES, PAUSE_REASON_CHOICES, PAUSED, REDACTION_KIND_CHOICES, REDACTION_LOOK_CHOICES, REDACTION_SOUND_CHOICES, VIDEO_MODE, VIDEO_MODE_CHOICES,
} from './protocol.js';
import { useRelay } from './relay.js';
import { invalidate, setRenderer } from './render-scheduler.js';
import { chooseRole, role } from './role.js';
import { session } from './session.js';
import { buildStatPanels } from './stats-panels.js';
import { renderTalkBack, wireTalkBack } from './talk-back-panel.js';
import { renderTiles } from './tiles.js';
import { ownVideoMode, renderScreenList, setOwnVideoMode, syncSelection, watchPopouts } from './watch.js';
import { webrtcFailed } from './webrtc.js';

/** JavaScript errors nothing handled: shown in the log, where they would otherwise go unseen, and kept for checks. */
const pageErrors = [];

function recordPageError(message) {
  pageErrors.push(message);
  log(`Page error: ${message}`, 'error');
}

window.addEventListener('error', (event) => recordPageError(event.error?.message ?? event.message));
window.addEventListener('unhandledrejection', (event) => recordPageError(event.reason?.message ?? String(event.reason)));

/**
 * Draws the whole page from the session's state and this window's own choices (screens ticked or
 * popped out, sound muted), then tells the capture client what this window wants: syncSelection()
 * sends only when that has changed. Runs after invalidate(), once however many changes there were;
 * each part only changes what is different, so drawing often is cheap. A render function only
 * draws: it changes nothing else, and fetches nothing.
 */
function render() {
  const state = session?.state ?? null;
  settleRedacting(state); // first forget what the state no longer has
  renderTiles();
  renderConnection();
  renderPlayback();
  renderScreenList();
  renderControls(state);
  renderAudioDevices(state);
  renderCamera(state);
  renderPrivacy(state);
  renderRedactions();
  renderTalkBack();
  el.pausedBadge.hidden = state?.streaming.state !== PAUSED;
  syncSelection();
}

// For the browser console and automated checks: the latest statistics poll and capture state.
window.captureViewer = {
  get stats() {
    return session?.snapshot ?? null;
  },
  get state() {
    return session?.state ?? null;
  },
  /** JavaScript errors nothing handled, since the page opened. */
  get errors() {
    return [...pageErrors];
  },
  /** For tests: ends the WebRTC session as if the connection had failed (or, with none up, counts one more failure). */
  breakWebrtc() {
    if (session?.state) {
      webrtcFailed(session, 'it was broken on purpose', session.rtc.session);
    }
  },
};

/** Fills the page's lists of choices from protocol.js, which has each list of values once. */
function fillChoiceLists() {
  fillChoices(el.redactKind, REDACTION_KIND_CHOICES);
  fillChoices(el.redactLook, REDACTION_LOOK_CHOICES);
  fillChoices(el.redactSound, REDACTION_SOUND_CHOICES);
  fillChoices(el.control.recording.reason, PAUSE_REASON_CHOICES);
  fillChoices(el.privacy.reason, PAUSE_REASON_CHOICES);
  fillChoices(el.layout, LAYOUT_CHOICES);
  fillChoices(el.videoMode, VIDEO_MODE_CHOICES);
}

function start() {
  const page = readPage(location);
  useRelay(location);
  chooseRole(page.popout);
  setOwnVideoMode(page.video);
  setRenderer(render);

  // A pop-out shows nothing but its stream.
  document.body.classList.toggle('popout', !role.hasControls);
  document.title = role.titleFor(null) ?? document.title;

  fillChoiceLists(); // before anything reads or sets a list's value
  buildStatPanels();
  wireConnection();
  wirePlayback();
  wireControls();
  wireDevices();
  wirePrivacy();
  wireTalkBack();
  el.clearLog.addEventListener('click', () => el.log.replaceChildren());
  if (role.hasControls) {
    watchPopouts(); // only the main window has pop-outs
  }
  invalidate();

  // A browser without WebRTC watches JPEG pictures from the start.
  if (typeof RTCPeerConnection === 'undefined' && ownVideoMode === null) {
    setOwnVideoMode(VIDEO_MODE.jpeg);
    log('This browser has no WebRTC: showing JPEG pictures.', 'error');
  }

  el.url.value = page.url;
  if (page.autoconnect) {
    connect();
  }
}

start();
