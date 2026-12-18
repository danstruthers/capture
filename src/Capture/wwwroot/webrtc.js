// H.264 and VP8 mode: the WebRTC session the capture client offers (one video track per stream,
// all H.264 or all VP8, and the sound), answering it, and asking for a new one when it fails.
// After a few failures in a row the window falls back to JPEG pictures over its WebSocket. A
// browser whose answer turns H.264 down cannot play it: the window takes VP8 instead (or JPEG
// pictures, when the capture client does not offer VP8). A window that talks back also sends its
// microphone and camera on the session (talk-back-panel.js).

import { answerRefusesH264 } from './codecs.js';
import { retrySeconds } from './connection-status.js';
import { el, log } from './dom.js';
import { muted } from './playback.js';
import { offeredModes, restartMessage, STOPPED, usesWebrtc, VIDEO_MODE, VIDEO_MODE_NAME } from './protocol.js';
import { iceServers } from './relay.js';
import { invalidate } from './render-scheduler.js';
import { role } from './role.js';
import { send, session, Session } from './session.js';
import { attachTalkBack } from './talk-back-panel.js';
import { tiles } from './tiles.js';
import { ownVideoMode, setOwnVideoMode, videoMode } from './watch.js';

/** A WebRTC session that fails this many times in a row makes the window fall back to JPEG pictures. */
const WEBRTC_FAILURES_BEFORE_JPEG = 3;

/** How long a WebRTC connection that dropped ("disconnected") gets to come back by itself. */
const RTC_DISCONNECTED_GRACE_MS = 5000;

/**
 * A WebRTC session failed (on either side) or could not be set up: say why, close it, and ask the
 * capture client for a new one after a while, waiting longer after each failure in a row. The
 * capture client ignores the request if it has offered a newer session meanwhile. <number> is
 * the number of the session that failed.
 */
export function webrtcFailed(s, reason, number) {
  if (number === s.rtc.session) {
    closePeer(s);
  }

  // WebRTC that keeps failing here (a network that blocks it, say): this window carries on with
  // JPEG pictures over the connection it has, whatever other viewers get.
  if (s.rtcAttempts + 1 >= WEBRTC_FAILURES_BEFORE_JPEG && ownVideoMode === null) {
    useJpeg(s, `the ${VIDEO_MODE_NAME[videoMode(s.state)] ?? 'WebRTC'} stream failed ${s.rtcAttempts + 1} times in a row (${reason})`);
    return;
  }

  s.rtcFailure = { reason, session: number };
  clearTimeout(s.rtcRetryTimer);
  const seconds = retrySeconds(s.rtcAttempts);
  s.rtcAttempts++;
  log(`Asking for a new WebRTC session in ${seconds} s`);
  s.rtcRetryTimer = setTimeout(() => {
    s.rtcRetryTimer = 0;
    if (wantsWebrtc(s) && !s.rtc.peer) {
      send(restartMessage(number));
      invalidate();
    }
  }, seconds * 1000);
  invalidate();
}

/** This window gets JPEG pictures from now on, whatever the capture client's method; until the page is opened again, or a method is chosen. */
function useJpeg(s, why) {
  clearWebrtcFailure(s);
  log(`Showing JPEG pictures in this window instead: ${why}. Choosing a video method, or opening the page again, tries WebRTC again.`, 'error');
  setOwnVideoMode(VIDEO_MODE.jpeg);
}

/**
 * This browser turned H.264 down: the window gets VP8 from now on, whatever the capture client's
 * method, or JPEG pictures if the capture client does not offer VP8.
 */
function useVp8(s) {
  clearWebrtcFailure(s);
  if (!offeredModes(s.state).includes(VIDEO_MODE.vp8)) {
    useJpeg(s, 'this browser cannot play H.264, and the capture client does not offer VP8');
    return;
  }
  if (ownVideoMode !== VIDEO_MODE.vp8) {
    log('This browser cannot play H.264 over WebRTC: showing VP8 in this window instead.', 'error');
    setOwnVideoMode(VIDEO_MODE.vp8);
  }
}

/** Forgets a failure: a new session is up, or none is wanted any more. */
export function clearWebrtcFailure(s) {
  clearTimeout(s.rtcRetryTimer);
  s.rtcRetryTimer = 0;
  s.rtcFailure = null;
}

/** Whether the capture client sends this window its media over WebRTC now. */
function wantsWebrtc(s) {
  return session === s && s.state !== null && s.state.streaming.state !== STOPPED && usesWebrtc(videoMode(s.state));
}

