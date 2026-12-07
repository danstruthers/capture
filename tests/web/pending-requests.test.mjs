// The viewer page's requests, until the state confirms them or the capture client refuses them
// (src/Capture/wwwroot/pending-requests.js).

import assert from 'node:assert/strict';
import { test } from 'node:test';
import { ADDED_CAMERA, AUDIO_CONFIRM_MS, CAMERA_CONFIRM_MS, PendingRequests, SessionRequests } from '../../src/Capture/wwwroot/pending-requests.js';

/** A clock the test moves by hand. */
function fakeClock() {
  const clock = () => clock.now;
  clock.now = 1000;
  return clock;
}

test('a change asked for is shown until the state has it', () => {
  const requests = new PendingRequests(3000, fakeClock());
  assert.equal(requests.waiting, false);
  assert.equal(requests.value, undefined);

  requests.ask(7, ['mic']);
  assert.equal(requests.waiting, true);
  assert.deepEqual(requests.value, ['mic']);
  assert.equal(requests.asked(7), true);

  requests.settle((ids) => ids.includes('speakers'));
  assert.equal(requests.waiting, true, 'a state without it leaves it waiting');
  requests.settle((ids) => ids.includes('mic'));
  assert.equal(requests.waiting, false);
  assert.equal(requests.asked(7), false);
});

test('a change the state never confirms is given up after its time', () => {
  const clock = fakeClock();
  const requests = new PendingRequests(3000, clock);
  requests.ask(1, 'camera');
  clock.now += 3000;
  requests.settle(() => false);
  assert.equal(requests.waiting, true, 'not before the time is up');
  clock.now += 1;
  requests.settle(() => false);
  assert.equal(requests.waiting, false);
});

test('a refusal is shown in place of the change, until a new request or forgetError', () => {
  const requests = new PendingRequests(3000, fakeClock());
  requests.ask(1, 'camera');
  requests.refuse('No such camera');
  assert.equal(requests.waiting, false);
  assert.equal(requests.error, 'No such camera');

  requests.ask(2, 'other camera');
  assert.equal(requests.error, null, 'a new request clears it');

  requests.refuse('Still no such camera');
  requests.forgetError();
  assert.equal(requests.error, null);
});

test('a request tracked without a value is still known by its id', () => {
  const requests = new PendingRequests(0, fakeClock());
  assert.equal(requests.asked(0), false, 'no request is not request 0');
  requests.refuse('earlier');
  requests.track(5);
  assert.equal(requests.error, null);
  assert.equal(requests.asked(5), true);
  assert.equal(requests.asked(4), false);
  assert.equal(requests.waiting, false);
});

test('a refusal goes to the part of the page that sent the request', () => {
  const requests = new SessionRequests(fakeClock());
  assert.equal(requests.audio.confirmMs, AUDIO_CONFIRM_MS);
  assert.equal(requests.cameras.of('camera').confirmMs, CAMERA_CONFIRM_MS);

  requests.audio.ask(1, ['mic']);
  requests.cameras.of('camera').ask(2, 'cam');
  requests.cameras.of('camera').track(3);

  requests.refused(1, 'audio refused');
  requests.refused(3, 'rate refused');
  requests.refused(9, 'layout refused');
  assert.equal(requests.audio.error, 'audio refused');
  assert.equal(requests.audio.waiting, false);
  assert.equal(requests.cameras.of('camera').error, 'rate refused');
  assert.equal(requests.cameras.of('camera').waiting, false);
  assert.equal(requests.control.error, 'layout refused');

  // Once the audio change is settled, a late refusal of it is the rest's.
  requests.refused(1, 'late');
  assert.equal(requests.control.error, 'late');
});

test('each camera has requests of its own, and so does a camera being added', () => {
  const requests = new SessionRequests(fakeClock());
  assert.equal(requests.cameras.of('camera2'), requests.cameras.of('camera2'), 'the same each time');
  assert.notEqual(requests.cameras.of('camera2'), requests.cameras.of('camera'));

  requests.cameras.of('camera').ask(1, 'webcam');
  requests.cameras.of('camera2').ask(2, 'document');
  requests.cameras.of(ADDED_CAMERA).ask(3, 'ceiling');
  requests.refused(2, 'Document camera is in use');
  requests.refused(3, 'At most 4 cameras');

  assert.equal(requests.cameras.of('camera2').error, 'Document camera is in use');
  assert.equal(requests.cameras.of(ADDED_CAMERA).error, 'At most 4 cameras');
  assert.equal(requests.cameras.of('camera').error, null, 'the other cameras are not concerned');
  assert.equal(requests.cameras.of('camera').value, 'webcam');
  assert.equal(requests.control.error, null);
});
