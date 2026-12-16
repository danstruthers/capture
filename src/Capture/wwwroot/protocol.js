// The capture client's WebSocket protocol, as the viewer uses it. The capture client's side is
// src/Capture/Output/ViewerProtocol.cs, ViewerMessages.cs and ViewerRequests.cs; docs/protocol.md
// describes both.
//
// Text messages are JSON:
//   capture -> viewer   {"type":"state", version, remoteControl, layout, recording, streaming, video, sources, audio, camera, cameras, privacy, you, webRtc}
//                       {"type":"error","message":...,"request":<id of the request it answers, if it had one>,
//                        "code":<what kind of error: "invalid", "webrtc" or "refused"; null for a refused request>}
//                       {"type":"offer","session":n,"sdp":...,"sources":{"<mid>":"<stream id>",...}}
//                       ICE candidates, each with the "session" of its offer
//                       {"type":"close","session":n,"reason":...,"failed":true|false}
//   viewer -> capture   select, command, configure, redact and restart requests (built below), the WebRTC
//                       answer and ICE candidates, each with the "session" of the offer they answer
//
// WebRTC sessions are numbered. Only the offer and the close start and end one, never the state:
// a state can be older than the offer that follows it. Signaling for any session but the current
// one is ignored on both sides. When a session fails, on either side, the viewer asks for a new
// one with {"type":"restart","session":n}; that needs no remote control.
//
// The state's audio.devices lists every audio device the capture client can record: recording
// devices ("input") and playback devices ("output", recorded as what they play), each with its id,
// whether it is selected and how it is doing. "default-input" and "default-output" stand for
// Windows' default devices and follow them when they change. audio.channels says how the
// recordings' sound is laid out: "mono", or "split" (the recording devices on the left, the
// playback devices on the right). Viewers get the mono mix either way, and it is set when the
// capture client starts (--audio-channels): configure cannot change it.
//
// The state's cameras says which cameras are captured, each as a stream of its own, up to max of
// them: streams lists each camera in order ("camera", then "camera2" and so on), with the device
// it captures (selected: its id, or null while it is off), its frame rate (separate from the
// screens' and the other cameras'), its mode and its problem; devices lists the cameras there
// are, each with the stream that captures it (or null). A camera captured is one more of the
// sources, with kind "camera", its stream id, and number 100 for the first, 103, 104 and 105 for
// the others. The state's camera is the first camera alone, as a capture client made for one camera
// sends it: selected, frameRate, mode, problem, and devices with whether the first captures each.
//
// The streams of the screens are one per screen (kind "screen") or the whole desktop ("desktop"),
// as the layout says; or, when the capture client was started with --region or --window, a region
// of the desktop ("region", id "region", number 101) or a window followed as it moves ("window",
// id "window", number 102). A source's left, top, width and height say which part of the desktop
// it shows, one to one, but for a window: those say where the window was as its stream began, and
// its pictures show it wherever it is now (scaled down to fit when it is larger). The layout cannot
// be changed while the sources are a region or a window.
//
// The state's privacy says what is kept out of the capture besides pausing the recording:
// redactions (areas of the screens hidden, in desktop pixels like the sources' left, top, width
// and height, each with its kind, video "blank" (in color "black", "white" or "gray") or "blur",
// and audio "none", "mute" or "garble"; "fixed" ones are set in the capture client's options, or
// kept over a window by a privacy rule (then "rule" says which), and cannot be removed), the screens paused on their own (screens: [{screen, reason}]), and whether
// the cameras (all together), the microphones or the speakers are paused on their own (the reason, or null). audio
// says what the redactions do to the sound now: "none", "mute" or "garble" (muting wins).
//
// The state's you says who this window is, by the token in its address: the name of the person
// in the capture client's people file (null for a shared token, and when none is needed), and their
// role, "view" (watch only) or "control". remoteControl says whether it may control now.
//
// The state's webRtc says, for a window with a WebRTC session, how each stream it receives reaches
// it: source (the stream's id), estimateKbps (its share of what this window's network is reckoned
// to take), reduced (whether the capture client sends it from a second encoder at a lower bit rate,
// and size or frame rate, because the network cannot take it as it is recorded), and the width,
// height, frameRate and bitrateKbps of what it sends. null otherwise, and when the capture client
// runs without congestion control.
//
// Media arrives in one of two ways, chosen by the capture client's video mode, unless a window
// chose its own ("video" in its select message, or ?video= in the address):
//   h264  a WebRTC session offered by the capture client: one H.264 track per stream, Opus audio
//        (G.711 if the browser does not take Opus)
//   jpeg  binary messages on the socket (see parseMediaMessage)

