# The WebSocket protocol

How the viewer page, the overview and any other client talk to the capture client: the WebSocket's
messages, the binary framing of JPEG pictures and PCM sound, and the HTTP endpoints. For people
writing a client of their own, or changing the capture client.

## The WebSocket

A client connects to `ws://<host>:8081/`, or `ws://<host>:8081/?token=<token>` when the capture
client has tokens: a shared one, or each person's own from a people file (see
[Security](../README.md#security) and [People with tokens of their own](../README.md#people-with-tokens-of-their-own)); `wss://` when it serves HTTPS
(`--cert`). Text messages are JSON, with camelCase names and values (`"h264"`). The code that
defines them is [`ViewerProtocol.cs`](../src/Capture/Output/ViewerProtocol.cs) (the framing), with
[`ViewerMessages.cs`](../src/Capture/Output/ViewerMessages.cs) (what the capture client sends) and
[`ViewerRequests.cs`](../src/Capture/Output/ViewerRequests.cs) (what viewers send); this page
describes the same, and [`protocol.js`](../src/Capture/wwwroot/protocol.js) is the viewer page's
side.

From the capture client:

| Message | Meaning |
|---|---|
| `{"type":"state", "version":"1.0.0+5f1c2a9", "remoteControl":true, "layout":"separate", "recording":{…}, "streaming":{…}, "video":{…}, "sources":[…], "audio":{…}, "camera":{…}, "cameras":{…}, "privacy":{…}, "you":{…}, "webRtc":[…], "talkBack":{…}}` | Current state; sent on connect, on every change and once a second. `version` is what `capture --version` prints. `remoteControl` says whether this client may control the capture: false with `--no-remote-control`, and for a client whose token may only watch (the view-only token, or that of a person whose role is `view`). `you` says who the client is, by its token, `webRtc` how its streams reach it over WebRTC, and `talkBack` whether what a client that talks back sends is recorded. |
| `{"type":"error","message":"…","request":7,"code":null}` | A request was refused or failed, or a message could not be understood. `message` is written for the person who asked; `request` is the `id` of the request it answers, if that had one. `code` says what kind of error it is: `invalid` (a message this capture client does not understand: not JSON, no type or one it does not know, or a field it cannot take), `webrtc` (a WebRTC session could not be set up; ask for another with `restart`) or `refused` (the connection is not accepted: no token, the wrong one, or too many clients; the capture client closes it next, and trying the same address again will not help). A request that was understood, and then refused or failed, has no `code`. |
| `{"type":"offer","session":1,"sdp":"…","sources":{"1":"screen1","2":"screen2"}}` | WebRTC offer (H.264 and VP8 mode), with the stream each video section (by `mid`) carries. Its video sections offer H.264 alone in H.264 mode and VP8 alone in VP8 mode (RFC 7741 packetization, a 15-bit picture ID). For a client that talks back (`select`'s `talkBack`), the audio section is `sendrecv` (`recvonly` when the client asked for no sound, or the capture client has none) and, if it sends its camera, one more video section after the streams', `recvonly`, offering VP8 then H.264 and in no `sources`: the client answers them sending its tracks. Reply with the answer. `session` numbers this client's WebRTC sessions; see below. |
| `{"candidate":"…","sdpMid":"…","sdpMLineIndex":0,"session":1}` | ICE candidate. |
| `{"type":"close","session":1,"reason":"streaming stopped","failed":false}` | The capture client ended the session: close it. When `failed`, ask for a new one with `restart`. |

The parts of the state:

| Part | Fields |
|---|---|
| `recording` | `state` (`stopped`, `recording`, `paused`), `files` (the file names being written), `folder` (where they are saved, on the capture PC), `seconds` (recorded, pauses included, across all its files: segments, parts and changes of streams), `bytes`, `problem` (why the last recording stopped by itself: a write error or too little space; null once a new one starts), `saved` (how many files this run has finished, plus those moved off the PC by `--copy-to`: when it changes, a client that lists them asks again; the list is at `GET /recordings`, see [HTTP endpoints](#http-endpoints)), `pauseReason` (while paused, why: `manual`, `pci`, `privacy` or `break`; otherwise null) |
| `streaming` | `state` (`stopped`, `streaming`, `paused`), `viewers` (clients being sent media), `clients` (clients connected) |
| `video` | `mode` (`h264`, `vp8` or `jpeg`), `modes` (the modes this capture client offers, in that order: `vp8` only where it can encode VP8, which needs libvpx, vpx.dll beside the program), `frameRate` (the screens'), `jpegQuality`, `bitrateKbps` (the H.264 bit rate set for every stream; null when each works its own out, which its source's `bitrateKbps` says; VP8 viewers' encoder starts at the stream's H.264 bit rate) |
| each of `sources` | `id` (`screen1`, `screen2`, …, `desktop`, `region`, `window`, or `camera`, `camera2`, `camera3`, `camera4`), `number` (the screen number, 0 for the desktop, 101 for a region, 102 for a window, 100 for the first camera, 103, 104 and 105 for the others), `kind` (`screen`, `desktop`, `region` (`--region`), `window` (`--window`) or `camera`), `name`, `monitor` (for a screen, the name of the monitor showing it, when Windows has one), `screens` (those it is cut from: for a window, every screen), `primary`, position and size on the desktop (`left`, `top`, `width`, `height`; for the camera 0, 0 and its picture size; for a window, where it was when its stream began, and the stream's size: its pictures show it wherever it is now, at its own size or scaled down to fit), the encoded size (`videoWidth`, `videoHeight`), `frameRate`, `bitrateKbps`, `capturing` (whether anything uses it), `viewers` (clients receiving it), `capture` (the capture method, for the camera its mode: `camera, NV12 1920x1080 at 30 fps`), `encoder`, `hardware`, `gpuPath` (whether its pictures go to the H.264 encoder without leaving the GPU now: `--gpu-path`), and `problem` (why its pictures are missing, frozen or wrong: the PC is locked, a screen in HDR mode whose picture cannot be converted, a camera that stopped; to a client that gets VP8, also a stream whose VP8 encoder failed; null when they are fine) |
| `camera` | The first camera, as a capture client that captured one camera at most sent it, so that a client made for one camera still works: `selected` (the id of the camera it captures, or null), `frameRate`, `mode` (how it runs, for display), `problem` (why it is not delivering pictures, or why the last one asked for could not be used), `devices` (each camera's `id`, `name` and whether the first camera captures it: `selected`) |
| `cameras` | Every camera: `max` (the most there can be at once: 4), `streams` (each camera in order, the first, `camera`, always there, the others from when they are added until they are removed, also while switched off: `id`, its stream id; `selected`, the id of the camera it captures, or null while it is off or the camera chosen could not be used; `frameRate`, its own; `mode`; `problem`, as for `camera`), `devices` (each camera there is, and each captured even once unplugged: `id`, `name`, and `stream`, the id of the stream that captures it, or null) |
| `audio` | `enabled`, `selected` (the ids being recorded), `source` (`microphone`, `desktop`, `both` or `none` when the selection is just default devices, otherwise `devices`), `sampleRate` (of the PCM audio viewers get in JPEG mode: 8000; over WebRTC they get Opus at 48000, and recordings have 48000), `channels` (how the recordings' sound is laid out: `mono`, or `split` with the recording devices on the left and the playback devices on the right; viewers get the mono mix either way; set at startup with `--audio-channels`, and `configure` cannot change it), `devices` |
| `privacy` | `redactions` (each one's `id`, `kind` (`pci`, `sensitive` or `display`), `left`, `top`, `width`, `height` in desktop pixels, `video` (`blank` or `blur`), `color` (for a blank one: `black`, `white` or `gray`), `audio` (`none`, `mute` or `garble`), `fixed` for those set with `--redact` or kept by a privacy rule, which cannot be changed, and `rule`, the privacy rule that keeps one over a window (null for the others); those set with `--redact` first, then the rules', then the others oldest first: the order they are painted in), `screens` (the screens paused on their own: `screen`, its number, and `reason`), `camera` (why the cameras, every one of them together, are paused on their own, or null), `microphone` and `speakers` (why each is paused on its own, or null), `audio` (what the redactions do to the sound now: `none`, `mute` or `garble`; muting wins). See [Privacy](../README.md#privacy). |
| `you` | `name` (the person in the capture client's people file whose token the client gave; null for a shared token, and when none is needed) and `role` (`control`, or `view`: what the token lets it do; `remoteControl` says whether it may control now). Each client is sent its own. A person's name or role can change while connected, when the people file changes; a client whose person was taken out of the file, or whose role went down, is disconnected. |
| `webRtc` | For a client with a WebRTC session, how each stream it receives reaches it (see [On a slow network](../README.md#on-a-slow-network)), one entry per stream: `source` (the stream's id), `codec` (`h264` or `vp8`), `estimateKbps` (the stream's share of what the client's network is reckoned to take), `reduced` (in H.264, whether it is sent from a second encoder, at a lower bit rate and perhaps size or frame rate, because the network cannot take it as it is recorded; in VP8, whether the stream's VP8 encoder, which follows the slowest of its VP8 clients, runs below the stream's own bit rate), and the `width`, `height`, `frameRate` and `bitrateKbps` of what is sent. Each client is sent its own. `null` for a client without a WebRTC session, for one on the capture PC itself (which gets no congestion control), and when the capture client runs with `--no-congestion-control`. |
| `talkBack` | `recordedOn`: the name of the playback device the capture PC plays callers' sound on, when that device is recorded with all it plays, so that what a client talking back says is recorded and other viewers hear it (every playback device is recorded; see [Talking back](../README.md#talking-back)); `null` while callers are not recorded, as they are not meant to be. The viewer page tells whoever talks back. |

Each entry of `audio.devices`:

- `id`: the Windows endpoint ID, or `default-input` / `default-output` for the entries that stand
  for Windows' default recording and playback device;
- `kind` (`input` for recording devices, `output` for playback devices), `name`, `default`
  (whether it is Windows' default), `present` (connected), and for the default entries `device`,
  the name of the device they stand for;
- `selected`, `status` (`off`, `idle`, `starting`, `capturing` or `unavailable`), `problem`
  (why it is unavailable) and `format` (what it delivers while captured).

To the capture client:

| Message | Meaning |
|---|---|
| `{"type":"select","sources":["screen1"],"audio":true,"video":"jpeg"}` | Which streams this client wants, whether it wants sound, and how it gets its video: `"h264"` or `"vp8"` (WebRTC; VP8 for a browser that cannot play H.264, refused where the capture client cannot encode VP8, which `video.modes` says) or `"jpeg"` (pictures over the WebSocket) for this client alone, or `null` (or no `video`) for the capture client's video mode. A change between H.264 and VP8 replaces the client's WebRTC session with one in the other codec. Optionally `"maxFps":1` (0.1 to 60): at most that many JPEG pictures of each stream a second, each the newest there is when its turn comes (the overview of several PCs asks for one); without it, or `null`, every picture. It does not limit H.264 over WebRTC, and the capture client still encodes its JPEG pictures at the screens' frame rate for whichever client wants the most. Optionally `"talkBack":{"audio":true,"video":true}`: the client talks back, sending its microphone, its camera or both over WebRTC, to be played and shown at the capture PC and nowhere else; without it, or `null`, it sends nothing. A change of `talkBack` replaces the client's WebRTC session with one that takes what it sends (below). Each `select` says it again. Until a client says, it gets everything, in the capture client's mode. Allowed even when remote control is off. |
| `{"type":"command","target":"recording","action":"start","id":7}` | `target`: `recording` or `streaming`; `action`: `start`, `stop`, `pause`, `resume`. Pausing a recording can say why: `"reason":"pci"` (`manual`, the default, `pci`, `privacy` or `break`); see [Pauses](../README.md#pauses). `"action":"mark"` on the recording puts a marker in its event logs, with an optional `"label"` (at most 200 characters). The targets `screen` (with `"screen":2`, its number), `camera` (every camera together), `microphone` and `speakers` pause and resume just that, also with a reason: `{"type":"command","target":"screen","screen":2,"action":"pause","reason":"pci"}`; see [Paused on their own](../README.md#paused-on-their-own). |
| `{"type":"redact","action":"add","kind":"pci","left":100,"top":80,"width":400,"height":120,"id":9}` | Hides an area: `kind` is `pci`, `sensitive` (both also do something to the sound) or `display`; the area is in desktop pixels, or with `"screen":2` relative to that screen, or with `screen` alone all of it; `"screen":"all"` is every screen. `video` is `blank` (the default; `color` `black`, the default, `white` or `gray`) or `blur`; `audio`, for `pci` and `sensitive` only, is `mute` (the default) or `garble`. The area is cut to the screens being captured, and refused if less than 4 pixels each way of it is on them. `"action":"update"` with `"redaction":<id>` moves or resizes one (a new area or screen) or changes any of `kind`, `video`, `color` and `audio`; `"action":"remove"` with `"redaction":<id>` ends one; `"action":"clear"` ends all but those set with `--redact`, which cannot be changed. The new redaction is in the next state, with the highest `id`. |
| `{"type":"configure","frameRate":15,"id":8}` | Also `"layout":"separate"\|"desktop"` (refused when the capture client captures a region or a window), `"videoMode":"h264"\|"vp8"\|"jpeg"` (`vp8` refused where the capture client cannot encode VP8), `"camera":"<id from camera.devices>"\|"none"` (`false` or `null` mean `none` too) and `"cameraFrameRate":15` for the first camera, `"cameras":[…]` for any camera (below), `"bitrateKbps":2500` (100-100000, or 0 to work it out for each stream again), `"jpegQuality":40` (1-100), `"audioDevices":["default-input","{0.0.0.00000000}.{…}"]` (exactly the devices to record) and `"audioSource":"microphone"\|"desktop"\|"both"\|"none"` (shorthand for the default devices). Every setting is checked before any is applied, against what there is too (audio on, the cameras and audio devices connected, the screens there): a request that cannot be carried out changes nothing, and its error names the setting (for a camera, its stream id: `camera2: …`). They are applied in this order: frame rate, bit rate and JPEG quality, cameras, video mode, layout, audio; only a device that fails as it is opened can leave the ones before it applied. |
| `{"type":"configure","cameras":[{"id":"camera2","device":"<id>","frameRate":15}],"id":10}` | Changes cameras, each entry one camera, the others as they are. `id` is the camera's stream id (`camera`, `camera2`, `camera3` or `camera4`); `device` the id of a camera from `cameras.devices` to capture there (a camera not there yet is added), or `"none"` (`false`, `null`) to switch it off, when it stays to be switched on again; `frameRate` its own frame rate (1-60); `"remove":true` (with nothing else) takes it away, and its stream ends; the first camera is always there, so removing it switches it off. An entry without `id`, `{"device":"<id>"}`, adds a camera as the first stream id free that no other entry of the request names, refused when there are 4 already. A camera can be captured in one place only: choosing one that another camera captures is refused, unless the same request switches that one off or removes it (those come first). `camera` and `cameraFrameRate` are the same as an entry for `camera`, so one request cannot have both. |
| `{"type":"answer","sdp":"…","session":1}` | WebRTC answer. |
| `{"candidate":"…","sdpMid":"…","sdpMLineIndex":0,"session":1}` | ICE candidate. |
| `{"type":"restart","session":1}` | The session failed on this side (or the capture client closed it as `failed`): set up a new one. Ignored if that session has been replaced already. Allowed even when remote control is off. |

`command`, `redact` and `configure` need remote control and a token that may control (the full
token, or that of a person whose role is `control`): with
`--no-remote-control`, or from a client whose token may only watch, each is refused
with an error saying so (without a `code`; the client stays connected). `select`, `restart`, the
answer and ICE candidates are always allowed.

`id` is optional; an `error` refusing the request carries it back, so a client can tell which of
its requests failed. A client can also choose up front, in the address:
`ws://host:8081/?select=screen2&audio=0&video=jpeg` (a `video` this capture client does not
offer is ignored, and the client follows the capture client's mode).

WebRTC sessions are numbered per connection, from 1. The answer and ICE candidates carry the
`session` of the offer they belong to, and each side ignores signaling for any session but its
current one, so nothing meant for a session that was replaced reaches the next. Only `offer`
and `close` start and end a session; the state does not (a state can be older than the offer
that follows it). A change of streams sends a new offer only to the clients that watch a stream
that is new or was replaced; a client that later selects such a stream gets a new offer then.

A `select` whose `sources` is not a list of stream ids, whose `audio` is not `true` or `false`,
whose `video` is not `h264`, `vp8`, `jpeg` or `null`, whose `maxFps` is not a number from 0.1 to 60,
or whose `talkBack` is not an object whose `audio` and `video` are `true` or `false` (or `null`),
is refused with an `invalid` error. Both sides
ignore fields they do not know, except that `configure` refuses a setting it does not know, so
that a mistyped one changes nothing. A field that is `null` counts as not given, except where
`null` says something (`video`: the capture client's mode; `camera`, and a camera's `device`: none), and in `select`'s
`sources`, where it is refused: not giving `sources` means every stream.

In JPEG mode, media arrives as binary messages: a type byte, the stream number, a 64-bit
little-endian timestamp in 100 ns units, then the payload.

| Type | Payload |
|---|---|
| `1` | A JPEG picture of the stream with that number (100: the first camera). |
| `2` | 20 ms of 16-bit little-endian PCM, 8 kHz mono (stream number 0). |

The stream number is a handle: look it up in the state's `sources[].number` rather than reading
meaning into it. A client ignores binary messages of a type it does not know, as it ignores
unknown fields and message types in JSON.

## Over a SIP call

SIP goes over TCP, UDP or TLS (`--sip …;transport=tls`). What follows is the same over each, except
that over TLS a phone's media are SRTP instead of plain RTP: every medium offered has to be
`RTP/SAVP` with its key in the SDP (`a=crypto`, RFC 4568, `AES_CM_128_HMAC_SHA1_80` or `_32`), and
is answered, or offered by the capture client, the same way; another offer gets `488`. The
capture client then also sends, as a call's media start (every second for the first five) and on each medium
it has sent nothing on for 15 seconds, an RTP packet with a payload type neither side has agreed on, or,
where it may send no RTP, the four bytes `CR LF CR LF`: they keep the way open through routers (RFC 6263)
and are to be ignored.

A client can also reach a capture client registered with a SIP server (`--sip`) by calling its SIP
user, through that server, instead of opening the WebSocket. The INVITE's SDP offers one WebRTC
data channel (`m=application … UDP/DTLS/SCTP webrtc-datachannel`) and no other media, with all its
ICE candidates in the offer: the call has no way to send candidates found later. The token goes in
an `X-Capture-Token` header, and what would be the rest of the WebSocket address's query string
(`select`, `audio`, `video`) in `X-Capture-Query`, as in `X-Capture-Query: select=screen2&audio=0`.

The capture client answers `200` with its side of the connection, its candidates in the SDP. With
`--stun`, it first waits for the address the STUN server sees it at, 3 seconds at most: a client that
comes through a relay (TURN) reaches it at no other. Or it
refuses the call before answering, with the reason phrase written for the person: `403` without
one of its tokens, `486` when it has as many clients as it takes, `488` for an offer without a data
channel (without one, a phone's plain RTP offer: below). With `--sip-trust`, a call from the server without the header is let in to watch (the SIP server has decided it may call) if it offers a data channel or carries `X-Capture-Watch: 1`; any other is a call to the capture client's own phone, which rings (below). Any INVITE or OPTIONS that does not come from the server, from its address and port over the transport registered on, is refused with `403`. Such a server can name the caller, for the person at the capture PC, in an `X-Capture-Viewer` header: a display string, percent-encoded UTF-8 in the characters `encodeURIComponent` leaves (`A-Z a-z 0-9 - _ . ! ~ * ' ( )` and `%`), as in `X-Capture-Viewer: Front%20desk%20(400001)`. The capture client decodes it and reads nothing else into it. It ignores the header without `--sip-trust`, and when it is empty, malformed (another character, a `%` without two hex digits, bytes that are not UTF-8), longer than 4096 characters, or there is more than one; the caller is then named by the user of its From address, or else "Someone". The name is shown as plain text, on one line, at most 100 characters. Once the client opens a data channel labelled `viewer` on the answered call, everything
above happens over it: text messages are the same JSON, and binary ones the same framing. The
channel carries the state, the requests, and the signaling of the media sessions, whose video and
sound go in sessions of their own as for any client. A message larger than the client's
`a=max-message-size` (64 KB when its offer gives none) cannot go over the channel: a JPEG picture
or block of sound that large is left out. Either side ends the call with a `BYE`. The channel or
the connection closing ends it too, as does the capture client letting the client go.
[`sip-socket.js`](../src/Capture/wwwroot/sip-socket.js) is the viewer page's side, and
[`SipEndpoint.cs`](../src/Capture/Output/SipEndpoint.cs) the capture client's.

A phone's call, as a PBX bridges one, offers plain RTP (`RTP/AVP`) sound, and maybe video, instead
of a data channel; the token comes in the same header, and its name in `X-Capture-Viewer` (else
its number, from the From address). The capture client answers with Opus, G.711 (mu-law or
A-law) or G.722 sound, as the offer allows (G.722 with its 8 kHz RTP clock, 160 bytes
every 20 ms), and, if the offer takes H.264, one H.264 video track (packetization mode 1,
`profile-level-id=42e01f`). The track carries the stream named by `select` in `X-Capture-Query`,
or else the first screen, from that stream's live encoder. Both are `sendrecv` (the video
`recvonly` when there is no stream to send): the call is two-way, and what the phone sends (its
sound in any of those codecs, its camera in H.264) is played and shown at the capture PC and
nowhere else. A frame of its camera that cannot be decoded gets a PLI.

### The capture client's phone

The SIP account is a phone too (R37). With `--sip-trust`, an INVITE from the server that offers
plain RTP sound and carries neither `X-Capture-Watch` nor `X-Capture-Token` is a phone call: the
capture client answers `180 Ringing` at once and rings at the PC. The person there answers it
(`200` with an answer of G.722, G.711 mu-law or A-law, or Opus, and H.264 if offered, as for a
phone that watches) or declines it (`486 Busy Here`). It is also turned away with `486` while Do
not disturb is on (reason phrase `Do Not Disturb`), or while two calls are going on already. A
`CANCEL` ends it as a missed call. The caller is named by `X-Capture-Viewer`, as above, or else by
the From display name, or else its number. The server marks a call to watch with
`X-Capture-Watch: 1` (it adds it to the token calls of viewer pages and to the `*9` calls it
bridges from phones, and strips it from anything a phone sends); a viewer page's call, which offers
a data channel, is to watch with or without it.

Calls it places are INVITEs to `sip:<dialed>@<server>` (`#` as `%23`), From its own address of
record, sent over the connection it registered on. It answers a `401` or `407` with the account's
user and password (`--sip-password`). The offer is `RTP/AVP` sound (G.722, PCMU, PCMA, Opus, and
`telephone-event`) and H.264 video (payload type 96, `packetization-mode=1`,
`profile-level-id=42e01f`), both `sendrecv`. **Call for help** calls `sip:0@<server>`, which the
server sends to the help line of the capture client's group. A `183` with SDP is early media, and is played; a
`180` without it plays a ringback tone at the PC. A final refusal ends the call and is shown as
its status and reason phrase (`404 Not Found`).

In a call, either side can hold it with a re-INVITE: the capture client sends `a=sendonly` to
hold and `a=sendrecv` to resume, and takes `sendonly` or `inactive` from the other side as being
held, sending nothing until it is resumed. The dial pad's keys go as RFC 4733 telephone events
(0–9, `*` as 10, `#` as 11) on the sound's RTP. Video is sent only on the call talked on (answered,
held by neither side), from the stream's live encoder: the first camera on, or a screen the person
chose. The PLI and FIR in the other side's RTCP ask for a key frame.

## HTTP control requests

A program that would rather not hold a WebSocket open can send one `command`, `configure` or
`redact` request as an HTTP `POST /control?token=...`, with the request (the same JSON) as the
body: `{"type":"command","target":"recording","action":"pause","reason":"pci"}`. The
answer is `204` when it was done; otherwise the `error` message above, as JSON, with `400` for a
request that could not be understood, `409` for one that was refused, `500` for one that failed
and `403` for a client that may not ask. Who may ask is as for the recordings (see
[Security](../README.md#security)): a token that may only watch is not enough. The log and the
recordings' event logs name the person whose token it came with. On the PC itself,
`capture --pause` and `capture --resume` do the same without the server.

## HTTP endpoints

Everything is served on the one port (8081 unless `--port` says otherwise), over HTTPS with a
certificate. Who may reach each is under [Security](../README.md#security).

| Request | Answer |
|---|---|
| `GET /` | The viewer page; its files beside it (`/viewer.js`, ...). |
| `GET /overview` | The overview of several PCs (see [the README](../README.md#overview-of-several-pcs)). |
| `GET /` with `Upgrade: websocket` | The WebSocket above. |
| `GET /recordings` | The files this run has recorded, as JSON; `GET /recordings/{id}` downloads a finished one (as `video/mp4`, or as `application/octet-stream` for one encrypted with `--encrypt-to`, `name.mp4.enc`), or answers `410 Gone` for one moved off the PC by `--copy-to`. |
| `POST /control` | One request, as [above](#http-control-requests). |
| `GET /health`, `GET /metrics` | How the capture client is doing, as JSON (with who is connected: `connected`, each client's `name` and `role` as in the state's `you`) or in the Prometheus text format (see [Running unattended](../README.md#running-unattended)). |
