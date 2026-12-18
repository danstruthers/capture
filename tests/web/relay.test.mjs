// The relay the viewer page's connections may go through (src/Capture/wwwroot/relay.js): where the
// page's address gives it, and which of the page's connections use it.

import assert from 'node:assert/strict';
import { test } from 'node:test';
import { iceServers, relayIn, useRelay } from '../../src/Capture/wwwroot/relay.js';

const UDP = 'turn:voice.example.com:3478?transport=udp';
const TCP = 'turn:voice.example.com:3478?transport=tcp';
const relayHash = (values) => `#${new URLSearchParams(values)}`;

test('the relay is after the # of the page\'s address: each of its addresses, the name and the password', () => {
  const hash = relayHash([['relay', UDP], ['relay', TCP], ['relay-user', '1797163200:pat'], ['relay-password', 'a+b/c=']]);
  assert.deepEqual(relayIn(hash), [{ urls: [UDP, TCP], username: '1797163200:pat', credential: 'a+b/c=' }]);
});

test('a page whose address names no relay has none', () => {
  assert.deepEqual(relayIn(''), []);
  assert.deepEqual(relayIn('#'), []);
  assert.deepEqual(relayIn('#top'), []);
  assert.deepEqual(relayIn(undefined), [], 'a location without a hash, as a test gives');
});

test('what a browser would refuse is left out, so that the page still works without a relay', () => {
  assert.deepEqual(relayIn(relayHash([['relay', UDP]])), [], 'no name or password');
  assert.deepEqual(relayIn(relayHash([['relay', 'https://voice.example.com'], ['relay-user', 'u'], ['relay-password', 'p']])), [], 'not a relay');
  assert.deepEqual(
    relayIn(relayHash([['relay', 'nonsense'], ['relay', TCP], ['relay-user', 'u'], ['relay-password', 'p']])),
    [{ urls: [TCP], username: 'u', credential: 'p' }],
  );
});

test('the page takes its relay once, at startup, for every connection it makes', () => {
  assert.deepEqual(iceServers, []);
  useRelay({ hash: relayHash([['relay', UDP], ['relay-user', 'u'], ['relay-password', 'p']]) });
  assert.deepEqual(iceServers, [{ urls: [UDP], username: 'u', credential: 'p' }]);
  useRelay({ hash: '' });
  assert.deepEqual(iceServers, []);
});