export const PICTURE_MESSAGE = 1;
export const AUDIO_MESSAGE = 2;
const MEDIA_HEADER_LENGTH = 10;

// Values in the state that the page compares against: the names of the C# enums given with each, in
// lower case, kept here once rather than spelled out wherever they are compared. (The enums are
// found by name: some are in src/Capture/Output/Viewer*.cs, others beside the code that uses them.)

/** recording.state and streaming.state (RecordingState, StreamingState) share these two. */
export const STOPPED = 'stopped';
export const PAUSED = 'paused';

/** video.mode, a window's own choice of it, and video.modes, the ones the capture client offers (VideoMode). */
export const VIDEO_MODE = Object.freeze({ h264: 'h264', vp8: 'vp8', jpeg: 'jpeg' });

/** A video mode's video as people know it: "H.264", "VP8", "JPEG". */
export const VIDEO_MODE_NAME = Object.freeze({ [VIDEO_MODE.h264]: 'H.264', [VIDEO_MODE.vp8]: 'VP8', [VIDEO_MODE.jpeg]: 'JPEG' });

/** Whether a video mode's media come over WebRTC (H.264 and VP8), rather than over the WebSocket (JPEG). */
export function usesWebrtc(mode) {
  return mode === VIDEO_MODE.h264 || mode === VIDEO_MODE.vp8;
}

/**
 * The video modes the capture client offers: the state's video.modes (VP8 only where it can be
 * encoded); H.264 and JPEG from a capture client that does not say.
 */
export function offeredModes(state) {
  return state?.video?.modes ?? [VIDEO_MODE.h264, VIDEO_MODE.jpeg];
}

/** layout (ScreenLayout). */
export const LAYOUT = Object.freeze({ separate: 'separate', desktop: 'desktop' });

/** you.role (PersonRole): what the token this window connected with lets it do. */
export const ROLE = Object.freeze({ view: 'view', control: 'control' });

/** sources[].kind (SourceKind): a screen, the whole desktop, a region of it (--region), a window (--window) or the camera. */
export const SOURCE_KIND = Object.freeze({ screen: 'screen', desktop: 'desktop', region: 'region', window: 'window', camera: 'camera' });

/**
 * Whether redactions can be drawn on a source's picture: one that shows a fixed part of the desktop,
 * one to one (left, top, width and height say which). Not the camera, and not a window: it moves,
 * and may be scaled down to fit its stream, so a box drawn on it would not stay over what it covered.
 */
export function redactionsDrawnOn(source) {
  return source.kind === SOURCE_KIND.screen || source.kind === SOURCE_KIND.desktop || source.kind === SOURCE_KIND.region;
}

/** Whether the layout can be changed: not when the capture client captures a region or a window instead of the screens. */
export function layoutApplies(state) {
  return !(state?.sources ?? []).some((source) => source.kind === SOURCE_KIND.region || source.kind === SOURCE_KIND.window);
}

/** audio.devices[].kind (AudioDeviceKind) and .status (AudioDeviceStatus). */
export const DEVICE_KIND = Object.freeze({ input: 'input', output: 'output' });
export const DEVICE_STATUS = Object.freeze({ off: 'off', idle: 'idle', starting: 'starting', capturing: 'capturing', unavailable: 'unavailable' });

/** recording.pauseReason, and the reason a pause command gives (PauseReason). */
export const PAUSE_REASON = Object.freeze({ manual: 'manual', pci: 'pci', privacy: 'privacy', break: 'break' });

