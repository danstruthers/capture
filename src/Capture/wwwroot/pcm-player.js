// Playback of the raw PCM audio the capture client sends in JPEG mode.

/** 16-bit samples run from -32768 to 32767: dividing by this gives the -1 to 1 Web Audio plays. */
const PCM_FULL_SCALE = 32768;

// How far ahead of the present the blocks are scheduled, in seconds. Playback starts (and starts
// again, once it has caught up with the data) this far ahead, so that a late block leaves no gap.
const START_AHEAD = 0.1;
/** Less than this in hand counts as caught up with the data: start again with START_AHEAD. */
const CAUGHT_UP = 0.02;
/** More than this queued is far too much (a burst after a stall, a throttled tab, a slower clock here). */
const TOO_FAR_AHEAD = 0.6;
/** Too much queued is dropped until no more than this is left: a margin a little above START_AHEAD. */
const DRAINED = 0.15;

/**
 * Plays blocks of 16-bit PCM as they arrive. Each block is scheduled to start exactly where the
 * previous one ends, a little behind the moment of arrival so that late blocks leave no gap.
 */
export class PcmPlayer {
  /**
   * @param {number} sampleRate the stream's rate (the state's audio.sampleRate)
   * @param {boolean} muted whether to start silent
   */
  constructor(sampleRate, muted) {
    this.sampleRate = sampleRate;
    try {
      // A context running at the stream's own rate plays consecutive blocks sample-exactly.
      this.context = new AudioContext({ sampleRate, latencyHint: 'interactive' });
    } catch {
      this.context = new AudioContext({ latencyHint: 'interactive' });
    }
    this.gain = this.context.createGain();
    this.gain.connect(this.context.destination);
    this.nextTime = 0;
    this.draining = false;
    this.setMuted(muted);
  }

  /** Whether the browser is holding the sound back until someone clicks the page. */
  get suspended() {
    return this.context.state === 'suspended';
  }

  /** Seconds of audio scheduled but not yet played. */
  get buffered() {
    return Math.max(0, this.nextTime - this.context.currentTime);
  }

  /** @param {Int16Array} samples */
  play(samples) {
    const buffer = this.context.createBuffer(1, samples.length, this.sampleRate);
    const channel = buffer.getChannelData(0);
    for (let i = 0; i < samples.length; i++) {
      channel[i] = samples[i] / PCM_FULL_SCALE;
    }

    const now = this.context.currentTime;
    const ahead = this.nextTime - now;
    if (ahead < CAUGHT_UP) {
      this.nextTime = now + START_AHEAD; // starting, or caught up with the data: put some in hand
      this.draining = false;
    } else if (ahead > TOO_FAR_AHEAD) {
      // Far too much queued. Blocks arrive as fast as they play, so dropping only the ones above
      // TOO_FAR_AHEAD would keep the sound that far behind for good: drop until it is back to DRAINED.
      this.draining = true;
    }

    if (this.draining) {
      if (ahead > DRAINED) {
        return;
      }
      this.draining = false;
    }

    const source = this.context.createBufferSource();
    source.buffer = buffer;
    source.connect(this.gain);
    source.start(this.nextTime);
    this.nextTime += buffer.duration;
  }

  setMuted(value) {
    this.gain.gain.value = value ? 0 : 1;
  }

  resume() {
    return this.context.resume();
  }

  close() {
    this.context.close().catch(() => {});
  }
}
