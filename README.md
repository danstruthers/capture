# Capture

A Windows console application that captures the screens, a camera and audio, records them to MP4
and streams them to viewers. It serves its own web page for watching and remote control.

- **Screens**: each screen as its own stream, or the whole desktop (every screen, arranged as on
  the desktop) as one stream; or only a region of the desktop (`--region`), or only one window,
  followed as it moves (`--window`), for demos, tutorials and smaller files.
- **Camera**: any camera connected to the PC can be captured as well, as a stream of its own, at
  a frame rate of its own (30 fps unless you choose another); or shown in a corner of the screens'
  streams (`--camera-inset`), so that one file has both.
- **Video**: H.264, encoded once per stream and used for both the MP4 files and the live stream.
  A hardware encoder is used when the machine has a working one; otherwise the Microsoft software
  encoder.
- **Audio**: mixed from any number of audio devices, recording devices (microphones, line in) and
  playback devices (recorded as what they play), into 16-bit PCM at 48 kHz mono; by default, the
  Windows default microphone. A limiter keeps loud sound from clipping. That is stored as AAC in
  the MP4 files, and sent to viewers as Opus at 48 kHz over WebRTC, so that they hear what the
  recording has (G.711 at 8 kHz to a browser that does not take Opus), or cut down to 8 kHz as PCM
  over the WebSocket. With `--audio-channels split` the files are stereo instead, the recording
  devices (the agent) on the left and the playback devices (the customer) on the right.
- **Streaming**: WebRTC (H.264 + Opus), or as a fallback JPEG pictures and raw PCM over a WebSocket.
- **Remote control**: viewers can start, stop, pause and resume recording and streaming, change the
  frame rate, switch the screen layout and the video method, switch the camera on or off, choose
  which camera and set its frame rate, and see every audio device and choose which ones are
  recorded.
- **Privacy**: hide areas of the screens (redactions), drawn with the mouse in the viewer or sent
  by any client, in every recording and stream: blank (black, white or grey) or blurred beyond
  reading. Redactions of card details or other sensitive data also mute the sound, or garble it
  into a "wah-wah" that cannot be understood. Areas can be hidden always (`--redact`), every screen
  at once, and one screen, the camera, the microphones or the speakers can be paused on their own.
  Rules can do it without anyone remembering to (`--privacy-rule`): cover every window of a
  program or with a title, following it as it moves, or pause the recording while one is in front.
- **Viewer**: shows each screen, and the camera, in its own tile; you choose which ones to watch,
  zoom each one with the mouse wheel, and pop any of them out into a window of its own.

