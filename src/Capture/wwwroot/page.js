// What the page's own address says: which window this is, how it gets its video, and where it
// connects. Read once at startup; nothing here touches the page, so it can be tested without one.
//
//   ?popout=<stream id>   this window shows that one stream (see role.js)
//   ?video=jpeg|h264      this window's own video method, whatever the capture client's
//   ?url=ws://host:port/  the capture client to connect to, instead of the one that served the page
//   ?autoconnect          connect to it on load
//   ?token=...            the token of the capture client (that served the page, or that ?call= calls)
//   ?sip=ws://host:port/  the WebSocket of a SIP server through which to call the capture client,
//   &call=<user>          as this SIP user (its --sip); connects on load (see sip-socket.js)
//   #relay=turn:...       the relay its connections may go through (see relay.js)

import { VIDEO_MODE } from './protocol.js';

/** Where the form starts when the page was not served over HTTP (and so not by a capture client). */
export const FALLBACK_URL = 'ws://localhost:8081/';

/**
 * The capture client that served this page, at the same address (ws:// for http://), with the
 * token from the page's own address (http://host:8081/?token=...); null for a page not served over HTTP.
 * @param {{protocol: string, host: string, search: string}} location the page's location
 */
export function ownAddress(location) {
  if (location.protocol !== 'http:' && location.protocol !== 'https:') {
    return null;
  }
  const address = new URL(`${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/`);
  const token = new URLSearchParams(location.search).get('token');
  if (token) {
    address.searchParams.set('token', token);
  }
  return address.href;
}

/**
 * The address that calls a capture client through a SIP server (sip-socket.js): the server's
 * WebSocket, with the user to call and the token. Null if the server's address is not a
 * WebSocket one.
 */
export function sipAddress(server, call, token) {
  let address;
  try {
    address = new URL(server);
  } catch {
    return null;
  }
  if (address.protocol !== 'ws:' && address.protocol !== 'wss:') {
    return null;
  }
  address.searchParams.set('call', call);
  if (token) {
    address.searchParams.set('token', token);
  }
  return address.href;
}

/**
 * What the page's address asks for.
 * @param {{protocol: string, host: string, search: string}} location the page's location
 * @returns {{popout: string|null, video: string|null, url: string, autoconnect: boolean}}
 *   popout: the stream a pop-out window shows (a ?popout= that names no stream is the main window);
 *   video: the window's own video method, or null to follow the capture client's;
 *   url: the address the form starts with; autoconnect: whether to connect to it straight away
 */
export function readPage(location) {
  const parameters = new URLSearchParams(location.search);
  const video = parameters.get('video');
  const served = ownAddress(location);
  const sip = parameters.get('sip') && parameters.get('call')
    ? sipAddress(parameters.get('sip'), parameters.get('call'), parameters.get('token'))
    : null;
  return {
    popout: parameters.get('popout') || null,
    video: Object.values(VIDEO_MODE).includes(video) ? video : null,
    // The page connects to the capture client that served it, straight away. ?sip= and ?call=
    // call one through a SIP server instead, straight away too; ?url=ws://host:port/ names
    // another one, and ?autoconnect connects on load to that too.
    url: sip || parameters.get('url') || served || FALLBACK_URL,
    autoconnect: sip !== null || served !== null || parameters.has('autoconnect'),
  };
}
