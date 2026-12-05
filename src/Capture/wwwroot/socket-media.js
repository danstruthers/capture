// JPEG mode: pictures and PCM audio over the WebSocket, as binary messages (see protocol.js's
// parseMediaMessage). Each picture is drawn on its stream's tile; the sound is played by a PcmPlayer.

import { log } from './dom.js';
import { PcmPlayer } from './pcm-player.js';
import { AUDIO_MESSAGE, parseMediaMessage, pcmSamples, PICTURE_MESSAGE, STOPPED, VIDEO_MODE } from './protocol.js';
import { muted } from './playback.js';
import { invalidate } from './render-scheduler.js';
import { role } from './role.js';
import { session, Session, sourceName } from './session.js';
import { tiles } from './tiles.js';
import { videoMode } from './watch.js';

// The sound level meter: 16-bit samples peak at 32768, and between blocks the level falls by a
// fifth (and at each statistics poll by half, see stats.js), so that it dies away when no sound comes.
const PCM_FULL_SCALE = 32768;
const LEVEL_DECAY = 0.8;

/** Whether pictures and PCM audio come over the WebSocket: in JPEG mode, unless streaming is stopped. */
export function socketMediaFlows(s) {
  return s.state !== null && s.state.streaming.state !== STOPPED && videoMode(s.state) === VIDEO_MODE.jpeg;
}

/** A binary message from the capture client: a picture of one stream, or a block of sound. */
export function handleMedia(s, buffer) {
  const message = parseMediaMessage(buffer);
  if (!message || !socketMediaFlows(s)) {
    return; // late media, sent before streaming stopped or the mode changed
  }

  if (message.type === PICTURE_MESSAGE) {
    const source = s.state.sources.find((candidate) => candidate.number === message.number);
    if (!source) {
      return; // a stream from before a layout change
    }
    let counters = s.media.pictures.get(source.id);
    if (!counters) {
      counters = Session.pictureCounters();
      s.media.pictures.set(source.id, counters);
    }
    counters.received++;
    counters.bytes += message.payload.byteLength;
    showPicture(s, source.id, counters, message.payload);
  } else if (message.type === AUDIO_MESSAGE && role.playsAudio) {
    playPcm(s, pcmSamples(message.payload));
  }
}

async function showPicture(s, id, counters, jpeg) {
  if (counters.decoding) {
    // Still busy with an earlier picture: keep only the newest one waiting.
    if (counters.pending) {
      counters.skipped++;
    }
    counters.pending = jpeg;
    return;
  }

  counters.decoding = true;
  try {
    for (let next = jpeg; next; next = counters.pending, counters.pending = null) {
      const bitmap = await createImageBitmap(new Blob([next], { type: 'image/jpeg' }));
      const tile = tiles.get(id);
      if (session !== s || !socketMediaFlows(s) || !tile) {
        bitmap.close();
        return;
      }

      tile.draw(bitmap);
      counters.width = bitmap.width;
      counters.height = bitmap.height;
      bitmap.close();

      if (counters.shown++ === 0) {
        invalidate(); // the status line says live
      }
    }
  } catch (error) {
    log(`A picture of ${sourceName(id)} could not be shown: ${error.message}`, 'error');
  } finally {
    counters.decoding = false;
    if (counters.pending) {
      // The loop ended early (a picture failed, or the tile went away). The waiting picture is
      // dropped: shown later, it would be drawn after a newer one.
      counters.skipped++;
      counters.pending = null;
    }
  }
}

function playPcm(s, samples) {
  if (!s.media.pcm) {
    s.media.pcm = new PcmPlayer(s.state.audio.sampleRate, muted);
    invalidate(); // the browser may hold its sound back
  }

  s.media.pcmCounters.blocks++;
  s.media.pcmCounters.samples += samples.length;
  s.media.pcmCounters.bytes += samples.byteLength;

  let peak = 0;
  for (let i = 0; i < samples.length; i++) {
    peak = Math.max(peak, Math.abs(samples[i]));
  }
  s.media.pcmCounters.level = Math.max(peak / PCM_FULL_SCALE, s.media.pcmCounters.level * LEVEL_DECAY);

  s.media.pcm.play(samples);
}

/** Stops the sound and forgets the pictures: streaming stopped, the mode changed, or the connection closed. */
export function closeSocketMedia(s) {
  if (!s.media.pcm && s.media.pictures.size === 0 && s.media.pcmCounters.blocks === 0) {
    return; // nothing was open
  }

  s.media.pcm?.close();
  s.media = Session.noMedia();
  invalidate(); // the sound it was for has gone
  s.rateMemory = {};
  for (const tile of tiles.values()) {
    tile.clearPicture();
  }
}
