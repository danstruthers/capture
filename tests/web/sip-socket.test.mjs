// A viewer page calling a capture client through a SIP server (src/Capture/wwwroot/sip-socket.js),
// and the page addresses that ask for it (src/Capture/wwwroot/page.js), with a stand-in SIP
// server and browser.

import assert from 'node:assert/strict';
import { test } from 'node:test';
import { readPage, sipAddress } from '../../src/Capture/wwwroot/page.js';
import { recordingsAddress } from '../../src/Capture/wwwroot/protocol.js';
import {
  addressUri, buildMessage, callTarget, describeFailure, isSipAddress, parseMessage, routeSet, SipSocket, splitList, tagOf,
} from '../../src/Capture/wwwroot/sip-socket.js';

test('an address with ?call= calls through a SIP server, with the token and the rest in headers', () => {
  assert.equal(isSipAddress('ws://kamailio:8080/?call=capture&token=abc'), true);
  assert.equal(isSipAddress('ws://pc:8081/?token=abc'), false);
  assert.equal(isSipAddress('not an address'), false);

  assert.deepEqual(callTarget('ws://10.1.10.39:8080/?call=capture&token=abc&select=screen2&audio=0'), {
    socketUrl: 'ws://10.1.10.39:8080/',
    target: 'sip:capture@10.1.10.39',
    token: 'abc',
    query: 'select=screen2&audio=0',
    secure: false,
  });
  assert.equal(callTarget('wss://sip.example.com/ws?call=sip:pc7@example.com').target, 'sip:pc7@example.com');
  assert.equal(callTarget('wss://sip.example.com/ws?call=pc7').secure, true);
  assert.throws(() => callTarget('ws://kamailio:8080/?call='), /call= has to name/);
  assert.throws(() => callTarget('ws://kamailio:8080/?call=a b'), /call= has to name/);
});

test('the page takes ?sip= and ?call= to call a capture client on load, and lists no recordings then', () => {
  const file = (search) => ({ protocol: 'file:', host: '', search });
  assert.deepEqual(readPage(file('?sip=ws://10.1.10.39:8080/&call=capture&token=abc')), {
    popout: null, video: null, url: 'ws://10.1.10.39:8080/?call=capture&token=abc', autoconnect: true,
  });
  // A pop-out gets the whole address in ?url=, as for any other.
  assert.equal(readPage(file(`?popout=screen2&url=${encodeURIComponent('ws://k:8080/?call=capture')}`)).url, 'ws://k:8080/?call=capture');
  assert.equal(sipAddress('http://k:8080/', 'capture', null), null);
  assert.equal(readPage(file('?sip=http://k/&call=capture')).autoconnect, false);

  assert.equal(recordingsAddress('ws://10.1.10.39:8080/?call=capture&token=abc'), null);
  assert.equal(recordingsAddress('ws://pc:8081/?token=abc'), 'http://pc:8081/recordings?token=abc');
});

test('SIP messages are read with their headers in lower case, short forms and lists unfolded', () => {
  const message = parseMessage([
    'SIP/2.0 200 OK',
    'v: SIP/2.0/WS abc.invalid;branch=z9hG4bK1',
    'Record-Route: <sip:10.1.10.39:5060;transport=tcp;r2=on;lr>, <sip:10.1.10.39:8080;transport=ws;r2=on;lr>',
    'f: <sip:viewer@abc.invalid>;tag=from1',
    'To: "Capture, PC" <sip:capture@10.1.10.39>',
    '  ;tag=to1',
    'Contact: <sip:capture@192.168.1.5:5060;transport=tcp;alias=172.19.0.1~44680~2>',
    'Content-Length: 4',
    '',
    'body',
  ].join('\r\n'));
  assert.equal(message.status, 200);
  assert.equal(message.reason, 'OK');
  assert.equal(message.body, 'body');
  assert.deepEqual(message.headers.get('via'), ['SIP/2.0/WS abc.invalid;branch=z9hG4bK1']);
  assert.equal(tagOf(message.headers.get('from')[0]), 'from1');
  assert.equal(tagOf(message.headers.get('to')[0]), 'to1');
  assert.equal(addressUri(message.headers.get('contact')[0]), 'sip:capture@192.168.1.5:5060;transport=tcp;alias=172.19.0.1~44680~2');
  // The page's route is the Record-Route the other way round.
  assert.deepEqual(routeSet(message), ['<sip:10.1.10.39:8080;transport=ws;r2=on;lr>', '<sip:10.1.10.39:5060;transport=tcp;r2=on;lr>']);

  assert.deepEqual(parseMessage('BYE sip:viewer@abc.invalid;transport=ws SIP/2.0\r\nCall-ID: x\r\n\r\n').method, 'BYE');
  assert.equal(parseMessage('HTTP/1.1 200 OK\r\n\r\n'), null);
  assert.deepEqual(splitList('"a, b" <sip:x>, <sip:y;p=1,2>'), ['"a, b" <sip:x>', '<sip:y;p=1,2>']);
  assert.equal(buildMessage('OPTIONS sip:x SIP/2.0', [['Route', ['<sip:a>', '<sip:b>']]], 'é'),
    'OPTIONS sip:x SIP/2.0\r\nRoute: <sip:a>\r\nRoute: <sip:b>\r\nContent-Length: 2\r\n\r\né');
});

