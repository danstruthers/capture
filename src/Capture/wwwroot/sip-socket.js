// A viewer page's way to a capture client registered with a SIP server (the capture client's
// --sip): SIP over WebSocket (RFC 7118), just enough to call it, with a WebRTC data channel as the
// call's only media. Once the channel is open, the page talks over it exactly as it would over
// the capture client's own WebSocket (protocol.js), so SipSocket stands in for a WebSocket.
//
// The address is the SIP server's WebSocket with the user to call:
//   ws://10.1.10.39:8080/?call=capture&token=...   (wss:// for a server with TLS)
// call may be a whole address (capture@example.com); otherwise the call goes to that user at the
// server's host. The token goes in an X-Capture-Token header, and the rest of the query (select,
// audio, video) in X-Capture-Query, which the capture client reads as a WebSocket's query string.
//
// The page never registers: it only calls. It cannot answer a SIP server that asks for a password.

/** The parameter of an address that makes it a SIP one: the user to call. */
export const CALL_PARAMETER = 'call';

/** The header the capture client takes the token from. */
export const TOKEN_HEADER = 'X-Capture-Token';

/** The header with the rest of what the capture client would read from a WebSocket's query string. */
export const QUERY_HEADER = 'X-Capture-Query';

/** The label of the data channel the capture client expects. */
export const CHANNEL_LABEL = 'viewer';

/** How long the server may take to answer the call before the page gives up. */
const ANSWER_TIMEOUT_MS = 20000;

/** How long the browser may take to find its addresses before the offer goes without the rest. */
const GATHERING_TIMEOUT_MS = 3000;

// The short forms of header names (RFC 3261, 7.3.3), as their long forms in lower case.
const COMPACT = { i: 'call-id', m: 'contact', e: 'content-encoding', l: 'content-length', c: 'content-type', f: 'from', s: 'subject', k: 'supported', t: 'to', v: 'via' };

/** Whether this address calls through a SIP server, rather than connecting to the capture client itself. */
export function isSipAddress(url) {
  try {
    return new URL(url).searchParams.has(CALL_PARAMETER);
  } catch {
    return false;
  }
}

/**
 * What a SIP address says: the server's WebSocket (without the query), the address to call, the
 * token, and the rest of the query for the capture client.
 * @returns {{socketUrl: string, target: string, token: string|null, query: string, secure: boolean}}
 */
export function callTarget(url) {
  const address = new URL(url);
  const call = address.searchParams.get(CALL_PARAMETER)?.trim() ?? '';
  if (!/^[^\s@<>"]+(@[^\s@<>"]+)?$/.test(call)) {
    throw new Error(`${CALL_PARAMETER}= has to name the capture client's SIP user, as in ${CALL_PARAMETER}=capture`);
  }
  const target = `sip:${call.replace(/^sips?:/i, '')}${call.includes('@') ? '' : `@${address.hostname}`}`;
  const token = address.searchParams.get('token');
  const rest = new URLSearchParams(address.search);
  rest.delete(CALL_PARAMETER);
  rest.delete('token');
  address.search = '';
  address.hash = '';
  return { socketUrl: address.href, target, token, query: rest.toString(), secure: address.protocol === 'wss:' };
}

/** A random token of letters and digits, for tags, branches and Call-IDs. */
export function randomToken(length = 16) {
  const letters = 'abcdefghijklmnopqrstuvwxyz0123456789';
  const values = crypto.getRandomValues(new Uint8Array(length));
  return Array.from(values, (value) => letters[value % letters.length]).join('');
}

/**
 * A SIP request or response as text: the start line, the headers in order (a header given an
 * array is repeated), Content-Length, and the body.
 * @param {string} startLine e.g. 'INVITE sip:capture@host SIP/2.0' or 'SIP/2.0 200 OK'
 * @param {Array<[string, string|string[]]>} headers
 */
