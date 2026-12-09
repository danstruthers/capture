// Where the connection to the capture client stands, worked out in one place: the status line
// under the page title and the placeholder over the stage both say it, each in its own words, and
// the overview of several PCs (overview.js) goes by the same stages and waits for each PC. Who the
// window is connected as is worked out here too, for beside the status line. Nothing here touches
// the page, so it can be tested without one.

import { sentence } from './format.js';
import { PAUSED, ROLE, STOPPED, VIDEO_MODE, VIDEO_MODE_NAME } from './protocol.js';

/** How long to wait before trying again after <attempts> failures in a row: connecting, or asking for a WebRTC session. */
const RETRY_SECONDS = [1, 2, 5, 10];

/** The capture client sends its state at least once a second; this long without one, the connection is taken as lost. */
export const SILENCE_LIMIT_MS = 10000;

export function retrySeconds(attempts) {
  return RETRY_SECONDS[Math.min(attempts, RETRY_SECONDS.length - 1)];
}

/**
 * What the page knows about its connection, as describeConnection needs it.
 * @typedef {object} ConnectionFacts
 * @property {boolean} hasSession       a connection is open or being opened
 * @property {boolean} retrying         no connection, and the next attempt is waiting (see connectionLost)
 * @property {number} [retrySeconds]    how long until that attempt
 * @property {string} [lostReason]      why the last connection was lost
 * @property {{state: string, text: string}|null} [problem] why there is no connection, when that is worth saying
 * @property {boolean} [reached]        a connection to this address has worked before
 * @property {boolean} [socketOpened]   the WebSocket is open
 * @property {object|null} [state]      the capture client's last state
 * @property {string|null} [mode]       how this window gets its video now (VIDEO_MODE)
 * @property {boolean} [picturesShown]  JPEG mode: a picture has been shown
 * @property {string|null} [rtcFailure] H.264 and VP8 mode: why the last WebRTC session failed, until a new one is up
 * @property {boolean} [rtcRetrying]    H.264 and VP8 mode: a new WebRTC session will be asked for shortly
 * @property {boolean} [rtcConnected]   H.264 and VP8 mode: the WebRTC connection is up
 * @property {number} [tiles]           the streams shown in this window
 * @property {() => string[]} [nothingShown] title and text for the stage while no stream is shown (the role's)
 */

/**
 * The one place that says which stage the connection is at: none, waiting to try again, opening,
 * waiting for the first state, or connected with streaming stopped, paused, or playing over the
 * WebSocket (JPEG) or over WebRTC (H.264 or VP8).
 * @param {ConnectionFacts} c
 */
export function connectionPhase(c) {
  if (!c.hasSession) {
    return c.retrying ? 'retrying' : 'disconnected';
  }
  if (!c.socketOpened) {
    return 'opening';
  }
  if (!c.state) {
    return 'waiting';
  }
  if (c.state.streaming.state === STOPPED) {
    return 'stopped';
  }
  if (c.state.streaming.state === PAUSED) {
    return 'paused';
  }
  if (c.mode === VIDEO_MODE.jpeg) {
    return 'jpeg';
  }
  return c.rtcFailure && !c.rtcConnected ? 'rtc-failed' : 'webrtc';
}

/**
 * What the status line and the placeholder say about the connection.
 * @param {ConnectionFacts} c
 * @returns {{phase: string, status: {state: string, text: string}, placeholder: {hidden: boolean, title: string, text: string}}}
 *   status: the line under the page title, with its state ('idle', 'connecting', 'live' or 'error');
 *   placeholder: what the stage says while it shows no stream (a pop-out has no status line, so it says the rest here)
 */
export function describeConnection(c) {
  const phase = connectionPhase(c);
  const connecting = c.reached ? 'Reconnecting…' : 'Connecting…';
  const codec = VIDEO_MODE_NAME[c.mode] ?? VIDEO_MODE_NAME[VIDEO_MODE.h264];
  let status;
  let title = '';
  let text = '';

  switch (phase) {
    case 'retrying':
      status = { state: 'connecting', text: `Connection lost: ${c.lostReason}. Trying again in ${c.retrySeconds} s…` };
      title = 'Connection lost';
      text = `${sentence(c.lostReason)}. Trying again…`;
      break;
    case 'disconnected':
      status = c.problem ?? { state: 'idle', text: 'Not connected' };
      title = 'Not connected';
      text = 'Start the capture client, then press Connect.';
      break;
    case 'opening':
      status = { state: 'connecting', text: connecting };
      title = connecting;
      break;
    case 'waiting':
      status = { state: 'connecting', text: 'Connected, waiting for the capture client…' };
      title = connecting;
      break;
    case 'stopped':
      status = { state: 'idle', text: 'Connected · streaming is stopped' };
      title = 'Streaming is stopped';
      text = c.state.remoteControl ? 'Press Start under Streaming to watch.' : 'It has to be started on the capture client.';
      break;
    case 'paused':
      status = { state: 'idle', text: 'Connected · streaming is paused' };
      break;
    case 'jpeg':
      status = c.picturesShown ? { state: 'live', text: 'Live · JPEG' } : { state: 'connecting', text: 'Waiting for pictures…' };
      break;
    case 'rtc-failed':
      status = { state: 'error', text: `The ${codec} stream stopped: ${c.rtcFailure}. ${c.rtcRetrying ? 'Trying again shortly…' : 'Trying again…'}` };
      break;
    default:
      status = c.rtcConnected ? { state: 'live', text: `Live · ${codec}` } : { state: 'connecting', text: 'Starting the stream…' };
  }

  // While streaming, the stage says something only when it shows no stream.
  const streaming = phase === 'paused' || phase === 'jpeg' || phase === 'rtc-failed' || phase === 'webrtc';
  if (streaming && !c.tiles) {
    [title, text] = c.nothingShown();
  }
  return {
    phase,
    status,
    placeholder: { hidden: c.hasSession && !!c.state && c.tiles > 0, title, text },
  };
}

/**
 * Who this window is connected as, for beside the status line: the name of the person in the
 * capture client's people file whose token is in its address (the state's you), and whether they
 * may only watch. Null when there is no state, or the token is a shared one (or none is needed).
 * @returns {{text: string, title: string}|null}
 */
export function describeYou(state) {
  const name = state?.you?.name;
  if (!name) {
    return null;
  }
  const watchOnly = state.you.role === ROLE.view;
  return {
    text: watchOnly ? `${name} · watch only` : name,
    title: `Connected with ${name}'s own token, from the capture client's people file${watchOnly ? ': it may watch, not control' : ''}.`,
  };
}
