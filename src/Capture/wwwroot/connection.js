// The connection to the capture client: opening the WebSocket, handling its messages, noticing
// when it is lost and connecting again, and the status line and stage placeholder that say how
// it stands (worked out in connection-status.js).

import { describeConnection, describeYou, retrySeconds, SILENCE_LIMIT_MS } from './connection-status.js';
import { forgetRecordings } from './controls.js';
import { el, log } from './dom.js';
import { ERROR_CODE } from './protocol.js';
import { iceServers } from './relay.js';
import { invalidate } from './render-scheduler.js';
import { role } from './role.js';
import { Session, session, setSession } from './session.js';
import { isSipAddress, SipSocket } from './sip-socket.js';
import { closeSocketMedia, handleMedia } from './socket-media.js';
import { applyState } from './state-changes.js';
import { clearStats, pollStats } from './stats-panels.js';
import { stopTalkingBack } from './talk-back-panel.js';
import { tiles } from './tiles.js';
import { closePopouts, ownVideoMode, videoMode } from './watch.js';
import { acceptOffer, clearWebrtcFailure, closePeer, webrtcFailed } from './webrtc.js';

/** How often the statistics are polled. */
const STATS_INTERVAL_MS = 1000;

/**
 * Whether the person wants to be connected, from Connect (or ?autoconnect) until Disconnect, and
 * how a connection that dropped is being made again (see connectionLost).
 */
const link = {
  wanted: false,
  url: null,
  reached: false,   // a connection to this address has worked: losing it is worth retrying
  attempts: 0,      // reconnections in a row that got no state, for the backoff
  timer: 0,         // the next attempt
  retrySeconds: 0,  // how long until it
  lostReason: '',
  problem: null,    // {state, text}: why there is no connection, when that is worth saying (see describeConnection)
};

/**
 * The status line under the page title, who this window is connected as beside it, the placeholder
 * over the stage and the Connect button: worked out from the connection (link) and the session;
 * nothing sets them directly.
 */
export function renderConnection() {
  const s = session;
  const state = s?.state ?? null;
  const { status, placeholder } = describeConnection({
    hasSession: s !== null,
    retrying: !!link.timer,
    retrySeconds: link.retrySeconds,
    lostReason: link.lostReason,
    problem: link.problem,
    reached: link.reached,
    socketOpened: s?.socketOpened ?? false,
    state,
    mode: videoMode(state),
    picturesShown: !!s && [...s.media.pictures.values()].some((counters) => counters.shown > 0),
    rtcFailure: s?.rtcFailure?.reason ?? null,
    rtcRetrying: !!s?.rtcRetryTimer,
    rtcConnected: s?.rtc.peer?.connectionState === 'connected',
    tiles: tiles.size,
    nothingShown: () => role.describeNothingShown(state),
  });

  el.status.dataset.state = status.state;
  el.status.textContent = status.text;
  const you = describeYou(state);
  el.you.hidden = you === null;
  el.you.textContent = you?.text ?? '';
  el.you.title = you?.title ?? '';
  el.placeholder.hidden = placeholder.hidden;
  el.placeholderTitle.textContent = placeholder.title;
  el.placeholderText.textContent = placeholder.text;
  el.connect.textContent = s !== null || link.timer ? 'Disconnect' : 'Connect';
}

/** Connects to the address in the form, or (reconnecting) to the one given. */
export function connect(url = el.url.value.trim()) {
  if (!/^wss?:\/\/\S+$/i.test(url)) {
    link.problem = { state: 'error', text: 'The address has to start with ws:// or wss://' };
    invalidate();
    el.url.focus();
    return;
  }

  clearTimeout(link.timer);
  link.timer = 0;
  if (link.url !== url) {
    link.url = url;
    link.reached = false;
    link.attempts = 0;
  }
  link.wanted = true;
  link.problem = null;
  disconnect();

  const s = new Session(url);
  try {
    // A window with a video method of its own says so as it connects, so that it is never offered the other.
    const address = new URL(role.socketAddress(url));
    if (ownVideoMode) {
      address.searchParams.set('video', ownVideoMode);
    }
    // An address with ?call= reaches the capture client through a SIP server (sip-socket.js).
    s.socket = isSipAddress(address.href) ? new SipSocket(address.href, { iceServers }) : new WebSocket(address.href);
  } catch (error) {
    link.wanted = false;
    link.problem = { state: 'error', text: `That address cannot be used: ${error.message}` };
    invalidate();
    return;
  }

  s.socket.binaryType = 'arraybuffer';
  setSession(s);
  invalidate();
  log(`Connecting to ${url}`);

  s.socket.onopen = () => {
    s.socketOpened = true;
    s.openedAt = performance.now();
    s.lastMessageAt = s.openedAt;
    log('Connected to the capture client', 'good');
    invalidate();
  };

  s.socket.onmessage = (event) => {
    if (session !== s) {
      return;
    }
    if (typeof event.data === 'string') {
      s.bytesReceived += event.data.length;
      // Counted as it arrives, not as it is handled: a browser slow to answer an offer holds up
      // the messages after it, the states too, and that is not the capture client gone silent.
      s.lastMessageAt = performance.now();
      // Text messages are handled strictly one after another: a candidate must not be applied
      // before the offer that precedes it has finished being set.
      s.signaling = s.signaling.then(() => handleMessage(s, event.data));
    } else {
      s.bytesReceived += event.data.byteLength;
      handleMedia(s, event.data);
    }
  };

  s.socket.onclose = () => {
    if (session !== s) {
      return;
    }
    if (!s.socketOpened && !link.reached) {
      // Never reached at this address: most likely a mistake, not worth trying again and again.
      fail(s, s.socket.failure ?? `Cannot reach ${url}. Check that the capture client is running and that it accepts pages from ${location.origin}.`);
    } else {
      connectionLost(s, s.socketOpened ? 'the capture client closed the connection' : 'the capture client cannot be reached');
    }
  };

  s.statsTimer = setInterval(() => {
    if (s.socketOpened && performance.now() - s.lastMessageAt > SILENCE_LIMIT_MS) {
      // A host that vanished (asleep, unplugged) closes nothing: notice the silence instead.
      connectionLost(s, `nothing has come from the capture client for ${SILENCE_LIMIT_MS / 1000} s`);
    } else {
      pollStats(s);
    }
  }, STATS_INTERVAL_MS);
}