export function buildMessage(startLine, headers, body = '') {
  const lines = [startLine];
  for (const [name, value] of headers) {
    for (const one of Array.isArray(value) ? value : [value]) {
      lines.push(`${name}: ${one}`);
    }
  }
  lines.push(`Content-Length: ${new TextEncoder().encode(body).length}`);
  return `${lines.join('\r\n')}\r\n\r\n${body}`;
}

/**
 * Reads a SIP message. Header names are given in lower case, short forms as long ones, each
 * with every value it had, in order (a header repeated, or values separated by commas, for those
 * that may be: Via, Route and Record-Route).
 * @returns {{method: string|null, uri: string|null, status: number|null, reason: string|null,
 *   headers: Map<string, string[]>, body: string} | null} null if it is not SIP
 */
export function parseMessage(text) {
  const split = text.indexOf('\r\n\r\n');
  const head = split < 0 ? text : text.slice(0, split);
  const body = split < 0 ? '' : text.slice(split + 4);
  const lines = head.split('\r\n');
  const start = lines.shift() ?? '';
  let method = null;
  let uri = null;
  let status = null;
  let reason = null;
  const response = /^SIP\/2\.0 (\d{3}) ?(.*)$/.exec(start);
  const request = /^([A-Z]+) (\S+) SIP\/2\.0$/.exec(start);
  if (response) {
    status = Number(response[1]);
    reason = response[2];
  } else if (request) {
    method = request[1];
    uri = request[2];
  } else {
    return null;
  }

  // Lines that start with white space continue the header before.
  const unfolded = [];
  for (const line of lines) {
    if (/^[ \t]/.test(line) && unfolded.length > 0) {
      unfolded[unfolded.length - 1] += ` ${line.trim()}`;
    } else if (line.length > 0) {
      unfolded.push(line);
    }
  }

  const headers = new Map();
  for (const line of unfolded) {
    const colon = line.indexOf(':');
    if (colon <= 0) {
      continue;
    }
    let name = line.slice(0, colon).trim().toLowerCase();
    name = COMPACT[name] ?? name;
    const value = line.slice(colon + 1).trim();
    const values = ['via', 'route', 'record-route'].includes(name) ? splitList(value) : [value];
    headers.set(name, [...(headers.get(name) ?? []), ...values]);
  }
  return { method, uri, status, reason, headers, body };
}

/** The values of a header that holds a list, split at the commas outside <> and quotes. */
export function splitList(value) {
  const values = [];
  let depth = 0;
  let quoted = false;
  let current = '';
  for (const c of value) {
    if (c === '"') {
      quoted = !quoted;
    } else if (!quoted && c === '<') {
      depth++;
    } else if (!quoted && c === '>') {
      depth--;
    } else if (!quoted && depth === 0 && c === ',') {
      values.push(current.trim());
      current = '';
      continue;
    }
    current += c;
  }
  if (current.trim()) {
    values.push(current.trim());
  }
  return values;
}

/** A header's first value, or null. */
export function header(message, name) {
  return message.headers.get(name.toLowerCase())?.[0] ?? null;
}

/** The URI in a header's address (<sip:...>, or the bare URI before any parameters). */
export function addressUri(value) {
  const bracketed = /<([^>]*)>/.exec(value ?? '');
  if (bracketed) {
    return bracketed[1];
  }
  return (value ?? '').split(';')[0].trim();
}

/** A tag= parameter of a From or To header, outside its <>, or null. */
export function tagOf(value) {
  const outside = (value ?? '').replace(/<[^>]*>/, '');
  return /;\s*tag=([^;\s]+)/i.exec(outside)?.[1] ?? null;
}

/**
 * The route set of a dialog the page started (RFC 3261, 12.1.2): the Record-Route values of the
 * answer, in reverse order.
 */
export function routeSet(response) {
  return [...(response.headers.get('record-route') ?? [])].reverse();
}

/**
 * The page's answer to a request the server sent it (a BYE, an OPTIONS): the same Via, From,
 * To, Call-ID and CSeq, with this status.
 */
