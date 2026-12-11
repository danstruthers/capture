// The Cameras and Audio devices sections: which cameras are captured (each as a stream of its
// own) and at what frame rate, and a tick box for each audio device the capture client can record.

import {
  addCameraSettings, cameraChoices, cameraLabel, cameraName, cameraRateSettings, camerasOf, camerasToAdd, chooseCameraSettings, FIRST_CAMERA,
  removeCameraSettings,
} from './cameras.js';
import { el, log } from './dom.js';
import { sentence } from './format.js';
import { configureMessage, DEVICE_KIND, DEVICE_STATUS, isDefaultDeviceEntry, NO_CAMERA } from './protocol.js';
import { REMOTE_CONTROL_OFF } from './controls.js';
import { ADDED_CAMERA } from './pending-requests.js';
import { invalidate } from './render-scheduler.js';
import { sendRequest, session } from './session.js';

/** The keys of what the lists show, so that each is rebuilt only when it would look different. */
const cameraListKeys = new Map(); // by camera stream id
let moreCamerasKey = '';
let addListKey = '';
let audioListKey = '';

/** Each camera's controls, by its stream id: the first camera's are in the page, the others' are made for them. */
const cameraViews = new Map();

// ---------------------------------------------------------------------------------------------
// Cameras: which ones are captured, each as a stream of its own, and at what frame rate
// ---------------------------------------------------------------------------------------------

/** The camera <id> captures as far as this page knows: a change it asked for counts before the capture client confirms it. */
function cameraChoice(s, stream) {
  return s?.requests.cameras.of(stream.id).value ?? stream.selected ?? NO_CAMERA;
}

/** The line under a camera, and its kind: how it is doing, or why it is not. */
function describeCamera(state, s, stream, cameras) {
  const source = state.sources.find((candidate) => candidate.id === stream.id);
  const requests = s.requests.cameras.of(stream.id);
  if (requests.error) {
    return [requests.error, 'error'];
  }
  if (requests.waiting) {
    return [requests.value === NO_CAMERA ? 'Switching the camera off…' : `Opening ${cameraName(state, requests.value)}…`, 'info'];
  }
  if (stream.problem) {
    return [sentence(stream.problem), 'error'];
  }
  if (source) {
    const encoded = `H.264 ${source.videoWidth} × ${source.videoHeight} at ${source.frameRate} fps, ${source.hardware ? 'hardware' : 'software'} encoder`;
    return [`${stream.mode} · ${source.capturing ? encoded : 'idle: nothing is recorded or watched'}`, 'info'];
  }
  if (cameras.devices.length === 0) {
    return ['The capture client has no camera.', 'info'];
  }
  return [state.remoteControl ? 'Choose a camera to capture it as well.' : `${REMOTE_CONTROL_OFF}, so this cannot be changed here.`, 'info'];
}

/** The controls of a camera other than the first: its name and Remove button, the line under it, its list and its frame rate. */
function cameraView(id) {
  const box = document.createElement('div');
  box.className = 'camera-more';
  box.dataset.camera = id;

  const head = document.createElement('div');
  head.className = 'control-head';
  const name = document.createElement('span');
  name.className = 'control-name';
  name.textContent = cameraLabel(id);
  const remove = document.createElement('button');
  remove.type = 'button';
  remove.textContent = 'Remove';
  remove.title = `Stop capturing ${cameraLabel(id).toLowerCase()} and take it away`;
  remove.setAttribute('aria-label', `Remove ${cameraLabel(id).toLowerCase()}`);
  remove.addEventListener('click', () => removeCamera(id));
  head.append(name, remove);

  const note = document.createElement('p');
  note.className = 'note';
  note.setAttribute('role', 'status');
  note.id = `${id}-note`;

  const settings = document.createElement('div');
  settings.className = 'settings';
  const selectLabel = document.createElement('label');
  selectLabel.htmlFor = id;
  selectLabel.textContent = 'Capture';
  const select = document.createElement('select');
  select.id = id;
  select.addEventListener('change', () => chooseCamera(id, select.value));
  const rateLabel = document.createElement('label');
  rateLabel.htmlFor = `${id}-rate`;
  rateLabel.textContent = 'Frame rate';
  const withUnit = document.createElement('span');
  withUnit.className = 'with-unit';
  const rate = el.cameraRate.cloneNode(false);
  rate.id = `${id}-rate`;
  rate.addEventListener('change', () => setCameraRate(id, Number(rate.value)));
  const unit = document.createElement('span');
  unit.textContent = 'fps';
  withUnit.append(rate, unit);
  settings.append(selectLabel, select, rateLabel, withUnit);

  box.append(head, note, settings);
  return { box, select, rate, note, remove };
}

