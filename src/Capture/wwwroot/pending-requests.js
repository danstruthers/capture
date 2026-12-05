// The requests this window sends the capture client, and how they went: a change asked for is
// shown as asked until the state confirms it (or for a while at most), and a refusal is shown
// where the request was made. Nothing here touches the page, so it can be tested without one.

/** How long the page shows a camera it asked for before the state confirms it: a camera takes a while to open. */
export const CAMERA_CONFIRM_MS = 10000;

/** How long the page shows the audio devices it asked for before the state confirms them. */
export const AUDIO_CONFIRM_MS = 3000;

/** The requests of one part of the page (the audio devices, the camera, or the rest of the settings and commands). */
export class PendingRequests {
  /**
   * @param {number} confirmMs how long a change asked for is shown before the page goes back to what the state says
   * @param {() => number} clock the time in milliseconds (performance.now)
   */
  constructor(confirmMs = 0, clock = () => performance.now()) {
    this.confirmMs = confirmMs;
    this.clock = clock;
    this.change = null;   // {value, request, until}: a change sent but not yet confirmed
    this.lastRequest = 0; // the id of the last request sent with track()
    this.error = null;    // why the last request was refused, until a new one is sent
  }

  /** A request (with id <request>) that changes something to <value>, shown as asked until the state has it. */
  ask(request, value) {
    this.change = { value, request, until: this.clock() + this.confirmMs };
    this.error = null;
  }

  /** A request with nothing to show while it is applied: only a refusal of it matters. */
  track(request) {
    this.lastRequest = request;
    this.error = null;
  }

  /** What was asked for and is not yet confirmed; undefined when nothing is. */
  get value() {
    return this.change?.value;
  }

  get waiting() {
    return this.change !== null;
  }

  /** Whether request <id> is one of these: the change not yet confirmed, or the last request tracked. */
  asked(id) {
    return (this.change !== null && id === this.change.request) || (this.lastRequest !== 0 && id === this.lastRequest);
  }

  /** The capture client refused the request: what was asked for is no longer shown, and why it was refused is. */
  refuse(message) {
    this.change = null;
    this.error = message;
  }

  /** A refusal is about something that has since changed, or a new request is on its way. */
  forgetError() {
    this.error = null;
  }

  /**
   * A new state: the change asked for is no longer shown once <confirmed>(the value asked for)
   * says the state has it, or when the page has waited long enough.
   */
  settle(confirmed) {
    if (this.change && (confirmed(this.change.value) || this.clock() > this.change.until)) {
      this.change = null;
    }
  }
}

/** This window's requests on one connection: the audio devices, the camera, and every other command or setting. */
export class SessionRequests {
  constructor(clock = () => performance.now()) {
    this.audio = new PendingRequests(AUDIO_CONFIRM_MS, clock);
    this.camera = new PendingRequests(CAMERA_CONFIRM_MS, clock); // the camera chosen (ask), and its frame rate (track)
    this.control = new PendingRequests(0, clock);                // only refusals: they are shown under Remote control
  }

  /** An error answering request <id>: the part of the page that sent it shows why. */
  refused(id, message) {
    const part = this.audio.asked(id) ? this.audio : this.camera.asked(id) ? this.camera : this.control;
    part.refuse(message);
  }
}