export function buildResponse(request, status, reason, toTag = null) {
  let to = header(request, 'to') ?? '';
  if (toTag && !tagOf(to)) {
    to += `;tag=${toTag}`;
  }
  return buildMessage(`SIP/2.0 ${status} ${reason}`, [
    ['Via', request.headers.get('via') ?? []],
    ['From', header(request, 'from') ?? ''],
    ['To', to],
    ['Call-ID', header(request, 'call-id') ?? ''],
    ['CSeq', header(request, 'cseq') ?? ''],
  ]);
}

/** What the page tells the person when the call is refused or fails: from the SIP status and reason. */
export function describeFailure(status, reason, target) {
  const user = target.replace(/^sip:/, '');
  switch (status) {
    case 404:
    case 480:
      return `${user} is not registered with the SIP server. Check that the capture client is running with --sip and that the address names its user.`;
    case 401:
    case 407:
      return 'The SIP server asks for a password, which this page cannot give. Let the server accept calls from the page without one.';
    case 403:
    case 486:
      return reason || `The capture client refused the call (${status}).`;
    case 488:
      return `${user} does not take viewer pages' calls (${status} ${reason}).`;
    default:
      return `The call to ${user} failed: ${status} ${reason}`.trim();
  }
}

/**
 * A call to a capture client through a SIP server, looking to the page like the capture client's
 * WebSocket: readyState, binaryType, onopen, onmessage, onclose, send() and close(). failure says,
 * once it closed without ever opening, why (for the person).
 */
export class SipSocket {
  static CONNECTING = 0;

  static OPEN = 1;

  static CLOSING = 2;

  static CLOSED = 3;

  /**
   * @param {string} url the address (see callTarget)
   * @param {{iceServers?: RTCIceServer[], WebSocket?: typeof WebSocket, RTCPeerConnection?: typeof RTCPeerConnection}} [options]
   *   iceServers: the relay the call may go through (relay.js); the rest are stand-ins for tests
   */
  constructor(url, options = {}) {
    this.url = url;
    this.readyState = SipSocket.CONNECTING;
    this.binaryType = 'arraybuffer';
    this.onopen = null;
    this.onmessage = null;
    this.onclose = null;
    this.onerror = null;
    /** Why the call failed before it opened, for the person; null otherwise. */
    this.failure = null;

    this._call = callTarget(url); // throws for an address with a mistake in it, as new WebSocket would
    this._PeerConnection = options.RTCPeerConnection ?? globalThis.RTCPeerConnection;
    this._iceServers = options.iceServers ?? [];
    this._host = `${randomToken(12)}.invalid`;
    this._callId = randomToken(24);
    this._fromTag = randomToken(10);
    this._inviteBranch = null;
    this._inviteText = null;
    this._cseq = 1;
    this._dialog = null; // { toHeader, remoteTarget, routes } once answered
    this._peer = null;
    this._channel = null;
    this._timer = 0;

    const WebSocketClass = options.WebSocket ?? globalThis.WebSocket;
    this._socket = new WebSocketClass(this._call.socketUrl, 'sip');
    this._socket.onopen = () => {
      this._invite().catch((error) => this._finish(`The call could not be started: ${error.message}`));
    };
    this._socket.onmessage = (event) => {
      if (typeof event.data === 'string') {
        this._handle(event.data);
      }
    };
    this._socket.onclose = () => this._finish(`Cannot reach the SIP server at ${this._call.socketUrl}.`, 'the SIP server closed the connection');
  }

  /** Sends a message over the data channel (only while open, as a WebSocket would refuse to). */
  send(data) {
    if (this.readyState !== SipSocket.OPEN) {
      throw new Error('The call is not connected.');
    }
    this._channel.send(data);
  }

  /** Hangs up (or cancels the call still ringing) and closes everything. */
  close() {
    this._end('The call was ended.', 'the page ended the call');
  }

