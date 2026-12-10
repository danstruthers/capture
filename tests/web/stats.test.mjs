// What the viewer page's statistics polls measure (src/Capture/wwwroot/stats.js).

import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  averageSinceLastPoll, describeCandidate, describeDelivery, measureControlOnly, measurePeer, measureSocketMedia, rateOf, roundTo, summarizeDelivery, summarizeVideo, wholeMilliseconds,
} from '../../src/Capture/wwwroot/stats.js';

test('a rate needs two polls, and a clock that moved on', () => {
  const memory = {};
  assert.equal(rateOf(memory, 'bytes', 100, 1000), undefined);
  assert.equal(rateOf(memory, 'bytes', 600, 1500), 1000);
  assert.equal(rateOf(memory, 'bytes', 700, 1500), undefined);
  assert.equal(rateOf(memory, 'bytes', undefined, 2000), undefined);
});

test('an average since the last poll counts only what came in between', () => {
  const memory = {};
  assert.equal(averageSinceLastPoll(memory, 'delay', 1.0, 10), undefined);
  assert.equal(averageSinceLastPoll(memory, 'delay', 1.5, 20), 0.05);
  assert.equal(averageSinceLastPoll(memory, 'delay', 1.5, 20), undefined, 'nothing counted');
});

test('rounding keeps what is not known unknown', () => {
  assert.equal(roundTo(29.97, 1), 30);
  assert.equal(roundTo(0.012345, 4), 0.0123);
  assert.equal(roundTo(undefined, 1), undefined);
  assert.equal(wholeMilliseconds(0.0126), 13);
  assert.equal(wholeMilliseconds(undefined), undefined);
});

test('a candidate is its type and address', () => {
  assert.equal(describeCandidate({ candidateType: 'host', address: '192.168.1.5', port: 50000 }), 'host 192.168.1.5:50000');
  assert.equal(describeCandidate({ candidateType: 'srflx', ip: '1.2.3.4', port: 9 }), 'srflx 1.2.3.4:9');
  assert.equal(describeCandidate({ candidateType: 'relay' }), 'relay');
  assert.equal(describeCandidate(undefined), '?');
});

test('the Video panel sums the streams shown, over those that know each number', () => {
  const perSource = {
    screen1: { codec: 'H.264 High', framesPerSecond: 30, bitsPerSecond: 1000, framesDecoded: 10, jitterMs: 4 },
    screen2: { codec: 'H.264 High', framesPerSecond: 25, bitsPerSecond: 3000, framesDecoded: 5, keyFramesAsked: 3, packetsLost: 2, jitterMs: 9 },
    popped: { codec: 'H.264 High', framesPerSecond: 60, bitsPerSecond: 9999 },
  };
  assert.deepEqual(summarizeVideo(perSource, ['screen1', 'screen2']), {
    streams: 2,
    codec: 'H.264 High',
    framesPerSecond: 27.5,
    bitsPerSecond: 4000,
    framesDecoded: 15,
    framesDropped: undefined,
    keyFramesDecoded: undefined,
    keyFramesAsked: 3,
    packetsLost: 2,
    jitterMs: 9,
  });
  assert.equal(summarizeVideo(perSource, ['camera']), null);
  assert.equal(summarizeVideo({}, []), null);
});

test('with only the WebSocket, the connection is all there is to show', () => {
  const found = measureControlOnly({ socketOpened: true, bytesReceived: 512, openedAt: 5 });
  assert.deepEqual(found, { sources: {}, audio: null, level: 0, connection: { transport: 'WebSocket (control only)', bytesReceived: 512, connectedAt: 5 } });
});

test('JPEG mode counts the pictures and sound as they arrived, and the level dies away', () => {
  const s = {
    url: 'ws://pc:8081/',
    bytesReceived: 4096,
    openedAt: 1,
    rateMemory: {},
    state: { audio: { sampleRate: 16000 } },
    media: {
      pictures: new Map([['screen1', { width: 1920, height: 1080, shown: 10, skipped: 1, received: 12, bytes: 50000 }]]),
      pcm: null,
      pcmCounters: { blocks: 3, samples: 480, bytes: 960, level: 0.8 },
    },
  };
  const found = measureSocketMedia(s);
  assert.equal(found.sources.screen1.codec, 'JPEG');
  assert.equal(found.sources.screen1.framesDecoded, 10);
  assert.equal(found.sources.screen1.framesDropped, 1);
  assert.equal(found.sources.screen1.framesReceived, 12);
  assert.equal(found.sources.screen1.framesPerSecond, undefined, 'a rate needs two polls');
  assert.equal(found.audio.codec, 'PCM 16-bit, 16 kHz');
  assert.equal(found.audio.packetsReceived, 3);
  assert.equal(found.level, 0.8);
  assert.equal(s.media.pcmCounters.level, 0.4);
  assert.deepEqual(found.connection, { transport: 'WebSocket', route: 'ws://pc:8081/', bytesReceived: 4096, connectedAt: 1 });

  s.media.pcmCounters.blocks = 0;
  assert.equal(measureSocketMedia(s).audio, null, 'no sound before the first block');
});

