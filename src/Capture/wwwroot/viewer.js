// Capture Viewer
//
// A test client for the capture client. It connects to the capture client's WebSocket, shows what
// the capture client is doing, plays its video streams (one per screen, or one for the whole
// desktop) and lets you control it. Each screen can be zoomed with the mouse wheel and moved into
// a window of its own: a popped-out screen is this same page in a window of its own
// (?popout=<stream id>), with its own connection that asks for that one stream and no audio.
//
// The messages are in protocol.js. The page keeps one Session per connection, and everything on
// the page is drawn from that session's state by render(). What differs between the main window
// and a pop-out is in one place: the window's role (mainRole, popoutRole).

import { describeCodec, EMPTY, formatBitRate, formatBytes, formatCount, formatDuration, formatFrameRate, formatMilliseconds } from './format.js';
import { PcmPlayer } from './pcm-player.js';
import {
  addressFor, AUDIO_MESSAGE, commandMessage, configureMessage, DEVICE_KIND, DEVICE_STATUS, ERROR_CODE, isDefaultDeviceEntry, LAYOUT, NO_CAMERA, parseMediaMessage, PAUSE_REASON_LABEL, PAUSED, pcmSamples,
  PICTURE_MESSAGE, recordingsAddress, redactMessage, REDACTION_AUDIO, REDACTION_KIND, REDACTION_KIND_LABEL, REDACTION_VIDEO, restartMessage, selectMessage,
  SOURCE_KIND, STOPPED, VIDEO_MODE,
} from './protocol.js';
import { MIN_REDACTION_SIZE, pointOnDesktop, RedactionLayer } from './redaction.js';
import { Zoom } from './zoom.js';

// How long the page shows a change it asked for before the state confirms it (a camera takes a
// while to open; the rest are quick), and then goes back to what the state says.
const CAMERA_CONFIRM_MS = 10000;
const AUDIO_CONFIRM_MS = 3000;
const MOVE_CONFIRM_MS = 3000;

// A pop-out window's size: at most 1280 wide or 60% of the screen, the picture's shape, and room
// for the window's title.
const POPOUT_MAX_WIDTH = 1280;
const POPOUT_SHARE_OF_SCREEN = 0.6;
const POPOUT_TITLE_HEIGHT = 40;

// The sound level meter: 16-bit samples peak at 32768; between blocks the level falls by a fifth,
// and at each statistics poll by half, so that it dies away when no sound comes.
const PCM_FULL_SCALE = 32768;
const LEVEL_DECAY = 0.8;
const LEVEL_FALL_PER_POLL = 0.5;

/** Why the page cannot change something: said in several places, the same way. */
const REMOTE_CONTROL_OFF = 'Remote control is turned off on the capture client';

/** What the redactions do to the sound now, for people; null when they leave it alone. */
function describeSoundPrivacy(audio) {
  return audio === REDACTION_AUDIO.mute ? 'The sound is muted while card details or other sensitive data are redacted.'
    : audio === REDACTION_AUDIO.garble ? 'The sound is garbled while card details or other sensitive data are redacted.'
    : null;
}

/** Where to connect when the page was not served by a capture client (opened as a file). */
const FALLBACK_URL = 'ws://localhost:8081/';
const STATS_INTERVAL_MS = 1000;
const MAX_LOG_LINES = 300;

const STAT_FIELDS = {
  video: ['Streams', 'Codec', 'Frame rate', 'Bit rate', 'Frames shown', 'Frames dropped', 'Key frames', 'Packets lost', 'Jitter'],
  audio: ['Codec', 'Bit rate', 'Packets received', 'Packets lost', 'Buffered'],
  connection: ['Transport', 'Route', 'Round trip', 'Received', 'Connected for'],
};

const parameters = new URLSearchParams(location.search);

/** What this window is for: see mainRole and popoutRole. A ?popout= that names no stream is the main window. */
const role = parameters.get('popout') ? popoutRole(parameters.get('popout')) : mainRole();

const byId = (id) => document.getElementById(id);

const el = {
  form: byId('connect-form'),
  url: byId('url'),
  connect: byId('connect'),
  status: byId('status'),
  stage: byId('stage'),
  tiles: byId('tiles'),
  placeholder: byId('placeholder'),
  placeholderTitle: byId('placeholder-title'),
  placeholderText: byId('placeholder-text'),
  pausedBadge: byId('paused-badge'),
  privacyBadge: byId('privacy-badge'),
  redactKind: byId('redact-kind'),
  redactLook: byId('redact-look'),
  redactSound: byId('redact-sound'),
  redactEverything: byId('redact-everything'),
  redactDraw: byId('redact-draw'),
  unmute: byId('unmute'),
  mute: byId('mute'),
  fullscreen: byId('fullscreen'),
  webrtcAudio: byId('webrtc-audio'),
  level: byId('level'),
  log: byId('log'),
  clearLog: byId('clear-log'),
  controlNote: byId('control-note'),
  layout: byId('layout'),
  videoMode: byId('video-mode'),
  frameRate: byId('frame-rate'),
  bitrate: byId('bitrate'),
  jpegQuality: byId('jpeg-quality'),
  camera: byId('camera'),
  cameraRate: byId('camera-rate'),
  cameraNote: byId('camera-note'),
  audioDevices: byId('audio-devices'),
  audioNote: byId('audio-note'),
  audioGroups: byId('audio-groups'),
  audioInputs: byId('audio-inputs'),
  audioOutputs: byId('audio-outputs'),
  screens: byId('screens'),
  tileTemplate: byId('tile-template'),
  stats: {
    video: byId('video-stats'),
    audio: byId('audio-stats'),
    connection: byId('connection-stats'),
  },
  control: {
    recording: { state: byId('recording-state'), detail: byId('recording-detail'), start: byId('recording-start'), pause: byId('recording-pause'), reason: byId('recording-pause-reason'), stop: byId('recording-stop'), markLabel: byId('recording-mark-label'), mark: byId('recording-mark') },
    streaming: { state: byId('streaming-state'), detail: byId('streaming-detail'), start: byId('streaming-start'), pause: byId('streaming-pause'), stop: byId('streaming-stop') },
  },
  recordings: { box: byId('recordings'), count: byId('recordings-count'), list: byId('recordings-list') },
  privacy: { note: byId('privacy-note'), reason: byId('privacy-reason'), sources: byId('privacy-sources'), list: byId('redactions-list'), count: byId('redactions-count'), clear: byId('redactions-clear') },
};

/** The current connection, or null. Handlers compare against it to ignore events from an old one. */
let session = null;

/**
 * Whether the person wants to be connected, from Connect (or ?autoconnect) until Disconnect, and
 * how a connection that dropped is being made again (see connectionLost).
 */
const link = {
  wanted: false,
  url: null,
  reached: false,   // a connection to this address has worked: losing it is worth retrying
  attempts: 0,      // reconnections in a row that got no state, for the backoff
  timer: 0,         // the next attempt
  retrySeconds: 0,  // how long until it
  lostReason: '',
  problem: null,    // {state, text}: why there is no connection, when that is worth saying (see describeStatus)
};

/** JavaScript errors nothing handled: shown in the log, where they would otherwise go unseen, and kept for checks. */
const pageErrors = [];

function recordPageError(message) {
  pageErrors.push(message);
  log(`Page error: ${message}`, 'error');
}

window.addEventListener('error', (event) => recordPageError(event.error?.message ?? event.message));
window.addEventListener('unhandledrejection', (event) => recordPageError(event.reason?.message ?? String(event.reason)));

/** Whether the person has asked for silence; applies to both playback paths. */
let muted = false;

/**
 * How this window gets its video, whatever the capture client sends other viewers: "jpeg" or
 * "h264", or null to follow the capture client's video method. Set by ?video=, and by the window
 * itself when WebRTC does not work here (see webrtcFailed).
 */
let ownVideoMode = Object.values(VIDEO_MODE).includes(parameters.get('video')) ? parameters.get('video') : null;

/** A WebRTC session that fails this many times in a row makes the window fall back to JPEG pictures. */
const WEBRTC_FAILURES_BEFORE_JPEG = 3;

/** How this window gets its video now: its own choice, or the capture client's method. */
function videoMode(state) {
  return ownVideoMode ?? state?.video.mode ?? null;
}

/** The tile of each stream shown in this window, by stream id. */
const tiles = new Map();

/** Streams the person has chosen not to watch in this window. */
const deselected = new Set();

/** Streams shown in windows of their own, by stream id. */
const popouts = new Map();

/** Value cells of the statistics panels, by panel and label. */
const statCells = {};

let screenListKey = '';
let audioListKey = '';
let cameraListKey = '';

/** The id of the last command or configure request; an error refusing a request carries its id. */
let lastRequestId = 0;

// ---------------------------------------------------------------------------------------------
// The window's role: the main window, or a pop-out showing one stream
// ---------------------------------------------------------------------------------------------

/**
 * The main window shows the streams the person ticks (less those popped out), plays the sound and
 * holds the controls.
 */
function mainRole() {
  return {
    hasControls: true,
    playsAudio: true,
    socketAddress: (url) => url,
    /** The streams to show: the screens in the order they are arranged, then the camera. */
    wantedSources: (sources) => sources
      .filter((source) => !deselected.has(source.id) && !popouts.has(source.id))
      .sort((a, b) => (a.kind === SOURCE_KIND.camera) - (b.kind === SOURCE_KIND.camera) || a.left - b.left || a.top - b.top),
    /** Title and text for the stage while streaming is on but no stream is shown. */
    describeNothingShown(state) {
      if (state.sources.length === 0) {
        return ['No screens to show', 'The capture client offers no screens right now.'];
      }
      return state.sources.every((source) => popouts.has(source.id))
        ? ['Every screen is in its own window', 'Close one of those windows, or press Bring back under Watch.']
        : ['No screen selected', 'Tick a screen under Watch.'];
    },
    /** Sets up a tile's window button. */
    setUpWindowButton(button, id) {
      button.title = 'Show this screen in a window of its own';
      button.addEventListener('click', () => popOut(id));
    },
    titleFor: () => null, // the page's own
  };
}

/**
 * A pop-out (?popout=<stream id>) is this same page in a window of its own, with its own
 * connection: it shows its one stream, silently, and nothing else.
 */
function popoutRole(id) {
  return {
    hasControls: false,
    playsAudio: false,
    // It asks for its one stream and no audio as it connects, so it is never sent anything else.
    socketAddress: (url) => addressFor(url, id),
    wantedSources: (sources) => sources.filter((source) => source.id === id),
    describeNothingShown: () => [`${sourceName(id)} is no longer captured`, 'The capture client changed its layout. Close this window.'],
    setUpWindowButton(button) {
      button.textContent = 'Close';
      button.title = 'Close this window. The screen goes back to the main window.';
      button.addEventListener('click', () => window.close());
    },
    titleFor: (state) => `${state?.sources.find((source) => source.id === id)?.name ?? id} – Capture Viewer`,
  };
}

// ---------------------------------------------------------------------------------------------
// Page chrome
// ---------------------------------------------------------------------------------------------

