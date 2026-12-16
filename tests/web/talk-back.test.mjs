// Talking back from the viewer page: whether this page can, which sections of the capture
// client's offer take the microphone and the camera, and what the page asks the browser for and
// tells the capture client (src/Capture/wwwroot/talk-back.js).

import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import { mediaAttempts, notTaken, showPreview, talkBackField, talkBackRecording, talkBackSections, talkBackShortfall, talkBackUnavailable } from '../../src/Capture/wwwroot/talk-back.js';

/** What a page that can talk back has. */
const able = { secure: true, getUserMedia: true, replaceTrack: true, mode: 'h264', connected: true };

/** An offer as the capture client makes one: one section per entry, [media, direction, mid, port]. */
const offer = (...sections) => ['v=0', 'o=- 1 1 IN IP4 127.0.0.1', 's=-', 't=0 0',
  ...sections.flatMap(([media, direction, mid, port = 9]) => [
    `m=${media} ${port} UDP/TLS/RTP/SAVPF 96`,
    `a=mid:${mid}`,
    `a=${direction}`,
    `a=rtpmap:96 ${media === 'audio' ? 'opus/48000/2' : 'VP8/90000'}`,
  ])].join('\r\n');

test('a page can talk back only where the browser gives it a camera and microphone and sends them over webrtc', () => {
  assert.equal(talkBackUnavailable(able), null);
  assert.match(talkBackUnavailable({ ...able, secure: false }), /HTTPS.*localhost/);
  assert.match(talkBackUnavailable({ ...able, getUserMedia: false }), /camera or microphone/);
  assert.match(talkBackUnavailable({ ...able, replaceTrack: false }), /WebRTC/);
  assert.match(talkBackUnavailable({ ...able, mode: 'jpeg' }), /JPEG/);
  assert.match(talkBackUnavailable({ ...able, connected: false }), /Connect/);
  assert.equal(talkBackUnavailable({ ...able, mode: 'vp8' }), null);

  // The first reason that holds is the one given: a page over http on another PC cannot, connected or not.
  assert.match(talkBackUnavailable({ ...able, secure: false, connected: false }), /HTTPS/);
});

test('the sections of an offer that take what the page sends are those the capture client receives on', () => {
  // Sound both ways, and a section for the camera after the screens'.
  assert.deepEqual(
    talkBackSections(offer(['audio', 'sendrecv', '0'], ['video', 'sendonly', '1'], ['video', 'sendonly', '2'], ['video', 'recvonly', '3'])),
    { microphone: { mid: '0', direction: 'sendrecv' }, camera: { mid: '3', direction: 'sendonly' } });

  // A page that does not hear the capture client's sound only sends its own.
  assert.deepEqual(
    talkBackSections(offer(['audio', 'recvonly', '0'], ['video', 'sendonly', '1'])),
    { microphone: { mid: '0', direction: 'sendonly' }, camera: null });

  // Not talking back, or a capture client older than talking back: nothing takes it.
  assert.deepEqual(talkBackSections(offer(['audio', 'sendonly', '0'], ['video', 'sendonly', '1'])), { microphone: null, camera: null });

  // A section turned down (port 0) takes nothing.
  assert.deepEqual(talkBackSections(offer(['video', 'recvonly', '4', 0])), { microphone: null, camera: null });
  assert.deepEqual(talkBackSections(''), { microphone: null, camera: null });
});

test('what the capture client made no room for is named, so the page can say so', () => {
  const both = { microphone: { mid: '0', direction: 'sendrecv' }, camera: { mid: '3', direction: 'sendonly' } };
  assert.deepEqual(notTaken(both, { audio: true, video: true }), []);
  assert.deepEqual(notTaken({ microphone: null, camera: null }, { audio: true, video: true }), ['microphone', 'camera']);
  assert.deepEqual(notTaken({ ...both, camera: null }, { audio: true, video: true }), ['camera']);
  assert.deepEqual(notTaken({ microphone: null, camera: null }, { audio: false, video: true }), ['camera']);
});

test('the browser is asked for the camera and microphone, then for either alone if both cannot be had', () => {
  const [both, microphone, camera] = mediaAttempts();
  assert.equal(both.audio.echoCancellation, true, 'the capture PC\'s speakers are heard back otherwise');
  assert.ok(both.video);
  assert.deepEqual(microphone, { audio: both.audio, video: false });
  assert.deepEqual(camera, { audio: false, video: both.video });
  assert.ok(both.video.width.ideal <= 640, 'a small picture: it is shown in a window at the PC');
});

test('the select message says what the page sends back, or nothing when it sends nothing', () => {
  assert.deepEqual(talkBackField({ audio: true, video: true }), { audio: true, video: true });
  assert.deepEqual(talkBackField({ audio: true, video: false }), { audio: true, video: false });
  assert.equal(talkBackField({ audio: false, video: false }), null);
  assert.equal(talkBackField(null), null);
});

test('nothing the page sends is said to be recorded, unless the capture pc records the speakers it plays it on', () => {
  assert.equal(talkBackRecording(null), 'Nothing you send is recorded.');
  assert.equal(talkBackRecording(undefined), 'Nothing you send is recorded.');
  assert.equal(
    talkBackRecording('Speakers (Realtek(R) Audio)'),
    'Your sound is recorded, and heard by other viewers: the capture PC plays it on Speakers (Realtek(R) Audio), which it records. Your picture is not.',
  );
});

test('the preview shows the picture the page sends, playing, and nothing once it stops', () => {
  let plays = 0;
  const video = { srcObject: null, play: () => { plays++; return Promise.resolve(); } };
  const stream = { id: 'camera and microphone' };
  showPreview(video, stream);
  assert.equal(video.srcObject, stream);
  assert.equal(plays, 1, 'a video given a stream shows only its first picture until it plays');
  showPreview(video, null);
  assert.equal(video.srcObject, null);
  assert.equal(plays, 1);
});

test('a preview the browser will not play is no failure', async () => {
  const video = { srcObject: null, play: () => Promise.reject(new DOMException('not allowed', 'NotAllowedError')) };
  showPreview(video, { id: 'camera' });
  await new Promise((resolve) => setTimeout(resolve, 0)); // no unhandled rejection
});

test('the preview is hidden while the page sends no picture: the stylesheet lets hidden hide it', async () => {
  const css = await readFile(new URL('../../src/Capture/wwwroot/viewer.css', import.meta.url), 'utf8');
  assert.match(css, /\.talk-back-preview\[hidden\]\s*\{[^}]*display:\s*none/);
});

test('the page says what it asked for and could not have, and why: as when the capture pc has the camera', () => {
  const inUse = new DOMException('Could not start video source', 'NotReadableError');
  assert.equal(talkBackShortfall({ audio: true, video: false }, inUse),
    'Your camera could not be used (Could not start video source): another program may have it, such as the capture client on this PC.');
  assert.equal(talkBackShortfall({ audio: false, video: true }, new DOMException('', 'NotFoundError')),
    'Your microphone could not be used (NotFoundError).');
  assert.equal(talkBackShortfall({ audio: true, video: true }, null), '');
  assert.equal(talkBackShortfall({ audio: true, video: false }, null), '', 'nothing more to say when nothing failed');
});
