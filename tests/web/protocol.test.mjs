// The viewer page's protocol helpers (src/Capture/wwwroot/protocol.js): reading binary media
// messages and building the messages and addresses the page sends.

import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  addressFor, AUDIO_MESSAGE, commandMessage, configureMessage, isDefaultDeviceEntry, LAYOUT, LAYOUT_CHOICES, layoutApplies, offeredModes, parseMediaMessage, PAUSE_REASON,
  PAUSE_REASON_CHOICES, PAUSE_REASON_LABEL, pcmSamples, PICTURE_MESSAGE, recordingsAddress, REDACTION_AUDIO, REDACTION_COLOR, REDACTION_KIND,
  REDACTION_KIND_CHOICES, REDACTION_LOOK_CHOICES, REDACTION_SOUND_CHOICES, REDACTION_VIDEO, redactionsDrawnOn, redactMessage, restartMessage,
  selectMessage, SOURCE_KIND, usesWebrtc, VIDEO_MODE, VIDEO_MODE_CHOICES, VIDEO_MODE_NAME,
} from '../../src/Capture/wwwroot/protocol.js';

test('a binary media message is read by its header', () => {
  const message = parseMediaMessage(new Uint8Array([1, 3, 16, 0, 0, 0, 0, 0, 0, 0, 0xAB, 0xCD]).buffer);
  assert.equal(message.type, PICTURE_MESSAGE);
  assert.equal(message.number, 3);
  assert.deepEqual([...message.payload], [0xAB, 0xCD]);
});

test('a message shorter than its header is not read at all', () => {
  assert.equal(parseMediaMessage(new Uint8Array(9).buffer), null);
});

test('a message with only a header has an empty payload', () => {
  const message = parseMediaMessage(new Uint8Array([2, 0, 0, 0, 0, 0, 0, 0, 0, 0]).buffer);
  assert.equal(message.type, AUDIO_MESSAGE);
  assert.equal(message.payload.length, 0);
});

test('PCM samples are 16-bit little-endian, wherever the payload starts', () => {
  const message = parseMediaMessage(new Uint8Array([2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x00, 0xFF, 0x7F, 0x00, 0x80]).buffer);
  assert.deepEqual([...pcmSamples(message.payload)], [1, 32767, -32768]);
});

test('the messages the page sends carry what they are given', () => {
  assert.deepEqual(selectMessage(['screen1'], true), { type: 'select', sources: ['screen1'], audio: true, video: null });
  assert.deepEqual(selectMessage([], false, 'jpeg'), { type: 'select', sources: [], audio: false, video: 'jpeg' });
  assert.deepEqual(selectMessage(['screen1'], false, 'jpeg', 1), { type: 'select', sources: ['screen1'], audio: false, video: 'jpeg', maxFps: 1 }, 'the overview asks for fewer pictures');
  assert.deepEqual(
    selectMessage(['screen1'], true, null, null, { audio: true, video: false }),
    { type: 'select', sources: ['screen1'], audio: true, video: null, talkBack: { audio: true, video: false } },
    'a page that talks back says what it sends');
  assert.deepEqual(restartMessage(4), { type: 'restart', session: 4 });
  assert.deepEqual(redactMessage('remove', { redaction: 2 }), { type: 'redact', action: 'remove', redaction: 2 });
  assert.deepEqual(redactMessage('clear'), { type: 'redact', action: 'clear' });
  assert.deepEqual(configureMessage({ frameRate: 15 }), { type: 'configure', frameRate: 15 });
});

test('a command gives its reason only when it has one', () => {
  assert.deepEqual(commandMessage('recording', 'pause', 'pci'), { type: 'command', target: 'recording', action: 'pause', reason: 'pci' });
  assert.deepEqual(commandMessage('streaming', 'pause', undefined), { type: 'command', target: 'streaming', action: 'pause' });
  assert.deepEqual(commandMessage('screen', 'resume', null, { screen: 2 }), { type: 'command', target: 'screen', action: 'resume', screen: 2 });
});

test('a pop-out asks for its one stream and no audio as it connects', () => {
  assert.equal(addressFor('ws://pc:8081/?token=abc', 'screen2'), 'ws://pc:8081/?token=abc&select=screen2&audio=0');
});

