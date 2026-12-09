// How the viewer page shows numbers and text (src/Capture/wwwroot/format.js).

import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  describeCodec, EMPTY, formatBitRate, formatBytes, formatCount, formatDuration, formatFrameRate, formatMilliseconds, sentence,
} from '../../src/Capture/wwwroot/format.js';

test('bit rates are in kbit/s, and in Mbit/s from a million', () => {
  assert.equal(formatBitRate(96000), '96 kbit/s');
  assert.equal(formatBitRate(999_499), '999 kbit/s');
  assert.equal(formatBitRate(2_500_000), '2.50 Mbit/s');
  assert.equal(formatBitRate(undefined), EMPTY);
});

test('sizes are in KB, in MB from a mebibyte, and in GB from a gibibyte', () => {
  assert.equal(formatBytes(2048), '2 KB');
  assert.equal(formatBytes(3 * 1_048_576), '3.0 MB');
  assert.equal(formatBytes(1023 * 1_048_576), '1023.0 MB');
  assert.equal(formatBytes(48.25 * 1_073_741_824), '48.3 GB');
  assert.equal(formatBytes(undefined), EMPTY);
});

test('durations are minutes and seconds, with hours only when there are some', () => {
  assert.equal(formatDuration(65_000), '01:05');
  assert.equal(formatDuration(3_725_000), '1:02:05');
  assert.equal(formatDuration(999), '00:00');
});

test('frame rates, delays and counts, with a dash for what is not known', () => {
  assert.equal(formatFrameRate(29.9), '29.9 fps');
  assert.equal(formatFrameRate(undefined), EMPTY);
  assert.equal(formatMilliseconds(0.0125), '12.5 ms'); // it takes seconds
  assert.equal(formatMilliseconds(undefined), EMPTY);
  assert.equal(formatCount(7), '7');
  assert.equal(formatCount(undefined), EMPTY);
});

test('codecs are named as people know them', () => {
  const h264 = (profile) => describeCodec({ mimeType: 'video/H264', sdpFmtpLine: `level-asymmetry-allowed=1;profile-level-id=${profile}` });
  assert.equal(h264('42e01f'), 'H.264 Constrained Baseline');
  assert.equal(h264('42001f'), 'H.264 Baseline');
  assert.equal(h264('4d001f'), 'H.264 Main');
  assert.equal(h264('64001f'), 'H.264 High');
  assert.equal(describeCodec({ mimeType: 'video/H264' }), 'H.264');
  assert.equal(describeCodec({ mimeType: 'video/VP8', clockRate: 90000 }), 'VP8');
  assert.equal(describeCodec({ mimeType: 'audio/PCMU', clockRate: 8000 }), 'G.711 µ-law, 8 kHz');
  assert.equal(describeCodec({ mimeType: 'audio/PCMA', clockRate: 8000 }), 'G.711 A-law, 8 kHz');
  assert.equal(describeCodec({ mimeType: 'audio/opus', clockRate: 48000 }), 'Opus, 48 kHz');
  assert.equal(describeCodec(undefined), EMPTY);
});

test('the capture client\'s phrases start with a capital as sentences of their own', () => {
  assert.equal(sentence('the screen is locked'), 'The screen is locked');
  assert.equal(sentence(''), '');
});
