// The overview of several PCs: its list of PCs and the addresses worked out from each
// (src/Capture/wwwroot/overview-list.js), and the words on each PC's tile
// (src/Capture/wwwroot/overview-status.js).

import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  connectionBlocked, DEFAULT_PORT, entryParameter, healthAddress, loadEntries, overviewLink, parseEntry, probeAddress,
  readOverviewPage, saveEntries, socketAddress, STORAGE_KEY, viewerLink,
} from '../../src/Capture/wwwroot/overview-list.js';
import { chooseStream, describePc, LOW_FREE_SPACE, STUCK_OFFLOAD_SECONDS } from '../../src/Capture/wwwroot/overview-status.js';

const anna = { label: 'Anna', address: 'ws://10.0.0.21:8081/', token: 'view-1' };

test('an entry is the address the capture client shows, or its websocket, with a label before it if wanted', () => {
  assert.deepEqual(parseEntry('http://10.0.0.21:8081/?token=view-1'), { label: '10.0.0.21', address: 'ws://10.0.0.21:8081/', token: 'view-1' });
  assert.deepEqual(parseEntry('Anna,ws://10.0.0.21:8081/?token=view-1'), anna);
  assert.deepEqual(parseEntry('  Smith, Anna , http://10.0.0.21:8081/?token=view-1 '), { ...anna, label: 'Smith, Anna' }, 'a comma in the label is kept');
  assert.deepEqual(parseEntry('Desk 4,https://desk4.example:9000/'), { label: 'Desk 4', address: 'wss://desk4.example:9000/', token: '' });
  assert.deepEqual(parseEntry('wss://pc/?token=t'), { label: 'pc', address: 'wss://pc/', token: 't' }, 'a scheme given keeps its own port');
});

test('an address without a scheme gets the page\'s own kind of address, and port 8081 unless it has one', () => {
  assert.deepEqual(parseEntry('pc7'), { label: 'pc7', address: `ws://pc7:${DEFAULT_PORT}/`, token: '' });
  assert.deepEqual(parseEntry('Ben,pc8:9001/?token=abc'), { label: 'Ben', address: 'ws://pc8:9001/', token: 'abc' });
  assert.deepEqual(parseEntry('pc7', 'https:'), { label: 'pc7', address: `wss://pc7:${DEFAULT_PORT}/`, token: '' });
});

test('what is not the address of a capture client is not an entry', () => {
  for (const text of ['', '   ', 'Anna,', 'ftp://pc/', 'http://', 'ws://exa mple/']) {
    assert.equal(parseEntry(text), null, text);
  }
});

test('the page\'s address lists the pcs, an entry given twice once, and says which it could not read', () => {
  const location = {
    protocol: 'http:',
    search: '?pc=Anna,ws://10.0.0.21:8081/?token=view-1&pc=ftp://nope&pc=Again,http://10.0.0.21:8081/?token=view-1&pc=pc9&pc=10.0.0.21:8081/?token=other',
  };
  const page = readOverviewPage(location);
  assert.deepEqual(page.entries, [
    anna,
    { label: 'pc9', address: 'ws://pc9:8081/', token: '' },
    { label: '10.0.0.21', address: 'ws://10.0.0.21:8081/', token: 'other' }, // the same PC with another token is another entry
  ]);
  assert.deepEqual(page.unreadable, ['ftp://nope']);
  assert.equal(page.given, true);
  assert.deepEqual(readOverviewPage({ protocol: 'http:', search: '' }), { entries: [], unreadable: [], given: false });
});

test('a link to the list reads back as the same list, tokens and all', () => {
  const entries = [anna, { label: '10.0.0.22', address: 'wss://10.0.0.22:8081/', token: 'a&b#c+d e%' }];
  assert.equal(entryParameter(anna), 'Anna,ws://10.0.0.21:8081/?token=view-1');
  assert.equal(entryParameter(entries[1]), 'wss://10.0.0.22:8081/?token=a%26b%23c%2Bd+e%25', 'no label when it is the host');

  const link = overviewLink({ origin: 'http://supervisor:8081', pathname: '/overview' }, entries);
  assert.ok(link.startsWith('http://supervisor:8081/overview?pc=Anna,ws://10.0.0.21:8081/?token=view-1&pc='), link);
  const url = new URL(link);
  assert.deepEqual(readOverviewPage({ protocol: url.protocol, search: url.search }).entries, entries);
  assert.equal(overviewLink({ origin: 'http://supervisor:8081', pathname: '/overview' }, []), 'http://supervisor:8081/overview');
});

test('each pc is watched on its websocket, opened at its own page, and asked for its status, with its token', () => {
  assert.equal(socketAddress(anna), 'ws://10.0.0.21:8081/?token=view-1&select=&audio=0&video=jpeg');
  assert.equal(viewerLink(anna), 'http://10.0.0.21:8081/?token=view-1');
  assert.equal(healthAddress(anna), 'http://10.0.0.21:8081/health?token=view-1');
  assert.equal(probeAddress(anna), 'http://10.0.0.21:8081/', 'the probe carries no token');

  const secure = { label: 'pc', address: 'wss://pc:8081/', token: '' };
  assert.equal(viewerLink(secure), 'https://pc:8081/');
  assert.equal(socketAddress(secure), 'wss://pc:8081/?select=&audio=0&video=jpeg');
});

