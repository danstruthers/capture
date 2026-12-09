// A state from the capture client: what it says it is doing. Applying one takes five steps, each
// its own function: choosing this window's own video method where the capture client's will not
// do here, logging what changed, settling this window's requests, forgetting choices about
// streams that are gone, and stopping media that is no longer wanted. The page is then drawn from
// the new state.

import { refreshRecordings } from './controls.js';
import { camerasOf, describeCameraChanges } from './cameras.js';
import { receivesH264, vp8InsteadOf } from './codecs.js';
import { describeAudioSelection, sameMembers } from './devices.js';
import { log } from './dom.js';
import { LAYOUT, NO_CAMERA, offeredModes, REDACTION_AUDIO, STOPPED, usesWebrtc, VIDEO_MODE, VIDEO_MODE_NAME } from './protocol.js';
import { ADDED_CAMERA } from './pending-requests.js';
import { describeSoundPrivacy } from './privacy.js';
import { invalidate } from './render-scheduler.js';
import { role } from './role.js';
import { closeSocketMedia } from './socket-media.js';
import { clearWebrtcFailure } from './webrtc.js';
import { closeWindow, deselected, ownVideoMode, popouts, setOwnVideoMode, videoMode } from './watch.js';

/** How the log says a video method. */
const VIDEO_METHOD = Object.freeze({
  [VIDEO_MODE.h264]: 'H.264 over WebRTC',
  [VIDEO_MODE.vp8]: 'VP8 over WebRTC',
  [VIDEO_MODE.jpeg]: 'JPEG pictures over the WebSocket',
});

/** Brings the page in line with what the capture client says it is doing. */
export function applyState(s, state) {
  const previous = s.state;
  s.state = state;

  chooseOwnVideoMode(state);
  logChanges(previous, state);
  settleRequests(s, previous, state);
  if (sourcesChanged(previous, state)) {
    forgetGoneSources(state);
  }
  stopUnwantedMedia(s, state);
  refreshRecordings(s);

  document.title = role.titleFor(state) ?? document.title;
  invalidate();
}

function sourcesChanged(previous, state) {
  return !previous || previous.sources.map((source) => source.id).join(',') !== state.sources.map((source) => source.id).join(',');
}

/** Says in the log what the new state changes (all of it, for the first state). */
function logChanges(previous, state) {
  const streaming = state.streaming.state;
  const mode = videoMode(state);

  if (!previous || previous.version !== state.version) {
    log(`Capture client ${state.version}`);
  }
  if (!previous || previous.streaming.state !== streaming) {
    log(`Streaming is ${streaming}`);
  }
  if (!previous || videoMode(previous) !== mode) {
    // What this window uses: the capture client's mode changing does not change a window that chose its own.
    log(`Video method: ${VIDEO_METHOD[mode] ?? mode}`);
  }
  if (sourcesChanged(previous, state)) {
    log(`Streams: ${state.sources.map((source) => `${source.name} (${source.videoWidth} × ${source.videoHeight})`).join(', ') || 'none'}`);
  }
  for (const stream of state.webRtc ?? []) {
    const before = previous?.webRtc?.find((other) => other.source === stream.source);
    if (before && before.reduced !== stream.reduced) {
      log(stream.reduced
        ? `${stream.source} is sent reduced for this network: ${stream.width} × ${stream.height}, ${stream.frameRate} fps, ${stream.bitrateKbps} kbit/s`
        : `${stream.source} is sent in full again`);
    }
  }
  if (previous && previous.layout !== state.layout) {
    log(`Layout: ${state.layout === LAYOUT.desktop ? 'the whole desktop as one stream' : 'each screen separately'}`);
  }
  if (previous && previous.recording.state !== state.recording.state) {
    log(`Recording is ${state.recording.state}${state.recording.files.length ? ` (${state.recording.files.join(', ')})` : ''}`);
  }
  if (state.recording.problem && state.recording.problem !== previous?.recording.problem) {
    log(`Recording stopped: ${state.recording.problem}`, 'error');
  }
  for (const source of state.sources) {
    const before = previous?.sources.find((candidate) => candidate.id === source.id);
    if ((source.problem ?? null) !== (before?.problem ?? null)) {
      log(source.problem ? `${source.name}: ${source.problem}` : `${source.name} is fine again`, source.problem ? 'error' : 'good');
    }
  }
  if (previous && previous.video.frameRate !== state.video.frameRate) {
    log(`Frame rate is ${state.video.frameRate} fps`);
  }
  if (previous && (previous.video.bitrateKbps ?? null) !== (state.video.bitrateKbps ?? null)) {
    log(`H.264 bit rate: ${state.video.bitrateKbps ? `${state.video.bitrateKbps} kbit/s for each stream` : 'worked out for each stream'}`);
  }
  if (previous && previous.video.jpegQuality !== state.video.jpegQuality) {
    log(`JPEG quality is ${state.video.jpegQuality}`);
  }
  if ((!previous || !sameMembers(previous.audio.selected, state.audio.selected)) && state.audio.enabled) {
    log(`Audio from: ${describeAudioSelection(state.audio)}`);
  }
  for (const line of describeCameraChanges(previous, state)) {
    log(line);
  }
  const redactions = state.privacy?.redactions.length ?? 0;
  if (previous && (previous.privacy?.redactions.length ?? 0) !== redactions) {
    log(redactions ? `Redactions: ${redactions}` : 'Nothing is redacted');
  }
  const audio = state.privacy?.audio ?? REDACTION_AUDIO.none;
  if ((previous?.privacy?.audio ?? REDACTION_AUDIO.none) !== audio) {
    log(describeSoundPrivacy(audio) ?? 'The sound is back', audio === REDACTION_AUDIO.none ? 'good' : 'error');
  }
}

