// Which video this browser can play over WebRTC, and what a window does about it: a browser that
// cannot play H.264 gets VP8 instead, when the capture client offers it, rather than falling back
// to JPEG pictures, which stay the fallback for when WebRTC itself does not work. The browser says
// what it can receive (RTCRtpReceiver.getCapabilities); one that does not say shows it in its
// answer to an H.264 offer, which turns H.264 down. Nothing here touches the page, so it can be
// tested without one.

import { offeredModes, VIDEO_MODE } from './protocol.js';

/**
 * Whether this browser can receive H.264 over WebRTC, as its receive capabilities for video say
 * (RTCRtpReceiver.getCapabilities('video') unless given): true or false; null when it does not say
 * (no WebRTC, or a browser without the call).
 */
export function receivesH264(capabilities = browserCapabilities()) {
  if (!Array.isArray(capabilities?.codecs)) {
    return null;
  }
  return capabilities.codecs.some((codec) => codec.mimeType?.toLowerCase() === 'video/h264');
}

function browserCapabilities() {
  try {
    return globalThis.RTCRtpReceiver?.getCapabilities?.('video') ?? null;
  } catch {
    return null;
  }
}

/**
 * The video codecs an SDP description takes, in lower case, each once: those of the rtpmap lines
 * of its video sections, leaving out a section turned down (port 0) and, if <skip> is given, those
 * of that direction (the section a page that talks back sends its camera on is no video it watches).
 */
export function videoCodecs(sdp, skip = null) {
  const codecs = new Set();
  const sections = [];
  let section = null;
  for (const line of (sdp ?? '').split(/\r?\n/)) {
    if (line.startsWith('m=')) {
      const [, port] = line.split(' ');
      section = { taken: line.startsWith('m=video') && port !== '0', direction: 'sendrecv', names: [] };
      sections.push(section);
    } else if (section && /^a=(sendrecv|sendonly|recvonly|inactive)$/.test(line.trim())) {
      section.direction = line.trim().slice(2);
    } else if (section && line.startsWith('a=rtpmap:')) {
      const name = line.split(' ')[1]?.split('/')[0];
      if (name) {
        section.names.push(name.toLowerCase());
      }
    }
  }
  for (const { taken, direction, names } of sections) {
    if (taken && direction !== skip) {
      names.forEach((name) => codecs.add(name));
    }
  }
  return [...codecs];
}

/**
 * Whether an answer to an offer of H.264 turned H.264 down: the browser cannot play it. The camera
 * of a page that talks back (a section the capture client only receives on) does not count.
 */
export function answerRefusesH264(offerSdp, answerSdp) {
  return videoCodecs(offerSdp, 'recvonly').includes(VIDEO_MODE.h264) && !videoCodecs(answerSdp, 'sendonly').includes(VIDEO_MODE.h264);
}


/**
 * The video mode a window that follows the capture client's should take for itself instead, given
 * the capture client's state and whether this browser plays H.264 (receivesH264 unless given): VP8
 * when the capture client sends H.264, this browser cannot play it, and VP8 is offered; null
 * (none: follow the capture client) otherwise.
 */
export function vp8InsteadOf(state, h264 = receivesH264()) {
  return state?.video?.mode === VIDEO_MODE.h264 && h264 === false && offeredModes(state).includes(VIDEO_MODE.vp8) ? VIDEO_MODE.vp8 : null;
}
