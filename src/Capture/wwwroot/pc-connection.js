// One PC's connection in the overview: a WebSocket to its capture client that asks for one stream
// as JPEG pictures, at most one a second, and no sound; its state, for the tile's words; its
// status (GET /health) every half minute, for the free space; and connecting again after a
// while when the connection is lost or cannot be made, as the viewer does (connection-status.js).
// Each PC has its own, and one PC's trouble never touches another's.

import { connectionPhase, retrySeconds, SILENCE_LIMIT_MS } from './connection-status.js';
import { ERROR_CODE, parseMediaMessage, PICTURE_MESSAGE, selectMessage, STOPPED, VIDEO_MODE } from './protocol.js';
import { chooseStream } from './overview-status.js';
import { connectionBlocked, healthAddress, probeAddress, socketAddress } from './overview-list.js';

/** The pictures the overview asks each PC for, a second (select's maxFps). */
export const OVERVIEW_FPS = 1;

/** How often the status (GET /health) is read, for the free space. */
const HEALTH_INTERVAL_MS = 30000;

/**
 * One PC's connection. It tells its tile through the callbacks: changed() when anything the tile
 * says may have changed, draw(bitmap) with each picture, clear() when the picture is no longer
 * current.
 */
export class PcConnection {
  /**
   * @param {import('./overview-list.js').PcEntry} entry
   * @param {{changed: () => void, draw: (bitmap: ImageBitmap) => void, clear: () => void}} tile
   * @param {{protocol: string, origin: string}} page the overview page's location
   */
  constructor(entry, tile, page) {
    this.entry = entry;
    this.tile = tile;
    this.origin = page.origin;
    this.blocked = connectionBlocked(entry, page.protocol);

    this.wanted = false;     // from start() until stop(), or until the PC turns the overview away
    this.socket = null;
    this.opened = false;
    this.reached = false;    // a connection has worked: one lost is worth retrying at once
    this.attempts = 0;       // attempts in a row that got no state, for the backoff
    this.timer = 0;          // the next attempt
    this.retrySeconds = 0;
    this.problem = null;     // {kind, text}: see PcFacts in overview-status.js
    this.state = null;
    this.health = null;
    this.lastStateAt = 0;
    this.silenceTimer = 0;
    this.healthTimer = 0;
    this.lastSelection = ''; // the select message sent, as JSON
    this.shownId = null;     // the stream the tile shows
    this.pictures = { decoding: false, pending: null, shown: 0 };
  }

  /** What overview-status.js needs to describe the PC. */
  get facts() {
    return {
      blocked: this.blocked,
      phase: connectionPhase({
        hasSession: this.socket !== null,
        retrying: !!this.timer,
        socketOpened: this.opened,
        state: this.state,
        mode: VIDEO_MODE.jpeg,
      }),
      problem: this.problem,
      retrySeconds: this.timer ? this.retrySeconds : 0,
      origin: this.origin,
      state: this.state,
      health: this.health,
      picture: this.pictures.shown > 0,
    };
  }

  /** Connects, and keeps connecting until stop(). */
  start() {
    this.wanted = true;
    this.problem = null;
    this.attempts = 0;
    clearTimeout(this.timer);
    this.timer = 0;
    this.connect();
  }

  /** Disconnects for good: the PC was removed, or the page is closing. */
  stop() {
    this.wanted = false;
    clearTimeout(this.timer);
    this.timer = 0;
    this.close();
  }

  connect() {
    this.timer = 0;
    if (this.blocked || !this.wanted) {
      this.tile.changed();
      return;
    }

    let socket;
    try {
      socket = new WebSocket(socketAddress(this.entry));
    } catch (error) {
      this.wanted = false;
      this.problem = { kind: 'refused', text: `that address cannot be used: ${error.message}.` };
      this.tile.changed();
      return;
    }
    socket.binaryType = 'arraybuffer';
    this.socket = socket;
    this.opened = false;

    socket.onopen = () => {
      if (this.socket === socket) {
        this.opened = true;
        this.lastStateAt = performance.now();
        this.tile.changed();
      }
    };
    socket.onmessage = (event) => {
      if (this.socket !== socket) {
        return;
      }
      if (typeof event.data === 'string') {
        this.handleText(event.data);
      } else {
        this.handlePicture(event.data);
      }
    };
    socket.onclose = () => {
      if (this.socket === socket) {
        this.lost(this.opened ? 'the capture client closed the connection' : null);
      }
    };

    // A PC that vanished (asleep, unplugged) closes nothing: notice the silence instead.
    this.silenceTimer = setInterval(() => {
      if (this.socket === socket && this.opened && performance.now() - this.lastStateAt > SILENCE_LIMIT_MS) {
        this.lost(`nothing has come from it for ${SILENCE_LIMIT_MS / 1000} s`);
      }
    }, 1000);
    this.tile.changed();
  }

