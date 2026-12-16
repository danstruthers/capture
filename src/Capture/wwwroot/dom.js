// The page's elements, found once by id, and the event log. The other modules reach the page
// through these.

const byId = (id) => document.getElementById(id);

export const el = {
  form: byId('connect-form'),
  url: byId('url'),
  connect: byId('connect'),
  status: byId('status'),
  you: byId('you'),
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
  cameraTitle: byId('camera-title'),
  cameraHead: byId('camera-head'),
  moreCameras: byId('more-cameras'),
  cameraAddRow: byId('camera-add-row'),
  cameraAdd: byId('camera-add'),
  cameraAddNote: byId('camera-add-note'),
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
  talkBack: { section: byId('talk-back'), note: byId('talk-back-note'), preview: byId('talk-back-preview'), start: byId('talk-back-start'), stop: byId('talk-back-stop') },
  privacy: { note: byId('privacy-note'), reason: byId('privacy-reason'), sources: byId('privacy-sources'), list: byId('redactions-list'), count: byId('redactions-count'), clear: byId('redactions-clear') },
};

/** Fills a list with one option for each entry of <choices> ({ value: text }), in that order; the first is chosen. */
export function fillChoices(select, choices) {
  select.replaceChildren(...Object.entries(choices).map(([value, text]) => new Option(text, value)));
}

/** The most lines the event log keeps: older ones are dropped, so that a long run does not slow the page. */
const MAX_LOG_LINES = 300;

/** Adds a line to the event log, with the time; <kind> is 'info', 'good' or 'error'. */
export function log(message, kind = 'info') {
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

export function toggleFullscreen(element) {
  if (document.fullscreenElement) {
    document.exitFullscreen();
  } else {
    element.requestFullscreen();
  }
}
