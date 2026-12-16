// The tiles over the stage: one per stream shown in this window, each with its picture (a video
// element for H.264, a canvas for JPEG), its zoom, its redactions and its buttons.

import { el, log, toggleFullscreen } from './dom.js';
import { sentence } from './format.js';
import { redactionHandlers } from './privacy.js';
import { redactionsDrawnOn, SOURCE_KIND, VIDEO_MODE } from './protocol.js';
import { RedactionLayer } from './redaction.js';
import { role } from './role.js';
import { session } from './session.js';
import { shownSources, videoMode } from './watch.js';
import { Zoom } from './zoom.js';

/** The tile of each stream shown in this window, by stream id. */
export const tiles = new Map();

class Tile {
  constructor(source) {
    // Imported, not cloned: a clone of the template's content belongs to the template's own inert
    // document until it is put in the page, and a browser may refuse to play() a video there without
    // a click (Brave does), which left a stream brought back from its pop-out black.
    this.element = document.importNode(el.tileTemplate.content.firstElementChild, true);
    this.element.dataset.source = source.id;
    this.id = source.id;
    this.name = this.element.querySelector('.tile-name');
    this.info = this.element.querySelector('.tile-info');
    this.zoomButton = this.element.querySelector('.tile-zoom');
    this.fullscreenButton = this.element.querySelector('.tile-fullscreen');
    this.popoutButton = this.element.querySelector('.tile-popout');
    this.view = this.element.querySelector('.tile-view');
    this.video = this.element.querySelector('video');
    this.canvas = this.element.querySelector('canvas');
    this.wait = this.element.querySelector('.tile-wait');
    this.problem = this.element.querySelector('.tile-problem');
    this.track = null;
    this.receiving = false;
    this.waitingSince = performance.now();

    // Redactions are drawn and changed over the screens, the desktop and a region (not the camera,
    // nor a window, which moves) in the window with the controls.
    this.layer = role.hasControls && redactionsDrawnOn(source) ? new RedactionLayer(this.view, redactionHandlers) : null;
    if (role.hasControls && source.kind === SOURCE_KIND.window) {
      this.view.title = "Redactions cannot be drawn on a window's stream: the window moves and may be scaled down to fit, so a box drawn "
        + 'here would not stay over what it covered. Redactions made otherwise (Redact all in Privacy, --redact, privacy rules) do cover it.';
    }
    this.zoom = new Zoom(this.view, [this.video, this.canvas], (scale, x, y) => {
      this.zoomButton.textContent = `${Math.round(scale * 100)}%`;
      this.layer?.setZoom(scale, x, y);
    });
    this.zoomButton.addEventListener('click', () => this.zoom.reset());
    this.fullscreenButton.addEventListener('click', () => toggleFullscreen(this.element));

    role.setUpWindowButton(this.popoutButton, this.id);

    this.video.addEventListener('resize', () => {
      if (this.video.videoWidth > 0) {
        this.markReceiving();
      }
    });

    this.update(source);
  }

  update(source) {
    this.source = source;
    const name = source.monitor ? `${source.name} – ${source.monitor}` : source.name;
    this.name.textContent = source.primary ? `${name} (primary)` : name;
    this.view.style.setProperty('--aspect', `${source.videoWidth} / ${source.videoHeight}`);
    this.layer?.setArea({ left: source.left, top: source.top, width: source.width, height: source.height }, source.videoWidth / source.videoHeight);
    this.setProblem(source.problem ? sentence(source.problem) : '');
  }

  /** Why the picture is missing, frozen or wrong, over the picture; '' for none. */
  setProblem(text) {
    if (this.problem.textContent !== text) {
      this.problem.textContent = text;
      this.problem.hidden = text === '';
    }
  }

  setMode(jpeg) {
    this.video.hidden = jpeg;
    this.canvas.hidden = !jpeg;
  }

  attach(track) {
    if (this.track === track) {
      return;
    }
    this.track = track;
    this.video.srcObject = track ? new MediaStream([track]) : null;
    if (track) {
      this.video.play().catch(() => {}); // muted video may always play
    } else {
      this.setReceiving(false);
    }
  }

  draw(bitmap) {
    if (this.canvas.width !== bitmap.width || this.canvas.height !== bitmap.height) {
      this.canvas.width = bitmap.width;
      this.canvas.height = bitmap.height;
    }
    this.canvas.getContext('2d').drawImage(bitmap, 0, 0);
    this.markReceiving();
  }

  clearPicture() {
    this.canvas.getContext('2d').clearRect(0, 0, this.canvas.width, this.canvas.height);
    this.setReceiving(false);
  }

  markReceiving() {
    if (!this.receiving) {
      this.setReceiving(true);
      log(`${this.source.name}: first picture after ${Math.round(performance.now() - this.waitingSince)} ms`, 'good');
    }
  }

  setReceiving(receiving) {
    if (!receiving) {
      this.waitingSince = performance.now(); // for the "first picture after" log
    }
    this.receiving = receiving;
    this.wait.hidden = receiving;
  }

  /** What the tile says while it has no picture. */
  setWaitText(text) {
    if (this.wait.textContent !== text) {
      this.wait.textContent = text;
    }
  }

  setInfo(text) {
    if (this.info.textContent !== text) {
      this.info.textContent = text;
    }
  }

  updateFullscreenButton() {
    this.fullscreenButton.textContent = document.fullscreenElement === this.element ? 'Exit full screen' : 'Full screen';
  }

  destroy() {
    this.attach(null);
    this.zoom.dispose();
    this.layer?.dispose();
    this.element.remove();
  }
}

/** Brings the tiles in line with the streams this window should show. */
export function renderTiles() {
  const s = session;
  const state = s?.state;
  const wanted = shownSources(state);
  const wantedIds = new Set(wanted.map((source) => source.id));

  for (const [id, tile] of tiles) {
    if (!wantedIds.has(id)) {
      tile.destroy();
      tiles.delete(id);
    }
  }

  const jpeg = videoMode(state) === VIDEO_MODE.jpeg;
  for (const source of wanted) {
    let tile = tiles.get(source.id);
    if (tile) {
      tile.update(source);
    } else {
      tile = new Tile(source);
      tiles.set(source.id, tile);
    }
    tile.setMode(jpeg);
    tile.attach(jpeg ? null : s.rtc.tracks.get(source.id) ?? null);
    tile.setWaitText(!jpeg && s.rtcFailure ? `The stream stopped: ${s.rtcFailure.reason}. Reconnecting…` : 'Waiting for video…');
  }

  // Re-append only when the order is wrong: moving a playing video element can interrupt it.
  const order = wanted.map((source) => tiles.get(source.id).element);
  if (order.some((element, index) => el.tiles.children[index] !== element)) {
    el.tiles.append(...order);
  }
  el.tiles.style.setProperty('--columns', wanted.length <= 1 ? 1 : wanted.length <= 4 ? 2 : 3);
}
