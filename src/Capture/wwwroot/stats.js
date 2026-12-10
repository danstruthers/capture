// Statistics: what one poll measures, whichever way the media come (the WebRTC connection's own
// statistics, or the pictures and sound counted as they arrived over the WebSocket). The panels
// that show them are in stats-panels.js. Nothing here touches the page, so it can be tested
// without one.

import { describeCodec, EMPTY } from './format.js';

/** The sound level meter falls by half at each poll, so that it dies away when no sound comes. */
const LEVEL_FALL_PER_POLL = 0.5;

/** The PCM sample rate assumed before the state gives one. */
const DEFAULT_SAMPLE_RATE = 8000;

/** Per-second rate of a counter, from the difference to the previous poll; <memory> keeps the counters between polls. */
export function rateOf(memory, key, value, timestamp) {
  const previous = memory[key];
  memory[key] = { value, timestamp };
  if (value === undefined || !previous || timestamp <= previous.timestamp) {
    return undefined;
  }
  return ((value - previous.value) * 1000) / (timestamp - previous.timestamp);
}

/**
 * The average of something since the previous poll: the change in its total over the change in its
 * count. Undefined at the first poll, or when nothing was counted in between.
 */
export function averageSinceLastPoll(memory, key, total, count) {
  const previous = memory[key];
  memory[key] = { total, count };
  if (total === undefined || count === undefined || !previous || count <= previous.count) {
    return undefined;
  }
  return (total - previous.total) / (count - previous.count);
}

/** Rounded to the given number of decimal places; an unknown value stays unknown. */
export function roundTo(value, places) {
  if (value === undefined) {
    return undefined;
  }
  const scale = 10 ** places;
  return Math.round(value * scale) / scale;
}

/** Seconds as whole milliseconds; an unknown value stays unknown. */
export function wholeMilliseconds(seconds) {
  return seconds === undefined ? undefined : Math.round(seconds * 1000);
}

/** "host 192.168.1.5:50000": an ICE candidate, for people. */
export function describeCandidate(candidate) {
  if (!candidate) {
    return '?';
  }
  const address = candidate.address ?? candidate.ip;
  return address ? `${candidate.candidateType} ${address}:${candidate.port}` : candidate.candidateType;
}

/**
 * Totals over the streams shown in this window (<shownIds>), for the Video panel; over the streams
 * that know each number. Null when none of them has statistics.
 */
export function summarizeVideo(perSource, shownIds) {
  const shown = shownIds.map((id) => perSource[id]).filter(Boolean);
  if (shown.length === 0) {
    return null;
  }
  const known = (key) => shown.map((stats) => stats[key]).filter((value) => value !== undefined);
  const total = (values) => values.reduce((sum, value) => sum + value, 0);
  const sum = (key) => {
    const values = known(key);
    return values.length === 0 ? undefined : total(values);
  };
  const frameRates = known('framesPerSecond');
  const jitters = known('jitterMs');
  return {
    streams: shown.length,
    codec: shown[0].codec,
    framesPerSecond: frameRates.length === 0 ? undefined : roundTo(total(frameRates) / frameRates.length, 1),
    bitsPerSecond: sum('bitsPerSecond'),
    framesDecoded: sum('framesDecoded'),
    framesDropped: sum('framesDropped'),
    keyFramesDecoded: sum('keyFramesDecoded'),
    keyFramesAsked: sum('keyFramesAsked'),
    packetsLost: sum('packetsLost'),
    jitterMs: jitters.length === 0 ? undefined : Math.max(...jitters),
  };
}

/**
 * How the streams shown in this window (<shownIds>) reach it over WebRTC, from the state's webRtc
 * (one entry per stream the capture client sends this window): what its network is reckoned to
 * take of them, and which of them it gets reduced for that network. Null when the state says
 * nothing (JPEG mode, no session, or the capture client runs without congestion control).
 */
export function summarizeDelivery(webRtc, shownIds) {
  if (!Array.isArray(webRtc)) {
    return null;
  }
  const shown = webRtc.filter((stream) => shownIds.includes(stream.source));
  if (shown.length === 0) {
    return null;
  }
  return {
    estimateBitsPerSecond: shown.reduce((sum, stream) => sum + stream.estimateKbps * 1000, 0),
    reduced: shown.filter((stream) => stream.reduced).map((stream) => stream.source),
    streams: shown.length,
  };
}