/** Shows one camera: its list (rebuilt only when it would look different), its frame rate, and the line under it. */
function renderCameraView(view, state, s, stream, cameras, canChange) {
  const choice = cameraChoice(s, stream);
  const choices = cameraChoices(cameras, stream.id);
  const key = JSON.stringify([choices, choice]);
  if (key !== cameraListKeys.get(stream.id)) {
    cameraListKeys.set(stream.id, key);
    view.select.replaceChildren(...choices.map(({ value, label, disabled }) => {
      const option = new Option(label, value);
      option.disabled = disabled;
      return option;
    }));
    view.select.value = choice;
  }
  view.select.disabled = !canChange || (cameras.devices.length === 0 && choice === NO_CAMERA);
  view.rate.disabled = !canChange;
  if (document.activeElement !== view.rate && String(view.rate.value) !== String(stream.frameRate)) {
    view.rate.value = stream.frameRate;
  }
  if (view.remove) {
    view.remove.disabled = !canChange;
  }

  const [note, kind] = describeCamera(state, s, stream, cameras);
  view.note.textContent = note;
  view.note.dataset.kind = kind;
}

export function renderCamera(state) {
  const s = session;
  const cameras = camerasOf(state);
  const canChange = Boolean(state?.remoteControl && state.camera);
  const several = cameras.streams.length > 1;
  el.cameraTitle.textContent = several ? 'Cameras' : 'Camera';
  el.cameraHead.hidden = !several;

  // The first camera's controls are in the page; the others' are made when they come.
  const first = cameras.streams.find((stream) => stream.id === FIRST_CAMERA);
  cameraViews.set(FIRST_CAMERA, { select: el.camera, rate: el.cameraRate, note: el.cameraNote, remove: null });
  const others = cameras.streams.filter((stream) => stream.id !== FIRST_CAMERA);
  const key = JSON.stringify(others.map((stream) => stream.id));
  if (key !== moreCamerasKey) {
    moreCamerasKey = key;
    // Those that went are taken away and those that came are made; the rest keep their controls,
    // not moved (which would take the focus from them), so what is being typed in one stays.
    const wanted = new Set(others.map((stream) => stream.id));
    for (const id of [...cameraViews.keys()].filter((id) => id !== FIRST_CAMERA && !wanted.has(id))) {
      cameraViews.get(id).box.remove();
      cameraViews.delete(id);
      cameraListKeys.delete(id);
    }
    let next = null;
    for (const stream of [...others].reverse()) {
      let view = cameraViews.get(stream.id);
      if (!view) {
        view = cameraView(stream.id);
        cameraViews.set(stream.id, view);
      }
      if (view.box.parentNode !== el.moreCameras || view.box.nextSibling !== next) {
        el.moreCameras.insertBefore(view.box, next);
      }
      next = view.box;
    }
  }

  if (!first) {
    if (cameraListKeys.get(FIRST_CAMERA) !== '') {
      cameraListKeys.set(FIRST_CAMERA, '');
      el.camera.replaceChildren(new Option('Off', NO_CAMERA));
    }
    el.camera.disabled = true;
    el.cameraRate.disabled = true;
    el.cameraNote.textContent = !state ? 'Connect to see the cameras.' : 'This capture client cannot capture a camera.';
    el.cameraNote.dataset.kind = 'info';
  }
  for (const stream of cameras.streams) {
    renderCameraView(cameraViews.get(stream.id), state, s, stream, cameras, canChange);
  }

  // Adding a camera: one no camera captures, while there is room for one more.
  const adding = s?.requests.cameras.of(ADDED_CAMERA);
  const toAdd = camerasToAdd(cameras);
  el.cameraAddRow.hidden = !state || cameras.max <= 1 || (toAdd.length === 0 && !adding?.error && !adding?.waiting);
  el.cameraAdd.disabled = !canChange || toAdd.length === 0 || Boolean(adding?.waiting);
  const addKey = JSON.stringify([toAdd, adding?.waiting ?? false]);
  if (addKey !== addListKey) {
    addListKey = addKey;
    const prompt = adding?.waiting ? `Adding ${cameraName(state, adding.value)}…` : toAdd.length > 0 ? 'Choose a camera…' : 'No other camera';
    el.cameraAdd.replaceChildren(new Option(prompt, ''), ...toAdd.map((device) => new Option(device.name, device.id)));
    el.cameraAdd.value = '';
  }
  el.cameraAddNote.hidden = !adding?.error;
  el.cameraAddNote.textContent = adding?.error ?? '';
}