/** What the PAUSED card calls each pause reason. */
export const PAUSE_REASON_LABEL =Object.freeze({ manual: 'Manual', pci: 'PCI', privacy: 'Privacy', break: 'Break' });

/** privacy.redactions[].kind (RedactionKind): what a redaction hides. pci and sensitive mute or garble the sound. */
export const REDACTION_KIND = Object.freeze({ pci: 'pci', sensitive: 'sensitive', display: 'display' });

/** What the page calls each kind. */
export const REDACTION_KIND_LABEL = Object.freeze({ pci: 'PCI', sensitive: 'Sensitive', display: 'Display only' });

/** privacy.redactions[].video (RedactionVideo): how a redaction hides its area. */
export const REDACTION_VIDEO = Object.freeze({ blank: 'blank', blur: 'blur' });

/** privacy.redactions[].color (RedactionColor): the colour of a blank redaction. */
export const REDACTION_COLOR = Object.freeze({ black: 'black', white: 'white', gray: 'gray' });

/** privacy.redactions[].audio and privacy.audio (RedactionAudio): what redactions do to the sound. */
export const REDACTION_AUDIO = Object.freeze({ none: 'none', mute: 'mute', garble: 'garble' });

// The page's lists of choices, value and text, in the order they are offered. The page fills its
// lists from these at startup, so that each list of values is written once, here, beside its enum.

/** The pause reasons a recording, a screen or the camera can be paused for (the two "Pause for" lists). */
export const PAUSE_REASON_CHOICES = Object.freeze({ ...PAUSE_REASON_LABEL, [PAUSE_REASON.pci]: 'PCI (card details)' });

/** What a new redaction hides (above the screens). */
export const REDACTION_KIND_CHOICES = Object.freeze({
  [REDACTION_KIND.pci]: 'PCI (card details)',
  [REDACTION_KIND.sensitive]: 'Sensitive data',
  [REDACTION_KIND.display]: REDACTION_KIND_LABEL.display,
});

/** How a new redaction looks: blank in one of the colours, or blurred. */
export const REDACTION_LOOK_CHOICES = Object.freeze({
  [REDACTION_COLOR.black]: 'Black',
  [REDACTION_COLOR.white]: 'White',
  [REDACTION_COLOR.gray]: 'Gray',
  [REDACTION_VIDEO.blur]: 'Blur',
});

/** What a new pci or sensitive redaction does to the sound. */
export const REDACTION_SOUND_CHOICES = Object.freeze({ [REDACTION_AUDIO.mute]: 'Mute sound', [REDACTION_AUDIO.garble]: 'Garble sound' });

/** The screens' layout. */
export const LAYOUT_CHOICES = Object.freeze({ [LAYOUT.separate]: 'Each screen separately', [LAYOUT.desktop]: 'Whole desktop' });

/** The video method. */
export const VIDEO_MODE_CHOICES = Object.freeze({ [VIDEO_MODE.h264]: 'H.264 over WebRTC', [VIDEO_MODE.vp8]: 'VP8 over WebRTC', [VIDEO_MODE.jpeg]: 'JPEG pictures' });

/** error.code (ErrorCodes): what kind of error it is. */
export const ERROR_CODE = Object.freeze({ invalid: 'invalid', webrtc: 'webrtc', refused: 'refused' });

/** What the page's camera list and a configure request say for no camera (ConfigureRequest.NoCamera). */
export const NO_CAMERA = 'none';

/** The audio device entries that stand for Windows' default recording and playback device. */
export const DEFAULT_DEVICE_IDS = ['default-input', 'default-output'];

export function isDefaultDeviceEntry(device) {
  return DEFAULT_DEVICE_IDS.includes(device.id);
}

/**
 * A binary message from the capture client (JPEG mode):
 * [type: 1 byte][stream number: 1 byte][timestamp: int64 little-endian, 100 ns units][payload].
 * Type 1 is a JPEG picture of the stream with that number; type 2 is 16-bit little-endian PCM,
 * mono, at the state's audio.sampleRate. Null if it is too short to be one.
 * @param {ArrayBuffer} buffer
 * @returns {{type: number, number: number, payload: Uint8Array} | null}
 */
