// Playing in this window: muting the sound (both ways it comes), the button that turns the sound
// on when the browser holds it back, and full screen.

import { el, toggleFullscreen } from './dom.js';
import { invalidate } from './render-scheduler.js';
import { session } from './session.js';
import { tiles } from './tiles.js';

/** Whether the person has asked for silence; applies to both playback paths. */
export let muted = false;

/** Whether the browser is holding this window's sound back until someone clicks the page: the sound button shows then. */
function soundBlocked() {
  const s = session;
  return !!s && (s.rtc.playBlocked || (s.media.pcm?.suspended ?? false));
}

function setMuted(value) {
  muted = value;
  el.webrtcAudio.muted = value;
  session?.media.pcm?.setMuted(value);
  if (!value) {
    // A click: the browser lets the sound play now.
    session?.media.pcm?.resume().then(invalidate, () => {});
    if (session) {
      session.rtc.playBlocked = false;
    }
    if (el.webrtcAudio.srcObject) {
      el.webrtcAudio.play().catch(() => {});
    }
  }
  invalidate(); // a muted page asks for no audio (see syncSelection)
}

/** The sound and full screen buttons, over the stage and on each tile. */
export function renderPlayback() {
  const active = session !== null;
  el.mute.disabled = !active;
  el.fullscreen.disabled = !active || tiles.size === 0;
  el.mute.textContent = muted ? 'Unmute' : 'Mute';
  el.fullscreen.textContent = document.fullscreenElement === el.stage ? 'Exit full screen' : 'Full screen';
  el.unmute.hidden = !soundBlocked();
  for (const tile of tiles.values()) {
    tile.updateFullscreenButton();
  }
}

export function wirePlayback() {
  el.mute.addEventListener('click', () => setMuted(!muted));
  el.unmute.addEventListener('click', () => setMuted(false));
  el.fullscreen.addEventListener('click', () => toggleFullscreen(el.stage));
  document.addEventListener('fullscreenchange', invalidate);
}