test('the recordings are fetched from the capture client connected to, with its token', () => {
  assert.equal(recordingsAddress('ws://pc:8081/?token=abc&select=screen1'), 'http://pc:8081/recordings?token=abc');
  assert.equal(recordingsAddress('wss://pc/', 3), 'https://pc/recordings/3');
  assert.equal(recordingsAddress('http://pc/'), null);
  assert.equal(recordingsAddress('not an address'), null);
});

test('the default device entries are told apart from the devices', () => {
  assert.equal(isDefaultDeviceEntry({ id: 'default-input' }), true);
  assert.equal(isDefaultDeviceEntry({ id: 'default-output' }), true);
  assert.equal(isDefaultDeviceEntry({ id: '{0.0.1.00000000}.{abc}' }), false);
});

test('redactions are drawn on screens, the desktop and a region, not on a window or the camera', () => {
  assert.equal(redactionsDrawnOn({ kind: SOURCE_KIND.screen }), true);
  assert.equal(redactionsDrawnOn({ kind: SOURCE_KIND.desktop }), true);
  assert.equal(redactionsDrawnOn({ kind: SOURCE_KIND.region }), true);
  assert.equal(redactionsDrawnOn({ kind: SOURCE_KIND.window }), false);
  assert.equal(redactionsDrawnOn({ kind: SOURCE_KIND.camera }), false);
});

test('the layout cannot be changed while the stream of the screens is a region or a window', () => {
  assert.equal(layoutApplies(null), true);
  assert.equal(layoutApplies({ sources: [{ kind: 'screen' }, { kind: 'camera' }] }), true);
  assert.equal(layoutApplies({ sources: [{ kind: 'region' }, { kind: 'camera' }] }), false);
  assert.equal(layoutApplies({ sources: [{ kind: 'window' }] }), false);
});

test('the page offers every value of each list it fills, and nothing else, in the order of its enum', () => {
  assert.deepEqual(Object.keys(PAUSE_REASON_CHOICES), Object.values(PAUSE_REASON));
  assert.deepEqual(Object.keys(PAUSE_REASON_LABEL), Object.values(PAUSE_REASON));
  assert.deepEqual(Object.keys(REDACTION_KIND_CHOICES), Object.values(REDACTION_KIND));
  assert.deepEqual(Object.keys(REDACTION_LOOK_CHOICES), [...Object.values(REDACTION_COLOR), REDACTION_VIDEO.blur]);
  assert.deepEqual(Object.keys(REDACTION_SOUND_CHOICES), Object.values(REDACTION_AUDIO).filter((audio) => audio !== REDACTION_AUDIO.none));
  assert.deepEqual(Object.keys(LAYOUT_CHOICES), Object.values(LAYOUT));
  assert.deepEqual(Object.keys(VIDEO_MODE_CHOICES), Object.values(VIDEO_MODE));
  assert.deepEqual(Object.keys(VIDEO_MODE_NAME), Object.values(VIDEO_MODE));
  assert.equal(PAUSE_REASON_CHOICES.pci, 'PCI (card details)');
});

test('h264 and vp8 come over webrtc, jpeg over the websocket; vp8 only where the capture client offers it', () => {
  assert.deepEqual(Object.values(VIDEO_MODE).filter(usesWebrtc), ['h264', 'vp8']);
  assert.deepEqual(VIDEO_MODE_CHOICES, { h264: 'H.264 over WebRTC', vp8: 'VP8 over WebRTC', jpeg: 'JPEG pictures' });
  assert.deepEqual(offeredModes({ video: { mode: 'h264', modes: ['h264', 'vp8', 'jpeg'] } }), ['h264', 'vp8', 'jpeg']);
  assert.deepEqual(offeredModes({ video: { mode: 'h264', modes: ['h264', 'jpeg'] } }), ['h264', 'jpeg']);
  assert.deepEqual(offeredModes({ video: { mode: 'h264' } }), ['h264', 'jpeg']);
  assert.deepEqual(selectMessage(['screen1'], true, 'vp8'), { type: 'select', sources: ['screen1'], audio: true, video: 'vp8' });
});
