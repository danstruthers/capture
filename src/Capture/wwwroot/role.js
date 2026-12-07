// What this window is: the main window, or a pop-out showing one stream. Everything that differs
// between the two is here.

import { addressFor, SOURCE_KIND } from './protocol.js';
import { sourceName } from './session.js';
import { deselected, popOut, popouts } from './watch.js';

/** What this window is for: see mainRole and popoutRole. Set once at startup (chooseRole). */
export let role = null;

/** Makes this window a pop-out for the stream <popout>, or the main window for null. */
export function chooseRole(popout) {
  role = popout ? popoutRole(popout) : mainRole();
}

/**
 * The main window shows the streams the person ticks (less those popped out), plays the sound and
 * holds the controls.
 */
function mainRole() {
  return {
    hasControls: true,
    playsAudio: true,
    socketAddress: (url) => url,
    /** The streams to show: the screens in the order they are arranged, then the cameras in order. */
    wantedSources: (sources) => sources
      .filter((source) => !deselected.has(source.id) && !popouts.has(source.id))
      .sort((a, b) => (a.kind === SOURCE_KIND.camera) - (b.kind === SOURCE_KIND.camera) || a.left - b.left || a.top - b.top || a.number - b.number),
    /** Title and text for the stage while streaming is on but no stream is shown. */
    describeNothingShown(state) {
      if (state.sources.length === 0) {
        return ['No screens to show', 'The capture client offers no screens right now.'];
      }
      return state.sources.every((source) => popouts.has(source.id))
        ? ['Every screen is in its own window', 'Close one of those windows, or press Bring back under Watch.']
        : ['No screen selected', 'Tick a screen under Watch.'];
    },
    /** Sets up a tile's window button. */
    setUpWindowButton(button, id) {
      button.title = 'Show this screen in a window of its own';
      button.addEventListener('click', () => popOut(id));
    },
    titleFor: () => null, // the page's own
  };
}

/**
 * A pop-out (?popout=<stream id>) is this same page in a window of its own, with its own
 * connection: it shows its one stream, silently, and nothing else.
 */
function popoutRole(id) {
  return {
    hasControls: false,
    playsAudio: false,
    // It asks for its one stream and no audio as it connects, so it is never sent anything else.
    socketAddress: (url) => addressFor(url, id),
    wantedSources: (sources) => sources.filter((source) => source.id === id),
    describeNothingShown: () => [`${sourceName(id)} is no longer captured`, 'The capture client changed its layout. Close this window.'],
    setUpWindowButton(button) {
      button.textContent = 'Close';
      button.title = 'Close this window. The screen goes back to the main window.';
      button.addEventListener('click', () => window.close());
    },
    titleFor: (state) => `${state?.sources.find((source) => source.id === id)?.name ?? id} – Capture Viewer`,
  };
}
