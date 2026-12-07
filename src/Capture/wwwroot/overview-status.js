// What the overview says about one PC: which of its streams it shows, and its tile's words: the
// headline (recording, paused and why, not recording; or why there is no connection), the
// details (streaming, viewers, free space), what is kept private, and the problems. Worked out
// from the PC's state, its last answer to GET /health and how the connection stands; nothing here
// touches the page, so it can be tested without one.

import { cameraProblems } from './cameras.js';
import { formatBytes, formatDuration, sentence } from './format.js';
import { DEVICE_STATUS, PAUSE_REASON_LABEL, PAUSED, REDACTION_AUDIO, REDACTION_KIND_LABEL, SOURCE_KIND, STOPPED } from './protocol.js';

/** Less free space than this is a problem, as GET /health says (HealthEndpoint.LowFreeSpace): recording stops at 500 MB. */
export const LOW_FREE_SPACE = 1024 * 1024 * 1024;

/** A finished recording waiting this long to be moved off the PC (--copy-to) is a problem, as GET /health says (HealthEndpoint.StuckOffload). */
export const STUCK_OFFLOAD_SECONDS = 3600;

/**
 * The stream a PC's tile shows: the region or window captured, or the whole desktop, when that is
 * what the PC offers; otherwise its primary screen, or the screen furthest left; the camera only
 * when there is nothing else. Null when it offers none.
 * @param {object|null} state the PC's last state
 */
export function chooseStream(state) {
  const sources = state?.sources ?? [];
  const screens = sources.filter((source) => source.kind !== SOURCE_KIND.camera);
  const whole = screens.find((source) => source.kind !== SOURCE_KIND.screen);
  if (whole) {
    return whole;
  }
  const primary = screens.find((source) => source.primary);
  if (primary) {
    return primary;
  }
  const leftmost = [...screens].sort((a, b) => a.left - b.left || a.top - b.top)[0];
  return leftmost ?? sources[0] ?? null;
}

/**
 * What the overview knows about one PC, as describePc needs it.
 * @typedef {object} PcFacts
 * @property {string|null} [blocked]  why this page cannot connect to the PC at all (see connectionBlocked)
 * @property {string} phase           where the connection stands (connectionPhase in connection-status.js)
 * @property {{kind: string, text: string}|null} [problem] why there is no connection: kind 'refused'
 *   (turned away with a reason: the token, too many clients), 'not-allowed' (the PC answers, but
 *   not to pages from this origin), 'unreachable', or 'lost' (it was connected); text says more
 * @property {number} [retrySeconds]  how long until the next attempt, while one is waiting
 * @property {string} [origin]        this page's origin, for --allow-origin
 * @property {object|null} [state]    the PC's last state
 * @property {object|null} [health]   its last answer to GET /health, if the page could read one
 * @property {boolean} [picture]      a picture of the stream shown is on the tile
 */

/**
 * The words on one PC's tile.
 * @param {PcFacts} f
 * @returns {{status: string, headline: string, recording: boolean, details: string[], privacy: string[], problems: string[], wait: string}}
 *   status: 'recording', 'paused' or 'stopped' (the recording's state) once the PC has said; before
 *   that 'connecting', 'offline', 'not-allowed', 'refused' or 'blocked'. recording: whether to show
 *   the red dot. wait: what the picture area says while it has no picture to show ('' when it has).
 */
export function describePc(f) {
  const nothing = { recording: false, details: [], privacy: [], problems: [] };
  const retry = f.retrySeconds ? ` Trying again in ${f.retrySeconds} s…` : '';

  if (f.blocked) {
    return { ...nothing, status: 'blocked', headline: 'Cannot connect from this page', wait: f.blocked };
  }
  if (f.problem?.kind === 'refused') {
    return { ...nothing, status: 'refused', headline: 'Turned away', wait: `${sentence(f.problem.text)} Check the token, then press Try again.` };
  }
  if (f.phase === 'retrying' || f.phase === 'disconnected') {
    if (f.problem?.kind === 'not-allowed') {
      return {
        ...nothing,
        status: 'not-allowed',
        headline: 'Does not accept this page',
        wait: `This PC answers, but does not let pages from ${f.origin} connect. Start its capture client with --allow-origin ${f.origin}.${retry}`,
      };
    }
    const lost = f.problem?.kind === 'lost';
    return {
      ...nothing,
      status: 'offline',
      headline: lost ? 'Connection lost' : 'Cannot be reached',
      wait: lost
        ? `${sentence(f.problem.text)}.${retry}`
        : `Check that the PC is on and its capture client is running, listening beyond itself (--bind), and allowed through its firewall.${retry}`,
    };
  }
  if (!f.state) {
    return { ...nothing, status: 'connecting', headline: 'Connecting…', wait: 'Connecting…' };
  }

  const state = f.state;
  const recording = state.recording;
  const length = formatDuration(recording.seconds * 1000);
  const headline = recording.state === STOPPED ? 'Not recording'
    : recording.state === PAUSED ? `Paused · ${PAUSE_REASON_LABEL[recording.pauseReason] ?? 'Manual'} · ${length}`
      : `Recording · ${length}`;

  return {
    status: recording.state,
    headline,
    recording: recording.state !== STOPPED && recording.state !== PAUSED,
    details: describeDetails(state, f.health),
    privacy: describePrivacy(state),
    problems: describeProblems(state, f.health),
    // While streaming is paused, that is said over the last picture.
    wait: f.picture && state.streaming.state !== STOPPED && state.streaming.state !== PAUSED ? '' : describeNoPicture(state),
  };
}