Media Foundation does the conversion, encoding, resampling and MP4 writing. The code calls it
through [TerraFX.Interop.Windows](https://github.com/terrafx/terrafx.interop.windows), which
declares the Windows SDK for C#.

## Requirements

- Windows 10 or later, with an interactive desktop session
- .NET 10 SDK to build; to run a build elsewhere, the .NET 10 runtime and the ASP.NET Core 10
  runtime (the viewer's web server is ASP.NET Core's Kestrel; see [Publishing](#publishing))
- A current Chromium-based browser or Firefox for the viewer

## Quick start

```powershell
dotnet run --project src/Capture   # records every screen and waits for viewers
```

Open <http://localhost:8081> in a browser to watch: the page connects by itself. Stop the
capture client with Ctrl+C; that
finalizes the MP4 files, which are in `Videos\Capture` unless you set `--output-dir`. The
capture client says at startup how much an hour of recording takes, and warns when the folder has
less room than that. `--no-record` starts it just for watching.

Useful variations:

```powershell
capture --list-devices                    # screens (with their monitors), cameras (with their modes), audio devices, H.264 encoders
capture --camera 1 --camera-fps 15        # the first camera as well, at 15 fps
capture --camera 1 --camera-max-height 720   # ... at most 720 tall (1080 unless set)
capture --layout desktop                  # all screens as one stream
capture --screens 1                       # only screen 1
capture --region 0,0,1280,720             # only this part of the desktop (desktop pixels), as one stream
capture --region 2:0,0,1280,720           # ... the top-left 1280x720 of screen 2
capture --window "*Notepad*"              # only the first window whose title matches, following it
capture --window "process=excel"          # ... the first window of Excel
capture --camera 1 --camera-inset bottom-right/25   # the camera in a corner of the screens' video: one file
capture --no-record --no-stream           # start idle; begin from the viewer
capture --fps 15 --max-width 1280         # less CPU and bandwidth
capture --audio-source both               # default microphone + what the default speakers play
capture --audio-source both --audio-channels split   # ... in stereo: microphone left, speakers right
capture --audio-device 2 --audio-device Headphones   # particular devices (numbers from --list-devices)
capture --video-mode jpeg                 # JPEG pictures instead of WebRTC
capture --no-server -o demo.mp4           # just record: demo-screen1.mp4, … (demo.mp4 with one stream)
capture --output-dir D:\Recordings        # save recordings somewhere other than Videos\Capture
capture --copy-to \\fileserver\recordings # move each finished file to a share: see "Running unattended"
capture --bind 0.0.0.0                    # viewers on other PCs too: see "Watching from another PC"
capture --bind 0.0.0.0 --cert capture.pfx # ... over HTTPS and WSS (the password in CAPTURE_CERT_PASSWORD)
capture --view-token <secret>             # a second token that may only watch: see Security
capture --no-tray                         # no icon in the notification area: see "Running unattended"
capture --install-logon-task --segment 600   # start like this at each sign-in: see "Running unattended"
```

`capture --help` lists every option, and `capture --version` prints the version and the commit it
was built from.

## Configuration

Settings can come from `capture.json`, looked for in the current directory and then next to
`capture.exe`. Its keys are the command-line option names without the dashes (`videoMode` or
`video-mode`), and the command line overrides the file; a list given on the command line
(`--audio-device`, `--allow-origin`, `--screens`, `--redact`) replaces the file's. On/off options can be
written `"record": false` in the file and `--record`, `--no-record` or `--record=false` on the
command line. The `capture.json` that comes with the program has the settings most often changed,
all commented out, so the program's own defaults apply until you change one; `capture --help`
lists the rest.

```jsonc
{
  "layout": "separate",          // "separate" (a stream per screen) or "desktop" (one stream)
  "screens": [1, 2],             // which screens; leave out for all
  "fps": 30,                     // 1-60; viewers can change it while running
  "camera": "Live Camera",       // a camera to capture as well, by part of the name or number; leave out for none
  "cameraFps": 30,               // 1-60, the camera's own; viewers can change it too
  "cameraInset": "bottom-right/25", // the camera in a corner of the screens' streams instead of a file of its own
  "videoMode": "h264",           // "h264" (WebRTC) or "jpeg" (pictures over the WebSocket)
  "audioSource": "microphone",   // Windows' default devices: "microphone", "desktop", "both" or "none"
  "audioDevice": ["Headset"],    // particular devices, by part of the name or number (see below)
  "audioChannels": "mono",       // "mono", or "split": recording devices left, playback devices right
  "outputDir": "D:\\Recordings", // where recordings are saved (default: Capture in Videos)
  "container": "fmp4",           // "fmp4" (fragmented: survives a crash) or "mp4" (the usual layout)
  "copyTo": "\\\\fileserver\\recordings\\%COMPUTERNAME%", // move each finished file there; see Running unattended
  "record": true,                // start recording at launch
  "stream": true,                // start streaming at launch
  "bind": "127.0.0.1",
  "port": 8081,
  "redact": ["1:0,1040,1920,40/gray"], // areas always hidden (black, white, gray or blur); see Privacy
  "privacyRule": ["redact:pci/blur; window=*Payment*"], // windows kept out by themselves; see Privacy
  "tray": true,                  // the notification-area icon that shows the recording; false for none
  "token": "choose-a-long-secret", // viewers open http://host:8081/?token=…; see Security
  "viewToken": "another-long-secret", // a second token, with which viewers may only watch
  "cert": "C:\\Certificates\\capture.pfx" // serve HTTPS and WSS; the password in "certPassword" or CAPTURE_CERT_PASSWORD
}
```

Screens and cameras are numbered from 1, in the order `capture --list-devices` shows them.
Audio devices and cameras are found the same way: by number, by the id Windows gives them, by
whole name, or by part of the name that only one of them has (case and extra spaces do not
count). Their numbers change as devices are plugged in or out, so a saved setting is better off
with a name.
`--camera none` on the command line undoes a camera named in the file (in the file, `"camera": "none"` or `false`).

**A region or a window instead of the screens.** `--region` (`"region"`) makes one part of the
desktop the one stream of the screens: `left,top,width,height` in desktop pixels (as
`--list-devices` shows the screens), `screen:left,top,width,height` relative to that screen's
top-left corner (it moves with the screen), or a screen's number for all of it. It is cut from
the screens it overlaps; parts on no screen are black, and an odd width or height loses a pixel.
`--window` (`"window"`) makes one window the stream, followed as it moves: a pattern for its title
(`"*Notepad*"`; `*` and `?` as in the privacy rules), or `"window=<title>; process=<program>"`
with either or both. The first window that matches, topmost first, is taken, and followed for as
long as it can be seen and still matches; then the next that matches. The stream keeps the size
the window has when it begins (1280 × 720 if none can be seen then; `--max-width` and
`--max-height` scale it down as for a screen); a window of another size later is scaled to fit,
keeping its shape, with black bars. While no matching window can be seen, the stream is black
with "WINDOW NOT FOUND" across it, and never shows another part of the desktop. A window's stream
is the desktop where the window is, not the window on its own: whatever is in front of it (a menu,
a notification, another window) shows too, and a minimized window is not found. Either one
replaces the layout's streams, so `--layout` does not apply and viewers cannot change it;
`--screens` is refused with them, and only one of the two can be given (each screen can only be
captured once at a time). `"none"` (or `false`) on either undoes the file's.

**The camera in a corner.** `--camera-inset <corner>[/<percent>]` (`"cameraInset"`) shows the
camera in a corner of each stream of the screens (`top-left`, `top-right`, `bottom-left` or
`bottom-right`), as wide as that share of the stream's width (10-50 %, 25 unless set), keeping the
camera's shape, with a thin frame. The recording then has one file per stream of the screens with
the camera in it, and no file of the camera's own; viewers can still watch the camera on its own.
It applies whenever a camera is captured (`--camera`, or chosen in the viewer). While the camera is
paused on its own, its corner shows its PAUSED card; while the recording is paused, every stream
shows its card, without the corner; with no camera, or before its first picture, there is no corner.

Audio comes from Windows' default devices unless particular ones are named: `"microphone"` is the
default recording device, `"desktop"` what the default playback device plays. Each `audioDevice`
is recorded as well; a recording device named there takes the place of the default microphone,
and a playback device that of the default desktop audio. Viewers can change all of this while
the capture client runs.

The recordings' sound is one channel, every device mixed together, unless `--audio-channels
split` (`"audioChannels": "split"`) says otherwise. Then the files are stereo: the recording
devices (microphones, line in: the agent) on the left, and the playback devices (what the PC
plays: the customer in a softphone) on the right, each side the mix of its own devices, so that
speech-to-text and quality review can tell the two apart. Viewers hear the mono mix either way.
It is set when the capture client starts; viewers cannot change it. Pausing the recording, and
redactions that mute or garble the sound, act on both sides; pausing the microphones or the
speakers on their own silences their side. Each mix, mono or either side, goes through a peak
limiter rather than being clipped: sound that would go over -1 dBFS is turned down smoothly, a
millisecond ahead of its peak, and back up over a fraction of a second; quieter sound is left as
it is.

## Running unattended

For a recording that runs on its own (a scheduled task, a long session nobody watches):

```powershell
capture --no-server --segment 600 --keep-days 30 --output-dir D:\Recordings --log-file D:\Recordings\capture.log
capture --stop                            # from another console or a script: stop it cleanly
capture --pause pci                       # pause the recording, for a reason; capture --resume goes on
capture --install-logon-task --segment 600 --keep-days 30   # start like this each time you sign in
capture --uninstall-logon-task            # ... and no longer
capture --segment 600 --copy-to \\fileserver\recordings\%COMPUTERNAME%   # move each finished file to a share
```

- `capture --install-logon-task [options]` makes a Task Scheduler task, for your own account, that
  starts capture each time you sign in to Windows, with the options given beside the flag, and
  then ends without starting a capture. The options are checked as for a start, so a mistake shows
  now rather than at the next sign-in; `capture.json` next to `capture.exe` still supplies the
  defaults, so they can live there instead. The task starts `capture.exe` in the folder the
  command was run in, so that relative paths, and a `capture.json` there, mean the same then. It
  runs in your desktop session (a Windows service could not capture it), with your ordinary
  rights (not elevated), on battery power too, and with no time limit; its console window opens
  with it. Running the command again replaces the task with the new options, and
  `capture --uninstall-logon-task` removes it. The task is called `capture at sign-in (<user
  name>)`, and is registered with `schtasks.exe` from an XML definition (schtasks' own options
  cannot lift Task Scheduler's three-day time limit or its battery conditions).
- While capture runs, an icon in the notification area shows the person at the PC whether they
  are being recorded: a red dot while recording, amber with two bars while paused, and a grey ring
  when not recording, with a blue dot in its corner while anyone watches. Its tooltip says the
  same in words, with the pause reason and how many are watching. Its menu, on a right or left
  click, pauses (for the reason `manual`) and resumes, starts and stops the recording, opens the
  viewer page (with the token, when the server is on), and quits as Ctrl+C does; the recordings'
  event logs say that the tray icon asked. Windows may first put a new icon among the hidden ones
  (under the ^ on the taskbar); drag it onto the taskbar to keep it in sight. `--no-tray`
  (`"tray": false`) turns it off. Whether recording has to be shown to the person being recorded
  is a matter of local law and workplace policy, not something this program decides: the icon is
  on unless it is turned off.

- `--keep-days 30` deletes recordings older than 30 days, and `--max-folder-gb 200` the oldest
  while the recordings take more than 200 GB, at startup and every hour, so that the disk does not
  fill and stop the recording (see [Recording](#recording)).
- `--copy-to \\fileserver\recordings\%COMPUTERNAME%` moves each recording file, once it is
  finished, with its event log, to that folder or share, so that recordings reach central storage
  without anyone downloading them; with `--segment 600` that is every 10 minutes. Each copy is
  checked against the file's SHA-256 before the file here is deleted, and a share that cannot be
  reached (offline, full, access denied) only makes the files wait here and be tried again, also
  at the next start. `--copy-mode copy` keeps the files here as well, for `--keep-days` and
  `--max-folder-gb` to delete. See [Recording](#recording) for the details.
- `--segment 600` starts a new file every 10 minutes, which keeps files a manageable size. Every
  file is finalized on stop, Ctrl+C, `capture --stop`, closing the console window, signing out
  and shutting Windows down; one that is not (a crash, the process killed) still plays up to its
  last fragment, a third of a second or so before the end, unless it was written with
  `--container mp4` (see [Recording](#recording)).
- `capture --stop` (with the same `--port`, 8081 unless set) asks the capture client to stop as
  Ctrl+C would, and returns once its recordings are saved.
- `capture --mark <label>` puts a marker in the recording, as the viewer's Mark button does.
- `capture --pause <reason>` (`manual`, `pci`, `privacy` or `break`) and `capture --resume`
  pause and resume the recording of the capture client on the same `--port`, from another console,
  a script or another program, such as a payment page's helper that pauses while card details are
  taken. They work without the server, and only for the same Windows user. Programs can also
  `POST /control` (see the WebSocket protocol).
- `--pause-key Ctrl+Alt+P` (`"pauseKey"` in `capture.json`) pauses and resumes the recording from
  any program with that key: Ctrl, Alt, Shift or Win with a letter, digit, F1-F24, Pause or
  ScrollLock, then optionally the reason, `Ctrl+Alt+P/pci` (otherwise `manual`). A key another
  program already has is refused, with a warning.
- For monitoring, `GET /health?token=...` says how the capture client is doing, as JSON: the
  recording and streaming state, the free space, and what is wrong now (a stream that cannot be
  captured, a recording that stopped by itself, a lost audio device, less than 1 GB free, a
  finished recording that has waited an hour or more for `--copy-to`), with
  status `200` when all is well and `503` when not. With `--copy-to` it also has `offload`:
  `destination`, `mode` (`move` or `copy`), `waiting` (finished files not yet moved there),
  `oldestWaitSeconds` (how long the one waiting longest has waited, in this run), `offloaded`
  (files moved or copied this run) and `lastError` (why the last try failed, while a file waits; otherwise
  null); without it, `offload` is null. `GET /metrics?token=...` gives the same and
  each stream's running totals (pictures taken, unchanged, encoded, dropped; bytes) in the
  Prometheus text format, with `capture_offload_waiting`, `capture_offload_oldest_wait_seconds`
  and `capture_offloaded_total` for `--copy-to`. They only read, so they answer with `--no-remote-control` too, and to
  the view-only token (`--view-token`) as well as the full one; the address checks apply as for
  the page. A page from an origin given with `--allow-origin` may read them (the overview of
  several PCs reads the free space so).
- `--log-file` adds the log to the end of a file, each line with its date, and errors with their
  full details. Output redirected to a file also gets dated lines.
- In the capture client's console window, **R** starts or stops recording, **P** pauses or
  resumes it, **N** starts new files and **Q** quits. The window's title says whether it is
  recording and how many viewers are watching.
- While recording, the PC does not go to sleep (the screens may still turn off).
- An audio device named with `--audio-device` that is unplugged at startup is recorded once it is
  plugged in. A screen that is added, removed or changes resolution is picked up by itself.
- The exit code says how it went: 0 when all went well, 1 when capture failed or the last
  recording stopped by itself (a write error, too little space; without the server or remote
  control, nobody could start it again, so the run ends then), 2 for a mistake in the options, 3
  when the port is in use.

## The viewer

The capture client serves the viewer page on its own port: <http://localhost:8081/> (with the
token, if it has one: `http://localhost:8081/?token=…`; `https://` with a certificate). The page
connects back to the capture client that served it as soon as it opens, over `ws://`, or `wss://`
when it was served over `https://`. It is one static page in `src/Capture/wwwroot`: HTML,
CSS and a few JavaScript modules, with no build step or dependencies, built into `capture.exe` so
that the page always matches the program. `viewer.js` puts the page together and starts it; each
other module holds one part (its header comment says which), and `protocol.js` has the messages.
The modules that need no page (`protocol.js`, `format.js`, `page.js`, `connection-status.js`,
`pending-requests.js`, `stats.js`, `render-scheduler.js`, and the overview's `overview-list.js` and
`overview-status.js`) have tests of their own in `tests/web`. The same files hold the overview of
several PCs (`overview.html`, see below).

- **Screens**: one tile per stream, side by side in a grid in the order the screens run from left
  to right on the desktop, the camera's last. Each tile shows its size, frame rate and bit rate.
  A region or a window is one tile, named so under Watch; a window's says over its picture when no
  matching window can be seen.
- **Watch**: tick the screens to show in this window. Screens nobody watches are not sent, and if
  nothing else needs them (no recording) they are not captured at all.
- **Zoom**: scroll the mouse wheel over a screen to zoom in around the pointer, drag to move
  around, double-click (or click the percentage) to go back to 100%.
- **Pop out**: opens the screen in a window of its own, which you can move to another monitor,
  resize or make full screen. Closing that window (or **Bring back** under Watch) returns the
  screen to the main window. A pop-out window has its own connection to the capture client, asks
  for only its screen and plays no sound, so audio is never heard twice.
- **Remote control**: Start / Pause / Stop for recording and for streaming (a recording's pause
  with its reason, chosen beside the button; choosing another while paused changes it; a marker,
  with a label, for the event logs), the layout, the video
  method, the screens' frame rate, the H.264 bit rate of every stream (empty: worked out for each
  from its size and frame rate) and the JPEG quality. A new bit rate gives each stream a new
  encoder, whose video begins with a key frame; a recording carries on, in a new part only if the
  new encoder's stream headers differ (as a new frame rate's do). The panel always shows the
  capture client's actual state.
- **Redacting**: above the screens, choose what the redaction hides (**PCI** or **Sensitive**, which
  also mute or garble the sound while it is there, or **Display only**), how it looks (**Black**,
  **White**, **Gray** or **Blur**) and what it does to the sound (**Mute** or **Garble**), press
  **Redact an area**, and drag over a screen. The box shows tinted (or blurred) until you press
  **Redact** (or Enter); **Cancel** (or Esc) forgets it. From then on the area is hidden, with
  "REDACTED" across it, in the recording and for every viewer. Click a redaction to select it: drag
  it to move it, drag a corner or edge to resize it, and its bin (or Delete) removes it. Wheel zoom
  still works while drawing, for precise boxes; **Done redacting** (or Esc) stops drawing. Every
  viewer sees every redaction. On a region's tile (`--region`) a box drawn covers the same desktop
  pixels it does on a screen. A window's tile (`--window`) takes no drawing (its tooltip says why):
  the window moves and is scaled to fit, so a box drawn on it would not stay over what it covered.
  Redactions made otherwise (**Redact all**, `--redact`, privacy rules) cover it wherever it goes.
  With a region or a window the layout cannot be changed, and the list is greyed out.
- **Privacy**: pause one screen, the camera, the microphones or the speakers on their own, for the
  reason chosen there; **Redact all** hides a whole screen and **Redact everything** every screen,
  as chosen above the screens (Blur with Garble sound is a pause that keeps going: a picture and a
  voice, but nothing that can be read or understood); and the list of redactions, each with
  **Remove** (not those set with `--redact`), and **Remove all**. A badge over the screens says
  when the sound is muted or garbled, or something is paused.
- **Recorded files**: under Recording, the files this run of the capture client has recorded,
  newest first, each finished one a link that downloads it. Only those files are listed, never
  anything else in the folder, and only to a window that may control the capture.
- **Camera**: which camera to capture (or **Off**) and its frame rate, separate from the screens'.
  The camera then appears under Watch and as a tile like a screen, and can be zoomed and popped out
  the same way. Under the heading: the mode the camera runs in and how it is encoded, or why it
  cannot be used.
- **Audio devices**: every recording device and every playback device of the capture client's PC,
  each with a tick box: ticked devices are mixed into the audio. Each group starts with **Default
  device**, which follows Windows' default. Under each device: whether it is live (and the format
  it delivers), starting, idle (nothing is being recorded or watched), or why it cannot be
  recorded. The list is refreshed every couple of seconds, so plugging in a headset shows up.