function chooseCamera(id, value) {
  const s = session;
  if (!s?.state) {
    return;
  }
  log(`Request: ${cameraLabel(id, camerasOf(s.state).streams.length > 1).toLowerCase()} ${value === NO_CAMERA ? 'off' : cameraName(s.state, value)}`);
  s.requests.cameras.of(id).ask(sendRequest(configureMessage(chooseCameraSettings(id, value))), value);
  invalidate();
}

function setCameraRate(id, value) {
  const s = session;
  if (!s?.state) {
    return;
  }
  // The capture client checks the rate; a refusal says what it has to be (see handleMessage).
  log(`Request: ${cameraLabel(id, camerasOf(s.state).streams.length > 1).toLowerCase()} frame rate = ${value}`);
  s.requests.cameras.of(id).track(sendRequest(configureMessage(cameraRateSettings(id, value))));
  invalidate();
}

function addCamera(device) {
  const s = session;
  if (!s?.state || !device) {
    return;
  }
  log(`Request: add ${cameraName(s.state, device)}`);
  s.requests.cameras.of(ADDED_CAMERA).ask(sendRequest(configureMessage(addCameraSettings(device))), device);
  invalidate();
}

function removeCamera(id) {
  const s = session;
  if (!s?.state) {
    return;
  }
  log(`Request: remove ${cameraLabel(id).toLowerCase()}`);
  s.requests.cameras.of(id).track(sendRequest(configureMessage(removeCameraSettings(id))));
  invalidate();
}

// ---------------------------------------------------------------------------------------------
// Audio devices: a tick box for each device the capture client can record
// ---------------------------------------------------------------------------------------------

export function sameMembers(a = [], b = []) {
  return a.length === b.length && a.every((item) => b.includes(item));
}

/** What is selected as far as this page knows: a change it asked for counts before the capture client confirms it. */
function audioSelection(s) {
  return s?.requests.audio.value ?? s?.state?.audio?.selected ?? [];
}

/** "the default recording device (Microphone (USB Audio))", or the device's name. */
function audioDeviceLabel(device) {
  if (isDefaultDeviceEntry(device)) {
    const kind = device.kind === DEVICE_KIND.input ? 'recording' : 'playback';
    return device.device ? `the default ${kind} device (${device.device})` : `the default ${kind} device`;
  }
  return device.name;
}

export function describeAudioSelection(audio) {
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
export function renderAudioDevices(state) {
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
  } else if (s?.requests.audio.error) {
    note = s.requests.audio.error;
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
  s.requests.audio.ask(sendRequest(configureMessage({ audioDevices: ids })), ids);
  invalidate();
}

export function wireDevices() {
  el.camera.addEventListener('change', () => chooseCamera(FIRST_CAMERA, el.camera.value));
  el.cameraRate.addEventListener('change', () => setCameraRate(FIRST_CAMERA, Number(el.cameraRate.value)));
  el.cameraAdd.addEventListener('change', () => addCamera(el.cameraAdd.value));
}
