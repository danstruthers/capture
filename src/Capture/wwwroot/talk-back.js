// Talking back: the person watching sends their microphone and camera to the person at the
// capture PC, who hears and sees them. Nothing they send is sent to anyone else, nor recorded, as
// long as the capture client can play their sound on a playback device it does not record; when
// it cannot, the state says so ("talkBack": {"recordedOn": device}) and talkBackRecording tells them.
// The page asks for it in its select message ("talkBack"); the capture client then offers a new
// WebRTC session whose audio section receives as well as sends, and with a section after the
// screens' that only receives, for the camera. The page answers that offer sending its tracks on
// those sections. What is here decides whether the page can, which sections take what, and what to
// ask the browser and the capture client for; nothing here touches the page, so it can be tested
// without one (talk-back-panel.js does the rest).

import { VIDEO_MODE } from './protocol.js';

/**
 * Why this page cannot talk back now, or null if it can. <page> says what it has:
 * secure (window.isSecureContext: HTTPS, or http://localhost), getUserMedia (the browser can give
 * it a camera and microphone), replaceTrack (WebRTC that can send them), mode (how this window gets
 * its video), connected (to a capture client that streams). The first reason that holds is given.
 */
export function talkBackUnavailable({ secure, getUserMedia, replaceTrack, mode, connected }) {
  if (!secure) {
    return 'Talking back needs this page over HTTPS, or at http://localhost on the capture PC: browsers give a page the camera and microphone only then.';
  }
  if (!getUserMedia) {
    return 'This browser cannot give the page a camera or microphone.';
  }
  if (!replaceTrack) {
    return 'This browser has no WebRTC to send your camera and microphone with.';
  }
  if (!connected) {
    return 'Connect to a capture client that is streaming to talk back.';
  }
  if (mode === VIDEO_MODE.jpeg) {
    return 'Talking back needs WebRTC: this window shows JPEG pictures. Choose H.264 or VP8 as the video method.';
  }
  return null;
}

/**
 * The sections of the capture client's offer that take what the page sends: the microphone on the
 * audio section, if the capture client receives on it, and the camera on a video section it only
 * receives on. Each with its mid and the direction the page's transceiver takes to answer it:
 * "sendrecv" for sound that goes both ways, "sendonly" otherwise. Null for one there is none of
 * (the page does not talk back, or the capture client is older than talking back).
 */
export function talkBackSections(sdp) {
  const sections = [];
  let section = null;
  for (const line of (sdp ?? '').split(/\r?\n/)) {
    if (line.startsWith('m=')) {
      const [kind, port] = line.slice(2).split(' ');
      section = { kind, open: port !== '0', mid: null, direction: 'sendrecv' };
      sections.push(section);
    } else if (section && line.startsWith('a=mid:')) {
      section.mid = line.slice('a=mid:'.length).trim();
    } else if (section && /^a=(sendrecv|sendonly|recvonly|inactive)$/.test(line.trim())) {
      section.direction = line.trim().slice(2);
    }
  }

  // The directions are the capture client's: it receives on recvonly and sendrecv sections.
  const receiving = sections.filter((s) => s.open && s.mid !== null && (s.direction === 'recvonly' || s.direction === 'sendrecv'));
  const audio = receiving.find((s) => s.kind === 'audio');
  const video = receiving.find((s) => s.kind === 'video' && s.direction === 'recvonly');
  return {
    microphone: audio ? { mid: audio.mid, direction: audio.direction === 'sendrecv' ? 'sendrecv' : 'sendonly' } : null,
    camera: video ? { mid: video.mid, direction: 'sendonly' } : null,
  };
}

/** What the page sends (<sending>: {audio, video}) that the offer has no section for: 'microphone', 'camera'. */
export function notTaken(sections, sending) {
  const missing = [];
  if (sending.audio && !sections.microphone) {
    missing.push('microphone');
  }
  if (sending.video && !sections.camera) {
    missing.push('camera');
  }
  return missing;
}

/**
 * What to ask the browser for (getUserMedia), in turn until one is given: the microphone and the
 * camera, then the microphone alone, then the camera alone (a PC without a camera, or one another
 * program has). The sound with echo cancellation, as the person at the capture PC may be heard
 * through its speakers; the picture small, as it is shown in a window at the PC.
 */
export function mediaAttempts() {
  const audio = { echoCancellation: true, noiseSuppression: true, autoGainControl: true };
  const video = { width: { ideal: 640 }, height: { ideal: 480 }, frameRate: { ideal: 15, max: 30 } };
  return [{ audio, video }, { audio, video: false }, { audio: false, video }];
}

/**
 * Shows the picture the page sends in the preview <video> as it is sent (<stream>), or nothing
 * (null). A video given a stream shows only its first picture until it plays; muted, the browser
 * lets it play, and if it will not, the preview just stays still.
 */
export function showPreview(video, stream) {
  video.srcObject = stream;
  if (stream) {
    video.play().catch(() => {});
  }
}

/**
 * What the page says of what it asked the browser for and could not have (<sending>: {audio,
 * video}, what it got; <failure>, why the first attempt, for both, failed): '' when it got both or
 * nothing failed. A camera another program has, such as the capture client on the same PC, cannot
 * be had (NotReadableError).
 */
export function talkBackShortfall(sending, failure) {
  if (!failure || (sending.audio && sending.video)) {
    return '';
  }
  const missing = sending.video ? 'microphone' : 'camera';
  const busy = failure.name === 'NotReadableError' ? ': another program may have it, such as the capture client on this PC' : '';
  return `Your ${missing} could not be used (${failure.message || failure.name})${busy}.`;
}

/** The select message's "talkBack" for what the page sends (<sending>: {audio, video}), or null when it sends nothing. */
export function talkBackField(sending) {
  return sending && (sending.audio || sending.video) ? { audio: Boolean(sending.audio), video: Boolean(sending.video) } : null;
}

/**
 * What the page says of whether what the person talking back sends is recorded: nothing is, unless
 * the state names the playback device the capture PC plays callers on as recorded (<recordedOn>,
 * the state's talkBack.recordedOn), as it is when every playback device is.
 */
export function talkBackRecording(recordedOn) {
  return recordedOn
    ? `Your sound is recorded, and heard by other viewers: the capture PC plays it on ${recordedOn}, which it records. Your picture is not.`
    : 'Nothing you send is recorded.';
}