  /**
   * The connection dropped, or could not be made (<reason> null). Unless the PC turned the
   * overview away, try again after a while, waiting longer after each attempt that fails. A
   * connection that never opened is either refused by the PC's origin check or not reached at
   * all, and the browser does not say which: asking for the PC's page tells them apart.
   */
  lost(reason) {
    this.close();
    if (!this.wanted) {
      this.tile.changed();
      return;
    }

    const wait = retrySeconds(this.attempts++);
    this.retrySeconds = wait;
    this.timer = setTimeout(() => this.connect(), wait * 1000);
    if (reason !== null) {
      this.problem = { kind: 'lost', text: reason };
      this.tile.changed();
      return;
    }

    this.problem = { kind: 'unreachable', text: '' };
    this.tile.changed();
    // An opaque answer is enough: it says something answered. The page carries no token.
    fetch(probeAddress(this.entry), { mode: 'no-cors', cache: 'no-store' })
      .then(() => {
        if (this.problem?.kind === 'unreachable' && this.socket === null) {
          this.problem = { kind: 'not-allowed', text: '' };
          this.tile.changed();
        }
      })
      .catch(() => {}); // not reached: as said already
  }

  /** Closes the connection, if there is one, and forgets what came through it. */
  close() {
    clearInterval(this.silenceTimer);
    clearInterval(this.healthTimer);
    this.silenceTimer = 0;
    this.healthTimer = 0;
    const socket = this.socket;
    this.socket = null;
    this.opened = false;
    this.state = null;
    this.health = null;
    this.lastSelection = '';
    this.forgetPicture();
    if (socket) {
      try {
        socket.close();
      } catch {
        // Already closed.
      }
    }
  }

  handleText(data) {
    let message;
    try {
      message = JSON.parse(data);
    } catch {
      return; // not JSON: nothing the overview can use
    }

    if (message.type === 'state') {
      this.applyState(message);
    } else if (message.type === 'error' && message.code === ERROR_CODE.refused) {
      // Not let in (no token, the wrong one, too many clients): the PC closes the connection
      // next, and trying the same address again would only be refused again.
      this.wanted = false;
      this.close();
      this.problem = { kind: 'refused', text: message.message };
      this.tile.changed();
    }
    // Other errors answer requests the overview does not make.
  }

  applyState(state) {
    const first = this.state === null;
    this.state = state;
    this.lastStateAt = performance.now();
    this.reached = true;
    this.attempts = 0;
    this.problem = null;

    // The overview shows one stream; when that changes, or streaming stops, the picture it has is no longer current.
    const shown = chooseStream(state);
    const shownId = shown?.id ?? null;
    if (shownId !== this.shownId || state.streaming.state === STOPPED) {
      this.forgetPicture();
    }
    this.shownId = shownId;
    const selection = JSON.stringify(selectMessage(shownId ? [shownId] : [], false, VIDEO_MODE.jpeg, OVERVIEW_FPS));
    if (selection !== this.lastSelection && this.socket?.readyState === WebSocket.OPEN) {
      this.socket.send(selection);
      this.lastSelection = selection;
    }

    if (first) {
      this.readHealth();
      this.healthTimer = setInterval(() => this.readHealth(), HEALTH_INTERVAL_MS);
    }
    this.tile.changed();
  }

  /**
   * Reads the PC's status for its free space. A PC whose capture client does not let this page
   * read it (an older one, or one that does not allow the page's origin) has none to show.
   */
  async readHealth() {
    const socket = this.socket;
    try {
      const response = await fetch(healthAddress(this.entry), { cache: 'no-store' });
      // 503 says something is wrong, and still has the report.
      const report = response.status === 200 || response.status === 503 ? await response.json() : null;
      if (this.socket === socket && socket !== null) {
        this.health = report;
        this.tile.changed();
      }
    } catch {
      if (this.socket === socket && socket !== null) {
        this.health = null;
        this.tile.changed();
      }
    }
  }

  handlePicture(buffer) {
    const message = parseMediaMessage(buffer);
    if (!message || message.type !== PICTURE_MESSAGE || !this.state) {
      return;
    }
    const source = this.state.sources.find((candidate) => candidate.number === message.number);
    if (source?.id !== this.shownId) {
      return; // late: a stream it no longer shows
    }
    this.showPicture(message.payload);
  }

  /** Decodes and draws a picture; while one is being decoded, only the newest one waits. */
  async showPicture(jpeg) {
    const pictures = this.pictures;
    if (pictures.decoding) {
      pictures.pending = jpeg;
      return;
    }

    pictures.decoding = true;
    try {
      for (let next = jpeg; next; next = pictures.pending, pictures.pending = null) {
        const bitmap = await createImageBitmap(new Blob([next], { type: 'image/jpeg' }));
        if (this.pictures !== pictures) {
          bitmap.close();
          return; // the connection closed, or the stream shown changed
        }
        this.tile.draw(bitmap);
        bitmap.close();
        if (pictures.shown++ === 0) {
          this.tile.changed();
        }
      }
    } catch {
      // A picture that cannot be decoded is skipped; the next one comes within a second.
    } finally {
      pictures.decoding = false;
      pictures.pending = null;
    }
  }

  forgetPicture() {
    const had = this.pictures.shown > 0;
    this.pictures = { decoding: false, pending: null, shown: 0 };
    if (had) {
      this.tile.clear();
    }
  }
}