function buildStatPanels() {
  for (const [panel, labels] of Object.entries(STAT_FIELDS)) {
    statCells[panel] = {};
    for (const label of labels) {
      const term = document.createElement('dt');
      term.textContent = label;
      const value = document.createElement('dd');
      value.textContent = EMPTY;
      el.stats[panel].append(term, value);
      statCells[panel][label] = value;
    }
  }
}

function showStats(panel, values) {
  for (const label of STAT_FIELDS[panel]) {
    const text = values?.[label] ?? EMPTY;
    const cell = statCells[panel][label];
    if (cell.textContent !== text) {
      cell.textContent = text;
    }
  }
}

function clearStats() {
  for (const panel of Object.keys(STAT_FIELDS)) {
    showStats(panel, null);
  }
  el.level.value = 0;
}

/** The status line and the sound button, as describeStatus and soundBlocked say: cheap enough to call whenever either may have changed. */
function renderStatus() {
  const { state, text } = describeStatus();
  el.status.dataset.state = state;
  el.status.textContent = text;
  el.unmute.hidden = !soundBlocked();
}

/**
 * The line under the page title: what is going on right now, worked out from the connection
 * (link) and the session; nothing sets it directly.
 */
function describeStatus() {
  const s = session;
  if (!s) {
    if (link.timer) {
      return { state: 'connecting', text: `Connection lost: ${link.lostReason}. Trying again in ${link.retrySeconds} s…` };
    }
    return link.problem ?? { state: 'idle', text: 'Not connected' };
  }

  const state = s.state;
  if (!s.socketOpened) {
    return { state: 'connecting', text: link.reached ? 'Reconnecting…' : 'Connecting…' };
  } else if (!state) {
    return { state: 'connecting', text: 'Connected, waiting for the capture client…' };
  } else if (state.streaming.state === STOPPED) {
    return { state: 'idle', text: 'Connected · streaming is stopped' };
  } else if (state.streaming.state === PAUSED) {
    return { state: 'idle', text: 'Connected · streaming is paused' };
  } else if (videoMode(state) === VIDEO_MODE.jpeg) {
    const live = [...s.media.pictures.values()].some((counters) => counters.shown > 0);
    return live ? { state: 'live', text: 'Live · JPEG' } : { state: 'connecting', text: 'Waiting for pictures…' };
  } else if (s.rtcFailure && s.rtc.peer?.connectionState !== 'connected') {
    return { state: 'error', text: `The H.264 stream stopped: ${s.rtcFailure.reason}. ${s.rtcRetryTimer ? 'Trying again shortly…' : 'Trying again…'}` };
  }
  const connected = s.rtc.peer?.connectionState === 'connected';
  return connected ? { state: 'live', text: 'Live · H.264' } : { state: 'connecting', text: 'Starting the stream…' };
}

/** Whether the browser is holding this window's sound back until someone clicks the page: the sound button shows then. */
function soundBlocked() {
  const s = session;
  return !!s && (s.rtc.playBlocked || (s.media.pcm?.suspended ?? false));
}

function log(message, kind = 'info') {
  const item = document.createElement('li');
  item.dataset.kind = kind;

  const time = document.createElement('time');
  const now = new Date();
  time.textContent = `${now.toLocaleTimeString([], { hour12: false })}.${String(now.getMilliseconds()).padStart(3, '0')}`;

  const text = document.createElement('span');
  text.textContent = message;

  item.append(time, text);
  el.log.append(item);
  while (el.log.childElementCount > MAX_LOG_LINES) {
    el.log.firstElementChild.remove();
  }
  el.log.scrollTop = el.log.scrollHeight;
}

function updatePlaybackControls() {
  const active = session !== null;
  el.mute.disabled = !active;
  el.fullscreen.disabled = !active || tiles.size === 0;
  el.mute.textContent = muted ? 'Unmute' : 'Mute';
  el.fullscreen.textContent = document.fullscreenElement === el.stage ? 'Exit full screen' : 'Full screen';
  el.connect.textContent = active || link.timer ? 'Disconnect' : 'Connect';
  for (const tile of tiles.values()) {
    tile.updateFullscreenButton();
  }
}

function toggleFullscreen(element) {
  if (document.fullscreenElement) {
    document.exitFullscreen();
  } else {
    element.requestFullscreen();
  }
}

function sourceById(id) {
  return session?.state?.sources.find((source) => source.id === id) ?? null;
}

function sourceName(id) {
  return sourceById(id)?.name ?? id;
}

/** The capture client's problems are phrased to follow "because": as a sentence of their own they start with a capital. */
function sentence(text) {
  return text.charAt(0).toUpperCase() + text.slice(1);
}

// ---------------------------------------------------------------------------------------------
// Tiles: one per stream shown in this window
// ---------------------------------------------------------------------------------------------

class Tile {
  constructor(source) {
    this.element = el.tileTemplate.content.firstElementChild.cloneNode(true);
    this.element.dataset.source = source.id;
    this.id = source.id;
    this.name = this.element.querySelector('.tile-name');
    this.info = this.element.querySelector('.tile-info');
    this.zoomButton = this.element.querySelector('.tile-zoom');
    this.fullscreenButton = this.element.querySelector('.tile-fullscreen');
    this.popoutButton = this.element.querySelector('.tile-popout');
    this.view = this.element.querySelector('.tile-view');
    this.video = this.element.querySelector('video');
    this.canvas = this.element.querySelector('canvas');
    this.wait = this.element.querySelector('.tile-wait');
    this.problem = this.element.querySelector('.tile-problem');
    this.track = null;
    this.receiving = false;
    this.waitingSince = performance.now();

    // Redactions are drawn and changed over the screens (not the camera) in the window with the controls.
    this.layer = role.hasControls && source.kind !== SOURCE_KIND.camera ? new RedactionLayer(this.view, redactionHandlers) : null;
    this.zoom = new Zoom(this.view, [this.video, this.canvas], (scale, x, y) => {
      this.zoomButton.textContent = `${Math.round(scale * 100)}%`;
      this.layer?.setZoom(scale, x, y);
    });
    this.zoomButton.addEventListener('click', () => this.zoom.reset());
    this.fullscreenButton.addEventListener('click', () => toggleFullscreen(this.element));

    role.setUpWindowButton(this.popoutButton, this.id);

    this.video.addEventListener('resize', () => {
      if (this.video.videoWidth > 0) {
        this.markReceiving();
      }
    });

    this.update(source);
  }

  update(source) {
    this.source = source;
    const name = source.monitor ? `${source.name} – ${source.monitor}` : source.name;
    this.name.textContent = source.primary ? `${name} (primary)` : name;
    this.view.style.setProperty('--aspect', `${source.videoWidth} / ${source.videoHeight}`);
    this.layer?.setArea({ left: source.left, top: source.top, width: source.width, height: source.height }, source.videoWidth / source.videoHeight);
    this.setProblem(source.problem ? sentence(source.problem) : '');
  }

  /** Why the picture is missing, frozen or wrong, over the picture; '' for none. */
  setProblem(text) {
    if (this.problem.textContent !== text) {
      this.problem.textContent = text;
      this.problem.hidden = text === '';
    }
  }

  setMode(jpeg) {
    this.video.hidden = jpeg;
    this.canvas.hidden = !jpeg;
  }

  attach(track) {
    if (this.track === track) {
      return;
    }
    this.track = track;
    this.video.srcObject = track ? new MediaStream([track]) : null;
    if (track) {
      this.video.play().catch(() => {}); // muted video may always play
    } else {
      this.setReceiving(false);
    }
  }

  draw(bitmap) {
    if (this.canvas.width !== bitmap.width || this.canvas.height !== bitmap.height) {
      this.canvas.width = bitmap.width;
      this.canvas.height = bitmap.height;
    }
    this.canvas.getContext('2d').drawImage(bitmap, 0, 0);
    this.markReceiving();
  }

  clearPicture() {
    this.canvas.getContext('2d').clearRect(0, 0, this.canvas.width, this.canvas.height);
    this.setReceiving(false);
  }

  markReceiving() {
    if (!this.receiving) {
      this.setReceiving(true);
      log(`${this.source.name}: first picture after ${Math.round(performance.now() - this.waitingSince)} ms`, 'good');
    }
  }

  setReceiving(receiving) {
    if (!receiving) {
      this.waitingSince = performance.now(); // for the "first picture after" log
    }
    this.receiving = receiving;
    this.wait.hidden = receiving;
  }

  /** What the tile says while it has no picture. */
  setWaitText(text) {
    if (this.wait.textContent !== text) {
      this.wait.textContent = text;
    }
  }

  setInfo(text) {
    if (this.info.textContent !== text) {
      this.info.textContent = text;
    }
  }

  updateFullscreenButton() {
    this.fullscreenButton.textContent = document.fullscreenElement === this.element ? 'Exit full screen' : 'Full screen';
  }

  destroy() {
    this.attach(null);
    this.zoom.dispose();
    this.layer?.dispose();
    this.element.remove();
  }
}

/** Brings the tiles in line with the streams this window should show. */
function renderTiles() {
  const s = session;
  const state = s?.state;
  const wanted = state && state.streaming.state !== STOPPED ? role.wantedSources(state.sources) : [];
  const wantedIds = new Set(wanted.map((source) => source.id));

  for (const [id, tile] of tiles) {
    if (!wantedIds.has(id)) {
      tile.destroy();
      tiles.delete(id);
    }
  }

  const jpeg = videoMode(state) === VIDEO_MODE.jpeg;
  for (const source of wanted) {
    let tile = tiles.get(source.id);
    if (tile) {
      tile.update(source);
    } else {
      tile = new Tile(source);
      tiles.set(source.id, tile);
    }
    tile.setMode(jpeg);
    tile.attach(jpeg ? null : s.rtc.tracks.get(source.id) ?? null);
    tile.setWaitText(!jpeg && s.rtcFailure ? `The stream stopped: ${s.rtcFailure.reason}. Reconnecting…` : 'Waiting for video…');
  }

  // Re-append only when the order is wrong: moving a playing video element can interrupt it.
  const order = wanted.map((source) => tiles.get(source.id).element);
  if (order.some((element, index) => el.tiles.children[index] !== element)) {
    el.tiles.append(...order);
  }
  el.tiles.style.setProperty('--columns', wanted.length <= 1 ? 1 : wanted.length <= 4 ? 2 : 3);
}

/**
 * Draws the whole page from the session's state and this window's own choices (screens ticked or
 * popped out, sound muted). Whatever changes either calls this; each part only changes what is
 * different, so calling it often is cheap. Telling the capture client what this window wants is
 * separate: syncSelection().
 */
function render() {
  const state = session?.state ?? null;
  renderTiles();
  updatePlaceholder();
  updatePlaybackControls();
  renderScreenList();
  showControls(state);
  renderAudioDevices(state);
  renderCamera(state);
  renderPrivacy(state);
  renderRedactions();
  renderStatus();
  el.pausedBadge.hidden = state?.streaming.state !== PAUSED;
}