test('a page opened over https cannot connect to a ws:// address, and says so', () => {
  assert.match(connectionBlocked(anna, 'https:'), /https:\/\/.*ws:\/\/.*--cert/);
  assert.equal(connectionBlocked(anna, 'http:'), null);
  assert.equal(connectionBlocked({ ...anna, address: 'wss://10.0.0.21:8081/' }, 'https:'), null);
  assert.equal(connectionBlocked({ ...anna, address: 'wss://10.0.0.21:8081/' }, 'http:'), null);
});

test('the list is remembered in the browser, and a browser that will not keep it is no trouble', () => {
  const kept = new Map();
  const storage = { getItem: (key) => kept.get(key) ?? null, setItem: (key, value) => kept.set(key, value) };
  assert.deepEqual(loadEntries(storage), []);
  assert.equal(saveEntries(storage, [anna]), true);
  assert.deepEqual(loadEntries(storage), [anna]);

  kept.set(STORAGE_KEY, 'not json');
  assert.deepEqual(loadEntries(storage), []);
  kept.set(STORAGE_KEY, JSON.stringify([{ label: 'x' }, anna]));
  assert.deepEqual(loadEntries(storage), [], 'a list with anything else in it is not used');

  const refusing = { getItem() { throw new Error('SecurityError'); }, setItem() { throw new Error('QuotaExceededError'); } };
  assert.deepEqual(loadEntries(refusing), []);
  assert.equal(saveEntries(refusing, [anna]), false);
  assert.deepEqual(loadEntries(null), []);
  assert.equal(saveEntries(null, [anna]), false);
});

/** A screen, as the state lists one. */
const screen = (number, left, changes = {}) => ({
  id: `screen${number}`, number, kind: 'screen', name: `Screen ${number}`, primary: false, left, top: 0, problem: null, ...changes,
});

/** A state of a pc that records and streams, with <changes> on top. */
const stateWith = (changes = {}) => ({
  recording: { state: 'recording', seconds: 754, pauseReason: null, problem: null },
  streaming: { state: 'streaming', viewers: 1, clients: 1 },
  sources: [screen(1, 0)],
  camera: { selected: null, problem: null },
  audio: { devices: [] },
  privacy: { redactions: [], screens: [], camera: null, microphone: null, speakers: null, audio: 'none' },
  ...changes,
});

const connected = (changes = {}) => ({ phase: 'jpeg', problem: null, origin: 'http://supervisor:8081', state: stateWith(), health: null, picture: true, ...changes });

test('a tile shows the region, window or desktop captured, else the primary screen, else the screen on the left', () => {
  assert.equal(chooseStream(null), null);
  assert.equal(chooseStream({ sources: [] }), null);
  assert.equal(chooseStream({ sources: [screen(2, 1920), screen(1, 0)] }).id, 'screen1');
  assert.equal(chooseStream({ sources: [screen(1, 0), screen(2, 1920, { primary: true })] }).id, 'screen2');
  assert.equal(chooseStream({ sources: [{ id: 'camera', kind: 'camera' }, { id: 'region', kind: 'region', left: 0 }] }).id, 'region');
  assert.equal(chooseStream({ sources: [{ id: 'camera', kind: 'camera' }] }).id, 'camera', 'the camera only when there is nothing else');
});

test('recording, paused with its reason, or not recording; with a red dot only while recording', () => {
  const recording = describePc(connected());
  assert.equal(recording.status, 'recording');
  assert.equal(recording.headline, 'Recording · 12:34');
  assert.equal(recording.recording, true);
  assert.equal(recording.wait, '', 'nothing over the picture');
  assert.deepEqual(recording.details, ['Streaming', 'No other viewer']);

  const paused = describePc(connected({ state: stateWith({ recording: { state: 'paused', seconds: 65, pauseReason: 'pci', problem: null } }) }));
  assert.deepEqual([paused.status, paused.headline, paused.recording], ['paused', 'Paused · PCI · 01:05', false]);

  const stopped = describePc(connected({ state: stateWith({ recording: { state: 'stopped', seconds: 0, pauseReason: null, problem: 'the disk is full' } }) }));
  assert.deepEqual([stopped.status, stopped.headline, stopped.recording], ['stopped', 'Not recording', false]);
  assert.deepEqual(stopped.problems, ['Recording stopped: the disk is full']);
});