/**
 * The audio devices and the cameras asked for are shown as asked until the state has them (or the
 * page has waited long enough); a refusal is forgotten once what it was about has changed.
 */
function settleRequests(s, previous, state) {
  const { audio, cameras } = s.requests;
  if (!previous || !sameMembers(previous.audio.selected, state.audio.selected)) {
    audio.forgetError(); // a refusal is about a selection that has since changed
  }
  audio.settle((ids) => sameMembers(ids, state.audio.selected));

  const before = camerasOf(previous).streams;
  for (const stream of camerasOf(state).streams) {
    const camera = cameras.of(stream.id);
    const selected = stream.selected ?? NO_CAMERA;
    if ((before.find((other) => other.id === stream.id)?.selected ?? NO_CAMERA) !== selected) {
      camera.forgetError(); // a refusal is about a camera that has since changed
    }
    camera.settle((value) => value === selected);
  }

  // A camera being added is there once some camera captures it.
  const adding = cameras.of(ADDED_CAMERA);
  if (before.length !== camerasOf(state).streams.length) {
    adding.forgetError(); // the cameras have changed since
  }
  adding.settle((device) => camerasOf(state).streams.some((stream) => stream.selected === device));
}

/** Forgets choices about streams that no longer exist, and closes their windows. */
function forgetGoneSources(state) {
  const exists = (id) => state.sources.some((source) => source.id === id);
  for (const id of [...deselected]) {
    if (!exists(id)) {
      deselected.delete(id);
    }
  }
  for (const [id, win] of [...popouts]) {
    if (!exists(id)) {
      popouts.delete(id);
      closeWindow(win);
    }
  }
}

/**
 * A window that follows the capture client's video method, in a browser that cannot play H.264,
 * takes VP8 for itself while the capture client sends H.264 (and offers VP8). A window's own
 * method that the capture client does not offer (VP8, where libvpx cannot be loaded) gives way:
 * to JPEG pictures in a browser that cannot play H.264, otherwise to the capture client's method.
 */
function chooseOwnVideoMode(state) {
  if (ownVideoMode !== null && !offeredModes(state).includes(ownVideoMode)) {
    const instead = receivesH264() === false ? VIDEO_MODE.jpeg : null;
    log(`The capture client does not offer ${VIDEO_MODE_NAME[ownVideoMode] ?? ownVideoMode}: ${instead ? 'showing JPEG pictures' : 'following its video method'} in this window instead.`, 'error');
    setOwnVideoMode(instead);
    return;
  }

  if (ownVideoMode === null && vp8InsteadOf(state)) {
    log('This browser cannot play H.264 over WebRTC: showing VP8 in this window instead.', 'error');
    setOwnVideoMode(VIDEO_MODE.vp8);
  }
}

/**
 * The WebRTC session is started and ended by the capture client's offer and close messages, not
 * by the state: a state can be older than an offer that follows it. Only a retry is no longer
 * wanted. The pictures over the socket stop with the state.
 */
function stopUnwantedMedia(s, state) {
  const streaming = state.streaming.state;
  const mode = videoMode(state);
  if (streaming === STOPPED || !usesWebrtc(mode)) {
    clearWebrtcFailure(s);
  }
  if (streaming === STOPPED || mode !== VIDEO_MODE.jpeg) {
    closeSocketMedia(s);
  }
}
