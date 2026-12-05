// When the page is drawn. Whatever changes what the page shows calls invalidate(); the page is then
// drawn once, as soon as the code running now has finished, however many changes it made. Nothing
// here touches the page, so it can be tested without one.
//
// The drawing waits for a microtask rather than an animation frame: a browser holds animation
// frames back in a window that is hidden or in the background, and the page has to keep up with
// the capture client there too (its pop-outs closing, a connection lost).

let renderer = null;
let scheduled = false;

/** Sets what drawing the page does: viewer.js's render(). */
export function setRenderer(render) {
  renderer = render;
}

/**
 * Asks for the page to be drawn again. A render function must not call this (it would draw for
 * ever): it only draws what is there.
 */
export function invalidate() {
  if (scheduled) {
    return;
  }
  scheduled = true;
  queueMicrotask(() => {
    scheduled = false;
    renderer?.();
  });
}