function updatePlaceholder() {
  const s = session;
  const state = s?.state;
  let title = '';
  let text = '';

  if (!s && link.timer) {
    // A pop-out has no status line: say it here.
    title = 'Connection lost';
    text = `${sentence(link.lostReason)}. Trying again…`;
  } else if (!s) {
    title = 'Not connected';
    text = 'Start the capture client, then press Connect.';
  } else if (!state) {
    title = link.reached ? 'Reconnecting…' : 'Connecting…';
  } else if (state.streaming.state === STOPPED) {
    title = 'Streaming is stopped';
    text = state.remoteControl ? 'Press Start under Streaming to watch.' : 'It has to be started on the capture client.';
  } else if (tiles.size === 0) {
    [title, text] = role.describeNothingShown(state);
  }

  el.placeholder.hidden = s !== null && state !== null && tiles.size > 0;
  el.placeholderTitle.textContent = title;
  el.placeholderText.textContent = text;
}

/** Tells the capture client which streams this window shows, so it is sent (and has to encode) nothing else. */
function syncSelection() {
  const s = session;
  if (!s?.state || s.socket.readyState !== WebSocket.OPEN) {
    return;
  }
  // A muted page asks for no audio, so that the capture client can close its audio devices.
  const message = selectMessage([...tiles.keys()].sort(), role.playsAudio && !muted, ownVideoMode);
  const key = JSON.stringify(message);
  if (key !== s.lastSelection) {
    s.lastSelection = key;
    send(message);
  }
}

/** The list under Watch: a tick box and a pop-out button per stream. */
function renderScreenList() {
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
      render();
      syncSelection();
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

function popOut(id) {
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
    url.searchParams.set('video', ownVideoMode); // a window that fell back to JPEG opens its pop-outs that way too
  }

  const win = window.open(url.href, `capture-${id}`, `popup,width=${width},height=${height}`);
  if (!win) {
    log(`The browser blocked the window for ${source.name}. Allow pop-ups for this page and try again.`, 'error');
    return;
  }

  popouts.set(id, win);
  log(`${source.name} is in a window of its own`);
  render();
  syncSelection();
}

function closeWindow(win) {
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
  render();
  syncSelection();
}

function closePopouts() {
  popouts.forEach(closeWindow);
  popouts.clear();
}

// A pop-out that is closed (by its own button, the window's close box or anything else) returns its screen here.
setInterval(() => {
  const closed = [...popouts].filter(([, win]) => win.closed).map(([id]) => id);
  if (closed.length > 0) {
    screensBack(closed);
  }
}, 500);

// ---------------------------------------------------------------------------------------------
// Connection
// ---------------------------------------------------------------------------------------------

/**
 * One connection to the capture client, and everything learned through it. Every connection gets
 * a new session, and the handlers of a connection check that its session is still the current one
 * (`session === s`), so that nothing from an old connection reaches the page.
 */
class Session {
  constructor(url) {
    this.url = url;

    // The WebSocket: control messages both ways, and media in JPEG mode.
    this.socket = null;
    this.socketOpened = false;
    this.openedAt = 0;
    this.lastStateAt = 0; // performance.now() of the last state, to notice a connection gone silent
    this.bytesReceived = 0;
    this.signaling = Promise.resolve(); // text messages, handled strictly one after another

    // What the capture client says it is doing, and how this window's requests to it went.
    this.state = null;
    this.lastSelection = '';  // the last select message sent, as JSON
    this.audioPending = null; // {ids, request, until}: an audio device change sent but not yet confirmed
    this.audioError = null;   // why the last audio device change was refused
    this.controlError = null; // why the last other command or setting was refused
    this.cameraPending = null;  // {value, request, until}: a camera change sent but not yet confirmed
    this.cameraRateRequest = 0; // the id of the last camera frame rate request
    this.cameraError = null;    // why the last camera change was refused

    /** H.264 mode: the WebRTC connection; see acceptOffer and closePeer. */
    this.rtc = Session.noRtc();

    /** H.264 mode: why the last WebRTC session failed, and the request for a new one; see webrtcFailed. */
    this.rtcFailure = null;  // {reason, session}: shown until a new session is up
    this.rtcRetryTimer = 0;
    this.rtcAttempts = 0;    // failures in a row, for the backoff

    /** JPEG mode: pictures and PCM audio over the WebSocket; see handleMedia and closeSocketMedia. */
    this.media = Session.noMedia();

    // Statistics: polled every second (pollStats).
    this.statsTimer = 0;
    this.polling = false; // a poll is waiting for the browser's statistics; the next one is skipped
    this.rateMemory = {}; // the counters at the last poll, for rates and averages since then
    this.snapshot = { state: 'connecting' };
  }

  static noRtc() {
    return {
      peer: null,
      session: 0,               // the number of the capture client's offer this peer answers
      tracks: new Map(),        // stream id -> video track
      trackToSource: new Map(), // track id -> stream id
      connectedAt: 0,
      disconnectedTimer: 0,     // gives a connection that dropped a few seconds to come back
      playBlocked: false,       // the browser will not play its sound until someone clicks the page
    };
  }

  static noMedia() {
    return {
      pictures: new Map(), // stream id -> picture counters (Session.pictureCounters)
      pcm: null,           // the PcmPlayer, once audio arrives
      pcmCounters: { blocks: 0, samples: 0, bytes: 0, level: 0 },
    };
  }

  static pictureCounters() {
    return { decoding: false, pending: null, received: 0, shown: 0, skipped: 0, bytes: 0, width: 0, height: 0 };
  }
}

/** How long to wait before trying again after <attempts> failures in a row: connecting, or asking for a WebRTC session. */
const RETRY_SECONDS = [1, 2, 5, 10];
const retrySeconds = (attempts) => RETRY_SECONDS[Math.min(attempts, RETRY_SECONDS.length - 1)];

/** The capture client sends its state at least once a second; this long without one, the connection is taken as lost. */
const SILENCE_LIMIT_MS = 10000;

/** Connects to the address in the form, or (reconnecting) to the one given. */
function connect(url = el.url.value.trim()) {
  if (!/^wss?:\/\/\S+$/i.test(url)) {
    link.problem = { state: 'error', text: 'The address has to start with ws:// or wss://' };
    renderStatus();
    el.url.focus();
    return;
  }

  clearTimeout(link.timer);
  link.timer = 0;
  if (link.url !== url) {
    link.url = url;
    link.reached = false;
    link.attempts = 0;
  }
  link.wanted = true;
  link.problem = null;
  disconnect();

  const s = new Session(url);
  try {
    // A window with a video method of its own says so as it connects, so that it is never offered the other.
    const address = new URL(role.socketAddress(url));
    if (ownVideoMode) {
      address.searchParams.set('video', ownVideoMode);
    }
    s.socket = new WebSocket(address.href);
  } catch (error) {
    link.wanted = false;
    link.problem = { state: 'error', text: `That address cannot be used: ${error.message}` };
    render();
    return;
  }

  s.socket.binaryType = 'arraybuffer';
  session = s;
  render();
  log(`Connecting to ${url}`);

  s.socket.onopen = () => {
    s.socketOpened = true;
    s.openedAt = performance.now();
    s.lastStateAt = s.openedAt;
    log('Connected to the capture client', 'good');
    renderStatus();
  };

  s.socket.onmessage = (event) => {
    if (session !== s) {
      return;
    }
    if (typeof event.data === 'string') {
      s.bytesReceived += event.data.length;
      // Text messages are handled strictly one after another: a candidate must not be applied
      // before the offer that precedes it has finished being set.
      s.signaling = s.signaling.then(() => handleMessage(s, event.data));
    } else {
      s.bytesReceived += event.data.byteLength;
      handleMedia(s, event.data);
    }
  };

  s.socket.onclose = () => {
    if (session !== s) {
      return;
    }
    if (!s.socketOpened && !link.reached) {
      // Never reached at this address: most likely a mistake, not worth trying again and again.
      fail(s, `Cannot reach ${url}. Check that the capture client is running and that it accepts pages from ${location.origin}.`);
    } else {
      connectionLost(s, s.socketOpened ? 'the capture client closed the connection' : 'the capture client cannot be reached');
    }
  };

  s.statsTimer = setInterval(() => {
    if (s.socketOpened && performance.now() - s.lastStateAt > SILENCE_LIMIT_MS) {
      // A host that vanished (asleep, unplugged) closes nothing: notice the silence instead.
      connectionLost(s, `nothing has come from the capture client for ${SILENCE_LIMIT_MS / 1000} s`);
    } else {
      pollStats(s);
    }
  }, STATS_INTERVAL_MS);
}

/**
 * The connection dropped. While the person wants to be connected, connect again after a while,
 * waiting longer after each attempt that fails. Pop-outs stay open: each one does the same.
 */
function connectionLost(s, reason) {
  if (session !== s) {
    return;
  }
  log(`Connection lost: ${reason}`, 'error');
  disconnect();
  if (!link.wanted) {
    link.problem = { state: 'idle', text: `Disconnected: ${reason}` };
    render();
    return;
  }

  const seconds = retrySeconds(link.attempts);
  link.attempts++;
  link.lostReason = reason;
  link.retrySeconds = seconds;
  link.timer = setTimeout(() => {
    link.timer = 0;
    if (link.wanted && !session) {
      connect(link.url);
    }
  }, seconds * 1000);
  render();
}

/** The person ends the connection (Disconnect, or leaving the page): no reconnecting, and the pop-outs close too. */
function stopConnecting() {
  link.wanted = false;
  clearTimeout(link.timer);
  link.timer = 0;
  disconnect();
  renderStatus(); // disconnect() draws only when there was a session
  closePopouts();
}

function send(message) {
  if (session?.socket.readyState === WebSocket.OPEN) {
    session.socket.send(JSON.stringify(message));
  }
}

/** Sends a command or configure request with a new id, and returns the id. */
function sendRequest(message) {
  const id = ++lastRequestId;
  send({ ...message, id });
  return id;
}

async function handleMessage(s, data) {
  if (session !== s) {
    return;
  }

  let message;
  try {
    message = JSON.parse(data);
  } catch {
    log('Ignored a message that is not JSON', 'error');
    return;
  }

  try {
    if (message.type === 'state') {
      applyState(s, message);
    } else if (message.type === 'error') {
      if (message.code === ERROR_CODE.refused) {
        // Not let in (no token, the wrong one, too many viewers): the capture client closes the
        // connection next, and trying the same address again would only be refused again.
        fail(s, `The capture client refused the connection: ${message.message}`);
        return;
      }
      log(message.message, 'error');
      if (s.audioPending && message.request === s.audioPending.request) {
        // The audio change just asked for was refused: the list goes back to what is recorded.
        s.audioPending = null;
        s.audioError = message.message;
      } else if ((s.cameraPending && message.request === s.cameraPending.request) || (s.cameraRateRequest && message.request === s.cameraRateRequest)) {
        // A camera change was refused: the Camera section says why, and shows the camera there is.
        s.cameraPending = null;
        s.cameraError = message.message;
      } else if (message.request !== null && message.request !== undefined) {
        s.controlError = message.message;
      } else if (message.code === ERROR_CODE.webrtc) {
        webrtcFailed(s, message.message, s.rtc.session);
      }
      // Any other error answers no request of this page's: the log above is where it belongs.
      render();
    } else if (message.type === 'offer') {
      await acceptOffer(s, message);
    } else if (message.type === 'close') {
      // Only the capture client's offer and close start and end a session; the state does not.
      if (message.session === s.rtc.session) {
        log(`WebRTC session ${message.session} ended: ${message.reason}`, message.failed ? 'error' : 'info');
        closePeer(s);
        if (message.failed) {
          webrtcFailed(s, message.reason, message.session);
        }
        render();
      }
    } else if (message.candidate) {
      // The capture client sends a session's candidates after its offer, and messages are handled
      // in order; a candidate of another session belongs to one already closed.
      if (message.session === s.rtc.session && s.rtc.peer?.remoteDescription) {
        await s.rtc.peer.addIceCandidate(message);
      }
    }
  } catch (error) {
    log(`A message from the capture client could not be handled: ${error.message}`, 'error');
  }
}

