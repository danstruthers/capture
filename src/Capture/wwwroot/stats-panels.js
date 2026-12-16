// The statistics panels (Video, Audio, Connection), the line over each tile and the sound level
// meter: polled every second (pollStats) from what stats.js measures, and kept as a snapshot for
// the browser console and the end-to-end test.

import { el } from './dom.js';
import { EMPTY, formatBitRate, formatBytes, formatCount, formatDuration, formatFrameRate, formatMilliseconds } from './format.js';
import { role } from './role.js';
import { session } from './session.js';
import { socketMediaFlows } from './socket-media.js';
import { describeDelivery, measureControlOnly, measurePeer, measureSocketMedia, summarizeDelivery, summarizeVideo } from './stats.js';
import { tiles } from './tiles.js';
import { popouts, videoMode } from './watch.js';

const STAT_FIELDS = {
  video: ['Streams', 'Codec', 'Frame rate', 'Bit rate', 'Frames shown', 'Frames dropped', 'Key frames', 'Key frames asked', 'Packets lost', 'Jitter', 'Network'],
  audio: ['Codec', 'Bit rate', 'Packets received', 'Packets lost', 'Buffered'],
  connection: ['Transport', 'Route', 'Round trip', 'Received', 'Connected for'],
};

/** Value cells of the statistics panels, by panel and label. */
const statCells = {};

/**
 * What the last statistics poll found. The panels show it, and the end-to-end test
 * (tests/EndToEnd.ps1) reads it through window.captureViewer.stats, so these names are a contract.
 * @typedef {object} StatsSnapshot
 * @property {string} state              'connecting', 'connected', or the WebRTC connection's state
 * @property {string|null} mode          the video mode
 * @property {string|null} streaming     the streaming state
 * @property {string|null} recording     the recording state
 * @property {string|null} layout
 * @property {number|null} webrtcSession the number of the WebRTC session this window has, if any
 * @property {string[]} tiles            the streams shown in this window
 * @property {string[]} popouts          the streams in windows of their own
 * @property {Object<string, number>} zoom   each tile's zoom, by stream id
 * @property {Object<string, import('./stats.js').StreamStats>} sources   by stream id
 * @property {object|null} video         totals over this window's tiles: streams, codec, framesPerSecond, bitsPerSecond, framesDecoded, ...
 * @property {object|null} delivery      over WebRTC, how this window's tiles reach it: estimateBitsPerSecond, reduced (the ids of those
 *                                       sent reduced for its network), streams; null otherwise (summarizeDelivery)
 * @property {import('./stats.js').AudioStats|null} audio     null in a pop-out
 */

export function buildStatPanels() {
  for (const [panel, labels] of Object.entries(STAT_FIELDS)) {
    statCells[panel] = {};
    for (const label of labels) {
      const term = document.createElement('dt');
      term.textContent = label;
      const value = document.createElement('dd');
      value.textContent = EMPTY;
      el.stats[panel].append(term, value);
      statCells[panel][label] = value;
    }
  }
}

function showStats(panel, values) {
  for (const label of STAT_FIELDS[panel]) {
    const text = values?.[label] ?? EMPTY;
    const cell = statCells[panel][label];
    if (cell.textContent !== text) {
      cell.textContent = text;
    }
  }
}

export function clearStats() {
  for (const panel of Object.keys(STAT_FIELDS)) {
    showStats(panel, null);
  }
  el.level.value = 0;
}

function showVideoSummary(video, delivery) {
  showStats('video', video && {
    'Network': describeDelivery(delivery, formatBitRate) ?? EMPTY,
    'Streams': String(video.streams),
    'Codec': video.codec,
    'Frame rate': formatFrameRate(video.framesPerSecond),
    'Bit rate': formatBitRate(video.bitsPerSecond),
    'Frames shown': formatCount(video.framesDecoded),
    'Frames dropped': formatCount(video.framesDropped),
    'Key frames': formatCount(video.keyFramesDecoded),
    'Key frames asked': formatCount(video.keyFramesAsked),
    'Packets lost': formatCount(video.packetsLost),
    'Jitter': video.jitterMs === undefined ? EMPTY : `${video.jitterMs} ms`,
  });
}

function showTileInfo(perSource, delivery) {
  for (const [id, tile] of tiles) {
    const stats = perSource[id];
    const reduced = delivery?.reduced.includes(id) ? ' · reduced for this network' : '';
    const vp8 = stats?.codec === 'VP8' ? ' · VP8' : ''; // H.264 goes without saying
    tile.setInfo(stats?.width
      ? `${stats.width} × ${stats.height} · ${formatFrameRate(stats.framesPerSecond)} · ${formatBitRate(stats.bitsPerSecond)}${vp8}${reduced}`
      : '');
  }
}

function showAudioStats(audio) {
  showStats('audio', audio && {
    'Codec': audio.codec,
    'Bit rate': formatBitRate(audio.bitsPerSecond),
    'Packets received': formatCount(audio.packetsReceived),
    'Packets lost': formatCount(audio.packetsLost),
    'Buffered': formatMilliseconds(audio.bufferedSeconds),
  });
}

function showConnectionStats(connection) {
  showStats('connection', {
    'Transport': connection.transport,
    'Route': connection.route ?? EMPTY,
    'Round trip': formatMilliseconds(connection.roundTripSeconds),
    'Received': formatBytes(connection.bytesReceived),
    'Connected for': connection.connectedAt ? formatDuration(performance.now() - connection.connectedAt) : EMPTY,
  });
}

/** Measures what the session receives, shows it, and keeps it as the session's snapshot. */
export async function pollStats(s) {
  if (session !== s || s.polling) {
    return; // a newer connection, or the last poll is still waiting for the browser's statistics
  }

  s.polling = true;
  try {
    const found = socketMediaFlows(s) ? measureSocketMedia(s) : s.rtc.peer ? await measurePeer(s, role.playsAudio) : measureControlOnly(s);
    if (session !== s || !found) {
      return; // a newer connection, or the WebRTC connection went away while it was asked
    }

    // Read after the wait for the statistics, so that the snapshot describes one moment.
    const state = s.state;

    const video = summarizeVideo(found.sources, [...tiles.keys()]);
    const delivery = found.state ? summarizeDelivery(state?.webRtc, [...tiles.keys()]) : null;
    showVideoSummary(video, delivery);
    showTileInfo(found.sources, delivery);
    showAudioStats(found.audio);
    el.level.value = found.level;
    showConnectionStats(found.connection);

    /** @type {StatsSnapshot} */
    s.snapshot = {
      state: found.state ?? (s.socketOpened ? 'connected' : 'connecting'),
      mode: videoMode(state),
      streaming: state?.streaming.state ?? null,
      recording: state?.recording.state ?? null,
      layout: state?.layout ?? null,
      webrtcSession: s.rtc.session || null,
      tiles: [...tiles.keys()],
      popouts: [...popouts.keys()],
      zoom: Object.fromEntries([...tiles].map(([id, tile]) => [id, Math.round(tile.zoom.scale * 100) / 100])),
      sources: found.sources,
      video,
      delivery,
      audio: found.audio,
    };
  } finally {
    s.polling = false;
  }
}
