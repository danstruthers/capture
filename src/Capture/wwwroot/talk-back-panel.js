// The Talk back panel: asking the browser for the camera and microphone, telling the capture
// client (select's "talkBack"), sending them on each WebRTC session it offers (attachTalkBack,
// from acceptOffer), stopping, and saying why this page cannot when it cannot. The rules are in
// talk-back.js.

import { el, log } from './dom.js';
import { STOPPED } from './protocol.js';
import { invalidate } from './render-scheduler.js';
import { session } from './session.js';
import { mediaAttempts, notTaken, showPreview, talkBackField, talkBackRecording, talkBackSections, talkBackShortfall, talkBackUnavailable } from './talk-back.js';
import { resendSelection, videoMode } from './watch.js';

/** How long the capture client gets to offer a session that takes what this page sends, before the page says it has not. */
const TAKE_WAIT_MS = 6000;

/**
 * What this window sends back while it talks back: the browser's stream, whether it has sound and
 * a picture, and whether the capture client has offered a session that takes them; null otherwise.
 */
let talking = null;

/** Whether the browser is being asked for the camera and microphone. */
let starting = false;

/** Why the last start failed, for the panel; null when it did not. */
let problem = null;

/** The select message's "talkBack": what this window sends back, or null. */
export function selectionTalkBack() {
  return talkBackField(talking);
}

/** Why this window cannot talk back now, or null. */
function unavailable() {
  const s = session;
  return talkBackUnavailable({
    secure: window.isSecureContext === true,
    getUserMedia: typeof navigator.mediaDevices?.getUserMedia === 'function',
    replaceTrack: typeof RTCRtpSender !== 'undefined' && typeof RTCRtpSender.prototype.replaceTrack === 'function',
    mode: videoMode(s?.state),
    connected: Boolean(s?.state) && s.state.streaming.state !== STOPPED,
  });
}

/** "camera and microphone", "microphone" or "camera": what <sending> has. */
function describe(sending) {
  return [sending.video && 'camera', sending.audio && 'microphone'].filter(Boolean).join(' and ');
}

/** Asks the browser for the camera and microphone (or either, if both cannot be had), then sends them. */
async function start() {
  if (talking || starting || unavailable()) {
    return;
  }
  starting = true;
  problem = null;
  invalidate();

  let stream = null;
  let failure = null;
  let firstFailure = null; // why both could not be had, if only one could
  for (const constraints of mediaAttempts()) {
    try {
      stream = await navigator.mediaDevices.getUserMedia(constraints);
      break;
    } catch (error) {
      failure = error;
      firstFailure ??= error;
      if (error.name === 'NotAllowedError' || error.name === 'SecurityError') {
        break; // the person, or the browser, said no: not asked again for less
      }
    }
  }
  starting = false;

  if (!stream) {
    problem = failure?.name === 'NotAllowedError'
      ? 'The browser was not allowed your camera or microphone. Allow them for this page (from the icon in the address bar), then press Talk back again.'
      : `No camera or microphone could be had (${failure?.message || failure?.name || 'there are none'}).`;
    log(`Talking back: ${problem}`, 'error');
    invalidate();
    return;
  }

  const sending = { stream, audio: stream.getAudioTracks().length > 0, video: stream.getVideoTracks().length > 0, taken: false, since: performance.now() };
  sending.shortfall = talkBackShortfall(sending, firstFailure);
  talking = sending;
  for (const track of stream.getTracks()) {
    // The browser stops a track whose device goes away, or whose permission is taken back.
    track.addEventListener('ended', () => {
      if (talking === sending && stream.getTracks().every((each) => each.readyState === 'ended')) {
        stopTalkingBack('the browser stopped the camera and microphone');
      }
    });
  }
  showPreview(el.talkBack.preview, sending.video ? stream : null);
  log(`Talking back: sending your ${describe(sending)} to the person at the capture PC.`, 'good');
  if (sending.shortfall) {
    log(`Talking back: ${sending.shortfall}`, 'error');
  }
  setTimeout(invalidate, TAKE_WAIT_MS); // to say so if the capture client has not taken them by then
  resendSelection();
  invalidate();
}

/** Stops sending the camera and microphone, lets the browser have them back, and tells the capture client. */
export function stopTalkingBack(why = null) {
  if (!talking) {
    return;
  }
  const { stream } = talking;
  talking = null;
  for (const track of stream.getTracks()) {
    track.stop();
  }
  showPreview(el.talkBack.preview, null);
  log(`Stopped talking back${why ? ` (${why})` : ''}.`);
  resendSelection();
  invalidate();
}

/**
 * Sends this window's microphone and camera on a WebRTC session the capture client offered, on the
 * sections it made for them (talkBackSections). Called between setRemoteDescription and
 * createAnswer; does nothing while this window does not talk back.
 */
export async function attachTalkBack(peer, offerSdp) {
  if (!talking) {
    return;
  }
  const sending = talking;
  const sections = talkBackSections(offerSdp);
  if (notTaken(sections, sending).length > 0) {
    return; // a session offered before the capture client heard: the next one takes them
  }

  const byMid = new Map(peer.getTransceivers().map((transceiver) => [transceiver.mid, transceiver]));
  const tracks = [
    [sections.microphone, sending.stream.getAudioTracks()[0]],
    [sections.camera, sending.stream.getVideoTracks()[0]],
  ];
  for (const [section, track] of tracks) {
    const transceiver = section && track ? byMid.get(section.mid) : null;
    if (transceiver) {
      transceiver.direction = section.direction;
      await transceiver.sender.replaceTrack(track);
    }
  }
  sending.taken = true;
  invalidate();
}

/** Draws the Talk back panel. */
export function renderTalkBack() {
  const t = el.talkBack;
  const reason = unavailable();
  t.start.hidden = talking !== null;
  t.start.disabled = reason !== null || starting;
  t.stop.hidden = talking === null;
  t.preview.hidden = !talking?.video;

  let note;
  let kind = 'info';
  if (talking) {
    const waited = performance.now() - talking.since;
    if (reason) {
      note = `Not sent now: ${reason}`;
      kind = 'error';
    } else if (!talking.taken && waited > TAKE_WAIT_MS) {
      note = `The capture client has not taken your ${describe(talking)}: it may be older than this page.`;
      kind = 'error';
    } else {
      // Being recorded is not what anyone talking back expects: it stands out.
      const recordedOn = session?.state?.talkBack?.recordedOn;
      note = `Sending your ${describe(talking)}: the person at the capture PC ${talking.video ? 'sees and hears' : 'hears'} you. ${talkBackRecording(recordedOn)}`;
      kind = recordedOn && talking.audio ? 'error' : 'info';
      if (talking.shortfall) {
        note = `${note} ${talking.shortfall}`;
        kind = 'error';
      }
    }
  } else if (starting) {
    note = 'Asking the browser for your camera and microphone…';
  } else if (problem) {
    note = problem;
    kind = 'error';
  } else {
    note = reason ?? `Send your camera and microphone to the person at the capture PC: they see and hear you. ${talkBackRecording(session?.state?.talkBack?.recordedOn)}`;
  }
  if (t.note.textContent !== note) {
    t.note.textContent = note;
  }
  t.note.dataset.kind = kind;
}

/** Wires the panel's buttons. */
export function wireTalkBack() {
  el.talkBack.start.addEventListener('click', () => {
    start().catch((error) => log(`Talking back failed: ${error.message}`, 'error'));
  });
  el.talkBack.stop.addEventListener('click', () => stopTalkingBack());
  window.addEventListener('pagehide', () => stopTalkingBack());
}