/** What the picture area says while there is no picture. */
function describeNoPicture(state) {
  if (state.streaming.state === STOPPED) {
    return 'Streaming is stopped on this PC, so there is no picture.';
  }
  if (state.streaming.state === PAUSED) {
    return 'Streaming is paused on this PC.';
  }
  const shown = chooseStream(state);
  if (!shown) {
    return 'This PC offers no screens right now.';
  }
  return shown.problem ? sentence(shown.problem) : 'Waiting for a picture…';
}

/** Streaming, who else is connected, the free space, files waiting to be moved off the PC. */
function describeDetails(state, health) {
  const details = [];
  const streaming = state.streaming.state === STOPPED ? 'Streaming is stopped'
    : state.streaming.state === PAUSED ? 'Streaming is paused' : 'Streaming';
  const shown = chooseStream(state);
  details.push(shown && state.sources.length > 1 ? `${streaming} · showing ${shown.name}` : streaming);

  // This page is one of the clients.
  const others = Math.max(0, (state.streaming.clients ?? 1) - 1);
  details.push(others === 0 ? 'No other viewer' : `${others} other viewer${others === 1 ? '' : 's'} connected`);

  if (typeof health?.freeBytes === 'number') {
    details.push(`${formatBytes(health.freeBytes)} free`);
  }
  const waiting = health?.offload?.waiting ?? 0;
  if (waiting > 0) {
    details.push(`${waiting} finished recording${waiting === 1 ? '' : 's'} waiting for ${health.offload.destination}`);
  }
  return details;
}

/** What is kept out of the capture now, besides pausing the recording. */
function describePrivacy(state) {
  const privacy = state.privacy;
  if (!privacy) {
    return [];
  }
  const lines = [];
  const reason = (value) => PAUSE_REASON_LABEL[value] ?? sentence(String(value));

  const redactions = privacy.redactions ?? [];
  if (redactions.length > 0) {
    const kinds = [...new Set(redactions.map((redaction) => REDACTION_KIND_LABEL[redaction.kind] ?? redaction.kind))];
    lines.push(`${redactions.length} redaction${redactions.length === 1 ? '' : 's'} (${kinds.join(', ')})`);
  }
  for (const paused of privacy.screens ?? []) {
    lines.push(`Screen ${paused.screen} paused (${reason(paused.reason)})`);
  }
  for (const [name, value] of [['Camera', privacy.camera], ['Microphones', privacy.microphone], ['Speakers', privacy.speakers]]) {
    if (value) {
      lines.push(`${name} paused (${reason(value)})`);
    }
  }
  if (privacy.audio === REDACTION_AUDIO.mute) {
    lines.push('Sound muted by a redaction');
  } else if (privacy.audio === REDACTION_AUDIO.garble) {
    lines.push('Sound garbled by a redaction');
  }
  return lines;
}

/** What is wrong, in words: as GET /health counts it (HealthEndpoint.Health), with the streams' names. */
function describeProblems(state, health) {
  const problems = [];
  if (state.recording.problem) {
    problems.push(`Recording stopped: ${state.recording.problem}`);
  }
  for (const source of state.sources) {
    if (source.problem) {
      problems.push(`${source.name}: ${source.problem}`);
    }
  }
  problems.push(...cameraProblems(state));
  for (const device of state.audio?.devices ?? []) {
    if (device.selected && device.status === DEVICE_STATUS.unavailable) {
      problems.push(`${device.name}: ${device.problem ?? 'unavailable'}`);
    }
  }
  if (typeof health?.freeBytes === 'number' && health.freeBytes < LOW_FREE_SPACE) {
    problems.push(`Only ${formatBytes(health.freeBytes)} free where the recordings go`);
  }
  const offload = health?.offload;
  if (offload && offload.waiting > 0 && offload.oldestWaitSeconds >= STUCK_OFFLOAD_SECONDS) {
    const done = offload.mode === 'copy' ? 'copied' : 'moved';
    problems.push(`${offload.waiting} finished recording${offload.waiting === 1 ? '' : 's'} not yet ${done} to ${offload.destination}${offload.lastError ? `: ${offload.lastError}` : ''}`);
  }
  return problems;
}