  /** Hangs up, or cancels the call still ringing, then closes everything (_finish). */
  _end(failure, reason = failure) {
    if (this.readyState === SipSocket.CLOSED) {
      return;
    }
    if (this._dialog) {
      this._sendInDialog('BYE');
    } else if (this._inviteBranch) {
      this._sendCancel();
    }
    this._finish(failure, reason);
  }

  async _invite() {
    const peer = new this._PeerConnection({ iceServers: this._iceServers });
    this._peer = peer;
    const channel = peer.createDataChannel(CHANNEL_LABEL);
    channel.binaryType = 'arraybuffer';
    this._channel = channel;
    channel.onopen = () => {
      if (this.readyState !== SipSocket.CONNECTING) {
        return;
      }
      clearTimeout(this._timer);
      this.readyState = SipSocket.OPEN;
      this.onopen?.({});
    };
    channel.onmessage = (event) => this.onmessage?.({ data: event.data });
    channel.onclose = () => this._finish('The call ended before it could be used.', 'the call\'s data channel closed');
    peer.onconnectionstatechange = () => {
      if (peer.connectionState === 'failed') {
        this._finish('The browser could not reach the capture client\'s address for the call.', 'the call\'s connection failed');
      }
    };

    await peer.setLocalDescription(await peer.createOffer());
    // SIP has no way to send addresses found later: wait for them all, or long enough.
    await new Promise((resolve) => {
      if (peer.iceGatheringState === 'complete') {
        resolve();
        return;
      }
      const timer = setTimeout(resolve, GATHERING_TIMEOUT_MS);
      peer.addEventListener('icegatheringstatechange', () => {
        if (peer.iceGatheringState === 'complete') {
          clearTimeout(timer);
          resolve();
        }
      });
    });
    if (this.readyState === SipSocket.CLOSED) {
      return;
    }

    this._inviteBranch = `z9hG4bK${randomToken()}`;
    const headers = [
      ['Via', this._via(this._inviteBranch)],
      ['Max-Forwards', '70'],
      ['From', this._from()],
      ['To', `<${this._call.target}>`],
      ['Call-ID', this._callId],
      ['CSeq', `${this._cseq} INVITE`],
      ['Contact', `<sip:viewer@${this._host};transport=${this._call.secure ? 'wss' : 'ws'}>`],
      ['Allow', 'INVITE, ACK, CANCEL, BYE, OPTIONS'],
      ['User-Agent', 'Capture viewer page'],
    ];
    if (this._call.token) {
      headers.push([TOKEN_HEADER, this._call.token]);
    }
    if (this._call.query) {
      headers.push([QUERY_HEADER, this._call.query]);
    }
    headers.push(['Content-Type', 'application/sdp']);
    this._inviteText = buildMessage(`INVITE ${this._call.target} SIP/2.0`, headers, peer.localDescription.sdp);
    this._socket.send(this._inviteText);
    this._timer = setTimeout(() => {
      if (this.readyState === SipSocket.CONNECTING) {
        this._end(`${this._call.target.replace(/^sip:/, '')} did not answer within ${ANSWER_TIMEOUT_MS / 1000} s.`);
      }
    }, ANSWER_TIMEOUT_MS);
  }