test('a refused call tells the person why, in words', () => {
  assert.match(describeFailure(404, 'User Not Found', 'sip:capture@k'), /capture@k is not registered with the SIP server/);
  assert.match(describeFailure(407, 'Proxy Authentication Required', 'sip:capture@k'), /asks for a password/);
  assert.equal(describeFailure(403, 'The token in the address is not this capture client\'s.', 'sip:capture@k'), 'The token in the address is not this capture client\'s.');
  assert.equal(describeFailure(500, 'Server Error', 'sip:capture@k'), 'The call to capture@k failed: 500 Server Error');
});

/** A stand-in for the SIP server's WebSocket: what the page sends, and a way to answer. */
class FakeWebSocket {
  static last = null;

  constructor(url, protocol) {
    this.url = url;
    this.protocol = protocol;
    this.readyState = 0;
    this.sent = [];
    FakeWebSocket.last = this;
    queueMicrotask(() => {
      this.readyState = 1;
      this.onopen?.();
    });
  }

  send(text) {
    this.sent.push(text);
  }

  close() {
    this.readyState = 3;
  }

  receive(text) {
    this.onmessage?.({ data: text });
  }
}

/** A stand-in for the browser's WebRTC: its offer, the answer it is given, and its data channel. */
class FakePeerConnection {
  static last = null;

  constructor(configuration) {
    this.configuration = configuration;
    this.iceGatheringState = 'complete';
    this.connectionState = 'new';
    this.remote = null;
    this.closed = false;
    FakePeerConnection.last = this;
  }

  createDataChannel(label) {
    this.channel = {
      label, sent: [], closed: false, send(data) { this.sent.push(data); }, close() { this.closed = true; },
    };
    return this.channel;
  }

  async createOffer() {
    return { type: 'offer', sdp: 'v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n' };
  }

  async setLocalDescription(description) {
    this.localDescription = description;
  }

  async setRemoteDescription(description) {
    this.remote = description;
  }

  addEventListener() {}

  close() {
    this.closed = true;
  }
}

const settle = () => new Promise((resolve) => { setTimeout(resolve, 0); });

/** The page's call, made with the stand-ins, up to its INVITE. */
async function call(url = 'ws://10.1.10.39:8080/?call=capture&token=abc&select=screen1', options = {}) {
  const socket = new SipSocket(url, { WebSocket: FakeWebSocket, RTCPeerConnection: FakePeerConnection, ...options });
  const server = FakeWebSocket.last;
  await settle();
  const invite = parseMessage(server.sent[0]);
  return { socket, server, invite, peer: FakePeerConnection.last };
}

/** The server's 200 OK to the INVITE, with its answer. */
function ok(invite, toTag = 'to1') {
  return buildMessage('SIP/2.0 200 OK', [
    ['Via', invite.headers.get('via')],
    ['Record-Route', '<sip:10.1.10.39:5060;transport=tcp;r2=on;lr>, <sip:10.1.10.39:8080;transport=ws;r2=on;lr>'],
    ['From', invite.headers.get('from')[0]],
    ['To', `${invite.headers.get('to')[0]};tag=${toTag}`],
    ['Call-ID', invite.headers.get('call-id')[0]],
    ['CSeq', '1 INVITE'],
    ['Contact', '<sip:capture@192.168.1.5:5060;transport=tcp>'],
    ['Content-Type', 'application/sdp'],
  ], 'v=0\r\nanswer\r\n');
}

test('the page calls with its offer, the token and the rest of the query, over the SIP server\'s WebSocket', async () => {
  const { socket, server, invite } = await call();
  assert.equal(server.url, 'ws://10.1.10.39:8080/');
  assert.equal(server.protocol, 'sip');
  assert.equal(invite.method, 'INVITE');
  assert.equal(invite.uri, 'sip:capture@10.1.10.39');
  assert.equal(invite.headers.get('x-capture-token')[0], 'abc');
  assert.equal(invite.headers.get('x-capture-query')[0], 'select=screen1');
  assert.match(invite.headers.get('via')[0], /^SIP\/2\.0\/WS [a-z0-9]+\.invalid;branch=z9hG4bK/);
  assert.match(invite.body, /webrtc-datachannel/);
  assert.equal(invite.headers.get('content-length')[0], String(invite.body.length));
  socket.close();
});

test('the call may go through the relay the page was given', async () => {
  const iceServers = [{ urls: ['turn:voice.example.com:3478'], username: 'u', credential: 'p' }];
  const { socket, peer } = await call(undefined, { iceServers });
  assert.deepEqual(peer.configuration, { iceServers });
  socket.close();

  const without = await call();
  assert.deepEqual(without.peer.configuration, { iceServers: [] });
  without.socket.close();
});

