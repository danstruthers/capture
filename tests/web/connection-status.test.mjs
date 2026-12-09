// Where the connection stands, as the status line and the stage's placeholder say it
// (src/Capture/wwwroot/connection-status.js).

import assert from 'node:assert/strict';
import { test } from 'node:test';
import { connectionPhase, describeConnection, describeYou, retrySeconds } from '../../src/Capture/wwwroot/connection-status.js';

const nothingShown = () => ['No screen selected', 'Tick a screen under Watch.'];

/** A state with the given streaming state, and remote control on. */
const stateWith = (streaming, remoteControl = true) => ({ streaming: { state: streaming }, remoteControl });

/** The facts of a connection that is up, with a state; <changes> on top. */
const connected = (changes = {}) => ({
  hasSession: true, retrying: false, socketOpened: true, state: stateWith('streaming'), mode: 'h264', tiles: 2, nothingShown, ...changes,
});

test('the waits between attempts grow, and then stay at ten seconds', () => {
  assert.deepEqual([0, 1, 2, 3, 4, 50].map(retrySeconds), [1, 2, 5, 10, 10, 10]);
});

test('with no connection, the page says so, or why, or when it tries again', () => {
  const idle = describeConnection({ hasSession: false, retrying: false });
  assert.equal(idle.phase, 'disconnected');
  assert.deepEqual(idle.status, { state: 'idle', text: 'Not connected' });
  assert.deepEqual(idle.placeholder, { hidden: false, title: 'Not connected', text: 'Start the capture client, then press Connect.' });

  const problem = { state: 'error', text: 'The address has to start with ws:// or wss://' };
  assert.deepEqual(describeConnection({ hasSession: false, retrying: false, problem }).status, problem);

  const retrying = describeConnection({ hasSession: false, retrying: true, retrySeconds: 5, lostReason: 'the capture client closed the connection' });
  assert.equal(retrying.phase, 'retrying');
  assert.deepEqual(retrying.status, { state: 'connecting', text: 'Connection lost: the capture client closed the connection. Trying again in 5 s…' });
  assert.deepEqual(retrying.placeholder, { hidden: false, title: 'Connection lost', text: 'The capture client closed the connection. Trying again…' });
});

test('while connecting, the page says whether it has been connected before', () => {
  const opening = describeConnection({ hasSession: true, socketOpened: false, state: null, reached: false });
  assert.equal(opening.phase, 'opening');
  assert.deepEqual(opening.status, { state: 'connecting', text: 'Connecting…' });
  assert.deepEqual(opening.placeholder, { hidden: false, title: 'Connecting…', text: '' });

  const reopening = describeConnection({ hasSession: true, socketOpened: false, state: null, reached: true });
  assert.equal(reopening.status.text, 'Reconnecting…');
  assert.equal(reopening.placeholder.title, 'Reconnecting…');

  const waiting = describeConnection({ hasSession: true, socketOpened: true, state: null, reached: false });
  assert.equal(waiting.phase, 'waiting');
  assert.deepEqual(waiting.status, { state: 'connecting', text: 'Connected, waiting for the capture client…' });
  assert.equal(waiting.placeholder.title, 'Connecting…');
});

test('stopped streaming is said on the stage, with what to do about it', () => {
  const stopped = describeConnection(connected({ state: stateWith('stopped'), tiles: 0 }));
  assert.equal(stopped.phase, 'stopped');
  assert.deepEqual(stopped.status, { state: 'idle', text: 'Connected · streaming is stopped' });
  assert.deepEqual(stopped.placeholder, { hidden: false, title: 'Streaming is stopped', text: 'Press Start under Streaming to watch.' });
  assert.equal(describeConnection(connected({ state: stateWith('stopped', false), tiles: 0 })).placeholder.text, 'It has to be started on the capture client.');
});

test('while streaming, the stage shows the streams, or says why there are none', () => {
  const paused = describeConnection(connected({ state: stateWith('paused') }));
  assert.equal(paused.phase, 'paused');
  assert.deepEqual(paused.status, { state: 'idle', text: 'Connected · streaming is paused' });
  assert.deepEqual(paused.placeholder, { hidden: true, title: '', text: '' });

  const none = describeConnection(connected({ tiles: 0 }));
  assert.deepEqual(none.placeholder, { hidden: false, title: 'No screen selected', text: 'Tick a screen under Watch.' });
});

test('JPEG pictures are live once one has been shown', () => {
  assert.deepEqual(describeConnection(connected({ mode: 'jpeg', picturesShown: false })).status, { state: 'connecting', text: 'Waiting for pictures…' });
  assert.deepEqual(describeConnection(connected({ mode: 'jpeg', picturesShown: true })).status, { state: 'live', text: 'Live · JPEG' });
});

test('H.264 is live once the WebRTC connection is up, and says why when it failed', () => {
  assert.deepEqual(describeConnection(connected()).status, { state: 'connecting', text: 'Starting the stream…' });
  assert.deepEqual(describeConnection(connected({ rtcConnected: true })).status, { state: 'live', text: 'Live · H.264' });

  const failed = describeConnection(connected({ rtcFailure: 'the connection was lost', rtcRetrying: true }));
  assert.equal(failed.phase, 'rtc-failed');
  assert.deepEqual(failed.status, { state: 'error', text: 'The H.264 stream stopped: the connection was lost. Trying again shortly…' });
  assert.equal(describeConnection(connected({ rtcFailure: 'the connection was lost' })).status.text, 'The H.264 stream stopped: the connection was lost. Trying again…');

  // A failure is old news once a connection is up again.
  assert.equal(connectionPhase(connected({ rtcFailure: 'the connection was lost', rtcConnected: true })), 'webrtc');
});

test('VP8 is live once the WebRTC connection is up, and says so', () => {
  assert.deepEqual(describeConnection(connected({ mode: 'vp8', rtcConnected: true })).status, { state: 'live', text: 'Live · VP8' });
  assert.equal(describeConnection(connected({ mode: 'vp8', rtcFailure: 'the connection was lost' })).status.text, 'The VP8 stream stopped: the connection was lost. Trying again…');
  assert.equal(connectionPhase(connected({ mode: 'vp8' })), 'webrtc');
});

test('a window connected with a person\'s own token says whose it is, and whether they may only watch', () => {
  assert.deepEqual(describeYou({ you: { name: 'Alice Smith', role: 'control' } }), {
    text: 'Alice Smith',
    title: "Connected with Alice Smith's own token, from the capture client's people file.",
  });
  const room = describeYou({ you: { name: 'Training room', role: 'view' } });
  assert.equal(room.text, 'Training room · watch only');
  assert.match(room.title, /may watch, not control/);

  // A shared token, an older capture client, or no state yet: nothing to say.
  assert.equal(describeYou({ you: { name: null, role: 'control' } }), null);
  assert.equal(describeYou({ remoteControl: true }), null);
  assert.equal(describeYou(null), null);
});