/** The Video panel's Network line: what the network takes, and "reduced" when the capture client sends less than it records. */
export function describeDelivery(delivery, formatBitRate) {
  if (!delivery) {
    return undefined;
  }
  const rate = formatBitRate(delivery.estimateBitsPerSecond);
  if (delivery.reduced.length === 0) {
    return `${rate}, full`;
  }
  return delivery.streams === 1 ? `${rate}, reduced` : `${rate}, ${delivery.reduced.length} of ${delivery.streams} reduced`;
}

/**
 * What one statistics poll found, whichever way the media came: each source of statistics below
 * (measureControlOnly, measureSocketMedia, measurePeer) fills one of these, and pollStats shows it.
 * A number not known yet is left out (a rate needs two polls), and its panel shows a dash.
 * @typedef {object} Measurements
 * @property {Object<string, StreamStats>} sources   by stream id
 * @property {AudioStats|null} audio
 * @property {number} level              the audio level, 0 to 1
 * @property {ConnectionStats} connection
 * @property {string} [state]            the WebRTC connection's state, when there is one
 *
 * @typedef {object} StreamStats
 * @property {number} [width]
 * @property {number} [height]
 * @property {number} [framesPerSecond]
 * @property {number} [bitsPerSecond]
 * @property {string} codec              'JPEG', or the WebRTC codec ('H.264 Constrained Baseline')
 * @property {number} [framesDecoded]    pictures shown
 * @property {number} [framesDropped]
 * @property {number} [framesReceived]   JPEG only: pictures that arrived (some replaced before they were shown)
 * @property {number} [keyFramesDecoded] WebRTC only
 * @property {number} [keyFramesAsked]   WebRTC only: the key frames the browser asked for (PLI and FIR), after losing packets
 * @property {number} [packetsReceived]  WebRTC only
 * @property {number} [packetsLost]      WebRTC only
 * @property {number} [jitterMs]         WebRTC only
 *
 * @typedef {object} AudioStats
 * @property {string} codec
 * @property {number} [bitsPerSecond]
 * @property {number} [packetsReceived]  PCM blocks in JPEG mode, RTP packets in WebRTC
 * @property {number} [packetsLost]      WebRTC only
 * @property {number} [bufferedSeconds]  how long sound waits before it is played, now: in JPEG mode the
 *                                       PCM queued, in WebRTC the jitter buffer's delay since the last poll
 * @property {number} [totalSamplesReceived]
 * @property {string|null} [contextState] JPEG only: the Web Audio context's state ('running', 'suspended')
 * @property {number} [jitterMs]         WebRTC only
 * @property {number} [audioLevel]       WebRTC only: 0 to 1
 *
 * @typedef {object} ConnectionStats
 * @property {string} transport
 * @property {string} [route]
 * @property {number} [roundTripSeconds]
 * @property {number} [bytesReceived]
 * @property {number} [connectedAt]      performance.now() when the connection came up
 */

/**
 * Nothing is streaming to this window: there is only the WebSocket, for control.
 * @returns {Measurements}
 */
export function measureControlOnly(s) {
  return {
    sources: {},
    audio: null,
    level: 0,
    connection: { transport: s.socketOpened ? 'WebSocket (control only)' : EMPTY, bytesReceived: s.bytesReceived, connectedAt: s.openedAt },
  };
}

/**
 * JPEG mode: the pictures and PCM audio counted as they arrived over the WebSocket.
 * @returns {Measurements}
 */
export function measureSocketMedia(s) {
  const now = performance.now();
  const sources = {};
  for (const [id, counters] of s.media.pictures) {
    sources[id] = {
      width: counters.width,
      height: counters.height,
      framesPerSecond: roundTo(rateOf(s.rateMemory, `pictures:${id}`, counters.shown, now), 1),
      bitsPerSecond: roundTo(rateOf(s.rateMemory, `pictureBits:${id}`, counters.bytes * 8, now), 0),
      codec: 'JPEG',
      framesDecoded: counters.shown,
      framesDropped: counters.skipped,
      framesReceived: counters.received,
    };
  }

  const { pcm, pcmCounters } = s.media;
  const audioBits = rateOf(s.rateMemory, 'audioBits', pcmCounters.bytes * 8, now);
  const audio = pcmCounters.blocks === 0 ? null : {
    codec: `PCM 16-bit, ${(s.state?.audio.sampleRate ?? DEFAULT_SAMPLE_RATE) / 1000} kHz`,
    bitsPerSecond: roundTo(audioBits, 0),
    packetsReceived: pcmCounters.blocks,
    totalSamplesReceived: pcmCounters.samples,
    bufferedSeconds: roundTo(pcm?.buffered, 4),
    contextState: pcm?.context.state ?? null,
  };

  const level = pcmCounters.level;
  pcmCounters.level *= LEVEL_FALL_PER_POLL; // dies away unless new audio raises it

  return {
    sources,
    audio,
    level,
    connection: { transport: 'WebSocket', route: s.url, bytesReceived: s.bytesReceived, connectedAt: s.openedAt },
  };
}