function fail(s, message) {
  if (session !== s) {
    return;
  }
  log(message, 'error');
  link.wanted = false;
  link.problem = { state: 'error', text: message };
  disconnect();
}

function disconnect() {
  const s = session;
  if (s === null) {
    return;
  }

  session = null;
  clearInterval(s.statsTimer);
  try {
    s.socket.close();
  } catch {
    // Already closed.
  }
  closePeer(s);
  clearWebrtcFailure(s);
  closeSocketMedia(s);

  clearStats();
  render();
}

// ---------------------------------------------------------------------------------------------
// State and remote control
// ---------------------------------------------------------------------------------------------

/** Brings the page in line with what the capture client says it is doing. */
function applyState(s, state) {
  const previous = s.state;
  s.state = state;
  s.lastStateAt = performance.now();
  link.reached = true;
  link.attempts = 0;

  const streaming = state.streaming.state;
  const mode = videoMode(state);
  const sourcesChanged = !previous || previous.sources.map((source) => source.id).join(',') !== state.sources.map((source) => source.id).join(',');

  if (!previous || previous.version !== state.version) {
    log(`Capture client ${state.version}`);
  }
  if (!previous || previous.streaming.state !== streaming) {
    log(`Streaming is ${streaming}`);
  }
  if (!previous || videoMode(previous) !== mode) {
    // What this window uses: the capture client's mode changing does not change a window that chose its own.
    log(`Video method: ${mode === VIDEO_MODE.jpeg ? 'JPEG pictures over the WebSocket' : 'H.264 over WebRTC'}`);
  }
  if (sourcesChanged) {
    log(`Streams: ${state.sources.map((source) => `${source.name} (${source.videoWidth} × ${source.videoHeight})`).join(', ') || 'none'}`);

    // Forget choices about streams that no longer exist, and close their windows.
    for (const id of [...deselected]) {
      if (!state.sources.some((source) => source.id === id)) {
        deselected.delete(id);
      }
    }
    for (const [id, win] of [...popouts]) {
      if (!state.sources.some((source) => source.id === id)) {
        popouts.delete(id);
        closeWindow(win);
      }
    }
  }
  if (previous && previous.layout !== state.layout) {
    log(`Layout: ${state.layout === LAYOUT.desktop ? 'the whole desktop as one stream' : 'each screen separately'}`);
  }
  if (previous && previous.recording.state !== state.recording.state) {
    log(`Recording is ${state.recording.state}${state.recording.files.length ? ` (${state.recording.files.join(', ')})` : ''}`);
  }
  if (state.recording.problem && state.recording.problem !== previous?.recording.problem) {
    log(`Recording stopped: ${state.recording.problem}`, 'error');
  }
  for (const source of state.sources) {
    const before = previous?.sources.find((candidate) => candidate.id === source.id);
    if ((source.problem ?? null) !== (before?.problem ?? null)) {
      log(source.problem ? `${source.name}: ${source.problem}` : `${source.name} is fine again`, source.problem ? 'error' : 'good');
    }
  }
  if (previous && previous.video.frameRate !== state.video.frameRate) {
    log(`Frame rate is ${state.video.frameRate} fps`);
  }
  if (previous && (previous.video.bitrateKbps ?? null) !== (state.video.bitrateKbps ?? null)) {
    log(`H.264 bit rate: ${state.video.bitrateKbps ? `${state.video.bitrateKbps} kbit/s for each stream` : 'worked out for each stream'}`);
  }
  if (previous && previous.video.jpegQuality !== state.video.jpegQuality) {
    log(`JPEG quality is ${state.video.jpegQuality}`);
  }
  if (!previous || !sameMembers(previous.audio.selected, state.audio.selected)) {
    if (state.audio.enabled) {
      log(`Audio from: ${describeAudioSelection(state.audio)}`);
    }
    s.audioError = null; // a refusal is about a selection that has since changed
  }
  if (s.audioPending && (sameMembers(s.audioPending.ids, state.audio.selected) || performance.now() > s.audioPending.until)) {
    s.audioPending = null;
  }
  const camera = state.camera?.selected ?? NO_CAMERA;
  if ((previous?.camera?.selected ?? NO_CAMERA) !== camera) {
    log(camera === NO_CAMERA ? 'Camera: off' : `Camera: ${cameraName(state, camera)}`);
    s.cameraError = null; // a refusal is about a camera that has since changed
  }
  if (previous && previous.camera?.frameRate !== state.camera?.frameRate) {
    log(`Camera frame rate is ${state.camera.frameRate} fps`);
  }
  if (s.cameraPending && (s.cameraPending.value === camera || performance.now() > s.cameraPending.until)) {
    s.cameraPending = null;
  }
  const redactions = state.privacy?.redactions.length ?? 0;
  if (previous && (previous.privacy?.redactions.length ?? 0) !== redactions) {
    log(redactions ? `Redactions: ${redactions}` : 'Nothing is redacted');
  }
  const audio = state.privacy?.audio ?? REDACTION_AUDIO.none;
  if ((previous?.privacy?.audio ?? REDACTION_AUDIO.none) !== audio) {
    log(describeSoundPrivacy(audio) ?? 'The sound is back', audio === REDACTION_AUDIO.none ? 'good' : 'error');
  }


  // The WebRTC session is started and ended by the capture client's offer and close messages, not
  // by the state: a state can be older than an offer that follows it. Only a retry is no longer
  // wanted. The pictures over the socket stop with the state.
  if (streaming === STOPPED || mode !== VIDEO_MODE.h264) {
    clearWebrtcFailure(s);
  }
  if (streaming === STOPPED || mode !== VIDEO_MODE.jpeg) {
    closeSocketMedia(s);
  }

  document.title = role.titleFor(state) ?? document.title;

  render();
  syncSelection();
}

function showControlNote(text, kind = 'info') {
  el.controlNote.textContent = text;
  el.controlNote.dataset.kind = kind;
  el.controlNote.hidden = text === '';
}

function describeRecording(recording) {
  if (recording.state === STOPPED) {
    return recording.problem ? `Stopped: ${recording.problem}` : `Not recording · saves in ${recording.folder}`;
  }
  const files = recording.files.length === 0 ? 'starting…'
    : recording.files.length === 1 ? recording.files[0]
    : `${recording.files[0]} + ${recording.files.length - 1} more`;
  const paused = recording.state === PAUSED ? [`Paused (${PAUSE_REASON_LABEL[recording.pauseReason] ?? recording.pauseReason})`] : [];
  return [...paused, files, formatDuration(recording.seconds * 1000), formatBytes(recording.bytes)].join(' · ');
}

function describeStreaming(state) {
  const { streaming } = state;
  const method = videoMode(state) === VIDEO_MODE.jpeg ? 'JPEG' : 'H.264';
  if (streaming.state === STOPPED) {
    return `${streaming.clients} connected`;
  }
  return `${method} · ${streaming.viewers} watching of ${streaming.clients} connected`;
}

/**
 * The files this run of the capture client has recorded, from GET /recordings: fetched again
 * whenever the state says that files were finished or started.
 */
const recordings = { key: null };

function updateRecordings(state) {
  const url = session?.url ?? null;
  const shown = state !== null && state.remoteControl && recordingsAddress(url) !== null;
  el.recordings.box.hidden = !shown;
  if (!shown) {
    recordings.key = null;
    return;
  }
  const key = JSON.stringify([url, state.recording.saved, state.recording.files]);
  if (key !== recordings.key) {
    recordings.key = key;
    fetchRecordings(url, key);
  }
}

/** Fetches the list for <key>, and shows it unless a newer one has been asked for meanwhile. */
async function fetchRecordings(url, key) {
  let list = null;
  let problem = null;
  try {
    const response = await fetch(recordingsAddress(url), { cache: 'no-store' });
    if (response.ok) {
      list = await response.json();
    } else {
      problem = await response.text();
    }
  } catch (error) {
    problem = `The list of recorded files cannot be fetched: ${error.message}`;
  }
  // Two fetches can come back in either order: only the latest one asked for is shown.
  if (session?.url === url && recordings.key === key) {
    showRecordings(url, list, problem);
  }
}

function showRecordings(url, list, problem) {
  const items = [];
  if (problem) {
    const item = document.createElement('li');
    item.className = 'problem';
    item.textContent = problem;
    items.push(item);
  }
  for (const file of list?.files ?? []) {
    const item = document.createElement('li');
    item.dataset.id = file.id;
    let name;
    if (file.finished) {
      name = document.createElement('a');
      name.href = recordingsAddress(url, file.id);
      name.download = file.name;
    } else {
      name = document.createElement('span');
    }
    name.className = 'recording-name';
    name.textContent = file.name;
    const detail = document.createElement('span');
    detail.className = 'recording-detail';
    detail.textContent = file.finished
      ? `${formatBytes(file.bytes)} · ${new Date(file.started).toLocaleTimeString()}`
      : 'being recorded';
    item.append(name, detail);
    items.push(item);
  }
  if (list && list.files.length === 0) {
    const item = document.createElement('li');
    item.textContent = 'None yet.';
    items.push(item);
  }
  el.recordings.list.replaceChildren(...items);
  el.recordings.count.textContent = list ? `(${list.files.length})` : '';
  el.recordings.box.title = list ? `Folder: ${list.folder}` : '';
}

