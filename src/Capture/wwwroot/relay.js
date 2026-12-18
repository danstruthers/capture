// The relay (a TURN server) this page's connections may go through when the browser and the capture
// client cannot reach each other directly, as when each is behind its own home router. Whoever
// serves the page gives it in the page's address, after the #, which a browser never sends to a
// server, so that the password is in no server's log:
//
//   #relay=<turn:host:port?transport=udp>   its address; again for each other one
//   &relay-user=<name>&relay-password=<password>
//
// The browser still prefers a direct way when there is one. The capture client needs no relay of
// its own, but has to know its address on the internet (its --stun): the relay lets in only the
// addresses the browser has named to it.

/** The ICE servers of every WebRTC connection this page makes: the relay, or none. Set once at startup (useRelay). */
export let iceServers = [];

/** Takes the relay from the page's own address. */
export function useRelay(location) {
  iceServers = relayIn(location.hash);
}

/**
 * The relay in a page's address, as RTCPeerConnection takes it. None if it is not all there, or
 * not a relay: a browser would refuse to make any connection with it.
 * @param {string|undefined} hash the address from its # on
 * @returns {Array<{urls: string[], username: string, credential: string}>}
 */
export function relayIn(hash) {
  const values = new URLSearchParams((hash ?? '').replace(/^#/, ''));
  const urls = values.getAll('relay').filter((url) => /^turns?:[^/\s]+$/.test(url));
  const username = values.get('relay-user');
  const credential = values.get('relay-password');
  return urls.length > 0 && username && credential ? [{ urls, username, credential }] : [];
}