/**
 * H.264 and VP8 mode: the WebRTC connection's own statistics, with the sound's only for a window that
 * plays it (<playsAudio>). Null if the connection goes away meanwhile.
 * @returns {Promise<Measurements|null>}
 */
export async function measurePeer(s, playsAudio) {
  const peer = s.rtc.peer;
  let report;
  try {
    report = await peer.getStats();
  } catch {
    return null;
  }
  if (s.rtc.peer !== peer) {
    return null;
  }

  const stats = new Map();
  const videos = [];
  let audio;
  let pair;
  report.forEach((stat) => {
    stats.set(stat.id, stat);
    if (stat.type === 'inbound-rtp' && stat.kind === 'video') {
      videos.push(stat);
    } else if (stat.type === 'inbound-rtp' && stat.kind === 'audio') {
      audio = stat;
    }
  });
  report.forEach((stat) => {
    if (stat.type === 'transport' && stat.selectedCandidatePairId) {
      pair = stats.get(stat.selectedCandidatePairId);
    } else if (!pair && stat.type === 'candidate-pair' && stat.selected) {
      pair = stat; // Firefox marks the pair directly
    }
  });

  const sources = {};
  for (const video of videos) {
    const id = s.rtc.trackToSource.get(video.trackIdentifier);
    if (!id) {
      continue;
    }
    sources[id] = {
      width: video.frameWidth,
      height: video.frameHeight,
      framesPerSecond: video.framesPerSecond,
      bitsPerSecond: roundTo(rateOf(s.rateMemory, `video:${id}`, video.bytesReceived * 8, video.timestamp), 0),
      codec: describeCodec(stats.get(video.codecId)),
      framesDecoded: video.framesDecoded,
      framesDropped: video.framesDropped,
      keyFramesDecoded: video.keyFramesDecoded,
      keyFramesAsked: video.pliCount === undefined && video.firCount === undefined ? undefined : (video.pliCount ?? 0) + (video.firCount ?? 0),
      packetsReceived: video.packetsReceived,
      packetsLost: video.packetsLost,
      jitterMs: wholeMilliseconds(video.jitter),
    };
  }

  let audioStats = null;
  if (audio && playsAudio) {
    audioStats = {
      codec: describeCodec(stats.get(audio.codecId)),
      bitsPerSecond: roundTo(rateOf(s.rateMemory, 'audio', audio.bytesReceived * 8, audio.timestamp), 0),
      packetsReceived: audio.packetsReceived,
      packetsLost: audio.packetsLost,
      // The jitter buffer's delay since the last poll, not over the connection's life: like the
      // PCM queue in JPEG mode, it says how things are now.
      bufferedSeconds: roundTo(averageSinceLastPoll(s.rateMemory, 'audioDelay', audio.jitterBufferDelay, audio.jitterBufferEmittedCount), 4),
      totalSamplesReceived: audio.totalSamplesReceived,
      jitterMs: wholeMilliseconds(audio.jitter),
      audioLevel: audio.audioLevel,
    };
  }

  return {
    state: peer.connectionState,
    sources,
    audio: audioStats,
    level: audioStats?.audioLevel ?? 0,
    connection: {
      transport: `WebRTC (${peer.connectionState})`,
      route: pair ? `${describeCandidate(stats.get(pair.localCandidateId))} → ${describeCandidate(stats.get(pair.remoteCandidateId))}` : undefined,
      roundTripSeconds: pair?.currentRoundTripTime,
      bytesReceived: pair?.bytesReceived,
      connectedAt: s.rtc.connectedAt,
    },
  };
}