/** Answers the capture client's offer of a WebRTC session, in place of the one this window had. */
export async function acceptOffer(s, offer) {
  // Every offer is answered, even one in the codec this window has just turned from: the capture
  // client offers a session in the new one once it hears of it, and that replaces this one.
  closePeer(s);
  clearTimeout(s.rtcRetryTimer); // the new session is the retry
  s.rtcRetryTimer = 0;

  const peer = new RTCPeerConnection({ iceServers });
  const number = offer.session;
  s.rtc.peer = peer;
  s.rtc.session = number;
  s.rateMemory = {};
  const sourceByMid = new Map(Object.entries(offer.sources ?? {}));
  log(`Offer received for WebRTC session ${number} (${sourceByMid.size} video stream${sourceByMid.size === 1 ? '' : 's'}${/^m=audio/m.test(offer.sdp) ? ' and audio' : ''})`);

  peer.onicecandidate = (event) => {
    if (event.candidate && s.rtc.peer === peer) {
      send({ ...event.candidate.toJSON(), session: number });
    }
  };

  peer.onconnectionstatechange = () => {
    if (s.rtc.peer !== peer) {
      return;
    }
    const state = peer.connectionState;
    log(`WebRTC ${state}`, state === 'connected' ? 'good' : state === 'failed' ? 'error' : 'info');
    clearTimeout(s.rtc.disconnectedTimer);
    if (state === 'connected') {
      s.rtc.connectedAt = performance.now();
      s.rtcAttempts = 0;
      clearWebrtcFailure(s);
    } else if (state === 'failed') {
      webrtcFailed(s, 'the connection was lost', number);
    } else if (state === 'disconnected') {
      // Often only a moment's loss of packets: give it a chance to come back by itself.
      s.rtc.disconnectedTimer = setTimeout(() => {
        if (s.rtc.peer === peer && peer.connectionState === 'disconnected') {
          webrtcFailed(s, 'the connection was lost', number);
        }
      }, RTC_DISCONNECTED_GRACE_MS);
    }
    invalidate();
  };

  try {
    await peer.setRemoteDescription({ type: 'offer', sdp: offer.sdp });
    if (s.rtc.peer !== peer) {
      return; // closed meanwhile (the connection failed, or this page disconnected): its tracks are no use
    }

    // Each transceiver's mid says which stream its track carries; the tracks exist from here on and
    // start delivering pictures once the connection is up.
    for (const transceiver of peer.getTransceivers()) {
      const track = transceiver.receiver.track;
      if (track.kind === 'audio') {
        if (role.playsAudio) {
          playAudio(track, s.rtc);
        }
      } else if (sourceByMid.has(transceiver.mid)) {
        const id = sourceByMid.get(transceiver.mid);
        s.rtc.tracks.set(id, track);
        s.rtc.trackToSource.set(track.id, id);
      }
      // A live view: ask for the smallest receive buffer the network allows.
      if ('jitterBufferTarget' in transceiver.receiver) {
        transceiver.receiver.jitterBufferTarget = 0;
      }
    }
    invalidate(); // the tiles get their tracks

    // A window that talks back sends its microphone and camera on the sections made for them.
    await attachTalkBack(peer, offer.sdp);
    if (s.rtc.peer !== peer) {
      return;
    }

    await peer.setLocalDescription(await peer.createAnswer());
    if (s.rtc.peer === peer && answerRefusesH264(offer.sdp, peer.localDescription.sdp)) {
      closePeer(s);
      useVp8(s);
      return;
    }
  } catch (error) {
    // A connection that cannot answer its offer is no use: close it, say why there is no
    // picture, and ask for another one in a while.
    if (s.rtc.peer === peer) {
      webrtcFailed(s, `this browser could not answer the offer (${error.message})`, number);
    }
    throw error; // handleMessage logs it
  }

  if (s.rtc.peer === peer) {
    send({ ...peer.localDescription.toJSON(), session: number });
  }
}

/** Closes the WebRTC connection, if there is one, and forgets everything about it. */
export function closePeer(s) {
  const peer = s.rtc.peer;
  clearTimeout(s.rtc.disconnectedTimer);
  s.rtc = Session.noRtc();
  if (!peer) {
    return;
  }
  peer.close();
  el.webrtcAudio.srcObject = null;
  for (const tile of tiles.values()) {
    tile.attach(null);
  }
  invalidate(); // the sound it was for has gone
}

/** Plays a WebRTC session's audio track; <rtc> is that session's state, which notes when the browser blocks the sound. */
async function playAudio(track, rtc) {
  el.webrtcAudio.srcObject = new MediaStream([track]);
  el.webrtcAudio.muted = muted;
  try {
    await el.webrtcAudio.play();
  } catch (error) {
    if (error.name === 'NotAllowedError' && rtc) {
      // The browser will not start sound without a click on the page; offer a button.
      rtc.playBlocked = true;
      invalidate();
    }
    // An AbortError only means a newer play() call replaced this one.
  }
}