/** Shows a state in the remote-control panel; null means not connected. */
function showControls(state) {
  const enabled = state !== null && state.remoteControl;
  updateRecordings(state);

  for (const target of ['recording', 'streaming']) {
    const row = el.control[target];
    const current = state?.[target].state ?? 'unknown';
    row.state.dataset.state = current;
    row.state.textContent = state ? current : EMPTY;
    row.detail.textContent = !state ? ' ' : target === 'recording' ? describeRecording(state.recording) : describeStreaming(state);
    row.detail.dataset.kind = target === 'recording' && state?.recording.state === STOPPED && state.recording.problem ? 'error' : 'info';
    // The full place of each file, on the capture PC.
    row.detail.title = target === 'recording' && state
      ? [`Folder: ${state.recording.folder}`, ...state.recording.files].join('\n')
      : '';
    row.start.disabled = !enabled || current !== STOPPED;
    row.pause.disabled = !enabled || current === STOPPED;
    row.pause.textContent = current === PAUSED ? 'Resume' : 'Pause';
    row.stop.disabled = !enabled || current === STOPPED;
  }

  // Leave a field alone while the person is editing it. (A list keeps the focus after a choice,
  // so it also keeps showing that choice while the capture client applies it, which takes a while
  // for a layout.)
  const setValue = (field, value) => {
    if (document.activeElement !== field && String(field.value) !== String(value)) {
      field.value = value;
    }
  };

  // The reason can be chosen before pausing; while paused, the reason the capture client has.
  const reason = el.control.recording.reason;
  reason.disabled = !enabled || (state?.recording.state ?? STOPPED) === STOPPED;
  el.control.recording.mark.disabled = el.control.recording.markLabel.disabled = reason.disabled; // a marker needs a recording to go in
  if (state?.recording.state === PAUSED && state.recording.pauseReason) {
    setValue(reason, state.recording.pauseReason);
  }

  el.layout.disabled = !enabled;
  el.videoMode.disabled = !enabled;
  el.frameRate.disabled = !enabled;
  el.bitrate.disabled = !enabled;
  el.jpegQuality.disabled = !enabled;

  if (state) {
    setValue(el.layout, state.layout);
    setValue(el.videoMode, state.video.mode);
    setValue(el.frameRate, state.video.frameRate);
    setValue(el.bitrate, state.video.bitrateKbps ?? ''); // empty: automatic
    setValue(el.jpegQuality, state.video.jpegQuality);
  }

  // Why the panel cannot be used, or why the last request was refused.
  const error = enabled ? session?.controlError ?? null : null;
  showControlNote(!state ? 'Connect to control the capture client.'
    : !state.remoteControl ? `${REMOTE_CONTROL_OFF}.`
    : error ?? '', error ? 'error' : 'info');
}

// ---------------------------------------------------------------------------------------------
// Camera: which one is captured, as a stream of its own, and at what frame rate
// ---------------------------------------------------------------------------------------------

function cameraName(state, id) {
  return state?.camera?.devices.find((device) => device.id === id)?.name ?? 'a camera';
}

/** The camera chosen as far as this page knows: a change it asked for counts before the capture client confirms it. */
function cameraChoice(s) {
  return s?.cameraPending?.value ?? s?.state?.camera?.selected ?? NO_CAMERA;
}

/** The line under the Camera heading, and its kind: how the camera is doing, or why it is not. */
function describeCamera(state, s) {
  const camera = state.camera;
  const source = state.sources.find((candidate) => candidate.kind === SOURCE_KIND.camera);
  if (s.cameraError) {
    return [s.cameraError, 'error'];
  }
  if (s.cameraPending) {
    return [s.cameraPending.value === NO_CAMERA ? 'Switching the camera off…' : `Opening ${cameraName(state, s.cameraPending.value)}…`, 'info'];
  }
  if (camera.problem) {
    return [sentence(camera.problem), 'error'];
  }
  if (source) {
    const encoded = `H.264 ${source.videoWidth} × ${source.videoHeight} at ${source.frameRate} fps, ${source.hardware ? 'hardware' : 'software'} encoder`;
    return [`${camera.mode} · ${source.capturing ? encoded : 'idle: nothing is recorded or watched'}`, 'info'];
  }
  if (camera.devices.length === 0) {
    return ['The capture client has no camera.', 'info'];
  }
  return [state.remoteControl ? 'Choose a camera to capture it as well.' : `${REMOTE_CONTROL_OFF}, so this cannot be changed here.`, 'info'];
}

function renderCamera(state) {
  const s = session;
  const devices = state?.camera?.devices ?? [];
  const choice = cameraChoice(s);
  const canChange = Boolean(state?.remoteControl && state.camera);

  const key = JSON.stringify([devices.map((device) => [device.id, device.name]), choice]);
  if (key !== cameraListKey) {
    cameraListKey = key;
    el.camera.replaceChildren(new Option('Off', NO_CAMERA), ...devices.map((device) => new Option(device.name, device.id)));
    el.camera.value = choice;
  }
  el.camera.disabled = !canChange || (devices.length === 0 && choice === NO_CAMERA);
  el.cameraRate.disabled = !canChange;
  if (state?.camera && document.activeElement !== el.cameraRate && String(el.cameraRate.value) !== String(state.camera.frameRate)) {
    el.cameraRate.value = state.camera.frameRate;
  }

  const [note, kind] = !state ? ['Connect to see the cameras.', 'info']
    : !state.camera ? ['This capture client cannot capture a camera.', 'info']
    : describeCamera(state, s);
  el.cameraNote.textContent = note;
  el.cameraNote.dataset.kind = kind;
}

function chooseCamera(value) {
  const s = session;
  if (!s?.state) {
    return;
  }
  log(`Request: camera ${value === NO_CAMERA ? 'off' : cameraName(s.state, value)}`);
  const request = sendRequest(configureMessage({ camera: value }));
  s.cameraPending = { value, request, until: performance.now() + CAMERA_CONFIRM_MS };
  s.cameraError = null;
  render();
}

function setCameraRate(value) {
  const s = session;
  if (!s?.state) {
    return;
  }
  // The capture client checks the rate; a refusal says what it has to be (see handleMessage).
  s.cameraError = null;
  log(`Request: camera frame rate = ${value}`);
  s.cameraRateRequest = sendRequest(configureMessage({ cameraFrameRate: value }));
  render();
}

// ---------------------------------------------------------------------------------------------
// Audio devices: a tick box for each device the capture client can record
// ---------------------------------------------------------------------------------------------

function sameMembers(a = [], b = []) {
  return a.length === b.length && a.every((item) => b.includes(item));
}

/** What is selected as far as this page knows: a change it asked for counts before the capture client confirms it. */
function audioSelection(s) {
  return s?.audioPending?.ids ?? s?.state?.audio?.selected ?? [];
}

/** "the default recording device (Microphone (USB Audio))", or the device's name. */
function audioDeviceLabel(device) {
  if (isDefaultDeviceEntry(device)) {
    const kind = device.kind === DEVICE_KIND.input ? 'recording' : 'playback';
    return device.device ? `the default ${kind} device (${device.device})` : `the default ${kind} device`;
  }
  return device.name;
}

function describeAudioSelection(audio) {
  const names = audio.selected.map((id) => {
    const device = audio.devices.find((candidate) => candidate.id === id);
    return device ? audioDeviceLabel(device) : id;
  });
  return names.length > 0 ? names.join(' + ') : 'nothing (silence)';
}

/** The line under a device's name: which device a default entry is, and how a selected device is doing. */
function describeAudioDevice(device, selected) {
  const parts = [];
  if (isDefaultDeviceEntry(device)) {
    parts.push(device.device ?? `there is no ${device.kind === DEVICE_KIND.input ? 'recording' : 'playback'} device`);
  } else {
    if (device.default) {
      parts.push('Windows default');
    }
    if (!device.present) {
      parts.push('not connected');
    }
  }

  if (device.status === DEVICE_STATUS.capturing) {
    parts.push(device.format ? `live · ${device.format}` : 'live');
  } else if (selected && device.status === DEVICE_STATUS.starting) {
    parts.push('starting…');
  } else if (selected && device.status === DEVICE_STATUS.idle) {
    parts.push('idle: nothing is recorded or watched');
  } else if (selected && device.status === DEVICE_STATUS.unavailable) {
    parts.push(device.problem ?? 'unavailable');
  }
  return parts.join(' · ');
}

function audioDeviceItem(device, selected, canChange) {
  const item = document.createElement('li');
  item.dataset.status = selected || device.status === DEVICE_STATUS.capturing ? device.status : 'off';
  item.dataset.present = String(device.present);

  const label = document.createElement('label');
  const box = document.createElement('input');
  box.type = 'checkbox';
  box.dataset.device = device.id;
  box.checked = selected;
  box.disabled = !canChange || (!selected && !device.present);
  box.addEventListener('change', () => chooseAudioDevice(device, box.checked));

  const name = document.createElement('span');
  name.className = isDefaultDeviceEntry(device) ? 'device-name stand-in' : 'device-name';
  name.textContent = isDefaultDeviceEntry(device) ? 'Default device' : device.name;
  label.append(box, name);

  const detail = document.createElement('span');
  detail.className = 'device-detail';
  detail.textContent = describeAudioDevice(device, selected);

  item.append(label, detail);
  return item;
}

/** The list under Audio devices: recording devices, then playback devices, each with the default first. */
function renderAudioDevices(state) {
  const s = session;
  const audio = state?.audio;
  const canChange = Boolean(state?.remoteControl && audio?.enabled);
  const selected = new Set(audioSelection(s));
  const devices = audio?.enabled ? audio.devices ?? [] : [];

  let note = '';
  let kind = 'info';
  if (!state) {
    note = 'Connect to see the audio devices.';
  } else if (!audio.enabled) {
    note = 'Audio is turned off on the capture client.';
  } else if (s?.audioError) {
    note = s.audioError;
    kind = 'error';
  } else if (!state.remoteControl) {
    note = `${REMOTE_CONTROL_OFF}, so these cannot be changed here.`;
  } else if (selected.size === 0) {
    note = 'Nothing is ticked: the audio is silence.';
  }
  el.audioNote.textContent = note;
  el.audioNote.dataset.kind = kind;
  el.audioNote.hidden = note === '';
  el.audioGroups.hidden = devices.length === 0;

  const key = JSON.stringify([canChange, [...selected], devices]);
  if (key === audioListKey) {
    return;
  }
  audioListKey = key;

  // The list is rebuilt; keep the keyboard focus on the device that had it.
  const focused = el.audioDevices.contains(document.activeElement) ? document.activeElement.dataset.device : undefined;
  el.audioInputs.replaceChildren(...devices.filter((device) => device.kind === DEVICE_KIND.input).map((device) => audioDeviceItem(device, selected.has(device.id), canChange)));
  el.audioOutputs.replaceChildren(...devices.filter((device) => device.kind === DEVICE_KIND.output).map((device) => audioDeviceItem(device, selected.has(device.id), canChange)));
  if (focused !== undefined) {
    [...el.audioDevices.querySelectorAll('input')].find((box) => box.dataset.device === focused)?.focus();
  }
}

/** Asks the capture client to record, or stop recording, one device; the others stay as they are. */
function chooseAudioDevice(device, record) {
  const s = session;
  if (!s?.state) {
    return;
  }

  const ids = audioSelection(s).filter((id) => id !== device.id);
  if (record) {
    ids.push(device.id);
  }

  // Until the capture client confirms, the page shows what was asked for, and a second click builds on it.
  log(`Request: ${record ? 'record' : 'stop recording'} ${audioDeviceLabel(device)}`);
  const request = sendRequest(configureMessage({ audioDevices: ids }));
  s.audioPending = { ids, request, until: performance.now() + AUDIO_CONFIRM_MS };
  s.audioError = null;
  render();
}

/** A new request: the refusal of the last one no longer applies. */
function clearControlError() {
  if (session?.controlError) {
    session.controlError = null;
    render();
  }
}

function sendCommand(target, action, reason, fields = {}) {
  clearControlError();
  log(`Request: ${action} ${target}${fields.screen ? ` ${fields.screen}` : ''}${reason ? ` (${reason})` : ''}${fields.label ? `: ${fields.label}` : ''}`);
  sendRequest(commandMessage(target, action, reason, fields));
}

function configure(setting, value) {
  clearControlError();
  log(`Request: ${setting} = ${value}`);
  sendRequest(configureMessage({ [setting]: value }));
}

