// The current connection to the capture client (a Session), and sending to it. Everything the
// page shows is drawn from the session's state; connection.js opens and closes sessions.

import { SessionRequests } from './pending-requests.js';

/**
 * One connection to the capture client, and everything learned through it. Every connection gets
 * a new session, and the handlers of a connection check that its session is still the current one
 * (`session === s`), so that nothing from an old connection reaches the page.
 */
export class Session {
  constructor(url) {
    this.url = url;

    // The WebSocket: control messages both ways, and media in JPEG mode.
    this.socket = null;
    this.socketOpened = false;
    this.openedAt = 0;
    this.lastMessageAt = 0; // performance.now() of the last text message to arrive, to notice a connection gone silent
    this.bytesReceived = 0;
    this.signaling = Promise.resolve(); // text messages, handled strictly one after another

    // What the capture client says it is doing, and how this window's requests to it went.
    this.state = null;
    this.lastSelection = '';  // the last select message sent, as JSON
    this.requests = new SessionRequests();

    /** H.264 and VP8 mode: the WebRTC connection; see acceptOffer and closePeer. */
    this.rtc = Session.noRtc();

    /** H.264 and VP8 mode: why the last WebRTC session failed, and the request for a new one; see webrtcFailed. */
    this.rtcFailure = null;  // {reason, session}: shown until a new session is up
    this.rtcRetryTimer = 0;
    this.rtcAttempts = 0;    // failures in a row, for the backoff

    /** JPEG mode: pictures and PCM audio over the WebSocket; see handleMedia and closeSocketMedia. */
    this.media = Session.noMedia();

    // Statistics: polled every second (pollStats).
    this.statsTimer = 0;
    this.polling = false; // a poll is waiting for the browser's statistics; the next one is skipped
    this.rateMemory = {}; // the counters at the last poll, for rates and averages since then
    this.snapshot = { state: 'connecting' };
  }

  static noRtc() {
    return {
      peer: null,
      session: 0,               // the number of the capture client's offer this peer answers
      tracks: new Map(),        // stream id -> video track
      trackToSource: new Map(), // track id -> stream id
      connectedAt: 0,
      disconnectedTimer: 0,     // gives a connection that dropped a few seconds to come back
      playBlocked: false,       // the browser will not play its sound until someone clicks the page
    };
  }

  static noMedia() {
    return {
      pictures: new Map(), // stream id -> picture counters (Session.pictureCounters)
      pcm: null,           // the PcmPlayer, once audio arrives
      pcmCounters: { blocks: 0, samples: 0, bytes: 0, level: 0 },
    };
  }

  static pictureCounters() {
    return { decoding: false, pending: null, received: 0, shown: 0, skipped: 0, bytes: 0, width: 0, height: 0 };
  }
}

/** The current connection, or null. Handlers compare against it to ignore events from an old one. */
export let session = null;

/** Makes <s> the current session (connection.js only). */
export function setSession(s) {
  session = s;
}

/** The id of the last command or configure request; an error refusing a request carries its id. */
let lastRequestId = 0;

export function send(message) {
  if (session?.socket.readyState === WebSocket.OPEN) {
    session.socket.send(JSON.stringify(message));
  }
}

/** Sends a command or configure request with a new id, and returns the id. */
export function sendRequest(message) {
  const id = ++lastRequestId;
  send({ ...message, id });
  return id;
}

export function sourceById(id) {
  return session?.state?.sources.find((source) => source.id === id) ?? null;
}

export function sourceName(id) {
  return sourceById(id)?.name ?? id;
}
