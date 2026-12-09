// The Remote control panel: recording and streaming (start, pause, stop, markers), the layout,
// the video method, frame rate, bit rate and JPEG quality, and the files recorded; and sending
// commands and settings to the capture client.

import { el, log } from './dom.js';
import { EMPTY, formatBytes, formatDuration } from './format.js';
import { vp8InsteadOf } from './codecs.js';
import { commandMessage, configureMessage, layoutApplies, offeredModes, PAUSE_REASON_LABEL, PAUSED, recordingsAddress, STOPPED, VIDEO_MODE_NAME } from './protocol.js';
import { invalidate } from './render-scheduler.js';
import { sendRequest, session } from './session.js';
import { ownVideoMode, setOwnVideoMode, videoMode } from './watch.js';

/** Why the page cannot change something (the state's remoteControl is false): said in several places, the same way. */
export const REMOTE_CONTROL_OFF = 'This viewer may only watch (remote control is off on the capture client, or the token in the address may only watch)';

/**
 * The files this run of the capture client has recorded, from GET /recordings: fetched again
 * whenever the state says that files were finished or started (see refreshRecordings).
 */
const recordings = { key: null };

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
  const method = VIDEO_MODE_NAME[videoMode(state)] ?? 'H.264';
  if (streaming.state === STOPPED) {
    return `${streaming.clients} connected`;
  }
  return `${method} · ${streaming.viewers} watching of ${streaming.clients} connected`;
}

/** Whether the files recorded are listed: only to a window that may control the capture client, and that knows where to ask. */
function recordingsShown(s) {
  return !!s?.state && s.state.remoteControl && recordingsAddress(s.url) !== null;
}

/** A new state: fetches the list of files recorded again if they may have changed. */
export function refreshRecordings(s) {
  if (!recordingsShown(s)) {
    recordings.key = null;
    return;
  }
  const key = JSON.stringify([s.url, s.state.recording.saved, s.state.recording.files]);
  if (key !== recordings.key) {
    recordings.key = key;
    fetchRecordings(s.url, key);
  }
}

/** The connection has gone: the next one fetches the list afresh. */
export function forgetRecordings() {
  recordings.key = null;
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
    if (file.finished && !file.movedTo) {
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
    detail.textContent = file.movedTo
      ? `${formatBytes(file.bytes)} · moved to ${file.movedTo}`
      : file.finished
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
export function renderControls(state) {
  const enabled = state !== null && state.remoteControl;
  el.recordings.box.hidden = !recordingsShown(session);

  for (const target of ['recording', 'streaming']) {
    const row = el.control[target];
    const current = state?.[target].state ?? 'unknown';
    row.state.dataset.state = current;
    row.state.textContent = state ? current : EMPTY;
    row.detail.textContent = !state ? ' ' : target === 'recording' ? describeRecording(state.recording) : describeStreaming(state);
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

  // A region or a window is the one stream of the screens: there is no layout to change.
  el.layout.disabled = !enabled || !layoutApplies(state);
  el.layout.title = layoutApplies(state) ? '' : 'The capture client captures a region or a window (--region, --window), not the screens in a layout.';
  el.videoMode.disabled = !enabled;
  el.frameRate.disabled = !enabled;
  el.bitrate.disabled = !enabled;
  el.jpegQuality.disabled = !enabled;

  if (state) {
    // Only the methods the capture client offers (VP8 where it can encode it).
    for (const option of el.videoMode.options) {
      option.hidden = !offeredModes(state).includes(option.value);
    }
    setValue(el.layout, state.layout);
    setValue(el.videoMode, state.video.mode);
    setValue(el.frameRate, state.video.frameRate);
    setValue(el.bitrate, state.video.bitrateKbps ?? ''); // empty: automatic
    setValue(el.jpegQuality, state.video.jpegQuality);
  }

  // Why the panel cannot be used, or why the last request was refused.
  const error = enabled ? session?.requests.control.error ?? null : null;
  showControlNote(!state ? 'Connect to control the capture client.'
    : !state.remoteControl ? `${REMOTE_CONTROL_OFF}.`
    : error ?? '', error ? 'error' : 'info');
}

/** A new request: the refusal of the last one no longer applies. */
export function clearControlError() {
  if (session?.requests.control.error) {
    session.requests.control.forgetError();
    invalidate();
  }
}

export function sendCommand(target, action, reason, fields = {}) {
  clearControlError();
  log(`Request: ${action} ${target}${fields.screen ? ` ${fields.screen}` : ''}${reason ? ` (${reason})` : ''}${fields.label ? `: ${fields.label}` : ''}`);
  sendRequest(commandMessage(target, action, reason, fields));
}

function configure(setting, value) {
  clearControlError();
  log(`Request: ${setting} = ${value}`);
  sendRequest(configureMessage({ [setting]: value }));
}

/**
 * Sends a number typed into a field as a setting. The capture client checks it, so that its
 * limits are kept in one place, and a refusal says what the number has to be (see handleMessage).
 */
function configureNumber(setting, field, whenEmpty = null) {
  const text = field.value.trim();
  configure(setting, text === '' && whenEmpty !== null ? whenEmpty : Number(text));
}

export function wireControls() {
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

  el.layout.addEventListener('change', () => configure('layout', el.layout.value));
  el.videoMode.addEventListener('change', () => {
    // Choosing a method for everyone also takes this window back to it: H.264 as VP8, though, in a
    // browser that cannot play H.264 (see chooseOwnVideoMode).
    const own = vp8InsteadOf({ ...session?.state, video: { ...session?.state?.video, mode: el.videoMode.value } });
    if (ownVideoMode !== own) {
      if (session) {
        session.rtcAttempts = 0;
      }
      setOwnVideoMode(own);
    }
    configure('videoMode', el.videoMode.value);
  });

  el.bitrate.addEventListener('change', () => configureNumber('bitrateKbps', el.bitrate, 0)); // empty: work it out for each stream
  el.jpegQuality.addEventListener('change', () => configureNumber('jpegQuality', el.jpegQuality));
  el.frameRate.addEventListener('change', () => configureNumber('frameRate', el.frameRate));
}