// ---------------------------------------------------------------------------------------------
// Privacy: redactions drawn over the screens, and screens, the camera and the sound paused on
// their own
// ---------------------------------------------------------------------------------------------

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
  return redaction.video === REDACTION_VIDEO.blur ? REDACTION_VIDEO.blur : redaction.color ?? 'black';
}

/** "PCI · blur · garbled": what a redaction (or a style) is, for people. */
function describeStyle(redaction) {
  const sound = { mute: 'muted', garble: 'garbled' }[redaction.audio];
  return [redaction.fixed ? 'Always' : REDACTION_KIND_LABEL[redaction.kind] ?? redaction.kind, lookOf(redaction), sound].filter(Boolean).join(' · ');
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
    selected: redacting.selected === redaction.id,
    draft: false,
  }));
  if (redacting.draft) {
    const style = chosenStyle();
    boxes.push({ key: 'draft', rect: redacting.draft, kind: style.kind, look: lookOf(style), label: describeStyle(style), fixed: false, selected: true, draft: true });
  }
  return boxes;
}

/** Draws the redactions over every screen tile, and the draw button. */
function renderRedactions() {
  const state = session?.state ?? null;
  const editable = canControlPrivacy(state);
  if (!editable) {
    redacting.drawing = false;
    redacting.draft = null;
  }
  if (redacting.selected !== null && !redactionById(state, redacting.selected)) {
    redacting.selected = null; // removed, here or elsewhere
  }
  const moved = redacting.moved;
  if (moved && !moved.dragging) {
    const redaction = redactionById(state, moved.id);
    if (!redaction || sameRect(redaction, moved.rect) || performance.now() > moved.until) {
      redacting.moved = null; // the state has it (or it was refused)
    }
  }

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
const redactionHandlers = {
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

/** The part of the desktop the screens being captured cover, in desktop pixels; null with none. */
function desktopBounds(state) {
  const screens = (state?.sources ?? []).filter((source) => source.kind !== SOURCE_KIND.camera);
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

/** A pause/resume button for something paused on its own: a screen, the camera, the microphones, the speakers. */
function pauseButton(target, what, reason, enabled, fields = {}) {
  return reason
    ? privacyButton('Resume', `Capture ${what} again`, enabled, () => sendCommand(target, 'resume', undefined, fields))
    : privacyButton('Pause', `Stop capturing ${what} until resumed; the rest goes on`, enabled, () => sendCommand(target, 'pause', el.privacy.reason.value, fields));
}

function pausedText(reason, running) {
  return reason ? `Paused (${PAUSE_REASON_LABEL[reason] ?? reason})` : running;
}

let privacyKey = '';

/** The Privacy section: what can be paused on its own, the redactions, and the badge over the screens. */
function renderPrivacy(state) {
  const enabled = canControlPrivacy(state);
  const privacy = state?.privacy ?? null;
  el.privacy.reason.disabled = !enabled;
  el.privacy.note.textContent = !state ? 'Connect to keep things out of the capture.'
    : !state.remoteControl ? `${REMOTE_CONTROL_OFF}.`
    : describeSoundPrivacy(privacy?.audio) ?? 'Redact an area over the screens, or pause a screen, the camera or the sound on its own.';

  // The badge over the screens: whatever is kept out right now.
  const badge = [];
  if (privacy?.audio === REDACTION_AUDIO.mute || privacy?.audio === REDACTION_AUDIO.garble) {
    badge.push(privacy.audio === REDACTION_AUDIO.mute ? 'Sound muted' : 'Sound garbled');
  }
  for (const paused of privacy?.screens ?? []) {
    badge.push(`Screen ${paused.screen} paused`);
  }
  if (privacy?.camera) {
    badge.push('Camera paused');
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
  const key = JSON.stringify([enabled, privacy, screenNumbers(state), state?.camera?.selected ?? null, state?.audio.enabled ?? false, chosenStyle()]);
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
    if (state.camera?.selected || privacy?.camera) {
      rows.push(privacyRow('Camera', pausedText(privacy?.camera, 'Captured'), !!privacy?.camera, [pauseButton('camera', 'the camera', privacy?.camera, enabled)]));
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
    const remove = privacyButton('Remove', redaction.fixed ? 'Set in the capture client\'s options: it cannot be removed from here' : 'Stop redacting this area', enabled && !redaction.fixed, () => removeRedaction(redaction.id));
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

// ---------------------------------------------------------------------------------------------
// H.264 mode: WebRTC
// ---------------------------------------------------------------------------------------------

/** How long a WebRTC connection that dropped ("disconnected") gets to come back by itself. */
const RTC_DISCONNECTED_GRACE_MS = 5000;

/**
 * A WebRTC session failed (on either side) or could not be set up: say why, close it, and ask the
 * capture client for a new one after a while, waiting longer after each failure in a row. The
 * capture client ignores the request if it has offered a newer session meanwhile.
 */
function webrtcFailed(s, reason, session) {
  if (session === s.rtc.session) {
    closePeer(s);
  }

  // WebRTC that keeps failing here (a network that blocks it, a browser without H.264): this
  // window carries on with JPEG pictures over the connection it has, whatever other viewers get.
  if (s.rtcAttempts + 1 >= WEBRTC_FAILURES_BEFORE_JPEG && ownVideoMode === null) {
    useJpeg(s, `the H.264 stream failed ${s.rtcAttempts + 1} times in a row (${reason})`);
    return;
  }

  s.rtcFailure = { reason, session };
  clearTimeout(s.rtcRetryTimer);
  const seconds = retrySeconds(s.rtcAttempts);
  s.rtcAttempts++;
  log(`Asking for a new WebRTC session in ${seconds} s`);
  s.rtcRetryTimer = setTimeout(() => {
    s.rtcRetryTimer = 0;
    if (session !== null && wantsWebrtc(s) && !s.rtc.peer) {
      send(restartMessage(session));
      renderStatus();
    }
  }, seconds * 1000);
  render();
}

/** This window gets JPEG pictures from now on, whatever the capture client's method; until the page is opened again, or a method is chosen. */
function useJpeg(s, why) {
  ownVideoMode = VIDEO_MODE.jpeg;
  clearWebrtcFailure(s);
  log(`Showing JPEG pictures in this window instead: ${why}. Choosing a video method, or opening the page again, tries H.264 again.`, 'error');
  s.lastSelection = null;
  syncSelection();
  render();
}

/** Forgets a failure: a new session is up, or none is wanted any more. */
function clearWebrtcFailure(s) {
  clearTimeout(s.rtcRetryTimer);
  s.rtcRetryTimer = 0;
  s.rtcFailure = null;
}

/** Whether the capture client sends this window its media over WebRTC now. */
function wantsWebrtc(s) {
  return session === s && s.state !== null && s.state.streaming.state !== STOPPED && videoMode(s.state) === VIDEO_MODE.h264;
}

async function acceptOffer(s, offer) {
  closePeer(s);
  clearTimeout(s.rtcRetryTimer); // the new session is the retry
  s.rtcRetryTimer = 0;

  const peer = new RTCPeerConnection();
  const number = offer.session;
  s.rtc.peer = peer;
  s.rtc.session = number;
  s.rateMemory = {};
  const sourceByMid = new Map(Object.entries(offer.sources ?? {}));
  log(`Offer received for WebRTC session ${number} (${sourceByMid.size} video stream${sourceByMid.size === 1 ? '' : 's'}${/^m=audio/m.test(offer.sdp) ? ' and audio' : ''})`);

  peer.onicecandidate = (event) => {
    if (event.candidate && s.rtc.peer === peer) {
      send({ ...event.candidate.toJSON(), session: number });
    }
  };

  peer.onconnectionstatechange = () => {
    if (s.rtc.peer !== peer) {
      return;
    }
    const state = peer.connectionState;
    log(`WebRTC ${state}`, state === 'connected' ? 'good' : state === 'failed' ? 'error' : 'info');
    clearTimeout(s.rtc.disconnectedTimer);
    if (state === 'connected') {
      s.rtc.connectedAt = performance.now();
      s.rtcAttempts = 0;
      clearWebrtcFailure(s);
    } else if (state === 'failed') {
      webrtcFailed(s, 'the connection was lost', number);
    } else if (state === 'disconnected') {
      // Often only a moment's loss of packets: give it a chance to come back by itself.
      s.rtc.disconnectedTimer = setTimeout(() => {
        if (s.rtc.peer === peer && peer.connectionState === 'disconnected') {
          webrtcFailed(s, 'the connection was lost', number);
        }
      }, RTC_DISCONNECTED_GRACE_MS);
    }
    renderStatus();
  };

  try {
    await peer.setRemoteDescription({ type: 'offer', sdp: offer.sdp });
    if (s.rtc.peer !== peer) {
      return; // closed meanwhile (the connection failed, or this page disconnected): its tracks are no use
    }

    // Each transceiver's mid says which stream its track carries; the tracks exist from here on and
    // start delivering pictures once the connection is up.
    for (const transceiver of peer.getTransceivers()) {
      const track = transceiver.receiver.track;
      if (track.kind === 'audio') {
        if (role.playsAudio) {
          playAudio(track, s.rtc);
        }
      } else if (sourceByMid.has(transceiver.mid)) {
        const id = sourceByMid.get(transceiver.mid);
        s.rtc.tracks.set(id, track);
        s.rtc.trackToSource.set(track.id, id);
      }
      // A live view: ask for the smallest receive buffer the network allows.
      if ('jitterBufferTarget' in transceiver.receiver) {
        transceiver.receiver.jitterBufferTarget = 0;
      }
    }
    render(); // the tiles get their tracks

    await peer.setLocalDescription(await peer.createAnswer());
  } catch (error) {
    // A connection that cannot answer its offer is no use: close it, say why there is no
    // picture, and ask for another one in a while.
    if (s.rtc.peer === peer) {
      webrtcFailed(s, `this browser could not answer the offer (${error.message})`, number);
    }
    throw error; // handleMessage logs it
  }

  if (s.rtc.peer === peer) {
    send({ ...peer.localDescription.toJSON(), session: number });
  }
}

/** Closes the WebRTC connection, if there is one, and forgets everything about it. */
function closePeer(s) {
  const peer = s.rtc.peer;
  clearTimeout(s.rtc.disconnectedTimer);
  s.rtc = Session.noRtc();
  if (!peer) {
    return;
  }
  peer.close();
  el.webrtcAudio.srcObject = null;
  for (const tile of tiles.values()) {
    tile.attach(null);
  }
  renderStatus(); // the sound it was for has gone
}

/** Plays a WebRTC session's audio track; <rtc> is that session's state, which notes when the browser blocks the sound. */
async function playAudio(track, rtc) {
  el.webrtcAudio.srcObject = new MediaStream([track]);
  el.webrtcAudio.muted = muted;
  try {
    await el.webrtcAudio.play();
  } catch (error) {
    if (error.name === 'NotAllowedError' && rtc) {
      // The browser will not start sound without a click on the page; offer a button.
      rtc.playBlocked = true;
      renderStatus();
    }
    // An AbortError only means a newer play() call replaced this one.
  }
}

// ---------------------------------------------------------------------------------------------
// JPEG mode: pictures and PCM audio over the WebSocket
// ---------------------------------------------------------------------------------------------

/** Whether pictures and PCM audio come over the WebSocket: in JPEG mode, unless streaming is stopped. */
function socketMediaFlows(s) {
  return s.state !== null && s.state.streaming.state !== STOPPED && videoMode(s.state) === VIDEO_MODE.jpeg;
}

function handleMedia(s, buffer) {
  const message = parseMediaMessage(buffer);
  if (!message || !socketMediaFlows(s)) {
    return; // late media, sent before streaming stopped or the mode changed
  }

  if (message.type === PICTURE_MESSAGE) {
    const source = s.state.sources.find((candidate) => candidate.number === message.number);
    if (!source) {
      return; // a stream from before a layout change
    }
    let counters = s.media.pictures.get(source.id);
    if (!counters) {
      counters = Session.pictureCounters();
      s.media.pictures.set(source.id, counters);
    }
    counters.received++;
    counters.bytes += message.payload.byteLength;
    showPicture(s, source.id, counters, message.payload);
  } else if (message.type === AUDIO_MESSAGE && role.playsAudio) {
    playPcm(s, pcmSamples(message.payload));
  }
}

async function showPicture(s, id, counters, jpeg) {
  if (counters.decoding) {
    // Still busy with an earlier picture: keep only the newest one waiting.
    if (counters.pending) {
      counters.skipped++;
    }
    counters.pending = jpeg;
    return;
  }

  counters.decoding = true;
  try {
    for (let next = jpeg; next; next = counters.pending, counters.pending = null) {
      const bitmap = await createImageBitmap(new Blob([next], { type: 'image/jpeg' }));
      const tile = tiles.get(id);
      if (session !== s || !socketMediaFlows(s) || !tile) {
        bitmap.close();
        return;
      }

      tile.draw(bitmap);
      counters.width = bitmap.width;
      counters.height = bitmap.height;
      bitmap.close();

      if (counters.shown++ === 0) {
        renderStatus();
      }
    }
  } catch (error) {
    log(`A picture of ${sourceName(id)} could not be shown: ${error.message}`, 'error');
  } finally {
    counters.decoding = false;
    if (counters.pending) {
      // The loop ended early (a picture failed, or the tile went away). The waiting picture is
      // dropped: shown later, it would be drawn after a newer one.
      counters.skipped++;
      counters.pending = null;
    }
  }
}

function playPcm(s, samples) {
  if (!s.media.pcm) {
    s.media.pcm = new PcmPlayer(s.state.audio.sampleRate, muted);
    renderStatus(); // the browser may hold its sound back
  }

  s.media.pcmCounters.blocks++;
  s.media.pcmCounters.samples += samples.length;
  s.media.pcmCounters.bytes += samples.byteLength;

  let peak = 0;
  for (let i = 0; i < samples.length; i++) {
    peak = Math.max(peak, Math.abs(samples[i]));
  }
  s.media.pcmCounters.level = Math.max(peak / PCM_FULL_SCALE, s.media.pcmCounters.level * LEVEL_DECAY);

  s.media.pcm.play(samples);
}

function closeSocketMedia(s) {
  if (!s.media.pcm && s.media.pictures.size === 0 && s.media.pcmCounters.blocks === 0) {
    return; // nothing was open
  }

  s.media.pcm?.close();
  s.media = Session.noMedia();
  renderStatus(); // the sound it was for has gone
  s.rateMemory = {};
  for (const tile of tiles.values()) {
    tile.clearPicture();
  }
}

// ---------------------------------------------------------------------------------------------
// Statistics
// ---------------------------------------------------------------------------------------------

/** Per-second rate of a counter, from the difference to the previous poll. */
function rateOf(s, key, value, timestamp) {
  const previous = s.rateMemory[key];
  s.rateMemory[key] = { value, timestamp };
  if (value === undefined || !previous || timestamp <= previous.timestamp) {
    return undefined;
  }
  return ((value - previous.value) * 1000) / (timestamp - previous.timestamp);
}

/**
 * The average of something since the previous poll: the change in its total over the change in its
 * count. Undefined at the first poll, or when nothing was counted in between.
 */
function averageSinceLastPoll(s, key, total, count) {
  const previous = s.rateMemory[key];
  s.rateMemory[key] = { total, count };
  if (total === undefined || count === undefined || !previous || count <= previous.count) {
    return undefined;
  }
  return (total - previous.total) / (count - previous.count);
}

/** Rounded to the given number of decimal places; an unknown value stays unknown. */
function roundTo(value, places) {
  if (value === undefined) {
    return undefined;
  }
  const scale = 10 ** places;
  return Math.round(value * scale) / scale;
}

/** Seconds as whole milliseconds; an unknown value stays unknown. */
function wholeMilliseconds(seconds) {
  return seconds === undefined ? undefined : Math.round(seconds * 1000);
}

function describeCandidate(candidate) {
  if (!candidate) {
    return '?';
  }
  const address = candidate.address ?? candidate.ip;
  return address ? `${candidate.candidateType} ${address}:${candidate.port}` : candidate.candidateType;
}

/** Totals over the streams shown in this window, for the Video panel; over the streams that know each number. */
function summarizeVideo(perSource) {
  const shown = [...tiles.keys()].map((id) => perSource[id]).filter(Boolean);
  if (shown.length === 0) {
    return null;
  }
  const known = (key) => shown.map((stats) => stats[key]).filter((value) => value !== undefined);
  const total = (values) => values.reduce((sum, value) => sum + value, 0);
  const sum = (key) => {
    const values = known(key);
    return values.length === 0 ? undefined : total(values);
  };
  const frameRates = known('framesPerSecond');
  const jitters = known('jitterMs');
  return {
    streams: shown.length,
    codec: shown[0].codec,
    framesPerSecond: frameRates.length === 0 ? undefined : roundTo(total(frameRates) / frameRates.length, 1),
    bitsPerSecond: sum('bitsPerSecond'),
    framesDecoded: sum('framesDecoded'),
    framesDropped: sum('framesDropped'),
    keyFramesDecoded: sum('keyFramesDecoded'),
    packetsLost: sum('packetsLost'),
    jitterMs: jitters.length === 0 ? undefined : Math.max(...jitters),
  };
}

function showVideoSummary(video) {
  showStats('video', video && {
    'Streams': String(video.streams),
    'Codec': video.codec,
    'Frame rate': formatFrameRate(video.framesPerSecond),
    'Bit rate': formatBitRate(video.bitsPerSecond),
    'Frames shown': formatCount(video.framesDecoded),
    'Frames dropped': formatCount(video.framesDropped),
    'Key frames': formatCount(video.keyFramesDecoded),
    'Packets lost': formatCount(video.packetsLost),
    'Jitter': video.jitterMs === undefined ? EMPTY : `${video.jitterMs} ms`,
  });
}

function showTileInfo(perSource) {
  for (const [id, tile] of tiles) {
    const stats = perSource[id];
    tile.setInfo(stats?.width
      ? `${stats.width} × ${stats.height} · ${formatFrameRate(stats.framesPerSecond)} · ${formatBitRate(stats.bitsPerSecond)}`
      : '');
  }
}

/**
 * What one statistics poll found, whichever way the media came: each source of statistics below
 * (measureControlOnly, measureSocketMedia, measurePeer) fills one of these, and pollStats shows it.
 * A number not known yet is left out (a rate needs two polls), and its panel shows a dash.
 * @typedef {object} Measurements
 * @property {Object<string, StreamStats>} sources   by stream id
 * @property {AudioStats|null} audio
 * @property {number} level              the audio level, 0 to 1
 * @property {ConnectionStats} connection
 * @property {string} [state]            the WebRTC connection's state, when there is one
 *
 * @typedef {object} StreamStats
 * @property {number} [width]
 * @property {number} [height]
 * @property {number} [framesPerSecond]
 * @property {number} [bitsPerSecond]
 * @property {string} codec              'JPEG', or the WebRTC codec ('H.264 Constrained Baseline')
 * @property {number} [framesDecoded]    pictures shown
 * @property {number} [framesDropped]
 * @property {number} [framesReceived]   JPEG only: pictures that arrived (some replaced before they were shown)
 * @property {number} [keyFramesDecoded] WebRTC only
 * @property {number} [packetsReceived]  WebRTC only
 * @property {number} [packetsLost]      WebRTC only
 * @property {number} [jitterMs]         WebRTC only
 *
 * @typedef {object} AudioStats
 * @property {string} codec
 * @property {number} [bitsPerSecond]
 * @property {number} [packetsReceived]  PCM blocks in JPEG mode, RTP packets in WebRTC
 * @property {number} [packetsLost]      WebRTC only
 * @property {number} [bufferedSeconds]  how long sound waits before it is played, now: in JPEG mode the
 *                                       PCM queued, in WebRTC the jitter buffer's delay since the last poll
 * @property {number} [totalSamplesReceived]
 * @property {string|null} [contextState] JPEG only: the Web Audio context's state ('running', 'suspended')
 * @property {number} [jitterMs]         WebRTC only
 * @property {number} [audioLevel]       WebRTC only: 0 to 1
 *
 * @typedef {object} ConnectionStats
 * @property {string} transport
 * @property {string} [route]
 * @property {number} [roundTripSeconds]
 * @property {number} [bytesReceived]
 * @property {number} [connectedAt]      performance.now() when the connection came up
 */

/**
 * What the last statistics poll found. The panels show it, and the end-to-end test
 * (tests/EndToEnd.ps1) reads it through window.captureViewer.stats, so these names are a contract.
 * @typedef {object} StatsSnapshot
 * @property {string} state              'connecting', 'connected', or the WebRTC connection's state
 * @property {string|null} mode          the video mode
 * @property {string|null} streaming     the streaming state
 * @property {string|null} recording     the recording state
 * @property {string|null} layout
 * @property {number|null} webrtcSession the number of the WebRTC session this window has, if any
 * @property {string[]} tiles            the streams shown in this window
 * @property {string[]} popouts          the streams in windows of their own
 * @property {Object<string, number>} zoom   each tile's zoom, by stream id
 * @property {Object<string, StreamStats>} sources   by stream id
 * @property {object|null} video         totals over this window's tiles: streams, codec, framesPerSecond, bitsPerSecond, framesDecoded, ...
 * @property {AudioStats|null} audio     null in a pop-out
 */

async function pollStats(s) {
  if (session !== s || s.polling) {
    return; // a newer connection, or the last poll is still waiting for the browser's statistics
  }

  s.polling = true;
  try {
    const found = socketMediaFlows(s) ? measureSocketMedia(s) : s.rtc.peer ? await measurePeer(s) : measureControlOnly(s);
    if (session !== s || !found) {
      return; // a newer connection, or the WebRTC connection went away while it was asked
    }

    const video = summarizeVideo(found.sources);
    showVideoSummary(video);
    showTileInfo(found.sources);
    showAudioStats(found.audio);
    el.level.value = found.level;
    showConnectionStats(found.connection);

    // Read after the wait for the statistics, so that the snapshot describes one moment.
    const state = s.state;

    /** @type {StatsSnapshot} */
    s.snapshot = {
      state: found.state ?? (s.socketOpened ? 'connected' : 'connecting'),
      mode: videoMode(state),
      streaming: state?.streaming.state ?? null,
      recording: state?.recording.state ?? null,
      layout: state?.layout ?? null,
      webrtcSession: s.rtc.session || null,
      tiles: [...tiles.keys()],
      popouts: [...popouts.keys()],
      zoom: Object.fromEntries([...tiles].map(([id, tile]) => [id, Math.round(tile.zoom.scale * 100) / 100])),
      sources: found.sources,
      video,
      audio: found.audio,
    };
  } finally {
    s.polling = false;
  }
}

function showAudioStats(audio) {
  showStats('audio', audio && {
    'Codec': audio.codec,
    'Bit rate': formatBitRate(audio.bitsPerSecond),
    'Packets received': formatCount(audio.packetsReceived),
    'Packets lost': formatCount(audio.packetsLost),
    'Buffered': formatMilliseconds(audio.bufferedSeconds),
  });
}

function showConnectionStats(connection) {
  showStats('connection', {
    'Transport': connection.transport,
    'Route': connection.route ?? EMPTY,
    'Round trip': formatMilliseconds(connection.roundTripSeconds),
    'Received': formatBytes(connection.bytesReceived),
    'Connected for': connection.connectedAt ? formatDuration(performance.now() - connection.connectedAt) : EMPTY,
  });
}

/** Nothing is streaming to this window: there is only the WebSocket, for control. */
function measureControlOnly(s) {
  return {
    sources: {},
    audio: null,
    level: 0,
    connection: { transport: s.socketOpened ? 'WebSocket (control only)' : EMPTY, bytesReceived: s.bytesReceived, connectedAt: s.openedAt },
  };
}

/** JPEG mode: the pictures and PCM audio counted as they arrived over the WebSocket. */
function measureSocketMedia(s) {
  const now = performance.now();
  const sources = {};
  for (const [id, counters] of s.media.pictures) {
    sources[id] = {
      width: counters.width,
      height: counters.height,
      framesPerSecond: roundTo(rateOf(s, `pictures:${id}`, counters.shown, now), 1),
      bitsPerSecond: roundTo(rateOf(s, `pictureBits:${id}`, counters.bytes * 8, now), 0),
      codec: 'JPEG',
      framesDecoded: counters.shown,
      framesDropped: counters.skipped,
      framesReceived: counters.received,
    };
  }

  const { pcm, pcmCounters } = s.media;
  const audioBits = rateOf(s, 'audioBits', pcmCounters.bytes * 8, now);
  const audio = pcmCounters.blocks === 0 ? null : {
    codec: `PCM 16-bit, ${(s.state?.audio.sampleRate ?? 8000) / 1000} kHz`,
    bitsPerSecond: roundTo(audioBits, 0),
    packetsReceived: pcmCounters.blocks,
    totalSamplesReceived: pcmCounters.samples,
    bufferedSeconds: roundTo(pcm?.buffered, 4),
    contextState: pcm?.context.state ?? null,
  };

  const level = pcmCounters.level;
  pcmCounters.level *= LEVEL_FALL_PER_POLL; // dies away unless new audio raises it

  return {
    sources,
    audio,
    level,
    connection: { transport: 'WebSocket', route: s.url, bytesReceived: s.bytesReceived, connectedAt: s.openedAt },
  };
}

/** H.264 mode: the WebRTC connection's own statistics. Null if the connection goes away meanwhile. */
async function measurePeer(s) {
  const peer = s.rtc.peer;
  let report;
  try {
    report = await peer.getStats();
  } catch {
    return null;
  }
  if (session !== s || s.rtc.peer !== peer) {
    return null;
  }

  const stats = new Map();
  const videos = [];
  let audio;
  let pair;
  report.forEach((stat) => {
    stats.set(stat.id, stat);
    if (stat.type === 'inbound-rtp' && stat.kind === 'video') {
      videos.push(stat);
    } else if (stat.type === 'inbound-rtp' && stat.kind === 'audio') {
      audio = stat;
    }
  });
  report.forEach((stat) => {
    if (stat.type === 'transport' && stat.selectedCandidatePairId) {
      pair = stats.get(stat.selectedCandidatePairId);
    } else if (!pair && stat.type === 'candidate-pair' && stat.selected) {
      pair = stat; // Firefox marks the pair directly
    }
  });

  const sources = {};
  for (const video of videos) {
    const id = s.rtc.trackToSource.get(video.trackIdentifier);
    if (!id) {
      continue;
    }
    sources[id] = {
      width: video.frameWidth,
      height: video.frameHeight,
      framesPerSecond: video.framesPerSecond,
      bitsPerSecond: roundTo(rateOf(s, `video:${id}`, video.bytesReceived * 8, video.timestamp), 0),
      codec: describeCodec(stats.get(video.codecId)),
      framesDecoded: video.framesDecoded,
      framesDropped: video.framesDropped,
      keyFramesDecoded: video.keyFramesDecoded,
      packetsReceived: video.packetsReceived,
      packetsLost: video.packetsLost,
      jitterMs: wholeMilliseconds(video.jitter),
    };
  }

  let audioStats = null;
  if (audio && role.playsAudio) {
    audioStats = {
      codec: describeCodec(stats.get(audio.codecId)),
      bitsPerSecond: roundTo(rateOf(s, 'audio', audio.bytesReceived * 8, audio.timestamp), 0),
      packetsReceived: audio.packetsReceived,
      packetsLost: audio.packetsLost,
      // The jitter buffer's delay since the last poll, not over the connection's life: like the
      // PCM queue in JPEG mode, it says how things are now.
      bufferedSeconds: roundTo(averageSinceLastPoll(s, 'audioDelay', audio.jitterBufferDelay, audio.jitterBufferEmittedCount), 4),
      totalSamplesReceived: audio.totalSamplesReceived,
      jitterMs: wholeMilliseconds(audio.jitter),
      audioLevel: audio.audioLevel,
    };
  }

  return {
    state: peer.connectionState,
    sources,
    audio: audioStats,
    level: audioStats?.audioLevel ?? 0,
    connection: {
      transport: `WebRTC (${peer.connectionState})`,
      route: pair ? `${describeCandidate(stats.get(pair.localCandidateId))} → ${describeCandidate(stats.get(pair.remoteCandidateId))}` : undefined,
      roundTripSeconds: pair?.currentRoundTripTime,
      bytesReceived: pair?.bytesReceived,
      connectedAt: s.rtc.connectedAt,
    },
  };
}

// ---------------------------------------------------------------------------------------------
// Wiring
// ---------------------------------------------------------------------------------------------

el.form.addEventListener('submit', (event) => {
  event.preventDefault();
  if (session || link.timer) {
    log('Disconnected');
    link.problem = null;
    stopConnecting();
  } else {
    connect();
  }
});

for (const target of ['recording', 'streaming']) {
  const row = el.control[target];
  row.start.addEventListener('click', () => sendCommand(target, 'start'));
  row.stop.addEventListener('click', () => sendCommand(target, 'stop'));
  row.pause.addEventListener('click', () => session?.state?.[target].state === PAUSED
    ? sendCommand(target, 'resume')
    : sendCommand(target, 'pause', row.reason?.value));
}

// A marker, with what the field says (if anything); the field is cleared for the next one.
el.control.recording.mark.addEventListener('click', () => {
  const label = el.control.recording.markLabel.value.trim();
  sendCommand('recording', 'mark', null, label ? { label } : {});
  el.control.recording.markLabel.value = '';
});
el.control.recording.markLabel.addEventListener('keydown', (event) => {
  if (event.key === 'Enter') {
    el.control.recording.mark.click();
  }
});

// Another reason while paused carries on paused, for that reason.
el.control.recording.reason.addEventListener('change', () => {
  if (session?.state?.recording.state === PAUSED) {
    sendCommand('recording', 'pause', el.control.recording.reason.value);
  }
});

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
  control.addEventListener('change', render); // the Redact all buttons say which kind, and how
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

el.camera.addEventListener('change', () => chooseCamera(el.camera.value));
el.cameraRate.addEventListener('change', () => setCameraRate(Number(el.cameraRate.value)));
el.layout.addEventListener('change', () => configure('layout', el.layout.value));
el.videoMode.addEventListener('change', () => {
  // Choosing a method for everyone also takes this window back to it.
  if (ownVideoMode !== null) {
    ownVideoMode = null;
    if (session) {
      session.lastSelection = null;
      session.rtcAttempts = 0;
    }
    syncSelection();
  }
  configure('videoMode', el.videoMode.value);
});

/**
 * Sends a number typed into a field as a setting. The capture client checks it, so that its
 * limits are kept in one place, and a refusal says what the number has to be (see handleMessage).
 */
function configureNumber(setting, field, whenEmpty = null) {
  const text = field.value.trim();
  configure(setting, text === '' && whenEmpty !== null ? whenEmpty : Number(text));
}

el.bitrate.addEventListener('change', () => configureNumber('bitrateKbps', el.bitrate, 0)); // empty: work it out for each stream
el.jpegQuality.addEventListener('change', () => configureNumber('jpegQuality', el.jpegQuality));
el.frameRate.addEventListener('change', () => configureNumber('frameRate', el.frameRate));

function setMuted(value) {
  muted = value;
  el.webrtcAudio.muted = value;
  session?.media.pcm?.setMuted(value);
  if (!value) {
    // A click: the browser lets the sound play now.
    session?.media.pcm?.resume().then(renderStatus, () => {});
    if (session) {
      session.rtc.playBlocked = false;
    }
    if (el.webrtcAudio.srcObject) {
      el.webrtcAudio.play().catch(() => {});
    }
  }
  renderStatus();
  updatePlaybackControls();
  syncSelection();
}

el.mute.addEventListener('click', () => setMuted(!muted));
el.unmute.addEventListener('click', () => setMuted(false));
el.fullscreen.addEventListener('click', () => toggleFullscreen(el.stage));
document.addEventListener('fullscreenchange', updatePlaybackControls);
el.clearLog.addEventListener('click', () => el.log.replaceChildren());
window.addEventListener('pagehide', stopConnecting);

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

// A pop-out shows nothing but its stream.
document.body.classList.toggle('popout', !role.hasControls);
document.title = role.titleFor(null) ?? document.title;

buildStatPanels();
render();

/**
 * The capture client that served this page, at the same address (ws:// for http://), with the
 * token from the page's own address (http://host:8081/?token=...); null for a page opened as a file.
 */
function ownAddress() {
  if (location.protocol !== 'http:' && location.protocol !== 'https:') {
    return null;
  }
  const address = new URL(`${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/`);
  if (parameters.get('token')) {
    address.searchParams.set('token', parameters.get('token'));
  }
  return address.href;
}

// A browser without WebRTC watches JPEG pictures from the start.
if (typeof RTCPeerConnection === 'undefined' && ownVideoMode === null) {
  ownVideoMode = VIDEO_MODE.jpeg;
  log('This browser has no WebRTC: showing JPEG pictures.', 'error');
}

// The page connects to the capture client that served it, straight away. ?url=ws://host:port/
// names another one instead; ?autoconnect connects on load to that too.
el.url.value = parameters.get('url') || ownAddress() || FALLBACK_URL;

if (ownAddress() || parameters.has('autoconnect')) {
  connect();
}