test('streaming stopped or paused, and no picture yet, are said over the picture', () => {
  const stopped = describePc(connected({ phase: 'stopped', picture: false, state: stateWith({ streaming: { state: 'stopped', clients: 3 } }) }));
  assert.equal(stopped.wait, 'Streaming is stopped on this PC, so there is no picture.');
  assert.deepEqual(stopped.details, ['Streaming is stopped', '2 other viewers connected']);

  const paused = describePc(connected({ phase: 'paused', state: stateWith({ streaming: { state: 'paused', clients: 2 } }) }));
  assert.equal(paused.wait, 'Streaming is paused on this PC.', 'over the last picture');
  assert.deepEqual(paused.details, ['Streaming is paused', '1 other viewer connected']);

  assert.equal(describePc(connected({ picture: false })).wait, 'Waiting for a picture…');
  const locked = stateWith({ sources: [screen(1, 0, { problem: 'the PC is locked or showing a secure prompt' })] });
  assert.equal(describePc(connected({ picture: false, state: locked })).wait, 'The PC is locked or showing a secure prompt');
  assert.equal(describePc(connected({ picture: false, state: stateWith({ sources: [] }) })).wait, 'This PC offers no screens right now.');
});

test('the privacy in force: redactions and their kinds, things paused on their own, the sound', () => {
  const privacy = {
    redactions: [{ kind: 'pci' }, { kind: 'display' }, { kind: 'pci' }],
    screens: [{ screen: 2, reason: 'privacy' }],
    camera: 'break',
    microphone: null,
    speakers: 'pci',
    audio: 'mute',
  };
  assert.deepEqual(describePc(connected({ state: stateWith({ privacy }) })).privacy, [
    '3 redactions (PCI, Display only)', 'Screen 2 paused (Privacy)', 'Camera paused (Break)', 'Speakers paused (PCI)', 'Sound muted by a redaction',
  ]);
  assert.deepEqual(describePc(connected({ state: stateWith({ privacy: { ...privacy, redactions: [{ kind: 'sensitive' }], screens: [], camera: null, speakers: null, audio: 'garble' } }) })).privacy,
    ['1 redaction (Sensitive)', 'Sound garbled by a redaction']);
  assert.deepEqual(describePc(connected()).privacy, []);
});

test('problems in words: streams, the camera, audio devices, little room, recordings stuck on the pc', () => {
  const state = stateWith({
    sources: [screen(1, 0, { problem: 'the PC is locked or showing a secure prompt' }), screen(2, 1920)],
    camera: { selected: 'cam', problem: 'it is in use by another program' },
    audio: { devices: [
      { name: 'Headset', selected: true, status: 'unavailable', problem: 'it was unplugged' },
      { name: 'Speakers', selected: false, status: 'unavailable', problem: 'not selected, so no problem' },
    ] },
  });
  const health = {
    freeBytes: LOW_FREE_SPACE - 1,
    offload: { destination: '\\\\server\\recordings', mode: 'move', waiting: 2, oldestWaitSeconds: STUCK_OFFLOAD_SECONDS, lastError: 'access is denied' },
  };
  const d = describePc(connected({ state, health }));
  assert.deepEqual(d.problems, [
    'Screen 1: the PC is locked or showing a secure prompt',
    'Camera: it is in use by another program',
    'Headset: it was unplugged',
    'Only 1024.0 MB free where the recordings go',
    '2 finished recordings not yet moved to \\\\server\\recordings: access is denied',
  ]);
  assert.deepEqual(d.details, ['Streaming · showing Screen 1', 'No other viewer', '1024.0 MB free', '2 finished recordings waiting for \\\\server\\recordings']);

  const roomy = describePc(connected({ health: { freeBytes: 50 * LOW_FREE_SPACE, offload: null } }));
  assert.deepEqual(roomy.problems, []);
  assert.deepEqual(roomy.details, ['Streaming', 'No other viewer', '50.0 GB free']);
});

test('without a connection the tile says why: blocked, turned away, not allowed from this page, not reached, lost', () => {
  const blocked = describePc({ blocked: 'This overview was opened over https://…', phase: 'disconnected' });
  assert.deepEqual([blocked.status, blocked.wait], ['blocked', 'This overview was opened over https://…']);

  const refused = describePc({ phase: 'disconnected', problem: { kind: 'refused', text: 'this capture client needs a token: add ?token=...' } });
  assert.equal(refused.status, 'refused');
  assert.match(refused.wait, /^This capture client needs a token.*Try again\.$/);

  const notAllowed = describePc({ phase: 'retrying', retrySeconds: 5, origin: 'http://supervisor:8081', problem: { kind: 'not-allowed', text: '' } });
  assert.equal(notAllowed.status, 'not-allowed');
  assert.match(notAllowed.wait, /--allow-origin http:\/\/supervisor:8081\. Trying again in 5 s…$/);

  const unreachable = describePc({ phase: 'retrying', retrySeconds: 10, problem: { kind: 'unreachable', text: '' } });
  assert.deepEqual([unreachable.status, unreachable.headline], ['offline', 'Cannot be reached']);
  assert.match(unreachable.wait, /--bind.*Trying again in 10 s…$/);

  const lost = describePc({ phase: 'retrying', retrySeconds: 1, problem: { kind: 'lost', text: 'the capture client closed the connection' } });
  assert.deepEqual([lost.status, lost.headline, lost.wait], ['offline', 'Connection lost', 'The capture client closed the connection. Trying again in 1 s…']);

  for (const phase of ['opening', 'waiting']) {
    assert.deepEqual([describePc({ phase }).status, describePc({ phase }).headline], ['connecting', 'Connecting…']);
  }
});