export function parseMediaMessage(buffer) {
  if (buffer.byteLength < MEDIA_HEADER_LENGTH) {
    return null;
  }
  const header = new DataView(buffer);
  return { type: header.getUint8(0), number: header.getUint8(1), payload: new Uint8Array(buffer, MEDIA_HEADER_LENGTH) };
}

/** The PCM samples of an audio message's payload. */
export function pcmSamples(payload) {
  return new Int16Array(payload.buffer.slice(payload.byteOffset, payload.byteOffset + payload.byteLength));
}

/**
 * What a viewer window wants to be sent: these streams (ids), the sound or not, and how it gets
 * its video ("h264", "vp8", "jpeg", or null for the capture client's video method). maxFps, if given,
 * is the most JPEG pictures of each stream it wants a second (0.1 to 60): the overview of several
 * PCs asks for one, and gets the newest picture each time. talkBack, if given ({audio, video}), is
 * what the window sends back over WebRTC: its microphone, its camera, or both (talk-back.js).
 */
export function selectMessage(sources, audio, video = null, maxFps = null, talkBack = null) {
  const message = { type: 'select', sources, audio, video };
  if (maxFps !== null) {
    message.maxFps = maxFps;
  }
  if (talkBack !== null) {
    message.talkBack = talkBack;
  }
  return message;
}

/** Asks for a new WebRTC session in place of the one numbered <session>, which failed. */
export function restartMessage(session) {
  return { type: 'restart', session };
}

/**
 * Start, stop, pause or resume "recording" or "streaming"; pause or resume "screen" (with
 * fields.screen, its number), "camera" (every camera), "microphone" or "speakers". Pausing can give a reason
 * (PAUSE_REASON_LABEL), but pausing streaming does not. "mark" the recording puts a marker in it,
 * with fields.label if given.
 */
export function commandMessage(target, action, reason, fields = {}) {
  return reason ? { type: 'command', target, action, reason, ...fields } : { type: 'command', target, action, ...fields };
}

/**
 * Redactions: "add" ({kind, left, top, width, height} in desktop pixels, or {kind, screen} for all
 * of a screen, or {kind, screen: "all"} for every one; with video "blank" or "blur", color
 * "black", "white" or "gray", and for pci and sensitive audio "mute" or "garble"), "update"
 * ({redaction: id, ...what changes}), "remove" ({redaction: id}), "clear".
 */
export function redactMessage(action, fields = {}) {
  return { type: 'redact', action, ...fields };
}

/**
 * Changes settings: frameRate, cameraFrameRate and camera (a device id, or "none") for the first
 * camera, cameras (changes to any camera: [{id, device, frameRate}], {device} to add one,
 * {id, remove: true} to remove one), videoMode, layout, audioDevices, bitrateKbps (0 for
 * automatic), jpegQuality.
 */
export function configureMessage(settings) {
  return { type: 'configure', ...settings };
}

/** The capture client's address with the selection of a pop-out window, so that it is never sent anything else. */
export function addressFor(url, onlySource) {
  const address = new URL(url);
  address.searchParams.set('select', onlySource);
  address.searchParams.set('audio', '0');
  return address.href;
}

/**
 * Where the capture client at this WebSocket address serves its recordings: the list
 * (/recordings) or one file (/recordings/{id}), over http for ws:// and https for wss://, with the
 * address's token. Null for an address that is not a WebSocket one, and for one that calls through
 * a SIP server (?call=), whose page cannot reach the capture client's own web server.
 */
export function recordingsAddress(socketUrl, id = null) {
  let socket;
  try {
    socket = new URL(socketUrl);
  } catch {
    return null;
  }
  if (socket.protocol !== 'ws:' && socket.protocol !== 'wss:' || socket.searchParams.has('call')) {
    return null;
  }
  const address = new URL(`${socket.protocol === 'wss:' ? 'https' : 'http'}://${socket.host}/recordings${id === null ? '' : `/${id}`}`);
  const token = socket.searchParams.get('token');
  if (token) {
    address.searchParams.set('token', token);
  }
  return address.href;
}
