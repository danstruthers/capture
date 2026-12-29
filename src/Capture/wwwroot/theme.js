// Dark or light, for the viewer pages: Windows' own setting (as the browser tells it) until the
// button at the top picks one, which this browser remembers. theme.css holds each mode's look, chosen
// by data-theme on <html>.
//
// Not a module: it runs before the page is drawn, so that it is never seen in the other mode first.
// Inside the phone system's admin UI, which shows the viewer page in a frame, the mode picked there
// holds here too (both remember it under the same name, on the same site), and the button is its.

(() => {
  const KEY = 'theme';
  const root = document.documentElement;
  const light = window.matchMedia('(prefers-color-scheme: light)');
  const framed = window.parent !== window;
  let picked = null; // here, where the browser remembers nothing

  function saved() {
    let mode = null;
    try {
      mode = window.localStorage.getItem(KEY);
    } catch {
      // It remembers nothing.
    }
    return mode === 'dark' || mode === 'light' ? mode : picked;
  }

  function show() {
    root.dataset.theme = saved() ?? (light.matches ? 'light' : 'dark');
    document.getElementById('theme-switch')?.setAttribute('aria-label', `Switch to ${root.dataset.theme === 'dark' ? 'light' : 'dark'} mode`);
  }

  function pick() {
    picked = root.dataset.theme === 'dark' ? 'light' : 'dark';
    try {
      window.localStorage.setItem(KEY, picked);
    } catch {
      // Until the page is closed, then.
    }
    show();
  }

  show();
  light.addEventListener('change', show);
  window.addEventListener('storage', (event) => {
    if (event.key === KEY) {
      show();
    }
  });
  document.addEventListener('DOMContentLoaded', () => {
    const button = document.getElementById('theme-switch');
    button.hidden = framed;
    button.addEventListener('click', pick);
    show();
  });
})();
