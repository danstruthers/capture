// The cameras as the page shows them: each camera's stream ("camera", "camera2", ...), what it
// captures and at what frame rate, the cameras there are to choose from, and the requests that
// change them. Nothing here touches the page, so it can be tested without one.

import { NO_CAMERA } from './protocol.js';

/** The first camera's stream id: the state's camera, and a configure request's camera and cameraFrameRate, are about it. */
export const FIRST_CAMERA = 'camera';

/**
 * The state's cameras: {max, streams, devices}. From a capture client made for one camera, which
 * has only the state's camera, they are made from that: one camera, which cannot be added to.
 */
export function camerasOf(state) {
  if (state?.cameras) {
    return state.cameras;
  }
  const camera = state?.camera;
  if (!camera) {
    return { max: 0, streams: [], devices: [] };
  }
  return {
    max: 1,
    streams: [{ id: FIRST_CAMERA, selected: camera.selected, frameRate: camera.frameRate, mode: camera.mode, problem: camera.problem }],
    devices: (camera.devices ?? []).map((device) => ({ id: device.id, name: device.name, stream: device.selected ? FIRST_CAMERA : null })),
  };
}

/** "Camera 2" for camera2 and so on; the first is "Camera 1" beside others, and just "Camera" on its own. */
export function cameraLabel(id, several = true) {
  const number = id === FIRST_CAMERA ? 1 : Number(id.slice(FIRST_CAMERA.length));
  return number === 1 && !several ? 'Camera' : `Camera ${number}`;
}

/** The name of the camera with this device id, as the state lists it; "a camera" if it does not. */
export function cameraName(state, device) {
  return camerasOf(state).devices.find((entry) => entry.id === device)?.name ?? 'a camera';
}

/**
 * The choices of camera <id>'s list: Off, then every camera there is; one another camera
 * captures says which, and cannot be chosen here (switch it off there first).
 */
export function cameraChoices(cameras, id) {
  return [
    { value: NO_CAMERA, label: 'Off', disabled: false },
    ...cameras.devices.map((device) => {
      const elsewhere = Boolean(device.stream) && device.stream !== id;
      return { value: device.id, label: elsewhere ? `${device.name} (${cameraLabel(device.stream)})` : device.name, disabled: elsewhere };
    }),
  ];
}

/** The cameras that can be added: those no camera captures; none once there are as many cameras as there can be. */
export function camerasToAdd(cameras) {
  return cameras.streams.length >= cameras.max ? [] : cameras.devices.filter((device) => !device.stream);
}

/**
 * The settings of a configure request that has camera <id> capture <device> (or NO_CAMERA for
 * none): "camera" for the first, which any capture client takes; "cameras" for the others.
 */
export function chooseCameraSettings(id, device) {
  return id === FIRST_CAMERA ? { camera: device } : { cameras: [{ id, device }] };
}

/** The settings of a configure request that changes camera <id>'s frame rate. */
export function cameraRateSettings(id, frameRate) {
  return id === FIRST_CAMERA ? { cameraFrameRate: frameRate } : { cameras: [{ id, frameRate }] };
}

/** The settings of a configure request that adds a camera capturing <device>, as the first stream id free. */
export function addCameraSettings(device) {
  return { cameras: [{ device }] };
}

/** The settings of a configure request that removes camera <id>; the first is only switched off. */
export function removeCameraSettings(id) {
  return { cameras: [{ id, remove: true }] };
}

/** Each camera's problem in words ("Camera 2: Webcam stopped: …"), unless its stream says it already. */
export function cameraProblems(state) {
  const cameras = camerasOf(state);
  const several = cameras.streams.length > 1;
  return cameras.streams
    .filter((stream) => stream.problem && !(state.sources ?? []).some((source) => source.id === stream.id && source.problem === stream.problem))
    .map((stream) => `${cameraLabel(stream.id, several)}: ${stream.problem}`);
}

/** What changed in the cameras from <previous> to <state>, for the event log: one line each. */
export function describeCameraChanges(previous, state) {
  const before = new Map(camerasOf(previous).streams.map((stream) => [stream.id, stream]));
  const now = camerasOf(state);
  const several = now.streams.length > 1 || before.size > 1;
  const lines = [];
  for (const stream of now.streams) {
    const was = before.get(stream.id);
    const label = cameraLabel(stream.id, several);
    const added = Boolean(previous) && !was;
    if ((was?.selected ?? null) !== (stream.selected ?? null) || added) {
      lines.push(stream.selected ? `${label}: ${cameraName(state, stream.selected)}` : `${label}: off`);
    }
    if (was && was.frameRate !== stream.frameRate) {
      lines.push(`${label} frame rate is ${stream.frameRate} fps`);
    }
  }
  for (const id of before.keys()) {
    if (!now.streams.some((stream) => stream.id === id)) {
      lines.push(`${cameraLabel(id, several)} removed`);
    }
  }
  return lines;
}
