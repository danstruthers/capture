// What video a browser plays over WebRTC, and what a window does about one that cannot play H.264
// (src/Capture/wwwroot/codecs.js).

import assert from 'node:assert/strict';
import { test } from 'node:test';
import { answerRefusesH264, receivesH264, videoCodecs, vp8InsteadOf } from '../../src/Capture/wwwroot/codecs.js';

/** An SDP description with one video section per entry: [port, codec, codec...]. */
const sdp = (...sections) => ['v=0', 'm=audio 9 UDP/TLS/RTP/SAVPF 111', 'a=rtpmap:111 opus/48000/2',
  ...sections.flatMap(([port, ...codecs]) => [
    `m=video ${port} UDP/TLS/RTP/SAVPF ${codecs.map((_, i) => 96 + i).join(' ')}`,
    'a=mid:1',
    ...codecs.map((codec, i) => `a=rtpmap:${96 + i} ${codec}/90000`),
  ])].join('\r\n');

/** A state from a capture client sending <mode>, which offers <modes>. */
const stateWith = (mode, modes = ['h264', 'vp8', 'jpeg']) => ({ video: { mode, modes } });

test('the browser says whether it receives h264, or says nothing', () => {
  assert.equal(receivesH264({ codecs: [{ mimeType: 'video/VP8' }, { mimeType: 'video/H264', sdpFmtpLine: 'profile-level-id=42e01f' }] }), true);
  assert.equal(receivesH264({ codecs: [{ mimeType: 'video/VP8' }, { mimeType: 'video/VP9' }, { mimeType: 'video/AV1' }] }), false);
  assert.equal(receivesH264(null), null);
  assert.equal(receivesH264({}), null);
  assert.equal(receivesH264(), null); // node has no WebRTC
});

test('an sdp description takes the codecs of the video sections it does not turn down', () => {
  assert.deepEqual(videoCodecs(sdp([9, 'H264', 'rtx'], [9, 'H264'])), ['h264', 'rtx']);
  assert.deepEqual(videoCodecs(sdp([9, 'VP8'])), ['vp8']);
  assert.deepEqual(videoCodecs(sdp([0, 'H264'])), []);
  assert.deepEqual(videoCodecs(''), []);
});

test('an answer to an h264 offer that turns h264 down shows the browser cannot play it', () => {
  const offer = sdp([9, 'H264'], [9, 'H264']);
  assert.equal(answerRefusesH264(offer, sdp([0, 'H264'], [0, 'H264'])), true);
  assert.equal(answerRefusesH264(offer, sdp([9, 'VP8'])), true);
  assert.equal(answerRefusesH264(offer, sdp([9, 'H264'], [0, 'H264'])), false);
  assert.equal(answerRefusesH264(sdp([9, 'VP8']), sdp([0, 'VP8'])), false); // not an h264 offer
});


test('a browser that cannot play h264 takes vp8 for itself while the capture client sends h264, if it offers vp8', () => {
  assert.equal(vp8InsteadOf(stateWith('h264'), false), 'vp8');
  assert.equal(vp8InsteadOf(stateWith('h264'), true), null);
  assert.equal(vp8InsteadOf(stateWith('h264'), null), null); // it did not say: its answer will
  assert.equal(vp8InsteadOf(stateWith('jpeg'), false), null);
  assert.equal(vp8InsteadOf(stateWith('vp8'), false), null); // vp8 already
  assert.equal(vp8InsteadOf(stateWith('h264', ['h264', 'jpeg']), false), null); // libvpx missing on the capture pc
  assert.equal(vp8InsteadOf({ video: { mode: 'h264' } }, false), null); // a capture client that does not say offers no vp8
});

test('the section for the camera of a page that talks back is not taken for the video it watches', () => {
  // The capture client's offer: its streams in VP8, and a section that receives the page's camera in VP8 or H.264.
  const withCamera = (watched, camera) => ['v=0',
    'm=video 9 UDP/TLS/RTP/SAVPF 96', 'a=mid:1', `a=${watched}`, 'a=rtpmap:96 VP8/90000',
    'm=video 9 UDP/TLS/RTP/SAVPF 97 98', 'a=mid:2', `a=${camera}`, 'a=rtpmap:97 VP8/90000', 'a=rtpmap:98 H264/90000'].join('\r\n');
  const vp8Offer = withCamera('sendonly', 'recvonly');
  assert.deepEqual(videoCodecs(vp8Offer, 'recvonly'), ['vp8']);
  assert.equal(answerRefusesH264(vp8Offer, withCamera('recvonly', 'sendonly')), false, 'a VP8 offer, whatever the camera takes');

  // An H.264 offer whose answer takes H.264 for the streams, though the camera goes in VP8.
  const h264Offer = withCamera('sendonly', 'recvonly').replace('96 VP8', '96 H264');
  const answer = ['v=0', 'm=video 9 UDP/TLS/RTP/SAVPF 96', 'a=mid:1', 'a=recvonly', 'a=rtpmap:96 H264/90000',
    'm=video 9 UDP/TLS/RTP/SAVPF 97', 'a=mid:2', 'a=sendonly', 'a=rtpmap:97 VP8/90000'].join('\r\n');
  assert.equal(answerRefusesH264(h264Offer, answer), false);
  assert.equal(answerRefusesH264(h264Offer, answer.replace('96 H264', '96 VP8').replace('UDP/TLS/RTP/SAVPF 96', 'UDP/TLS/RTP/SAVPF 96')), true);
});
