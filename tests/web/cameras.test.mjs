// The cameras as the viewer page shows them, and the requests that change them
// (src/Capture/wwwroot/cameras.js).

import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  addCameraSettings, cameraChoices, cameraLabel, cameraName, cameraProblems, cameraRateSettings, camerasOf, camerasToAdd, chooseCameraSettings,
  describeCameraChanges, FIRST_CAMERA, removeCameraSettings,
} from '../../src/Capture/wwwroot/cameras.js';
import { NO_CAMERA } from '../../src/Capture/wwwroot/protocol.js';

const webcam = { id: 'id-webcam', name: 'Webcam' };
const document = { id: 'id-document', name: 'Document camera' };
const ceiling = { id: 'id-ceiling', name: 'Ceiling camera' };

/** A camera's stream as the state's cameras list it. */
const stream = (id, selected, changes = {}) => ({ id, selected, frameRate: 30, mode: selected ? 'NV12 1280x720 at 30 fps' : null, problem: null, ...changes });

/** A state with these camera streams, and the devices each captures. */
function stateWith(streams, { max = 4, devices = [webcam, document, ceiling], sources = [] } = {}) {
  return {
    sources,
    camera: { ...streams[0], devices: devices.map((device) => ({ ...device, selected: device.id === streams[0].selected })) },
    cameras: { max, streams, devices: devices.map((device) => ({ ...device, stream: streams.find((s) => s.selected === device.id)?.id ?? null })) },
  };
}

test('the cameras are the state\'s, or made from its one camera when the capture client is made for one', () => {
  const state = stateWith([stream('camera', 'id-webcam'), stream('camera2', null)]);
  assert.equal(camerasOf(state), state.cameras);

  const older = { camera: { selected: 'id-webcam', frameRate: 15, mode: 'MJPG', problem: null, devices: [{ ...webcam, selected: true }, { ...document, selected: false }] } };
  assert.deepEqual(camerasOf(older), {
    max: 1,
    streams: [{ id: FIRST_CAMERA, selected: 'id-webcam', frameRate: 15, mode: 'MJPG', problem: null }],
    devices: [{ ...webcam, stream: 'camera' }, { ...document, stream: null }],
  });
  assert.deepEqual(camerasToAdd(camerasOf(older)), [], 'one camera and no more');
  assert.deepEqual(camerasOf(null), { max: 0, streams: [], devices: [] });
});

test('each camera is named by its place: the first is just the camera when it is alone', () => {
  assert.equal(cameraLabel('camera', false), 'Camera');
  assert.equal(cameraLabel('camera'), 'Camera 1');
  assert.equal(cameraLabel('camera3'), 'Camera 3');
  assert.equal(cameraName(stateWith([stream('camera', null)]), 'id-document'), 'Document camera');
  assert.equal(cameraName(stateWith([stream('camera', null)]), 'id-gone'), 'a camera');
});

test('a camera\'s list offers every camera, but not one another camera captures', () => {
  const cameras = camerasOf(stateWith([stream('camera', 'id-webcam'), stream('camera2', 'id-document')]));

  assert.deepEqual(cameraChoices(cameras, 'camera2'), [
    { value: NO_CAMERA, label: 'Off', disabled: false },
    { value: 'id-webcam', label: 'Webcam (Camera 1)', disabled: true },
    { value: 'id-document', label: 'Document camera', disabled: false },
    { value: 'id-ceiling', label: 'Ceiling camera', disabled: false },
  ]);
});

test('a camera can be added while there is room for one and a camera no camera captures', () => {
  assert.deepEqual(camerasToAdd(camerasOf(stateWith([stream('camera', 'id-webcam')]))), [document, ceiling].map((device) => ({ ...device, stream: null })));
  assert.deepEqual(camerasToAdd(camerasOf(stateWith([stream('camera', 'id-webcam'), stream('camera2', null)], { max: 2 }))), [], 'as many cameras as there can be');
  assert.deepEqual(camerasToAdd(camerasOf(stateWith([stream('camera', 'id-webcam')], { devices: [webcam] }))), [], 'every camera is captured');
});

test('the first camera is changed as a capture client made for one camera takes it; the others with cameras', () => {
  assert.deepEqual(chooseCameraSettings('camera', 'id-webcam'), { camera: 'id-webcam' });
  assert.deepEqual(chooseCameraSettings('camera2', NO_CAMERA), { cameras: [{ id: 'camera2', device: NO_CAMERA }] });
  assert.deepEqual(cameraRateSettings('camera', 15), { cameraFrameRate: 15 });
  assert.deepEqual(cameraRateSettings('camera3', 10), { cameras: [{ id: 'camera3', frameRate: 10 }] });
  assert.deepEqual(addCameraSettings('id-ceiling'), { cameras: [{ device: 'id-ceiling' }] });
  assert.deepEqual(removeCameraSettings('camera2'), { cameras: [{ id: 'camera2', remove: true }] });
});

test('each camera\'s problem is said once, named by its place', () => {
  const state = stateWith(
    [stream('camera', 'id-webcam', { problem: 'it is in use' }), stream('camera2', null, { problem: 'Document camera stopped: it was unplugged' })],
    { sources: [{ id: 'camera', name: 'Webcam', problem: 'it is in use' }] },
  );
  assert.deepEqual(cameraProblems(state), ['Camera 2: Document camera stopped: it was unplugged'], 'the first camera\'s stream says it already');
  assert.deepEqual(cameraProblems({ sources: [], camera: { selected: null, problem: 'no camera', devices: [] } }), ['Camera: no camera']);
});

test('the log says which camera changed, and how', () => {
  const one = stateWith([stream('camera', 'id-webcam')]);
  const two = stateWith([stream('camera', 'id-webcam'), stream('camera2', 'id-document', { frameRate: 10 })]);
  const off = stateWith([stream('camera', 'id-webcam', { frameRate: 15 }), stream('camera2', null, { frameRate: 10 })]);

  assert.deepEqual(describeCameraChanges(undefined, one), ['Camera: Webcam'], 'at first, the camera captured');
  assert.deepEqual(describeCameraChanges(undefined, stateWith([stream('camera', null)])), [], 'nothing about a camera that is off from the start');
  assert.deepEqual(describeCameraChanges(one, two), ['Camera 2: Document camera']);
  assert.deepEqual(describeCameraChanges(two, off), ['Camera 1 frame rate is 15 fps', 'Camera 2: off']);
  assert.deepEqual(describeCameraChanges(off, stateWith([stream('camera', 'id-webcam', { frameRate: 15 })])), ['Camera 2 removed']);
  assert.deepEqual(describeCameraChanges(one, one), []);
});