- **Staying connected**: when the connection drops (the capture client restarted, the network
  went away) the page says so and connects again by itself after 1, 2, 5, then every 10 seconds,
  until you press Disconnect. A connection that has sent no state for 10 seconds (the capture
  client sends one at least once a second) counts as lost.
  Pop-out windows stay open and reconnect on their own. If the video stream itself fails, the
  page says so on the status line and over the screens, and asks for a new one the same way.
- `?url=ws://host:8081/` connects to another capture client instead, which has to allow this
  page's origin (`--allow-origin`). The page can also be opened as a file; it then connects
  only when asked, to `ws://localhost:8081/` unless `?url=` says otherwise.
- In the browser console, `captureViewer.stats` and `captureViewer.state` hold the latest numbers.
  A JavaScript error the page did not handle is shown in its log as "Page error: …", and kept in
  `captureViewer.errors`.

## Watching from another PC

The capture client listens only on this PC (`127.0.0.1`) unless told otherwise. To watch from
another PC, start it with `--bind 0.0.0.0` (or one of this PC's addresses). At startup it then
lists the addresses viewers can use, one per network adapter, each with a token:
`http://192.168.1.20:8081/?token=Xq3…`. On the watching PC, open that address in a browser:
nothing needs installing there. The token is what lets a viewer in; without it, or with the
wrong one, the page says it was turned away. It is made up afresh at each start unless you choose
one: `--token <secret>`, or better `"token"` in `capture.json`, which other users of the PC cannot
see the way they might see a command line. Use 8-128 letters, digits and `- . _ ~`. With a token
of your own, a bookmark of the address keeps working.

To let someone watch without controlling the capture or downloading recordings (a trainer, say),
give them a second token: `--view-token <secret>` (`"viewToken"` in `capture.json`), written the
same way and different from the first. At startup the capture client shows the address with each
token. A viewer with the view-only token sees the screens and hears the sound, chooses what it
watches and pops tiles out, but its page shows no controls, as with `--no-remote-control`. With a
view-only token and no `--token`, the full token is made up at each start, on this PC alone too.

Open the page by this PC's address (`192.168.1.20`) or its computer name. Under any other name
(one your router's DNS gives it, say) the capture client cannot tell the page from a web site
whose name was pointed at this PC, and turns it away; allow such a name with
`--allow-origin http://<that name>:8081` (`https://` with a certificate).

To watch several PCs on one page, open the overview, `/overview` on any capture client: see
Overview of several PCs below. Each PC it shows has to accept the overview's origin
(`--allow-origin`), and the view-only token is the one to give it.

**Firewall.** Windows asks the first time `capture.exe` listens on the network: allow it on
private networks. If that question was dismissed,
the program is blocked; an administrator can allow it again:

```powershell
New-NetFirewallRule -DisplayName "capture" -Direction Inbound -Action Allow -Profile Private -Program "C:\path\to\capture.exe"
```

Allow the program rather than a port: the page and the WebSocket use TCP port 8081, but the WebRTC media use
UDP ports chosen for each session. The media go through every network adapter (or only the one
`--bind` names), and the capture client offers the viewer all of this PC's addresses to choose from.

Anyone who can reach the port and has the token can watch, and control unless
`--no-remote-control` is given; with the view-only token, watch.

**HTTPS.** Without a certificate the page, the WebSocket and the tokens in their addresses are not
encrypted (the WebRTC media are, regardless), and the capture client warns about that at startup.
Give it a certificate and it serves HTTPS and WSS on the same port, and nothing unencrypted:

```powershell
$env:CAPTURE_CERT_PASSWORD = '…'                       # or --cert-password, or "certPassword" in capture.json
capture --bind 0.0.0.0 --cert C:\Certificates\capture.pfx
capture --bind 0.0.0.0 --cert-thumbprint 3A1F…          # or one in the Windows certificate store, with its private key
```

The addresses it shows then start with `https://`, and the page connects back with `wss://`. A
`.pfx` file has to hold the private key; `--cert-thumbprint` looks in the "Personal" store of the
current user, then of the computer (`certmgr.msc`, `certlm.msc`). Browsers trust the certificate
only if it was issued for the name or address in the address bar by an authority they trust (your
organisation's, or a public one); a self-signed one makes them warn, which is acceptable for a
test but teaches people to click warnings away. A certificate that cannot be opened stops the
capture client at startup with exit code 2, saying why; one that has expired is warned about.

## Overview of several PCs

A supervisor watching a team can see all their PCs on one page: every capture client also serves
the overview, at `/overview` (`http://<any capture client>:8081/overview`). It has a tile for each
PC listed: a small live picture (one picture a second), the PC's label, whether it is recording
(with a red dot, as on the tray icon; when paused, the reason and how long the recording is so
far), whether it is streaming, what is kept private there now (redactions and their kinds, screens,
the camera, microphones or speakers paused on their own, the sound muted or garbled), how many other
viewers are connected, the free space where the recordings go, and its problems in words (a
stream that cannot be captured, a recording that stopped by itself, an audio device lost, little
room left, recordings waiting long to be moved off the PC). **Open viewer** opens that PC's own
viewer page, with its token, in a new tab. A line under the title counts the PCs recording, paused,
with problems and not connected.

**The list of PCs** comes from the overview's own address, one `pc=` for each PC:

```
http://supervisor-pc:8081/overview?pc=Anna,http://192.168.1.21:8081/?token=VIEWTOKEN1&pc=Ben,ws://192.168.1.22:8081/?token=VIEWTOKEN2
```

Each is `label,address`. The label and its comma may be left out (the tile is then named after the
PC). The address is the one the capture client shows at startup (`http://…` or `https://…`, with
`?token=`), or its WebSocket address (`ws://…`, `wss://…`), or just `host:port` (then `ws://`, or
`wss://` for an overview opened over `https://`, and port 8081 if none is given). An address in the
overview's link may carry nothing but its token: an `&` in it would start the overview's next
parameter (the page's own **Link to this list** escapes what has to be).

The form at the top of the page adds a PC (label, address, token) and each tile's **Remove** takes
one off. The list is remembered in the browser (its local storage, so per browser and per user):
opening `/overview` without `pc=` shows the remembered list. A link with `pc=` shows its own list,
and replaces the remembered one only once it is changed on the page. **Link to this list** is the
overview's address with the list in it, to bookmark or pass on; it holds the tokens.

**Tokens.** Give the overview each PC's view-only token (`--view-token`, see Watching from another
PC): the overview only watches, and so does a viewer opened from its **Open viewer** link with that
token, so that the page and its links never carry the token that controls the PC. A PC that turns
the token away (or has 16 clients already) says so on its tile, with **Try again**; the overview
does not keep trying it.

**Allowing the overview.** The overview served by one PC connects to the others' WebSockets, and a
capture client accepts only its own page unless told otherwise (see Security). Start each PC's
capture client with the overview's origin, the address the supervisor opens it at, without the
path: `--allow-origin http://supervisor-pc:8081` (`"allowOrigin": ["http://supervisor-pc:8081"]` in
`capture.json`; with `--cert`, `https://`). The overview shows the origin to give. A PC that answers
but does not accept the page says so on its tile ("Does not accept this page ... --allow-origin
<origin>"), and one that cannot be reached says that instead; the overview tells them apart by
asking for the PC's page, without its token. Both are tried again after 1, 2, 5, then every 10
seconds, as the viewer does, and so is a connection that drops or sends nothing for 10 seconds.
The PC that served the overview needs no `--allow-origin` for itself when it is listed under the
name the overview was opened by (an IP address, `localhost` or its computer name). With
`--allow-origin`, the overview also reads each PC's `/health` for its free space; without it, or
from an older capture client, the tile just has no free space. The origin check itself is
unchanged: the overview gets no further than any other page from that origin would.

**http and https.** An overview opened over `https://` cannot connect to `ws://` addresses (browsers
block it as mixed content): such a tile says so, and connects to nothing. Open the overview over
`http://`, or give those PCs certificates and their `wss://` addresses. An overview opened over
`http://` can connect to `wss://` PCs, if the browser trusts their certificates: open
`https://<that PC>:8081/` once to see whether it does.

Each PC is asked for one stream, as JPEG pictures over its WebSocket at most once a second
(`select` with `maxFps`, see the protocol), and no sound: its region or window if it captures one,
or the whole desktop, otherwise its primary screen (or the screen furthest left), the camera only
if there is nothing else. The overview counts as a viewer on each PC (its tray icon and console
title say it is watched). In the browser console, `captureOverview.tiles` says what each tile shows.

## How it works

```
for each stream (each screen, or the whole desktop):
  screen(s) ──► capture (DXGI desktop duplication per screen, GDI fallback) ──► BGRX frame
                  │
                  ├─► video processor MFT (BGRX → NV12, scaling) ─► H.264 encoder MFT ─┬─► MP4 sink writer
                  │                                                                    └─► WebRTC track
                  └─► JPEG encoder ────────────────────────────────────────────────────► WebSocket

the camera, if one is chosen:
  camera ──► MF source reader (decodes MJPG, converts NV12/YUY2 to RGB32) ──► newest picture ──► BGRX frame,
             read at the camera's frame rate and from there handled like a screen's

each recording device (MF source reader) ─► resampler MFT ─┐
each playback device (WASAPI loopback) ───► resampler MFT ─┴─► mixer: 20 ms frames, 48 kHz PCM ┬─► AAC in every MP4
                                                                                               ├─► Opus encoder (48 kHz) ──────────────► Opus over WebRTC
                                                                                               └─► low-pass, every 6th sample: 8 kHz ┬─► G.711 over WebRTC (browsers without Opus)
                                                                                                                                     └─► PCM over WebSocket
```

- **Nothing runs unless it is needed.** A stream is only captured while it is recorded or while a
  viewer is watching it, and audio devices are only open while something uses them (a viewer with
  its sound muted does not count). An idle capture client uses no CPU and does not hold the
  microphone.
- **One clock.** Video frames are stamped when captured; audio is placed by the devices' own
  timestamps on the same clock, so sound and pictures line up across all streams, in the files and
  in the stream.
- **Audio devices** open in the background, side by side, and each joins the mix when it is ready:
  some take seconds to start (a monitor's speakers over HDMI have to wake up), and that holds up
  neither the other devices nor whatever turned audio on. While audio is in use the devices are
  looked at every two seconds. A device that stopped or was unplugged is opened again when it is
  back; one that will not open is tried again less and less often, up to once a minute. A **Default
  device** entry moves to the new default when Windows' default changes, and if it and the device
  it stands for are both ticked, that device is recorded once.
- **The desktop stream** composes the screens into one picture as they are arranged; parts of the
  desktop rectangle no screen covers (screens of different heights) are black. H.264 encoders take
  at most 4096 × 2304, so a wider desktop is scaled down to fit (two side-by-side screens of 2560
  and 1920 pixels become 4096 × 1316).
- **A region** (`--region`) is captured the same way, from the screens it overlaps, reading back
  only the part of each screen it covers (each screen is still duplicated whole on the GPU).
- **A window** (`--window`) is found by listing the windows (EnumWindows) as the privacy rules
  do, at most twice a second while there is none; the window found is then looked at for each
  picture by its handle (where it is, whether it can still be seen and still matches), which is
  far quicker. The screens under it are captured, reading back only the part under the window, and
  that part is copied into the stream's picture, or, when the window's size differs from the
  stream's, scaled on the CPU to fit (each pixel the average of those it covers, so text made
  smaller stays as readable as it can), with black bars. The mouse pointer is drawn as for a
  screen. Redactions and paused screens are placed on each picture where it shows them, so they
  follow the window and its scale. True capture of a window on its own (Windows.Graphics.Capture,
  which leaves out what is in front of it) is not used.
- **The camera inset** (`--camera-inset`): each new camera picture (or the camera's PAUSED card)
  is copied once for the screens' streams; each stream scales it once to its own corner, on the
  CPU, and copies that into every picture it sends, after the redactions. A screen that has not
  changed is sent again when the camera's picture has. With the inset the camera is captured
  whenever a stream of the screens is (it is no longer recorded on its own), and only the
  viewers that watch the camera's own stream make it be encoded.
- **HDR screens.** In HDR mode Windows composes the desktop in 16-bit floating point (scRGB), with
  SDR content scaled up to the *SDR content brightness* setting. The 8-bit picture desktop
  duplication normally hands over makes no allowance for that and looks far too bright and pale.
  For a screen in HDR mode the capture client takes the 16-bit picture instead and converts it back
  on the GPU (a compute shader): divide by the SDR white level, encode as sRGB. SDR content comes
  out with the values it was drawn with; HDR content brighter than SDR white (HDR video, games) is
  clipped to white. The white level is read again every two seconds, so moving the slider takes
  effect while running, and switching HDR on or off is picked up by itself.
- **Encoder choice** (`--encoder auto|hardware|software`). Each stream has its own encoder. Each
  hardware H.264 encoder MFT is tried in merit order and has to pass a short self-test (produce a
  key frame from synthetic frames) before it is used. With the default `--encoder auto`, the
  software encoder takes over if none passes, or if one fails later while running; consumer GPUs
  limit how many hardware encoding sessions run at once, so streams beyond that limit get the
  software encoder too. With `--encoder hardware` there is no fallback: starting fails without a
  working hardware encoder, and one that fails while running stops its stream (a screen's ends
  the capture).
- **Frame rate changes** replace each encoder with one configured for the new rate; the streams
  continue from their first key frame. A recording in progress continues in a new file if the new
  encoder's parameters differ.
- **Layout changes** set the streams up again from scratch: viewers get a new WebRTC session with
  the new set of tracks, and a recording in progress carries on with the new streams (see
  [Recording](#recording)). Setting the layout also looks the screens up again, so it picks up
  screens that were added, removed or rearranged. The camera's stream is not touched. With a
  region or a window there is no layout to change, but a change of the screens sets the stream up
  again the same way: the region is cut again (one given on a screen follows it), and a window's
  stream takes the size the window has then.
- **The camera** runs at its own pace on a thread of its own, and its stream reads the newest
  picture at the camera's frame rate. Of the modes the camera offers, among those at least as fast
  as that rate (if none is, the fastest, whose pictures are repeated to make up the rate), it runs
  in the one giving the largest video within `--camera-max-height` (1080 unless set; the screens'
  `--max-width` and `--max-height` do not apply to it), and of those the
  smallest picture (and uncompressed NV12 or YUY2 rather than MJPG when both are offered), so a
  camera is not decoded at 4K only for its video to be scaled down to 720p. The camera is only
  open while its stream is recorded or watched, so its light is off and other programs can use it
  the rest of the time; each time it is opened, its stream starts with the camera's first picture,
  not black or a picture from the last time. If it is unplugged or another program holds it, the
  stream repeats the last picture, the viewer says why, and the camera is opened again every two
  seconds until it delivers. A change of the camera's frame rate keeps its mode when that still
  fits, and replaces only the encoder, as for the screens; otherwise the camera's stream is set up
  again in the better mode. Switching the camera on, off or to another one is a change of streams
  for the viewers watching the camera, who get a new WebRTC session; the others keep theirs, and
  a recording carries on with the screens' files untouched (see [Recording](#recording)).
  The new stream is set up before the old one is taken down, so a camera that cannot be used is
  refused and the one before carries on. If the camera's stream fails (its encoder, say), the
  capture carries on without it and the viewer says why; a screen's failure still ends the
  capture. Its sound is not part of the stream: a camera's microphone is one more recording device
  under Audio devices.

### Recording

MP4 with H.264 video (the encoder's output, written without re-encoding) and AAC audio: the 48 kHz
PCM of the mix is encoded as AAC-LC (96 kbit/s, the lowest rate the Microsoft AAC encoder offers;
192 kbit/s for the two channels of `--audio-channels split`), which every MP4 player plays.

- Files are saved in `Capture` in your Videos folder unless `--output-dir` (`"outputDir"` in
  `capture.json`) says otherwise; an account without a Videos folder (a service) uses TEMP,
  which Windows can empty on its own. The folder may use environment variables
  (`%USERPROFILE%\Recordings`) and is created when recording starts; if it cannot be, the start
  is refused with the reason. The capture client logs the folder at startup. The viewer shows
  it while not recording, and the names of the files being written while recording; hovering
  over them shows the folder and every file.
- At startup the capture client logs the most an hour of recording takes at its settings (the
  encoders' bit rates and the audio; a still screen takes far less), and warns when the folder
  has less room than that beyond a 500 MB reserve. Recording stops when only the reserve is left,
  so that the files can still be finalized, and does not start with less than that.
- One file per stream, each with the audio: `capture-<date>-<time>-screen1.mp4`,
  `...-screen2.mp4` (or `...-region.mp4`, `...-window.mp4`); with a single stream (one screen,
  the desktop layout, a region or a window, and no camera file) just
  `capture-<date>-<time>.mp4`. With `-o name.mp4` the files are named after `name` (`.mp4` is
  added if it is missing); a relative `-o` is in the output folder, a full path is used as it is.
- The camera has a file of its own too: `...-camera.mp4`; not with `--camera-inset`, which
  records it in the corner of the screens' files instead.
- Every start makes new files (`name-2-screen1.mp4`, ...). A change of streams while recording
  touches only the streams that changed; the recording carries on under the same name:
  - switching the camera on adds `name-camera.mp4` (with its id, even when the recording had a
    single stream until then); switching it off finishes that file; switching to another
    camera, or switching it on again, carries on in its next file, `name-camera-part2.mp4`;
  - the screens' files carry on, untouched;
  - a layout change, or a change of the screens, finishes the old streams' files. A stream with
    the same id as one before (`screen1`, set up again) carries on in its next file; a new one
    (`desktop`, say) gets its own (`name-desktop.mp4`).
- Old recordings are deleted with `--keep-days <days>` (older than that) and `--max-folder-gb <GB>`
  (the oldest, while the recordings take more than that), at startup and every hour, each one
  logged. Only files the capture client names, in its output folder (`capture-<date>-<time>...mp4`,
  or the `-o` name's own files: `take.mp4`, `take-2-screen1.mp4`, ...), and never one being
  written; a file open in a player is passed over until the next hour.
- `--copy-to <folder>` (`"copyTo"`) moves each recording file, once it is finished, and its event
  log to another folder or a share (`\\server\share\path`; environment variables work, so
  `\\fileserver\recordings\%COMPUTERNAME%` keeps each PC's files apart). A file counts as finished
  once it has been finalized and its event log written for the last time, with the file's SHA-256:
  at the end of each segment, part or recording, and on stop. Then, on a thread of its own:
  - the file is copied to a temporary name at the destination (`name.mp4.copying`), read back,
    and checked against the SHA-256 its event log recorded (and its size); only then is it renamed
    to its own name, its event log put beside it (also checked), and the two deleted here. A copy
    that does not match is deleted and tried again later, and the file here is never deleted
    unless its copy has been checked. A file here that no longer matches the SHA-256 its own event
    log recorded is not moved at all, and an error says so.
  - Names are kept. If the destination has a different file of that name, the file gets a number
    there instead of replacing it: `name (2).mp4`, with `name (2).events.json` (the event log
    inside still names the file as it was recorded).
  - A destination that cannot be reached (a share offline, a full disk, access denied) is tried
    again after 10 seconds, then after twice as long each time, up to every 10 minutes; so is a
    file that failed on its own (open in another program, say). The problem is logged once, as a
    warning, until moving works again; each file moved is logged.
  - At startup the destination is created if need be and written to once, to warn straight away
    if it cannot be; the capture starts and records either way, since a share can be offline for
    a while (a laptop away from the office). Only a `--copy-to` that is the recordings' own folder
    is refused.
  - Files still waiting when the capture client stops are given up to 10 more seconds, then left
    here; the next start picks them up, with any other file of this program's names in the folder
    whose event log says it was finished (never one being written, by this or another capture
    client, and never one without an event log).
  - `--copy-mode copy` (`"copyMode": "copy"`) copies the same way but keeps the files here, for
    `--keep-days` and `--max-folder-gb` to delete in time. A file kept here is found again at the
    next start, and seen to be at the destination already (the same size, and the same event log
    beside it) without being read back again. With either mode, retention leaves a file alone
    until it has been moved or copied.
  - `GET /recordings` (and the viewer's list) still lists a file of this run once it has been
    moved, with its size and `movedTo`, the path it was moved to; asking to download it is
    answered `410 Gone`, saying where it went. `GET /health` reports the backlog (see
    [Running unattended](#running-unattended)).
  - Recordings moved to another computer can be watched by whoever can read that folder; the
    capture client warns about that at startup.
- A name an earlier run left in the folder is passed over (`-part3` after an old `-part2`)
  unless `--overwrite` is given.
- Beside each file is its event log, `name.events.json`: what happened in the file and when, so
  that it can be shown what was kept out of it, and why. It lists, each at its time in the file
  (seconds from the start) and by the PC's clock, with who asked (a viewer's address, a program
  over HTTP, this PC's command line, a key): the file's beginning, with the redactions and pauses
  already in force; every pause and resume of the recording, with the reason; every redaction
  added, changed or removed; a screen, the camera, the microphones or the speakers paused on
  their own; the sound muted or garbled; and markers. Once the file is finished, its length, size
  and SHA-256 are added, so that it can be checked against the file later. The log is written
  again whole at each event, so it is complete JSON even after a crash. Old recordings deleted by
  `--keep-days` or `--max-folder-gb` take their logs with them.
- A marker notes a moment ("complaint here") in the event logs of every file being recorded: the
  Mark button under Recording in the viewer, with an optional label; `capture --mark <label>`;
  or a `mark` command over the WebSocket or HTTP.
- A pause has a reason: `manual` (the default, and what the console's **P** key gives), `pci`
  (payment card details on screen or being said), `privacy` or `break`. A pause keeps its length
  in the files: until it is resumed or stopped, every stream shows the PAUSED card (the last
  picture before the pause, darkened, with "PAUSED" and the reason across it) and the audio is
  silence. Viewers see and hear the same, so nothing on screen or said during a pause is
  recorded or streamed; the screens and cameras are not even read. Pausing again with another
  reason carries on paused, for that reason.
- The files are fragmented MP4: the video and audio go to disk in fragments of about a third
  of a second, each with its own index and its own start time, and a new one begins at every
  key frame. (The program writes these files itself: Media Foundation's fragmented writer put
  key frames part way through fragments and gave them no start time, and Windows' own players
  then played the frames after such a key frame late, out of step with the sound.) A recording
  ends properly on stop, Ctrl+C, closing the console window, signing out or shutting Windows
  down. If instead the process is killed or crashes, the files still play up to their last
  fragment: File Explorer shows no length for such a file, but players and browsers play it and
  can seek in it. A power cut can also lose what Windows had not yet written to the disk. The
  fragments add well under 1% to the size.
- `--container mp4` (`"container": "mp4"`) writes the usual MP4 layout instead, with one index
  at the end, for a program that cannot read fragmented MP4 (some older video editors). Such a
  file is only playable once finalized: a crash leaves it unplayable, so `--segment <seconds>`
  (new files every N seconds: `name-screen1-001.mp4`, ...) is the way to limit what one costs.
- A stream's video can change format while recording: a new frame rate, or the software encoder
  taking over from a hardware encoder that failed. An MP4 video track holds one format, so the
  recording carries on in a new file, `name-screen1-part2.mp4`, `-part3`, ... (or the next
  segment, with `--segment`).

### Privacy

Besides pausing the whole recording, things can be kept out of the capture one at a time. Each
of these applies to everything captured while it is on, in every recording and for every viewer;
what was captured before it is not changed.

- **Redactions** hide areas of the screens: a box with "REDACTED" across it (and `PCI` or
  `Sensitive` under it) is painted into each picture before it is encoded, so the area never
  reaches a file or a viewer. There can be any number. An area is in desktop pixels (the primary
  screen's top-left corner is 0,0, as `capture --list-devices` and the sources' `left` and `top`
  show), so it stays put when the layout changes; one over two screens covers both, and one can
  cover every screen at once. A redaction has a kind:
  - `pci`: payment card details being collected or shown. The sound is muted (or garbled) while
    it is there.
  - `sensitive`: other sensitive data being collected or shown. The sound is muted (or garbled) too.
  - `display`: only what is on the screen. The sound is left alone.

  How it looks:
  - **blank**, in black, white or 50% grey, with its text in the colour that stands out (white on
    black, black on white and on grey). Nothing of what is under it is kept: the one for card
    details.
  - **blur**: the picture is averaged over blocks larger than a word's letters (32 pixels, more on
    tall screens), each average rounded to steps of 16, then smoothed between the blocks; the text
    is written over a darker band. Unlike a Gaussian blur, which can be undone well enough to read
    text again (for a card number, by blurring every guess the same way and comparing), this
    keeps one rounded colour per block and nothing else. The blocks belong to the picture, so
    moving the box does not show the picture through a shifted grid; but its edge blocks average
    only what is inside it, so moving it a pixel at a time changes them a little, mostly lost in
    the rounding. A letter typed under it can also change its block's colour by a step now and
    then: keep card details under a blank one.

  What it does to the sound (`pci` and `sensitive` only):
  - **mute**: silence.
  - **garble**: a muted horn's "wah-wah" that follows the voice's loudness and pitch, so it still
    sounds like someone talking, but is made afresh rather than filtered: nothing of the speech's
    own sound is in it, so there are no words to make out. Muting wins while both are on.

  Muted or garbled sound is still recorded, so the files keep their length and stay in step.
- **Always redacted**: `--redact <area>` (repeatable; `"redact": [...]` in `capture.json`) hides
  an area from the start to the end, leaving the sound alone, and viewers cannot move or remove
  it. The area is `left,top,width,height` in desktop pixels, `screen:left,top,width,height`
  relative to that screen's top-left corner (it moves with the screen if the screens are
  rearranged), a screen's number for all of it, or `all`; then optionally how it looks: `/black`
  (the default), `/white`, `/gray` or `/blur`. `--redact 1:0,1040,1920,40/gray` hides the bottom
  40 pixels of a 1080-pixel screen 1 in grey. An area on a screen that is not captured waits until
  it is.
- **Privacy rules**: `--privacy-rule <rule>` (repeatable; `"privacyRule": [...]` in
  `capture.json`) keeps windows out of the capture by themselves, so that nobody has to remember.
  A rule is an action, then which windows it is for, separated by `;`:
  - `redact:<kind>/<look>` covers every window it matches that can be seen (not minimized) with a
    redaction of that kind and look, which follows the window as it moves and ends when the window
    goes. The kind is `pci`, `sensitive` or `display` (the default) and decides the sound, as
    above; the look is as for `--redact` (black by default). Viewers cannot move or remove it.
  - `pause:<reason>` pauses the recording, for that reason (`privacy` by default), while a window
    it matches is in the foreground, and resumes it when none is. It acts only on the recording it
    finds being recorded, and resumes only a pause it made that is still in force for its reason:
    a person who pauses or resumes in between is not overruled until the foreground window changes
    again. While nothing is being recorded, a pause rule does nothing; to keep a window from live
    viewers then, use a redact rule.
  - `window=<pattern>` matches the window's title, `process=<pattern>` the file name of its
    program (`.exe` may be left out); give either or both. `*` stands for any text and `?` for
    one character, the whole title or name has to match, and letter case does not matter.

  For example, `--privacy-rule "redact:pci/blur; window=*Payment*; process=chrome"` blurs any
  Chrome window whose title has "Payment" in it, muting the sound while it is open, and
  `--privacy-rule "pause:pci; process=keepass"` pauses the recording while KeePass is in front.
  The windows are watched as they change (and looked at every second besides), and each redaction
  or pause a rule makes is logged and written in the recordings' event logs, as asked for by that
  rule. A window is covered only where it is on the screens being captured.
- **A screen paused on its own** shows the PAUSED card, with the reason, while the others go on.
  With a stream per screen, its stream is not read at all. In the whole-desktop layout it is still
  read with the others, and a PAUSED box covers it in every recording and stream; if every screen
  in it is paused, the stream shows the card, with a screen read during its own pause still covered.
  A region's or a window's stream is covered the same way where it shows a paused screen (a
  window's wherever it is now, at its scale), and shows the card when every screen it is cut from
  is paused (for a window, every screen).
- **The camera paused on its own** shows the PAUSED card, and is closed: it is not read, and its
  light goes off until it is resumed. (So does a camera while the recording is paused.) With
  `--camera-inset`, the corner of the screens' streams shows that card too.
- **Regions and windows** (`--region`, `--window`): redactions, privacy rules and paused screens
  apply to them as to the screens, in desktop pixels, placed where each picture shows them. A
  window's stream shows what is in front of the window as well, redactions included; it never
  shows the rest of the desktop, but it is not a privacy boundary of its own: what is dragged over
  the window is recorded.
- **The microphones or the speakers paused on their own**: what the recording devices (or the
  playback devices, recorded as what they play) pick up is left out of the mix; the rest of the
  sound goes on. In split recordings (`--audio-channels split`), their side is silent.

The console window's title lists what is redacted or paused.

### Video methods

| | H.264 (`h264`) | JPEG (`jpeg`) |
|---|---|---|
| Transport | WebRTC (UDP) | the WebSocket (TCP) |
| Video | H.264, one RTP track per stream | one JPEG per picture |
| Audio | Opus, 48 kHz mono, 48 kbit/s (G.711 µ-law, 8 kHz, if the browser does not take Opus) | 16-bit PCM, 8 kHz |
| Use | normal viewing | where WebRTC or H.264 is not available |

JPEG pictures are far larger than H.264 frames: a full-size 2560×1440 screen at 10 fps is around
10–20 Mbit/s. Lower `--fps`, `--max-width` or `--jpeg-quality` to reduce it.

`--video-mode` (or the viewer's Video method) sets the method every viewer gets unless it chose
its own. A viewer window that cannot use WebRTC falls back to JPEG pictures by itself, whatever
the others get: in a browser without WebRTC from the start, otherwise after its H.264 stream has
failed three times in a row, saying so in its log. Choosing a video method, or opening the page
again, tries H.264 again. `http://host:8081/?video=jpeg` opens a window that asks for JPEG
pictures from the start; its pop-out windows do the same.

## WebSocket protocol

A client connects to `ws://<host>:8081/`, or `ws://<host>:8081/?token=<token>` when the capture
client has a token (see Security); `wss://` when it serves HTTPS (`--cert`). Text messages are JSON, with camelCase names and
values (`"h264"`). The code that defines them is
[`ViewerProtocol.cs`](src/Capture/Output/ViewerProtocol.cs) (the framing), with
[`ViewerMessages.cs`](src/Capture/Output/ViewerMessages.cs) (what the capture client sends) and
[`ViewerRequests.cs`](src/Capture/Output/ViewerRequests.cs) (what viewers send); this section
describes the same.

From the capture client:

| Message | Meaning |
|---|---|
| `{"type":"state", "version":"1.0.0+5f1c2a9", "remoteControl":true, "layout":"separate", "recording":{…}, "streaming":{…}, "video":{…}, "sources":[…], "audio":{…}, "camera":{…}, "privacy":{…}}` | Current state; sent on connect, on every change and once a second. `version` is what `capture --version` prints. `remoteControl` says whether this client may control the capture: false with `--no-remote-control`, and for a client that connected with the view-only token. |
| `{"type":"error","message":"…","request":7,"code":null}` | A request was refused or failed, or a message could not be understood. `message` is written for the person who asked; `request` is the `id` of the request it answers, if that had one. `code` says what kind of error it is: `invalid` (a message this capture client does not understand: not JSON, no type or one it does not know, or a field it cannot take), `webrtc` (a WebRTC session could not be set up; ask for another with `restart`) or `refused` (the connection is not accepted: no token, the wrong one, or too many clients; the capture client closes it next, and trying the same address again will not help). A request that was understood, and then refused or failed, has no `code`. |
| `{"type":"offer","session":1,"sdp":"…","sources":{"1":"screen1","2":"screen2"}}` | WebRTC offer (H.264 mode), with the stream each video section (by `mid`) carries. Reply with the answer. `session` numbers this client's WebRTC sessions; see below. |
| `{"candidate":"…","sdpMid":"…","sdpMLineIndex":0,"session":1}` | ICE candidate. |
| `{"type":"close","session":1,"reason":"streaming stopped","failed":false}` | The capture client ended the session: close it. When `failed`, ask for a new one with `restart`. |

The parts of the state:

| Part | Fields |
|---|---|
| `recording` | `state` (`stopped`, `recording`, `paused`), `files` (the file names being written), `folder` (where they are saved, on the capture PC), `seconds` (recorded, pauses included, across all its files: segments, parts and changes of streams), `bytes`, `problem` (why the last recording stopped by itself: a write error or too little space; null once a new one starts), `saved` (how many files this run has finished, plus those moved off the PC by `--copy-to`: when it changes, a client that lists them asks again; the list is at `GET /recordings`, see Security), `pauseReason` (while paused, why: `manual`, `pci`, `privacy` or `break`; otherwise null) |
| `streaming` | `state` (`stopped`, `streaming`, `paused`), `viewers` (clients being sent media), `clients` (clients connected) |
| `video` | `mode` (`h264` or `jpeg`), `frameRate` (the screens'), `jpegQuality`, `bitrateKbps` (the bit rate set for every stream; null when each works its own out, which its source's `bitrateKbps` says) |
| each of `sources` | `id` (`screen1`, `screen2`, …, `desktop`, `region`, `window` or `camera`), `number` (the screen number, 0 for the desktop, 101 for a region, 102 for a window, 100 for the camera), `kind` (`screen`, `desktop`, `region` (`--region`), `window` (`--window`) or `camera`), `name`, `monitor` (for a screen, the name of the monitor showing it, when Windows has one), `screens` (those it is cut from: for a window, every screen), `primary`, position and size on the desktop (`left`, `top`, `width`, `height`; for the camera 0, 0 and its picture size; for a window, where it was when its stream began, and the stream's size: its pictures show it wherever it is now, scaled to fit), the encoded size (`videoWidth`, `videoHeight`), `frameRate`, `bitrateKbps`, `capturing` (whether anything uses it), `viewers` (clients receiving it), `capture` (the capture method, for the camera its mode: `camera, NV12 1920x1080 at 30 fps`), `encoder`, `hardware`, and `problem` (why its pictures are missing, frozen or wrong: the PC is locked, a screen in HDR mode whose picture cannot be converted, a camera that stopped; null when they are fine) |
| `camera` | `selected` (the id of the camera being captured, or null), `frameRate`, `mode` (how it runs, for display), `problem` (why it is not delivering pictures, or why the last one asked for could not be used), `devices` (each camera's `id`, `name` and whether it is `selected`) |
| `audio` | `enabled`, `selected` (the ids being recorded), `source` (`microphone`, `desktop`, `both` or `none` when the selection is just default devices, otherwise `devices`), `sampleRate` (of the PCM audio viewers get in JPEG mode: 8000; over WebRTC they get Opus at 48000, and recordings have 48000), `channels` (how the recordings' sound is laid out: `mono`, or `split` with the recording devices on the left and the playback devices on the right; viewers get the mono mix either way; set at startup with `--audio-channels`, and `configure` cannot change it), `devices` |
| `privacy` | `redactions` (each one's `id`, `kind` (`pci`, `sensitive` or `display`), `left`, `top`, `width`, `height` in desktop pixels, `video` (`blank` or `blur`), `color` (for a blank one: `black`, `white` or `gray`), `audio` (`none`, `mute` or `garble`), `fixed` for those set with `--redact` or kept by a privacy rule, which cannot be changed, and `rule`, the privacy rule that keeps one over a window (null for the others); those set with `--redact` first, then the rules', then the others oldest first: the order they are painted in), `screens` (the screens paused on their own: `screen`, its number, and `reason`), `camera`, `microphone` and `speakers` (why each is paused on its own, or null), `audio` (what the redactions do to the sound now: `none`, `mute` or `garble`; muting wins). See Privacy. |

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
| `{"type":"select","sources":["screen1"],"audio":true,"video":"jpeg"}` | Which streams this client wants, whether it wants sound, and how it gets its video: `"h264"` (WebRTC) or `"jpeg"` (pictures over the WebSocket) for this client alone, or `null` (or no `video`) for the capture client's video mode. Optionally `"maxFps":1` (0.1 to 60): at most that many JPEG pictures of each stream a second, each the newest there is when its turn comes (the overview of several PCs asks for one); without it, or `null`, every picture. It does not limit H.264 over WebRTC, and the capture client still encodes its JPEG pictures at the screens' frame rate for whichever client wants the most. Each `select` says it again. Until a client says, it gets everything, in the capture client's mode. Allowed even when remote control is off. |
| `{"type":"command","target":"recording","action":"start","id":7}` | `target`: `recording` or `streaming`; `action`: `start`, `stop`, `pause`, `resume`. Pausing a recording can say why: `"reason":"pci"` (`manual`, the default, `pci`, `privacy` or `break`); see Recording. `"action":"mark"` on the recording puts a marker in its event logs, with an optional `"label"` (at most 200 characters). The targets `screen` (with `"screen":2`, its number), `camera`, `microphone` and `speakers` pause and resume just that, also with a reason: `{"type":"command","target":"screen","screen":2,"action":"pause","reason":"pci"}`; see Privacy. |
| `{"type":"redact","action":"add","kind":"pci","left":100,"top":80,"width":400,"height":120,"id":9}` | Hides an area: `kind` is `pci`, `sensitive` (both also do something to the sound) or `display`; the area is in desktop pixels, or with `"screen":2` relative to that screen, or with `screen` alone all of it; `"screen":"all"` is every screen. `video` is `blank` (the default; `color` `black`, the default, `white` or `gray`) or `blur`; `audio`, for `pci` and `sensitive` only, is `mute` (the default) or `garble`. The area is cut to the screens being captured, and refused if less than 4 pixels each way of it is on them. `"action":"update"` with `"redaction":<id>` moves or resizes one (a new area or screen) or changes any of `kind`, `video`, `color` and `audio`; `"action":"remove"` with `"redaction":<id>` ends one; `"action":"clear"` ends all but those set with `--redact`, which cannot be changed. The new redaction is in the next state, with the highest `id`. |
| `{"type":"configure","frameRate":15,"id":8}` | Also `"layout":"separate"\|"desktop"` (refused when the capture client captures a region or a window), `"videoMode":"h264"\|"jpeg"`, `"camera":"<id from camera.devices>"\|"none"` (`false` or `null` mean `none` too), `"cameraFrameRate":15`, `"bitrateKbps":2500` (100-100000, or 0 to work it out for each stream again), `"jpegQuality":40` (1-100), `"audioDevices":["default-input","{0.0.0.00000000}.{…}"]` (exactly the devices to record) and `"audioSource":"microphone"\|"desktop"\|"both"\|"none"` (shorthand for the default devices). Every setting is checked before any is applied, against what there is too (audio on, the camera and audio devices connected, the screens there): a request that cannot be carried out changes nothing, and its error names the setting. They are applied in this order: frame rate, bit rate and JPEG quality, camera, video mode, layout, audio; only a device that fails as it is opened can leave the ones before it applied. |
| `{"type":"answer","sdp":"…","session":1}` | WebRTC answer. |
| `{"candidate":"…","sdpMid":"…","sdpMLineIndex":0,"session":1}` | ICE candidate. |
| `{"type":"restart","session":1}` | The session failed on this side (or the capture client closed it as `failed`): set up a new one. Ignored if that session has been replaced already. Allowed even when remote control is off. |

`command`, `redact` and `configure` need remote control and the full token: with
`--no-remote-control`, or from a client that connected with the view-only token, each is refused
with an error saying so (without a `code`; the client stays connected). `select`, `restart`, the
answer and ICE candidates are always allowed.

`id` is optional; an `error` refusing the request carries it back, so a client can tell which of
its requests failed. A client can also choose up front, in the address:
`ws://host:8081/?select=screen2&audio=0&video=jpeg`.

WebRTC sessions are numbered per connection, from 1. The answer and ICE candidates carry the
`session` of the offer they belong to, and each side ignores signaling for any session but its
current one, so nothing meant for a session that was replaced reaches the next. Only `offer`
and `close` start and end a session; the state does not (a state can be older than the offer
that follows it). A change of streams sends a new offer only to the clients that watch a stream
that is new or was replaced; a client that later selects such a stream gets a new offer then.

A `select` whose `sources` is not a list of stream ids, whose `audio` is not `true` or `false`,
whose `video` is not `h264`, `jpeg` or `null`, or whose `maxFps` is not a number from 0.1 to 60,
is refused with an `invalid` error. Both sides
ignore fields they do not know, except that `configure` refuses a setting it does not know, so
that a mistyped one changes nothing. A field that is `null` counts as not given, except where
`null` says something (`video`: the capture client's mode; `camera`: none), and in `select`'s
`sources`, where it is refused: not giving `sources` means every stream.

In JPEG mode, media arrives as binary messages: a type byte, the stream number, a 64-bit
little-endian timestamp in 100 ns units, then the payload.

| Type | Payload |
|---|---|
| `1` | A JPEG picture of the stream with that number (100: the camera). |
| `2` | 20 ms of 16-bit little-endian PCM, 8 kHz mono (stream number 0). |

The stream number is a handle: look it up in the state's `sources[].number` rather than reading
meaning into it. A client ignores binary messages of a type it does not know, as it ignores
unknown fields and message types in JSON.

A program that would rather not hold a WebSocket open can send one `command`, `configure` or
`redact` request as an HTTP `POST /control?token=...`, with the request (the same JSON) as the
body: `{"type":"command","target":"recording","action":"pause","reason":"pci"}`. The
answer is `204` when it was done; otherwise the `error` message above, as JSON, with `400` for a
request that could not be understood, `409` for one that was refused, `500` for one that failed
and `403` for a client that may not ask. Who may ask is as for the recordings (see Security): the
view-only token is not enough. On
the PC itself, `capture --pause` and `capture --resume` do the same without the server.

## Security

- The server listens on `127.0.0.1` unless `--bind` says otherwise. The WebRTC media sockets
  listen on UDP on every network adapter whatever `--bind` says, unless it names one adapter's
  address; they carry only the media of a session the WebSocket set up.
- Browsers may only connect from the page the capture client serves itself, plus any origin
  given with `--allow-origin`. (A WebSocket is not protected by the browser's same-origin policy,
  so without this check any web page could read the screens.) The page counts as its own only
  when the browser reached it by an IP address, `localhost` or this PC's name: a web site whose
  name was pointed at this PC (DNS rebinding) is turned away. Programs that are not browsers are
  not restricted by this.
- The page cannot be shown in another site's frame (`frame-ancestors 'none'`), and nothing else
  is served but the page's own files (the viewer at `/`, the overview at `/overview`), the
  recordings, control requests (`POST /control`) and the status (`/health`, `/metrics`, which a page
  from an origin given with `--allow-origin` may read).
- The recordings (`GET /recordings`, the list as JSON, and `GET /recordings/{id}`, a finished
  file; one moved off the PC by `--copy-to` is listed with `movedTo` and answered `410`) are only the files this run of the capture client has recorded, never anything else in
  the folder. They, and control requests over HTTP (`POST /control`), are served only with the
  full token (not the view-only one), only when viewers may control the capture
  (not with `--no-remote-control`), and only to a client that reached the capture client by an IP
  address, `localhost` or this PC's name, or to a page from an origin given with `--allow-origin`,
  as for the WebSocket. A page from another site cannot post control requests: its `Origin` is not
  allowed.
- `capture --pause` and `--resume` reach the capture client through a named pipe that only the
  same Windows user, in the same Windows session, can open.
- With a token (`--token`, or `"token"` in `capture.json`), a client has to give it in the
  address it connects to (`?token=…`); one without it, or with the wrong one, is told why and
  disconnected. Listening beyond this PC (a `--bind` other than localhost) always takes a token:
  if none was set, one is made up at each start and shown with the addresses. On localhost no
  token is needed unless one is set; setting one keeps out other users of the PC and other
  programs on it, which can otherwise connect like any client.
- A second token, `--view-token`, lets a client watch and no more: connect, get the state and
  the media, choose streams and ask for a new WebRTC session, and read `/health` and `/metrics`.
  Its requests to change the capture are refused, its state says `remoteControl: false`, and it
  gets neither the recordings nor `POST /control`. It has to differ from `--token`; with it, a
  full token is always needed (made up at each start if none was set). Tokens are compared in
  constant time.
- At most 16 clients are connected at once (a viewer page uses one per window). A client that
  stops reading is disconnected: when its messages pile up, when its connection reports an
  error, or when one send to it has waited for 10 seconds (a suspended browser, a computer gone to
  sleep), so that it no longer keeps its screens captured.
- At startup the capture client warns about each setting that lets others see more: listening
  beyond this PC, doing so without TLS, `--allow-origin *`, and recordings saved or moved (`--copy-to`) to a shared folder or a network
  drive. It also says when `capture.json` was found in the current folder, since whoever can put
  a file there can change the settings.
- With a certificate (`--cert` with a `.pfx` file, or `--cert-thumbprint` for one in the Windows
  certificate store) the port serves HTTPS and WSS only: the page, the tokens, the state, JPEG
  pictures and their sound, and downloads are encrypted. Without one they cross the network in
  the clear, so watch from other PCs without a certificate only on a network you trust. The WebRTC
  media are encrypted (DTLS-SRTP) either way. The `.pfx` password can come from the
  `CAPTURE_CERT_PASSWORD` environment variable, which keeps it off the command line.
- The web server is ASP.NET Core's Kestrel, with its limits on request headers and bodies and
  its WebSocket handling; it logs nothing to the console itself (its errors reach the capture
  client's log as warnings).

## Tests

```powershell
dotnet test                 # unit and Media Foundation round-trip tests
./tests/EndToEnd.ps1        # capture client + viewer in headless Edge, driven through every control
./tests/Churn.ps1           # 200 viewers come and go; the capture client must let go of each
node --test "tests/web/*.test.mjs"   # the viewer page's modules that need no page (Node 22 or later)
```

The end-to-end test needs a build (`dotnet build`), an interactive desktop session, Microsoft Edge
and PowerShell 7 (`pwsh`). The churn test needs the same but no browser: it connects, reads,
chooses streams, changes the frame rate and leaves (closing, or dropping the connection at once or
midway), a few hundred times, then checks that no client is left over and that the capture
client's handles, threads and memory are about where they were.

The round-trip tests encode synthetic frames, record them and decode the MP4 files again to check
the picture (colours, orientation), frame counts, durations, audio, one file per stream, and new
files after a change of streams, in both MP4 layouts; and that a fragmented file read before it
is finished, as a crash would leave it, plays. The screen capture tests compare desktop duplication with GDI,
for one screen and for the composed desktop (on an HDR screen this checks the HDR conversion
against what apps drew). The HDR conversion is also tested on its own with synthetic scRGB
pictures, on WARP (Windows' software rasterizer), so it is covered on any machine.

Hardware encoders cannot be tested on a machine without one, so the asynchronous encoder path is
exercised with a simulated asynchronous transform wrapped around the software encoder
(`AsyncTransformSimulator`). It can behave as hardware encoders do when things go wrong: ask for
several inputs at once or stop asking, send an error event, refuse an input, or change its output
type mid-stream. The tests check that no frame is lost or reordered, that frames it has no room
for are dropped oldest first, that a failure is final, and that the video pipeline then carries
on with the software encoder from a key frame. On a PC with a hardware encoder its own stream is
tested too (`HardwareEncoder` for `CAPTURE_TEST_REQUIRE`), and `./tests/EndToEnd.ps1 -Encoder
hardware` runs the whole client on it.

The audio mixer is tested with stand-in devices (which devices are open when, default-device
entries, refusals, slow devices, devices that stop or will not open, the mix itself) and with
this PC's real devices: every connected device is recorded at once. Its timing is tested on a
clock the test moves itself, so nothing waits for real time: each 20 ms window mixed once and
only when complete, catching up after a short stall and starting again at the present after a
long one, clipping, a failed device left out at once, retries after 2, 4, 8 ... seconds up to a
limit, and a device that does not answer in time being refused. The viewer protocol (what is
accepted and refused, the state's JSON, the binary framing), the origin check, RTP packetization
and the command-line options have tests of their own.

A viewer's connection is tested through a stand-in for its WebSocket (`FakeViewerSocket`), which
can stop reading or fail: who is let in (the token, the limit on clients), what a viewer asks for
up front and later, what a slow viewer is sent (the newest picture of each stream, the last
second of audio), letting go of a viewer that stopped reading or whose send failed, remote
control and its refusals, and that a real WebRTC offer names the stream of each video section.
The sound over WebRTC is tested too: the Opus encoder (a sound comes back from Concentus's
decoder as it went in), the offer (Opus first, as `opus/48000/2`, then G.711), and, with a
SIPSorcery peer on 127.0.0.1 in the browser's place, that a session whose browser takes Opus is
sent Opus packets 960 apart in RTP time, and one whose browser takes only G.711 is sent G.711.

The capture session is tested on a stand-in machine (`FakeSessionHost`: screens and a camera that
exist only in the test, with the real encoder and recorder): a layout change, and the recording
carrying on in new files; a layout that cannot be set up being refused with nothing changed; a
camera that fails being dropped while the screens carry on; screens that fail ending the capture,
said once; and shutting down saving playable files and letting go of every source.

Camera modes are chosen, cameras found by number and name, and a camera's picture copied out of
Media Foundation's buffers (top-down, bottom-up, padded rows, buffers too small to hold it), in
tests that need no camera;
with a real camera, tests check that it delivers pictures only while they are wanted and that its
stream is encoded at its own frame rate.

Some tests need things not every machine has: an interactive desktop, desktop duplication, two
screens, audio devices, a camera, Media Foundation (Windows Server and N editions can lack it).
Without them those tests are reported as skipped, with the reason; they never pass without
checking.

A skip can also hide a fault: if finding the camera broke, the camera tests would quietly skip.
On a PC that has these things, say so, and they become failures instead:

```powershell
$env:CAPTURE_TEST_REQUIRE = 'Screen,TwoScreens,DesktopDuplication,AudioDevices,Camera,MediaFoundation'
dotnet test                     # a test that needs one of them runs even if it seems to be missing
./tests/EndToEnd.ps1 -Require   # a check that would be skipped fails instead
```

The hardware tests check what their names say: that desktop duplication really read every screen
(not GDI standing in for it), that a camera is opened only when its pictures are wanted, and that
each recording device's audio lands at the present on the session clock.

The end-to-end test also chooses screens, zooms, pops a screen out into its own window and back,
opens the overview of several PCs (this capture client with its token, with a wrong token and,
on localhost, by another name whose origin it does not accept) and checks each tile, 
ticks and unticks audio devices, switches between the two layouts, and (with a camera) captures
the camera at its own frame rate, records it, shows it as JPEG and switches it off. It runs the capture client
with an empty configuration file, so a local `capture.json` does not change what it tests. When a
check fails it shows the logs and keeps its output folder.

Before that it runs the capture client on its own: `--help` and `--list-devices`, and a recording
with no server that stops by itself (`--duration 5 --segment 2`), checking the exit code, that
every segment was saved and said so, and the status line. It also checks the page's own helpers
(`format.js`, `protocol.js`), that viewers which vanish without closing are let go, and that the
page met no JavaScript error in the whole run.

GitHub builds every push to `main` and every pull request and runs `dotnet test` and the viewer
page's Node tests (`.github/workflows/build.yml`). Its runners have no screen, camera or audio device, so the tests
that need them are skipped there; the end-to-end test runs only on a desktop. Warnings fail the
build, as do the code style rules marked as enforced in `.editorconfig` (file-scoped namespaces,
braces, `_camelCase` private fields). Shared project settings are in `Directory.Build.props`,
which also has NuGet check every package, including those that come through other packages,
against the published advisories. Dependabot proposes package updates weekly.

## Layout

```
src/Capture/            the capture client: options, the capture session that wires it together, the status line,
                        the tray icon and the logon task,
                        pauses and privacy (redactions, things paused on their own)
  Video/                screens and capture areas, capture (desktop duplication, GDI, HDR conversion),
                        cameras, conversion, H.264 encoders and JPEG, the video pipeline, the PAUSED card, redaction boxes and blur
  Audio/                audio devices and selection, recording-device and loopback sources, timeline, mixer, limiter, resampler, garbler
  Output/               MP4 recorder and its files (fragmented MP4 written box by box); stream server
                        (Kestrel: the page, the WebSocket, the HTTP endpoints, TLS), one connection
                        per viewer, WebRTC sessions, RTP packetization; the viewer protocol and the
                        audio device list viewers see; tokens and the server's certificate
  Interop/              Helpers over TerraFX's declarations: COM, Media Foundation, Direct3D, Core Audio, Win32
  wwwroot/              the viewer page and the overview of several PCs, built into capture.exe
tests/Capture.Tests/    unit and round-trip tests
tests/web/              tests of the viewer page's modules that need no page (node --test)
tests/EndToEnd.ps1      end-to-end smoke test
.github/                the build workflow and Dependabot settings
```

## Changing the code

Some changes touch several files. Tests check that some of them agree: every option in the help
is one the parser knows, every example in the shipped `capture.json` is a valid setting, the state
has the names and values the viewer reads, and every file of the page is built in. Nothing checks
the README's tables, or that the page's modules send what the capture client reads.

Adding an option:

1. `Options.cs`: an entry in the option table (name, help text, parser) and its property; a check
   in `Validate` if it depends on other options.
2. `capture.json`, for a setting people will often change: a commented-out line showing the default.
3. README: the Configuration example, and Useful variations if it is a common need.
4. `OptionsTests`: the command line, the `capture.json` key, and what is refused.
5. If viewers can change it while running: the protocol list below as well.

Adding a field to the protocol:

1. `ViewerMessages.cs` (the state) or `ViewerRequests.cs` (a request): the record and its doc
   comment. JSON names are the property names in camelCase. A new request type also goes in
   `ViewerRequest.Read`.
2. `CaptureSession`: `GetState` fills the state; a `configure` setting is checked in `Check` before
   `Configure` applies anything.
3. `protocol.js`: the header comment, and a helper if the page sends it; the module of the part of
   the page that shows it reads it (`state-changes.js` logs what changes).
4. README: the protocol tables.
5. `ViewerProtocolTests`: the list of names in the state test, and what is refused.
6. `EndToEnd.ps1`, if the page does something with it.

A request that cannot be carried out throws `RefusedException`, whose message is written for the
person who asked and goes back to the viewer as the error. The remarks at the top of
`CaptureSession` say which threads do what; the session's update thread is the only one that acts
on changes.

## Notes and limits

- Rotated screens, and sessions without desktop duplication, are captured with GDI, which is much
  slower at high resolutions.
- HDR screens are captured as SDR: the recording and the stream are 8-bit SDR video, and HDR
  highlights are clipped. A graphics adapter older than Direct3D 11 cannot run the conversion;
  the capture client then warns that the screen will look too bright and pale (`--capture gdi` avoids it).
- Measured on a 2560×1440 and a 1920×1080 screen, the cost per frame is mostly not capturing but
  what follows: copying the picture for the encoders, converting it to NV12 (the most), and
  encoding it. A picture that has not changed (a still screen, with the mouse pointer where it
  was; a camera slower than the frame rate) is therefore not copied or converted again: H.264
  encodes the previous picture again, so recordings and WebRTC keep their full, constant frame
  rate, and JPEG viewers keep the picture they have, with the same one sent again once a second.
  Every stream adds its share, and the desktop stream also pays for scaling when it is wider than
  4096 pixels.
- The status line (`--stats`) shows, for each stream, the share of unchanged pictures and the
  time per frame of each step: `screen1 30.0 fps (65% unchanged), capture 3.6 ms, copy 2.0 ms,
  H.264 2385 kbit/s (convert 5.6 ms, encode 6.3 ms, deliver 0.1 ms, 20 ms behind)`. "deliver" is
  handing the frame to the recorder and the viewers; "behind" is how long after its capture a
  frame came out of the encoder. For JPEG it also counts pictures replaced by newer ones before
  the encoder could take them.
- Changes to the screens (a screen added or removed, moved, rotated or set to another resolution)
  are picked up within about two seconds: the streams are set up again, so a recording continues
  in new files and viewers get a new WebRTC session.
- Hardware encoders are fed system-memory NV12 frames; there is no Direct3D zero-copy path.
- Every audio device is reduced to mono, and the devices are added together (on their side, with
  `--audio-channels split`). A limiter keeps the sum from clipping, so several loud devices at once
  are turned down together rather than distorted; one device that is itself clipping stays so.
- A playback device is recorded as what Windows sends to it; a device nothing is playing on
  records silence.
- WebRTC sending has no congestion control: it suits a LAN, not a constrained link.
- The overview of several PCs gets one JPEG picture a second from each PC, at the PC's JPEG
  quality and full size (a 1920×1080 screen at quality 75 is roughly 100-200 KB a picture, so about
  1-2 Mbit/s for each PC), and the PC encodes JPEG pictures at its frame rate while the overview
  watches. Each overview is a client of each PC it shows (at most 16 clients each). It shows one
  stream of each PC and plays no sound.
- Live sound over WebRTC is Opus at 48 kbit/s, mono, in 20 ms packets, with variable bit rate:
  full band, close to the recording's AAC. It is encoded once, on the mixer's thread, for every
  viewer whose browser took Opus, by Concentus, a managed port of the Opus reference encoder (about
  1 ms of CPU per 20 ms frame, measured in a debug build). In-band error correction and
  discontinuous transmission are not used: on a LAN little is lost, and a packet of silence takes
  only a few bytes anyway. A browser that does not take Opus gets G.711 µ-law at 8 kHz instead,
  cut down from the same mix (telephone quality, up to 3.5 kHz); every current browser takes
  Opus. JPEG mode sends 16-bit PCM at 8 kHz.
- One camera at a time. Its picture is converted to RGB32 and back to NV12 on the CPU, like a
  screen's: cheap at 720p, noticeable at 1080p and above on a machine without a hardware encoder.
  With `--camera-inset`, each new camera picture is also copied once and scaled once for each
  stream of the screens, on the CPU (a few milliseconds for a 1080p camera).
- One region or one window at a time, in place of the screens' streams, not beside them: a screen
  can be duplicated only once at a time by one program. A window's stream is the desktop where the
  window is (what is in front of it shows too), not the window's own picture; and a window that
  changes size is scaled on the CPU, which costs more than a window that keeps the stream's size.

## Publishing

```powershell
dotnet publish src/Capture -c Release -o publish/capture
```

The folder can be copied to another PC that has the .NET 10 runtime and the ASP.NET Core 10
runtime (the web server is ASP.NET Core's Kestrel, part of the shared framework rather than a
package; the .NET download page has both, and the Hosting Bundle installs both at once). Without
the ASP.NET Core runtime, `capture.exe` does not start, and says which framework is missing. The
viewer page is built into `capture.exe`. It is published framework-dependent, not as a single file and not trimmed
(trimming needs a self-contained publish). The folder includes TerraFX.Interop.Windows.dll, about
29 MB, which declares the whole Windows SDK. `capture --version` and the state's `version` say
which commit a copy was built from.

A release sets `<Version>` in `Directory.Build.props` and is tagged `v<Version>` (`v1.0.0`).

## Licence

MIT: see [LICENSE](LICENSE). The components below have licences of their own.

## Third-party components

- [TerraFX.Interop.Windows](https://github.com/terrafx/terrafx.interop.windows) (MIT): C# declarations
  of the Windows SDK, used for all the native calls (Media Foundation, Direct3D, Core Audio, Win32).
- [SIPSorcery](https://github.com/sipsorcery-org/sipsorcery) (WebRTC). Its licence is BSD 3-Clause
  with an additional use restriction; read its `LICENSE.md` before distributing.
- [Concentus](https://github.com/lostromb/concentus) (BSD 3-Clause, as the Opus reference library
  it is ported from): the Opus encoder for viewers' sound over WebRTC. SIPSorcery depends on the
  same version.
- System.Drawing.Common (GDI+ JPEG encoding).
- ASP.NET Core (MIT), part of .NET: Kestrel serves the viewer page, its WebSocket, the HTTP
  endpoints and TLS.