test('an answered call is acknowledged along its route, opens with its channel, and the page talks over it', async () => {
  const { socket, server, invite, peer } = await call();
  const events = [];
  socket.onopen = () => events.push('open');
  socket.onmessage = (event) => events.push(event.data);

  server.receive(ok(invite));
  await settle();
  const ack = parseMessage(server.sent[1]);
  assert.equal(ack.method, 'ACK');
  assert.equal(ack.uri, 'sip:capture@192.168.1.5:5060;transport=tcp');
  assert.deepEqual(ack.headers.get('route'), ['<sip:10.1.10.39:8080;transport=ws;r2=on;lr>', '<sip:10.1.10.39:5060;transport=tcp;r2=on;lr>']);
  assert.equal(tagOf(ack.headers.get('to')[0]), 'to1');
  assert.equal(ack.headers.get('cseq')[0], '1 ACK');
  assert.equal(peer.remote.sdp, 'v=0\r\nanswer\r\n');

  // A 200 OK sent again (its ACK was late) is acknowledged again, and changes nothing else.
  server.receive(ok(invite));
  assert.equal(parseMessage(server.sent[2]).method, 'ACK');

  assert.equal(socket.readyState, SipSocket.CONNECTING);
  assert.throws(() => socket.send('{}'), /not connected/);
  peer.channel.onopen();
  assert.equal(socket.readyState, SipSocket.OPEN);
  peer.channel.onmessage({ data: '{"type":"state"}' });
  socket.send('{"type":"select"}');
  assert.deepEqual(events, ['open', '{"type":"state"}']);
  assert.deepEqual(peer.channel.sent, ['{"type":"select"}']);

  // The page hangs up: a BYE along the same route, with the next CSeq.
  let closed = null;
  socket.onclose = (event) => { closed = event; };
  socket.close();
  const bye = parseMessage(server.sent[3]);
  assert.equal(bye.method, 'BYE');
  assert.equal(bye.headers.get('cseq')[0], '2 BYE');
  assert.equal(bye.headers.get('route').length, 2);
  assert.equal(socket.readyState, SipSocket.CLOSED);
  assert.equal(closed.wasClean, true);
  assert.equal(peer.closed, true);
});

test('the capture client hanging up closes the page\'s side, which answers its BYE', async () => {
  const { socket, server, invite, peer } = await call();
  server.receive(ok(invite));
  await settle();
  peer.channel.onopen();
  let closed = null;
  socket.onclose = (event) => { closed = event; };

  server.receive(buildMessage('BYE sip:viewer@x.invalid;transport=ws SIP/2.0', [
    ['Via', 'SIP/2.0/WS 10.1.10.39:8080;branch=z9hG4bKk1'],
    ['From', `${invite.headers.get('to')[0]};tag=to1`],
    ['To', invite.headers.get('from')[0]],
    ['Call-ID', invite.headers.get('call-id')[0]],
    ['CSeq', '7 BYE'],
  ]));
  const reply = parseMessage(server.sent.at(-1));
  assert.equal(reply.status, 200);
  assert.equal(reply.headers.get('cseq')[0], '7 BYE');
  assert.equal(closed.reason, 'the capture client hung up');
  assert.equal(socket.readyState, SipSocket.CLOSED);
});

test('a refused call is acknowledged and closes with the reason, never having opened', async () => {
  const { socket, server, invite } = await call();
  let closed = null;
  socket.onclose = (event) => { closed = event; };
  server.receive(buildMessage('SIP/2.0 403 The token in the address is not this capture client\'s.', [
    ['Via', invite.headers.get('via')],
    ['From', invite.headers.get('from')[0]],
    ['To', `${invite.headers.get('to')[0]};tag=k1`],
    ['Call-ID', invite.headers.get('call-id')[0]],
    ['CSeq', '1 INVITE'],
  ]));
  const ack = parseMessage(server.sent[1]);
  assert.equal(ack.method, 'ACK');
  assert.equal(ack.headers.get('via')[0], invite.headers.get('via')[0]);
  assert.equal(socket.readyState, SipSocket.CLOSED);
  assert.equal(socket.failure, 'The token in the address is not this capture client\'s.');
  assert.equal(closed.wasClean, false);
});

test('a page that gives up before the answer cancels the call; requests of other calls are refused', async () => {
  const { socket, server, invite } = await call();
  server.receive(buildMessage('OPTIONS sip:viewer@x.invalid SIP/2.0', [['Via', 'SIP/2.0/WS k;branch=z9hG4bKo'], ['Call-ID', 'someone-else'], ['CSeq', '1 OPTIONS']]));
  assert.equal(parseMessage(server.sent[1]).status, 200);
  server.receive(buildMessage('BYE sip:viewer@x.invalid SIP/2.0', [['Via', 'SIP/2.0/WS k;branch=z9hG4bKb'], ['Call-ID', 'someone-else'], ['CSeq', '1 BYE']]));
  assert.equal(parseMessage(server.sent[2]).status, 481);

  socket.close();
  const cancel = parseMessage(server.sent[3]);
  assert.equal(cancel.method, 'CANCEL');
  assert.equal(cancel.headers.get('via')[0], invite.headers.get('via')[0]);
  assert.equal(cancel.headers.get('cseq')[0], '1 CANCEL');
});