/**
 * The connection dropped. While the person wants to be connected, connect again after a while,
 * waiting longer after each attempt that fails. Pop-outs stay open: each one does the same.
 */
function connectionLost(s, reason) {
  if (session !== s) {
    return;
  }
  log(`Connection lost: ${reason}`, 'error');
  disconnect();
  if (!link.wanted) {
    link.problem = { state: 'idle', text: `Disconnected: ${reason}` };
    invalidate();
    return;
  }

  const seconds = retrySeconds(link.attempts);
  link.attempts++;
  link.lostReason = reason;
  link.retrySeconds = seconds;
  link.timer = setTimeout(() => {
    link.timer = 0;
    if (link.wanted && !session) {
      connect(link.url);
    }
  }, seconds * 1000);
  invalidate();
}

/** The person ends the connection (Disconnect, or leaving the page): no reconnecting, and the pop-outs close too. */
export function stopConnecting() {
  link.wanted = false;
  clearTimeout(link.timer);
  link.timer = 0;
  disconnect();
  invalidate(); // disconnect() draws only when there was a session
  closePopouts();
}

/** Handles one text message from the capture client; nothing it says can throw out of here. */
async function handleMessage(s, data) {
  if (session !== s) {
    return;
  }

  let message;
  try {
    message = JSON.parse(data);
  } catch {
    log('Ignored a message that is not JSON', 'error');
    return;
  }

  try {
    if (message.type === 'state') {
      // A connection to this address works: losing it is worth retrying, starting with a short wait.
      link.reached = true;
      link.attempts = 0;
      applyState(s, message);
    } else if (message.type === 'error') {
      if (message.code === ERROR_CODE.refused) {
        // Not let in (no token, the wrong one, too many viewers): the capture client closes the
        // connection next, and trying the same address again would only be refused again.
        fail(s, `The capture client refused the connection: ${message.message}`);
        return;
      }
      log(message.message, 'error');
      if (message.request !== null && message.request !== undefined) {
        // A request was refused: the part of the page that sent it says why (the audio devices,
        // a camera, or Remote control), and shows what there is again.
        s.requests.refused(message.request, message.message);
      } else if (message.code === ERROR_CODE.webrtc) {
        webrtcFailed(s, message.message, s.rtc.session);
      }
      // Any other error answers no request of this page's: the log above is where it belongs.
      invalidate();
    } else if (message.type === 'offer') {
      await acceptOffer(s, message);
    } else if (message.type === 'close') {
      // Only the capture client's offer and close start and end a session; the state does not.
      if (message.session === s.rtc.session) {
        log(`WebRTC session ${message.session} ended: ${message.reason}`, message.failed ? 'error' : 'info');
        closePeer(s);
        if (message.failed) {
          webrtcFailed(s, message.reason, message.session);
        }
        invalidate();
      }
    } else if (message.candidate) {
      // The capture client sends a session's candidates after its offer, and messages are handled
      // in order; a candidate of another session belongs to one already closed.
      if (message.session === s.rtc.session && s.rtc.peer?.remoteDescription) {
        await s.rtc.peer.addIceCandidate(message);
      }
    }
  } catch (error) {
    log(`A message from the capture client could not be handled: ${error.message}`, 'error');
  }
}

/** The connection cannot work (refused, or never reached): say why, and do not try again. */
function fail(s, message) {
  if (session !== s) {
    return;
  }
  log(message, 'error');
  link.wanted = false;
  link.problem = { state: 'error', text: message };
  disconnect();
}

/** Closes the current session, if there is one, and everything it had open. */
function disconnect() {
  const s = session;
  if (s === null) {
    return;
  }

  setSession(null);
  clearInterval(s.statsTimer);
  try {
    s.socket.close();
  } catch {
    // Already closed.
  }
  closePeer(s);
  clearWebrtcFailure(s);
  closeSocketMedia(s);

  clearStats();
  forgetRecordings();
  invalidate();
}

export function wireConnection() {
  el.form.addEventListener('submit', (event) => {
    event.preventDefault();
    if (session || link.timer) {
      log('Disconnected');
      stopTalkingBack('disconnected'); // the camera and microphone go back to the browser
      link.problem = null;
      stopConnecting();
    } else {
      connect();
    }
  });
  window.addEventListener('pagehide', stopConnecting);
}
