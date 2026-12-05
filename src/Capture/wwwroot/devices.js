// The Camera and Audio devices sections: which camera is captured (as a stream of its own) and at
// what frame rate, and a tick box for each audio device the capture client can record.

import { el, log } from './dom.js';
import { sentence } from './format.js';
import { configureMessage, DEVICE_KIND, DEVICE_STATUS, isDefaultDeviceEntry, NO_CAMERA, SOURCE_KIND } from './protocol.js';
import { REMOTE_CONTROL_OFF } from './controls.js';
import { invalidate } from './render-scheduler.js';
import { sendRequest, session } from './session.js';

/** The keys of what the two lists show, so that each is rebuilt only when it would look different. */
let cameraListKey = '';
let audioListKey = '';

// ---------------------------------------------------------------------------------------------
// Camera: which one is captured, as a stream of its own, and at what frame rate
// ---------------------------------------------------------------------------------------------

export function cameraName(state, id) {
  return state?.camera?.devices.find((device) => device.id === id)?.name ?? 'a camera';
}

/** The camera chosen as far as this page knows: a change it asked for counts before the capture client confirms it. */
function cameraChoice(s) {
  return s?.requests.camera.value ?? s?.state?.camera?.selected ?? NO_CAMERA;
}

/** The line under the Camera heading, and its kind: how the camera is doing, or why it is not. */
function describeCamera(state, s) {
  const camera = state.camera;
  const source = state.sources.find((candidate) => candidate.kind === SOURCE_KIND.camera);
  const requests = s.requests.camera;
  if (requests.error) {
    return [requests.error, 'error'];
  }
  if (requests.waiting) {
    return [requests.value === NO_CAMERA ? 'Switching the camera off…' : `Opening ${cameraName(state, requests.value)}…`, 'info'];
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

export function renderCamera(state) {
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
  s.requests.camera.ask(sendRequest(configureMessage({ camera: value })), value);
  invalidate();
}

function setCameraRate(value) {
  const s = session;
  if (!s?.state) {
    return;
  }
  // The capture client checks the rate; a refusal says what it has to be (see handleMessage).
  log(`Request: camera frame rate = ${value}`);
  s.requests.camera.track(sendRequest(configureMessage({ cameraFrameRate: value })));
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
  el.camera.addEventListener('change', () => chooseCamera(el.camera.value));
  el.cameraRate.addEventListener('change', () => setCameraRate(Number(el.cameraRate.value)));
}
