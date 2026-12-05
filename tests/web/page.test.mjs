// What the viewer page's own address asks for (src/Capture/wwwroot/page.js), and when the page
// is drawn (src/Capture/wwwroot/render-scheduler.js).

import assert from 'node:assert/strict';
import { test } from 'node:test';
import { FALLBACK_URL, ownAddress, readPage } from '../../src/Capture/wwwroot/page.js';
import { invalidate, setRenderer } from '../../src/Capture/wwwroot/render-scheduler.js';

const served = (search = '', protocol = 'http:') => ({ protocol, host: 'pc:8081', search });

test('a page served by a capture client connects back to it, with its token', () => {
  assert.equal(ownAddress(served('?token=abc')), 'ws://pc:8081/?token=abc');
  assert.equal(ownAddress(served('', 'https:')), 'wss://pc:8081/');
  assert.equal(ownAddress({ protocol: 'file:', host: '', search: '' }), null);

  assert.deepEqual(readPage(served('?token=abc')), { popout: null, video: null, url: 'ws://pc:8081/?token=abc', autoconnect: true });
});

test('a page opened as a file connects only when asked to', () => {
  const file = (search) => ({ protocol: 'file:', host: '', search });
  assert.deepEqual(readPage(file('')), { popout: null, video: null, url: FALLBACK_URL, autoconnect: false });
  assert.deepEqual(readPage(file('?url=ws://other:9000/&autoconnect')), { popout: null, video: null, url: 'ws://other:9000/', autoconnect: true });
});

test('a pop-out names its stream, and a window its own video method', () => {
  const page = readPage(served('?popout=screen2&url=ws://pc:8081/&autoconnect&video=jpeg'));
  assert.equal(page.popout, 'screen2');
  assert.equal(page.video, 'jpeg');
  assert.equal(readPage(served('?popout=')).popout, null, 'a ?popout= that names no stream is the main window');
  assert.equal(readPage(served('?video=vp9')).video, null, 'an unknown method is ignored');
});

test('the page is drawn once after any number of changes, and again after the next', async () => {
  let renders = 0;
  setRenderer(() => renders++);
  invalidate();
  invalidate();
  invalidate();
  assert.equal(renders, 0, 'not while the code that changed things runs');
  await Promise.resolve();
  assert.equal(renders, 1);

  invalidate();
  await Promise.resolve();
  assert.equal(renders, 2);
});