  _handle(text) {
    const message = parseMessage(text);
    if (!message || header(message, 'call-id') !== this._callId) {
      if (message?.method && message.method !== 'ACK') {
        // Nothing of this call's: a request for a dialog the page does not know.
        this._socket.send(buildResponse(message, message.method === 'OPTIONS' ? 200 : 481, message.method === 'OPTIONS' ? 'OK' : 'Call/Transaction Does Not Exist'));
      }
      return;
    }

    if (message.method) {
      this._handleRequest(message);
      return;
    }

    const cseq = header(message, 'cseq') ?? '';
    if (!/\bINVITE$/i.test(cseq) || message.status < 200) {
      return; // provisional, or the answer to a BYE or CANCEL
    }

    if (message.status < 300) {
      const first = this._dialog === null;
      if (first) {
        this._dialog = {
          toHeader: header(message, 'to'),
          remoteTarget: addressUri(header(message, 'contact')) || this._call.target,
          routes: routeSet(message),
        };
      }
      // Every 2xx is acknowledged, a resent one too (its ACK was lost or late).
      this._sendInDialog('ACK', 1);
      if (first && this.readyState === SipSocket.CONNECTING) {
        this._peer.setRemoteDescription({ type: 'answer', sdp: message.body })
          .catch((error) => {
            this._end(`The capture client's answer could not be used: ${error.message}`);
          });
      }
      return;
    }

    // Refused: the ACK of a failure goes hop by hop, with the INVITE's branch.
    this._socket.send(buildMessage(`ACK ${this._call.target} SIP/2.0`, [
      ['Via', this._via(this._inviteBranch)],
      ['Max-Forwards', '70'],
      ['From', this._from()],
      ['To', header(message, 'to') ?? `<${this._call.target}>`],
      ['Call-ID', this._callId],
      ['CSeq', '1 ACK'],
    ]));
    this._inviteBranch = null;
    this._finish(describeFailure(message.status, message.reason, this._call.target));
  }

  _handleRequest(request) {
    switch (request.method) {
      case 'BYE':
        this._socket.send(buildResponse(request, 200, 'OK'));
        this._dialog = null;
        this._finish('The capture client ended the call.', 'the capture client hung up');
        break;
      case 'OPTIONS':
        this._socket.send(buildResponse(request, 200, 'OK'));
        break;
      case 'ACK':
        break;
      default:
        // A re-INVITE or anything else: the call stays as it is.
        this._socket.send(buildResponse(request, 488, 'Not Acceptable Here'));
    }
  }

  _via(branch) {
    return `SIP/2.0/${this._call.secure ? 'WSS' : 'WS'} ${this._host};branch=${branch}`;
  }

  _from() {
    return `<sip:viewer@${this._host}>;tag=${this._fromTag}`;
  }

  /** An ACK (of the INVITE: CSeq 1) or a BYE (the next CSeq) within the call. */
  _sendInDialog(method, cseq = ++this._cseq) {
    const dialog = this._dialog;
    if (!dialog || this._socket.readyState !== 1) {
      return;
    }
    this._socket.send(buildMessage(`${method} ${dialog.remoteTarget} SIP/2.0`, [
      ['Via', this._via(`z9hG4bK${randomToken()}`)],
      ['Max-Forwards', '70'],
      ['Route', dialog.routes],
      ['From', this._from()],
      ['To', dialog.toHeader],
      ['Call-ID', this._callId],
      ['CSeq', `${cseq} ${method}`],
    ]));
  }

  _sendCancel() {
    if (this._socket.readyState !== 1) {
      return;
    }
    this._socket.send(buildMessage(`CANCEL ${this._call.target} SIP/2.0`, [
      ['Via', this._via(this._inviteBranch)],
      ['Max-Forwards', '70'],
      ['From', this._from()],
      ['To', `<${this._call.target}>`],
      ['Call-ID', this._callId],
      ['CSeq', '1 CANCEL'],
    ]));
  }

  /**
   * Closed, once: whatever was open is closed, and the page told. failure is what it is told if
   * the call never opened; reason, what it is told otherwise.
   */
  _finish(failure, reason = failure) {
    if (this.readyState === SipSocket.CLOSED) {
      return;
    }
    const opened = this.readyState === SipSocket.OPEN;
    this.readyState = SipSocket.CLOSED;
    clearTimeout(this._timer);
    if (!opened) {
      this.failure = failure;
    }
    for (const close of [() => this._channel?.close(), () => this._peer?.close()]) {
      try {
        close();
      } catch {
        // Already closed.
      }
    }
    // Let a BYE or CANCEL just sent go out before the connection closes.
    setTimeout(() => {
      try {
        this._socket.close();
      } catch {
        // Already closed.
      }
    }, 250);
    this.onclose?.({ reason: opened ? reason : failure, wasClean: opened });
  }
}