test('WebRTC statistics are read per stream, and the sound only where it is played', async () => {
  const report = new Map([
    ['v1', { id: 'v1', type: 'inbound-rtp', kind: 'video', trackIdentifier: 'track-a', frameWidth: 1280, frameHeight: 720, framesPerSecond: 30, bytesReceived: 1000, timestamp: 1000, codecId: 'c1', framesDecoded: 90, jitter: 0.004 }],
    ['a1', { id: 'a1', type: 'inbound-rtp', kind: 'audio', bytesReceived: 100, timestamp: 1000, codecId: 'c2', packetsReceived: 50, audioLevel: 0.25 }],
    ['c1', { id: 'c1', mimeType: 'video/H264', sdpFmtpLine: 'profile-level-id=42e01f' }],
    ['c2', { id: 'c2', mimeType: 'audio/PCMU', clockRate: 8000 }],
    ['t', { id: 't', type: 'transport', selectedCandidatePairId: 'p' }],
    ['p', { id: 'p', type: 'candidate-pair', localCandidateId: 'l', remoteCandidateId: 'r', currentRoundTripTime: 0.002, bytesReceived: 777 }],
    ['l', { id: 'l', candidateType: 'host', address: '10.0.0.2', port: 1 }],
    ['r', { id: 'r', candidateType: 'host', address: '10.0.0.3', port: 2 }],
  ]);
  const peer = { connectionState: 'connected', getStats: async () => report };
  const s = { rateMemory: {}, rtc: { peer, trackToSource: new Map([['track-a', 'screen1']]), connectedAt: 3 } };

  const found = await measurePeer(s, true);
  assert.equal(found.state, 'connected');
  assert.equal(found.sources.screen1.codec, 'H.264 Constrained Baseline');
  assert.equal(found.sources.screen1.jitterMs, 4);
  assert.equal(found.audio.codec, 'G.711 µ-law, 8 kHz');
  assert.equal(found.level, 0.25);
  assert.deepEqual(found.connection, { transport: 'WebRTC (connected)', route: 'host 10.0.0.2:1 → host 10.0.0.3:2', roundTripSeconds: 0.002, bytesReceived: 777, connectedAt: 3 });

  const silent = await measurePeer({ ...s, rateMemory: {} }, false);
  assert.equal(silent.audio, null);
  assert.equal(silent.level, 0);
});

test('WebRTC statistics of a connection replaced meanwhile are not used', async () => {
  const s = { rateMemory: {}, rtc: {} };
  s.rtc.peer = { getStats: async () => { s.rtc.peer = null; return new Map(); } };
  assert.equal(await measurePeer(s, true), null);
});

test('the Network line sums what the network takes of the streams shown, and says which are reduced', () => {
  const webRtc = [
    { source: 'screen1', estimateKbps: 600, reduced: true, width: 960, height: 540, frameRate: 30, bitrateKbps: 550 },
    { source: 'screen2', estimateKbps: 900, reduced: false, width: 1920, height: 1080, frameRate: 30, bitrateKbps: 4000 },
  ];
  const rate = (bits) => `${bits / 1000} kbit/s`;

  const both = summarizeDelivery(webRtc, ['screen1', 'screen2', 'camera']);
  assert.deepEqual(both, { estimateBitsPerSecond: 1_500_000, reduced: ['screen1'], streams: 2 });
  assert.equal(describeDelivery(both, rate), '1500 kbit/s, 1 of 2 reduced');

  assert.equal(describeDelivery(summarizeDelivery(webRtc, ['screen1']), rate), '600 kbit/s, reduced');
  assert.equal(describeDelivery(summarizeDelivery(webRtc, ['screen2']), rate), '900 kbit/s, full');
  assert.equal(summarizeDelivery(webRtc, ['camera']), null, 'none of them shown here');
  assert.equal(summarizeDelivery(null, ['screen1']), null, 'no session, or no congestion control');
  assert.equal(describeDelivery(null, rate), undefined);
});
