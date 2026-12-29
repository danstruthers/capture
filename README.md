# Capture

A Windows console application that captures the screens, cameras and audio, records them to MP4
and streams them to viewers. It serves its own web page for watching and remote control.

- **Screens**: each screen as its own stream, or the whole desktop (every screen, arranged as on
  the desktop) as one stream; or only a region of the desktop (`--region`), or only one window,
  followed as it moves (`--window`), for demos, tutorials and smaller files: the screen where it
  is, or its own picture even where other windows cover it (`--window-source window`).
- **Cameras**: up to four cameras connected to the PC can be captured as well, each as a stream
  of its own, at a frame rate of its own (30 fps unless you choose another); or the first shown
  in a corner of the screens' streams (`--camera-inset`), so that one file has both.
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
- **Streaming**: WebRTC (H.264 + Opus; VP8 for browsers that cannot play H.264), or as a fallback
  JPEG pictures and raw PCM over a WebSocket. Recordings are H.264 whatever viewers get.
- **Remote control**: viewers can start, stop, pause and resume recording and streaming, change the
  frame rate, switch the screen layout and the video method, switch each camera on or off, choose
  which camera each one captures and set its frame rate, add and remove cameras, and see every
  audio device and choose which ones are recorded.
- **Privacy**: hide areas of the screens (redactions), drawn with the mouse in the viewer or sent
  by any client, in every recording and stream: blank (black, white or grey) or blurred beyond
  reading. Redactions of card details or other sensitive data also mute the sound, or garble it
  into a "wah-wah" that cannot be understood. Areas can be hidden always (`--redact`), every screen
  at once, and one screen, the cameras, the microphones or the speakers can be paused on their own.
  Rules can do it without anyone remembering to (`--privacy-rule`): cover every window of a
  program or with a title, following it as it moves, or pause the recording while one is in front.
- **Viewer**: shows each screen, and each camera, in its own tile; you choose which ones to watch,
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
capture --camera 1 --camera "Document"    # two cameras, each a stream and a file of its own
capture --layout desktop                  # all screens as one stream
capture --screens 1                       # only screen 1
capture --region 0,0,1280,720             # only this part of the desktop (desktop pixels), as one stream
capture --region 2:0,0,1280,720           # ... the top-left 1280x720 of screen 2
capture --window "*Notepad*"              # only the first window whose title matches, following it
capture --window "process=excel"          # ... the first window of Excel
capture --window "*Notepad*" --window-source window   # ... its own picture, even where other windows cover it
capture --camera 1 --camera-inset bottom-right/25   # the (first) camera in a corner of the screens' video: one file
capture --no-record --no-stream           # start idle; begin from the viewer
capture --fps 15 --max-width 1280         # less CPU and bandwidth
capture --audio-source both               # default microphone + what the default speakers play
capture --audio-source both --audio-channels split   # ... in stereo: microphone left, speakers right
capture --audio-device 2 --audio-device Headphones   # particular devices (numbers from --list-devices)
capture --video-mode jpeg                 # JPEG pictures instead of WebRTC
capture --video-mode vp8                  # VP8 over WebRTC, for browsers without H.264 (recordings stay H.264)
capture --no-server -o demo.mp4           # just record: demo-screen1.mp4, … (demo.mp4 with one stream)
capture --output-dir D:\Recordings        # save recordings somewhere other than Videos\Capture
capture --copy-to \\fileserver\recordings # move each finished file to a share: see "Running unattended"
capture --copy-to s3://recordings/pcs     # ... or to Amazon S3, Azure or Google: see "Where --copy-to can send them"
capture --bind 0.0.0.0                    # viewers on other PCs too: see "Watching from another PC"
capture --bind 0.0.0.0 --cert capture.pfx # ... over HTTPS and WSS (the password in CAPTURE_CERT_PASSWORD)
capture --view-token <secret>             # a second token that may only watch: see Security
capture --people people.json              # each person with a token of their own: see "People with tokens of their own"
capture --new-token                       # ... a new token, and the line for the people file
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
command line. The `capture.json` that comes with the program has every setting the file can hold,
all commented out, each with a word on what it does, so the program's own defaults apply until you
change one; `capture --help` lists every option, those that only make sense on the command line
(`--stop`, `--pause`, `--list-devices`, ...) included.

```jsonc
{
  "layout": "separate",          // "separate" (a stream per screen) or "desktop" (one stream)
  "screens": [1, 2],             // which screens; leave out for all
  "fps": 30,                     // 1-60; viewers can change it while running
  "camera": ["Live Camera", "Document"], // cameras to capture as well (one, or a list of up to 4), by part of the name or number; leave out for none
  "cameraFps": 30,               // 1-60, each camera's own; viewers can change it for each
  "cameraInset": "bottom-right/25", // the first camera in a corner of the screens' streams instead of a file of its own
  "videoMode": "h264",           // "h264" or "vp8" (WebRTC), or "jpeg" (pictures over the WebSocket); recordings are H.264
  "hdrHighlights": "compress",   // on an HDR screen, "compress" (tone map) or "clip" what is brighter than SDR white
  "gpuPath": "auto",             // keep the screens' pictures on the GPU on their way to the encoder: "auto", "on" or "off"; see Notes and limits
  "audioSource": "microphone",   // Windows' default devices: "microphone", "desktop", "both" or "none"
  "audioDevice": ["Headset"],    // particular devices, by part of the name or number (see below)
  "audioChannels": "mono",       // "mono", or "split": recording devices left, playback devices right
  "outputDir": "D:\\Recordings", // where recordings are saved (default: Capture in Videos)
  "container": "fmp4",           // "fmp4" (fragmented: survives a crash) or "mp4" (the usual layout)
  "encryptTo": "C:\\Certificates\\recordings.cer", // encrypt the recordings; see Encrypted recordings
  "copyTo": "\\\\fileserver\\recordings\\%COMPUTERNAME%", // move each finished file there; see Running unattended
  "record": true,                // start recording at launch
  "stream": true,                // start streaming at launch
  "congestionControl": true,     // fit each WebRTC viewer's video to its network; see On a slow network
  "bind": "127.0.0.1",
  "port": 8081,
  "redact": ["1:0,1040,1920,40/gray"], // areas always hidden (black, white, gray or blur); see Privacy
  "privacyRule": ["redact:pci/blur; window=*Payment*"], // windows kept out by themselves; see Privacy
  "tray": true,                  // the notification-area icon that shows the recording; false for none
  "theme": "windows",            // the program's own windows: "windows" (as Windows is set), "dark" or "light"
  "token": "choose-a-long-secret", // viewers open http://host:8081/?token=…; see Security
  "viewToken": "another-long-secret", // a second token, with which viewers may only watch
  "people": "C:\\Capture\\people.json", // each person's own token and role; see People with tokens of their own
  "cert": "C:\\Certificates\\capture.pfx" // serve HTTPS and WSS; the password in "certPassword" or CAPTURE_CERT_PASSWORD
}
```

Screens and cameras are numbered from 1, in the order `capture --list-devices` shows them.
Audio devices and cameras are found the same way: by number, by the id Windows gives them, by
whole name, or by part of the name that only one of them has (case and extra spaces do not
count). Their numbers change as devices are plugged in or out, so a saved setting is better off
with a name.
`--camera none` on the command line undoes the cameras named in the file (in the file, `"camera": "none"` or `false`).

**Several cameras.** `--camera` can be given up to four times (in the file, `"camera"` takes a
list), each camera once: naming the same camera twice, by name or number, is refused at startup.
Each camera is a stream of its own, with a pipeline and recording files of its own: the first is
`camera` (as when only one camera could be captured, so pages, scripts and recordings made for
one camera carry on as they were), the next `camera2`, then `camera3` and `camera4`.
`--camera-fps` and `--camera-max-height` apply to each of them, and viewers can change each
one's frame rate on its own. One camera that cannot be used at the start, fails or is unplugged
does not touch the others or the screens: it keeps its place, switched off, and says why there
is no camera there. Viewers can switch each camera on or off, choose which camera it captures,
add one (up to four) and remove one; the first camera is always there, so removing it switches it
off.

**A region or a window instead of the screens.** `--region` (`"region"`) makes one part of the
desktop the one stream of the screens: `left,top,width,height` in desktop pixels (as
`--list-devices` shows the screens), `screen:left,top,width,height` relative to that screen's
top-left corner (it moves with the screen), or a screen's number for all of it. It is cut from
the screens it overlaps; parts on no screen are black, and an odd width or height loses a pixel.
`--window` (`"window"`) makes one window the stream, followed as it moves: a pattern for its title
(`"*Notepad*"`; `*` and `?` as in the privacy rules), or `"window=<title>; process=<program>"`
with either or both. The first window that matches, topmost first, is taken, and followed for as
long as it is there and still matches; then the next that matches. While it is minimized or on
another virtual desktop the stream is black with "WINDOW NOT VISIBLE" and its title, and no other
window is taken, however many match (a second Notepad may hold what is not to be shown): only once
it has closed (or its program has hidden it, as some do instead of closing) is another taken.
The stream keeps the size the window has when it begins (an odd width or height made a pixel
larger; 1280 × 720 if none can be seen then; `--max-width` and `--max-height` scale it down as for
a screen). A window that is smaller later is shown at its own size, pixel for pixel, in the
middle, with black around it: it is never enlarged, as that only blurs it (viewers can zoom in
with the mouse wheel instead). A larger one is scaled down to fit, keeping its shape, each pixel
the average of exactly the part of the window it covers. While no matching window can be seen,
the stream is black with "WINDOW NOT FOUND" across it, and never shows another part of the
desktop; a window that is minimized while one is looked for is not found. Either one replaces
the layout's streams, so `--layout` does not apply and viewers cannot change it; `--screens` is
refused with them, and only one of the two can be given (each screen can only be captured once
at a time). `"none"` (or `false`) on either undoes the file's.

What a window's stream shows of the window, `--window-source` (`"windowSource"`) says:

- `screen` (the default): the desktop where the window is, not the window on its own. Whatever is
  in front of it shows too: a notification, another window, and the window's own menus and
  tooltips. The mouse pointer shows as on a screen.
- `window`: the window's own picture, through Windows.Graphics.Capture (Windows 10 1903 or
  later), even where other windows cover it: what is in front of it is not in the stream. Its
  menus, tooltips and other pop-ups are windows of their own, so they are not in it either; but
  Windows 10 does put in a dialog the window owns while the whole dialog lies within the window
  (not while any of it reaches past the window's edge). A part of the window off the screens is
  black, as Windows does not draw it. The
  mouse pointer shows while it is over the window (from Windows 10 2004; `--no-cursor` leaves it
  out). Windows 10 draws a yellow border around a window while it is captured this way, which no
  program can turn off; Windows 11 lets a program go without it, and the capture client asks
  for that. A window Windows will not capture this way shows black with "WINDOW CANNOT BE
  CAPTURED" and why, and the log and `/health` say so too; the stream never shows the screen
  there instead, which would show what covers the window. Windows refuses tool windows (palettes
  and the like) and windows owned by another (dialogs) on their own, and the window of a program
  with higher rights than the capture client's (one run as administrator, when the capture
  client is not), which a capture client run as administrator too can capture. Minimized, it is
  "WINDOW NOT VISIBLE" as with `screen`. Without `--window`, it does nothing but say so at startup.

**The camera in a corner.** `--camera-inset <corner>[/<percent>]` (`"cameraInset"`) shows the
first camera in a corner of each stream of the screens (`top-left`, `top-right`, `bottom-left` or
`bottom-right`), as wide as that share of the stream's width (10-50 %, 25 unless set), keeping the
camera's shape, with a thin frame. The recording then has one file per stream of the screens with
the camera in it, and no file of the camera's own; viewers can still watch the camera on its own.
It applies whenever the first camera captures one (`--camera`, or chosen in the viewer); the
other cameras are recorded and streamed on their own as usual, never in the corner. While the
cameras are paused on their own, the corner shows the first one's PAUSED card; while the recording
is paused, every stream shows its card, without the corner; with the first camera off, or before
its first picture, there is no corner.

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

## Recording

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
- Each camera has a file of its own too: `...-camera.mp4`, then `...-camera2.mp4` and so on;
  not the first with `--camera-inset`, which records it in the corner of the screens' files
  instead.
- Every start makes new files (`name-2-screen1.mp4`, ...). A change of streams while recording
  touches only the streams that changed; the recording carries on under the same name:
  - switching a camera on adds `name-camera.mp4` (`name-camera2.mp4` for the second, and so on:
    with its id, even when the recording had a single stream until then); switching it off, or
    removing it, finishes that file; switching it to another camera, or switching it on again,
    carries on in its next file, `name-camera-part2.mp4`; the other cameras' files carry on;
  - the screens' files carry on, untouched;
  - a layout change, or a change of the screens, finishes the old streams' files. A stream with
    the same id as one before (`screen1`, set up again) carries on in its next file; a new one
    (`desktop`, say) gets its own (`name-desktop.mp4`).
- Old recordings are deleted with `--keep-days <days>` (older than that) and `--max-folder-gb <GB>`
  (the oldest, while the recordings take more than that), at startup and every hour, each one
  logged. Only files the capture client names, in its output folder (`capture-<date>-<time>...mp4`,
  or the `-o` name's own files: `take.mp4`, `take-2-screen1.mp4`, ...), and never one being
  written; a file open in a player is passed over until the next hour.
- `--copy-to <destination>` (`"copyTo"`) moves each recording file, once it is finished, and its
  event log to another folder, a share (`\\server\share\path`), or cloud storage: Amazon S3 or
  S3-compatible storage, Azure Blob Storage, Google Cloud Storage (see
  [Where --copy-to can send them](#where---copy-to-can-send-them)). Environment variables work, so
  `\\fileserver\recordings\%COMPUTERNAME%` or `s3://recordings/%COMPUTERNAME%` keeps each PC's
  files apart. A file counts as finished once it has been finalized and its event log written for
  the last time, with the file's SHA-256: at the end of each segment, part or recording, and on
  stop. Then, on a thread of its own:
  - the file is read once, its SHA-256 worked out as it is read, and stored at the destination as
    a new file or object; what was read must have the size and the SHA-256 its event log recorded
    before its last bytes are sent, and the destination checks the copy as well (below). Only then
    is its event log put beside it, and the two deleted here. A copy that does not check out is
    thrown away and tried again later, and the file here is never deleted unless its copy has been
    checked. A file here that no longer matches the SHA-256 its own event log recorded is not
    moved at all, and an error says so.
  - Names are kept. If the destination has a different file of that name, the file gets a number
    there instead of replacing it: `name (2).mp4`, with `name (2).events.json` (the event log
    inside still names the file as it was recorded). A recording is only ever stored as a new
    file or object, never over one that is there; a file that is there already, the same size and
    SHA-256 (a run that stopped after storing it and before deleting it here), counts as moved.
  - A destination that cannot be reached (a share offline, a full disk, access denied, no network,
    no credentials) is tried again after 10 seconds, then after twice as long each time, up to
    every 10 minutes; so is a file that failed on its own (open in another program, say). The
    problem is logged once, as a warning, until moving works again; each file moved is logged.
  - At startup the log says where the files go and what kind of destination it is, and the
    destination is tried once, to warn straight away if it cannot be used: a folder is created if
    need be and written to; in a bucket or container an empty object named
    `.capture-write-test-<random>` is written, only if the name is free as recordings are, and
    deleted again (kept, and the log says so, where the credentials may not delete). That also
    tells a bucket that is not there, and credentials that may only read. The capture starts and
    records either way, since a share or the network can be away for a while (a laptop away from
    the office). A `--copy-to` that is the recordings' own folder, an address that cannot be one
    (an unknown scheme, a bucket or container name the service does not allow, a SAS or a signature
    in the address), and an option meant for another kind of destination are refused at startup
    (exit code 2).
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
    moved, with its size and `movedTo`, the path or address it was moved to
    (`s3://recordings/pc-17/take.mp4`); asking to download it is answered `410 Gone`, saying where
    it went. `GET /health` reports the backlog (see [Running unattended](#running-unattended)).
  - Recordings moved to another computer or to cloud storage can be watched by whoever can read
    them there; the capture client warns about that at startup, unless they are
    [encrypted](#encrypted-recordings).
- A name an earlier run left in the folder is passed over (`-part3` after an old `-part2`)
  unless `--overwrite` is given.
- Beside each file is its event log, `name.events.json` (`name.events.json.enc` beside an
  [encrypted recording](#encrypted-recordings)): what happened in the file and when, so
  that it can be shown what was kept out of it, and why. It lists, each at its time in the file
  (seconds from the start) and by the PC's clock, with who asked (`from`: a viewer at its
  address, a program over HTTP, this PC's command line, a key; a person in the
  [people file](#people-with-tokens-of-their-own) by name, `Alice Smith (a viewer at
  10.0.0.5:50123)`, and in `person` on its own): the file's beginning, with the redactions and pauses
  already in force; every pause and resume of the recording, with the reason; every redaction
  added, changed or removed; a screen, the cameras, the microphones or the speakers paused on
  their own; the sound muted or garbled; and markers. Once the file is finished, its length, size
  and SHA-256 are added, so that it can be checked against the file later. The log is written
  again whole at each event, so it is complete JSON even after a crash. Old recordings deleted by
  `--keep-days` or `--max-folder-gb` take their logs with them.
- A marker notes a moment ("complaint here") in the event logs of every file being recorded: the
  Mark button under Recording in the viewer, with an optional label; `capture --mark <label>`;
  or a `mark` command over the WebSocket or HTTP.
- A stream's video can change format while recording: a new frame rate, or the software encoder
  taking over from a hardware encoder that failed. An MP4 video track holds one format, so the
  recording carries on in a new file, `name-screen1-part2.mp4`, `-part3`, ... (or the next
  segment, with `--segment`).

### Where --copy-to can send them

`--copy-to` takes a folder, a share, or the address of a bucket or container with folders (a
prefix) after it; the files keep their names below it. Credentials never go in an option or in
`capture.json`: each kind of destination takes them from where its own tools look, and they are
never logged or shown in `GET /health` or an error. Environment variables have to be set where the
capture client starts: for a [logon task](#running-unattended), as variables of the user.

- **A folder or a share**: `--copy-to D:\Archive`, `--copy-to \\fileserver\recordings\%COMPUTERNAME%`.
  It is written to as the Windows account the capture client runs as. For a share that account
  cannot open, `--copy-user FILESERVER\recorder` (`"copyUser"`) connects to the share
  (`\\fileserver\recordings`) as that account, without a drive letter, as `net use` does, before it
  is used and again after it could not be reached; the password comes from the
  `CAPTURE_COPY_PASSWORD` environment variable only (without it, the capture client does not start).
  The connection ends when the capture client stops. Windows lets a session connect to a server
  as one account at a time, so a session already connected to that server as someone else is
  refused, and the log says so.
  Checked: the file is copied to a temporary name (`name.mp4.copying`), read back and compared
  (size and SHA-256), then renamed, never over another file.
- **Amazon S3**: `--copy-to s3://recordings/%COMPUTERNAME%`. The credentials are the AWS SDK's
  own: `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY` (and `AWS_SESSION_TOKEN`), a profile
  (`AWS_PROFILE`, `%USERPROFILE%\.aws\credentials`), or the role of the EC2 instance or ECS task.
  The region is `--s3-region eu-west-1` (`"s3Region"`), or else `AWS_REGION` or the profile's. They
  need `s3:ListBucket` on the bucket (so that a free name is answered "not found" rather than
  "access denied"), and `s3:GetObject`, `s3:PutObject` and `s3:AbortMultipartUpload` on the prefix.
  Checked: a file of up to 16 MB goes in one PUT, a larger one in parts of 16 MB; each request
  carries the SHA-256 of what it sends (`x-amz-checksum-sha256`), which S3 checks before it takes
  it, and the object is only made by the last request, with `If-None-Match: *`, so that it never
  replaces another. An upload that fails is abandoned; one cut off by stopping the capture client
  can leave its parts behind, which a lifecycle rule that aborts incomplete multipart uploads clears.
- **S3-compatible storage** (MinIO, Wasabi, Cloudflare R2, Backblaze B2): as Amazon S3, with the
  service's address: `--s3-endpoint https://s3.eu-central-003.backblazeb2.com --s3-region
  eu-central-003` (`"s3Endpoint"`), `--s3-endpoint https://<account>.r2.cloudflarestorage.com
  --s3-region auto`, `--s3-endpoint http://minio.local:9000`. Its buckets are addressed by path
  (`https://endpoint/bucket/key`). The service has to take SHA-256 checksums and `If-None-Match: *`
  on a PUT and on completing an upload; one that refuses them refuses the empty object written at
  startup too, and the log says why. One that ignores `If-None-Match: *` would let a file replace
  another of its name: nothing here can tell.
- **Azure Blob Storage**: `--copy-to https://pcrecordings.blob.core.windows.net/recordings/%COMPUTERNAME%`,
  or the same as `azure://pcrecordings/recordings/%COMPUTERNAME%` (the account, the container, the
  folders); the addresses of Azure Government and Azure China work in the `https://` form. The
  credentials are the first of: a SAS in `CAPTURE_AZURE_SAS` (with read, create and write
  permission on the container, `sp=rcw`), a connection string in `CAPTURE_AZURE_CONNECTION_STRING`
  (of the same account), or else `DefaultAzureCredential`: `AZURE_CLIENT_ID`, `AZURE_TENANT_ID` and
  `AZURE_CLIENT_SECRET`, a managed identity, or the Azure CLI's or Azure PowerShell's sign-in, whose
  identity needs the Storage Blob Data Contributor role on the container. A SAS in the address
  itself is refused. Checked: a file of up to 16 MB goes in one request, a larger one in blocks of
  16 MB; each request carries a CRC-64 of what it sends, which Azure checks, and the blob is only
  made with `If-None-Match: *`. The blocks of an upload that did not finish are discarded by Azure
  after a week.
- **Google Cloud Storage**: `--copy-to gs://pc-recordings/%COMPUTERNAME%`. The credentials are
  Application Default Credentials: `GOOGLE_APPLICATION_CREDENTIALS` (a service account's key file),
  `gcloud auth application-default login`, or the service account of a Google Cloud VM. It needs
  `storage.objects.create`, `get` and `delete` on the bucket (the Storage Object User role; `delete`
  because an event log is replaced). Checked: the upload is resumable, in chunks of 16 MB; the
  CRC-32C of the whole object goes with the last chunk, and Google refuses an object that does
  not match it; the object is only made if the name is free (`ifGenerationMatch=0`).

What is checked before a file here is deleted, whatever the destination:

1. What was read here is the file its event log describes: the same size and SHA-256 (for an
   [encrypted recording](#encrypted-recordings), the SHA-256 of the file as it is here). This is
   checked before the file's last bytes are sent, so a copy of anything else is never completed.
2. The destination has a complete and correct copy: a folder's is read back and compared; the
   cloud services check each request's checksum, as above, before they take it.
3. The copy was made under a name that was free, or the file there already has the same size and
   SHA-256.
4. Its event log is beside it.

The cloud stores keep the file's SHA-256 with each object, as the metadata `sha256`
(`x-amz-meta-sha256` on S3), so the next start sees a file that is there already without
downloading it, and anyone can check a download against it and against the event log.

### Pauses

A pause has a reason: `manual` (the default, and what the console's **P** key gives), `pci`
(payment card details on screen or being said), `privacy` or `break`. A pause keeps its length
in the files: until it is resumed or stopped, every stream shows the PAUSED card (the last
picture before the pause, darkened, with "PAUSED" and the reason across it) and the audio is
silence. Viewers see and hear the same, so nothing on screen or said during a pause is
recorded or streamed; the screens and cameras are not even read. Pausing again with another
reason carries on paused, for that reason.

The recording can be paused and resumed from:

- the viewer: **Pause** under Recording, for the reason chosen beside it (see [The viewer](#the-viewer));
- the console window's **P** key, and the tray icon's menu, for the reason `manual`;
- a key of your own, from any program: `--pause-key` (see [Running unattended](#running-unattended));
- another console, a script or a program: `capture --pause <reason>` and `capture --resume`, or
  `POST /control` (see [Running unattended](#running-unattended));
- a privacy rule, while a window is in front (see [Privacy rules](#privacy-rules)).

Each pause and resume is written in the event logs, with its reason and who asked. One screen, the
cameras, the microphones or the speakers can also be paused on their own while the rest goes on:
see [Paused on their own](#paused-on-their-own).

### If capture is killed or crashes

The files are fragmented MP4: the video and audio go to disk in fragments of about a third of a
second, each with its own index and its own start time, and a new one begins at every key frame.
A recording ends properly on stop, Ctrl+C, `capture --stop`, closing the console window, signing
out or shutting Windows down. If instead the process is killed or crashes, the files still play
up to their last fragment: File Explorer shows no length for such a file, but players and
browsers play it and can seek in it. A power cut can also lose what Windows had not yet written
to the disk. The fragments add well under 1% to the size.

`--container mp4` (`"container": "mp4"`) writes the usual MP4 layout instead, with one index
at the end, for a program that cannot read fragmented MP4 (some older video editors). Such a
file is only playable once finalized: a crash leaves it unplayable, so `--segment <seconds>`
(new files every N seconds: `name-screen1-001.mp4`, ...) is the way to limit what one costs.

### Encrypted recordings

`--encrypt-to <certificate>` (`"encryptTo"`) encrypts every recording and its event log to a
certificate, so that only whoever holds its private key can play or read them. The capture PC
needs only the certificate itself, the public key: a `.cer` file, or the thumbprint of a
certificate in the Windows certificate store ("My", then "Trusted People", of the current user,
then of the computer). It then cannot play its own recordings, and neither can anyone who copies
them off it, reads them where `--copy-to` moves them (a share, a bucket), or downloads them from the viewer.

- The files are `name.mp4.enc` and `name.events.json.enc` (with `-screen1`, `-001` and so on as
  usual); nothing is written in the clear. Each file, and each version of an event log, has a
  random key of its own, which only the certificate's private key can open. The viewer's list
  and its downloads, `--copy-to`, `--keep-days` and `--max-folder-gb` handle the encrypted files
  as they would the others; a download is the encrypted file.
- It needs RSA of 2048 bits or more, and `--container fmp4` (the default): `--container mp4` is
  refused with it, since Media Foundation rewrites the start of such a file when it finishes it.
  A certificate that is missing, not RSA or too short stops the capture client at startup (exit
  code 2); one that has expired is warned about and still used. At startup the log says which
  certificate the recordings are encrypted to (its subject and thumbprint), and warns if this PC
  has its private key as well.
- The event log's size and SHA-256 are those of the encrypted file, as it is on the disk, so a
  copy can be checked without decrypting it. This PC cannot read its encrypted event logs, so
  `--copy-to` checks each copy against the file as it read it, not against the SHA-256 in the
  log, and takes a file an earlier run left as finished when the file says it was.
- What it does not protect: what viewers watch (use a certificate for the server, `--cert`, and a
  token); the screens of the PC while it records; the names, sizes and times of the files, and
  the capture client's own log; and a PC whose administrator can change the program or watch the
  screen some other way. A recording stopped by a crash or a power cut decrypts up to where it
  ends, as an unencrypted one plays up to its last fragment.

Making a certificate, on the PC that is to decrypt the recordings (not a capture PC):

```powershell
$certificate = New-SelfSignedCertificate -Subject 'CN=Recordings' -Type DocumentEncryptionCert `
    -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy Exportable `
    -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(10)
Export-Certificate -Cert $certificate -FilePath recordings.cer      # for the capture PCs
Export-PfxCertificate -Cert $certificate -FilePath recordings.pfx `
    -Password (Read-Host -AsSecureString 'Password for the .pfx')   # the private key: keep it safe
```

Copy `recordings.cer` to each capture PC and give it with `--encrypt-to` (`"encryptTo":
"C:\\Certificates\\recordings.cer"`). Keep the private key, the `.pfx`, off the capture PCs, and
somewhere it cannot be lost: without it nobody can decrypt the recordings.

Decrypting, with `capture --decrypt <file>...`, which needs nothing else of the capture client
and reads no `capture.json`:

```powershell
capture --decrypt D:\Recordings\take.mp4.enc D:\Recordings\take.events.json.enc
capture --decrypt (Get-ChildItem D:\Recordings\*.enc).FullName --cert recordings.pfx --output-dir D:\Plain
```

- The private key is that of `--cert` (a `.pfx` file; its password from `--cert-password` or the
  `CAPTURE_CERT_PASSWORD` environment variable) or `--cert-thumbprint`, or, with neither, that of
  the certificate each file names, looked up in "My" of the current user, then of the computer.
- Each file is decrypted to its name without `.enc`, beside it or in `--output-dir`. A file
  already there is not replaced unless `--overwrite` is given.
- The exit code: 0 when every file was decrypted whole; 4 when one was never finished (the
  capture client was killed, the power was cut): it is decrypted up to where it ends, with a
  warning, and plays up to its last fragment; 1 when one could not be decrypted: there is no key
  for it, or it was changed or damaged, in which case what came before the damage is decrypted
  and the rest is not; 2 for a certificate that cannot be used.

## Privacy

Besides [pausing the whole recording](#pauses), things can be kept out of the capture one at a
time. Each of these applies to everything captured while it is on, in every recording and for
every viewer; what was captured before it is not changed.

### Redactions

Redactions hide areas of the screens: a box with "REDACTED" across it (and `PCI` or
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

### Always redacted

`--redact <area>` (repeatable; `"redact": [...]` in `capture.json`) hides an area from the start
to the end, leaving the sound alone, and viewers cannot move or remove it. The area is
`left,top,width,height` in desktop pixels, `screen:left,top,width,height` relative to that
screen's top-left corner (it moves with the screen if the screens are rearranged), a screen's
number for all of it, or `all`; then optionally how it looks: `/black` (the default), `/white`,
`/gray` or `/blur`. `--redact 1:0,1040,1920,40/gray` hides the bottom 40 pixels of a 1080-pixel
screen 1 in grey. An area on a screen that is not captured waits until it is.

### Privacy rules

`--privacy-rule <rule>` (repeatable; `"privacyRule": [...]` in `capture.json`) keeps windows out
of the capture by themselves, so that nobody has to remember. A rule is an action, then which
windows it is for, separated by `;`:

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
rule. A window is covered only where it is on the screens being captured (but see [Regions and
windows](#regions-and-windows) for a window's own picture).

### Paused on their own

One screen, the cameras, the microphones or the speakers can be paused on their own, each for a
[reason](#pauses), from the viewer's Privacy panel or by any client (see
[the protocol](docs/protocol.md)), while the rest goes on.

- **A screen paused on its own** shows the PAUSED card, with the reason, while the others go on.
  With a stream per screen, its stream is not read at all. In the whole-desktop layout it is still
  read with the others, and a PAUSED box covers it in every recording and stream; if every screen
  in it is paused, the stream shows the card, with a screen read during its own pause still covered.
  A region's or a window's stream is covered the same way where it shows a paused screen (a
  window's wherever it is now, at its scale, its own picture included), and shows the card
  when every screen it is cut from is paused (for a window, every screen).
- **The cameras paused on their own**: every camera together (there is one pause for all of
  them, `camera` in the protocol and `pause-camera` in the event logs) shows the PAUSED card,
  and is closed: it is not read, and its light goes off until it is resumed. (So does a camera
  while the recording is paused.) With `--camera-inset`, the corner of the screens' streams shows
  that card too.
- **The microphones or the speakers paused on their own**: what the recording devices (or the
  playback devices, recorded as what they play) pick up is left out of the mix; the rest of the
  sound goes on. In split recordings (`--audio-channels split`), their side is silent.

### Regions and windows

With `--region` or `--window`, redactions, privacy rules and paused screens apply to the one
stream as to the screens, in desktop pixels, placed where each picture shows them. A window's
stream shows what is in front of the window as well, redactions included; it never
shows the rest of the desktop, but it is not a privacy boundary of its own: what is dragged over
the window is recorded.

With `--window-source window` the stream is the window's own picture, laid where the window is
on the desktop, without the windows in front of it (but for its own dialogs, see above). What a
redaction, a paused screen or a privacy rule hides in the screen's capture stays hidden:

- a redaction (`--redact`, or a viewer's) covers the part of the window that lies over its area
  of the desktop, as it would on the screen;
- a screen paused on its own covers the part of the window on that screen; with every screen
  paused, the stream shows the PAUSED card, as does a pause of the recording;
- a privacy rule that matches the window followed covers all of it, wherever it is (off the
  screens too), not only where the rule's box last was;
- a privacy rule that matches another window covers that window's place, as on the screens,
  in front of this window or behind it: Windows 10 puts the dialogs a window owns into its own
  picture while they lie wholly within it, so another window, a password prompt say, can be in
  the picture after all.

The console window's title lists what is redacted or paused.

## Running unattended

For a recording that runs on its own (a scheduled task, a long session nobody watches):

```powershell
capture --no-server --segment 600 --keep-days 30 --output-dir D:\Recordings --log-file D:\Recordings\capture.log
capture --stop                            # from another console or a script: stop it cleanly
capture --pause pci                       # pause the recording, for a reason; capture --resume goes on
capture --install-logon-task --segment 600 --keep-days 30   # start like this each time you sign in
capture --uninstall-logon-task            # ... and no longer
capture --segment 600 --copy-to \\fileserver\recordings\%COMPUTERNAME%   # move each finished file to a share
capture --segment 600 --copy-to s3://recordings/%COMPUTERNAME%   # ... or to a bucket, with the AWS credentials in the environment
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
  same in words, with the pause reason and who is watching ("2 watching: Ada Admin, Front desk
  (400001)", or "nobody watching"). When someone starts watching, a notification says who, and how
  (in a browser or on a phone), once for each of them: someone who watches in several windows of a
  browser (the viewer page's pop-outs, or tabs) is one, and is told of once. Its menu, on a right or left
  click, lists who is watching, one to a line ("Ada Admin in a browser", "Front desk (400001) on a
  phone"), with who is [talking back](#talking-back) and an item to mute each of them (or show their
  video again), pauses (for the reason `manual`) and resumes, starts and stops the recording, opens
  [the phone](#the-phone)'s window and switches its **Do not disturb** (with `--sip`), opens the
  viewer page (with the token, when the server is on), and quits as Ctrl+C does; the recordings'
  event logs say that the tray icon asked. A viewer is named by their person in the people file,
  by the name a SIP server gives their call (see
  [Watching through a SIP server](#watching-through-a-sip-server)) or their phone's number, or else by
  their address; "watching" means being sent the video or the sound, so nobody is while streaming
  is stopped or paused. Windows may first put a new icon among the hidden ones
  (under the ^ on the taskbar); drag it onto the taskbar to keep it in sight. `--no-tray`
  (`"tray": false`) turns it off. Whether recording has to be shown to the person being recorded
  is a matter of local law and workplace policy, not something this program decides: the icon is
  on unless it is turned off.

- `--keep-days 30` deletes recordings older than 30 days, and `--max-folder-gb 200` the oldest
  while the recordings take more than 200 GB, at startup and every hour, so that the disk does not
  fill and stop the recording (see [Recording](#recording)).
- `--copy-to \\fileserver\recordings\%COMPUTERNAME%` moves each recording file, once it is
  finished, with its event log, to that folder or share, so that recordings reach central storage
  without anyone downloading them; with `--segment 600` that is every 10 minutes. It can be a
  bucket of Amazon S3 or S3-compatible storage, a container of Azure Blob Storage, or a bucket of
  Google Cloud Storage instead (see [Where --copy-to can send them](#where---copy-to-can-send-them)).
  Each copy is checked against the file's SHA-256 before the file here is deleted, and a
  destination that cannot be reached (offline, full, access denied) only makes the files wait here
  and be tried again, also at the next start. `--copy-mode copy` keeps the files here as well, for
  `--keep-days` and `--max-folder-gb` to delete. See [Recording](#recording) for the details.
- `--segment 600` starts a new file every 10 minutes, which keeps files a manageable size and
  limits what a crash can cost. Every file is finalized on stop, Ctrl+C, `capture --stop`,
  closing the console window, signing out and shutting Windows down; for one that is not, see
  [If capture is killed or crashes](#if-capture-is-killed-or-crashes).
- `capture --stop` (with the same `--port`, 8081 unless set) asks the capture client to stop as
  Ctrl+C would, and returns once its recordings are saved.
- `capture --mark <label>` puts a marker in the recording, as the viewer's Mark button does.
- `capture --pause <reason>` (see [Pauses](#pauses)) and `capture --resume`
  pause and resume the recording of the capture client on the same `--port`, from another console,
  a script or another program, such as a payment page's helper that pauses while card details are
  taken. They work without the server, and only for the same Windows user. Programs can also
  `POST /control` (see [HTTP control requests](docs/protocol.md#http-control-requests)).
- `--pause-key Ctrl+Alt+P` (`"pauseKey"` in `capture.json`) pauses and resumes the recording from
  any program with that key: Ctrl, Alt, Shift or Win with a letter, digit, F1-F24, Pause or
  ScrollLock, then optionally the reason, `Ctrl+Alt+P/pci` (otherwise `manual`). A key another
  program already has is refused, with a warning.
- For monitoring, `GET /health?token=...` says how the capture client is doing, as JSON: the
  recording and streaming state, who is connected (`connected`: each client's `name` from the
  people file, null for a shared token, and its `role`, `view` or `control`), the free space, and
  what is wrong now (a stream that cannot be
  captured, a camera that cannot be used or stopped, named by its stream (`camera2: ...`), a
  recording that stopped by itself, a lost audio device, less than 1 GB free, a
  finished recording that has waited an hour or more for `--copy-to`), with
  status `200` when all is well and `503` when not. With `--copy-to` it also has `offload`:
  `destination`, `mode` (`move` or `copy`), `waiting` (finished files not yet moved there),
  `oldestWaitSeconds` (how long the one waiting longest has waited, in this run), `offloaded`
  (files moved or copied this run) and `lastError` (why the last try failed, while a file waits; otherwise
  null); without it, `offload` is null. `GET /metrics?token=...` gives the same and
  each stream's running totals (pictures taken, unchanged, encoded, dropped, sent on the GPU path; bytes), whether its pictures go the GPU path now (`capture_gpu_path`), and whether a second encoder for slow networks (`capture_live_encoder`) or a VP8 encoder for VP8 viewers (`capture_vp8_encoder`) runs for it, in the
  Prometheus text format, labelled with the stream's id (`stream="camera2"`), with `capture_offload_waiting`, `capture_offload_oldest_wait_seconds`
  and `capture_offloaded_total` for `--copy-to`. They only read, so they answer with `--no-remote-control` too, and to
  a token that may only watch (`--view-token`, or a person whose role is view) as well as one that
  may control; the address checks apply as for the page. A page from an origin given with `--allow-origin` may read them (the overview of
  several PCs reads the free space so).
- `--log-file` adds the log to the end of a file, each line with its date, and errors with their
  full details. Output redirected to a file also gets dated lines.
- In the capture client's console window, **R** starts or stops recording, **P** pauses or
  resumes it, **N** starts new files and **Q** quits. The window's title says whether it is
  recording, who is watching and how ("capture: recording · 2 watching: Ada Admin in a browser,
  Front desk (400001) on a phone", or "nobody watching"), and how many cameras are on.
- While recording, the PC does not go to sleep (the screens may still turn off).
- An audio device named with `--audio-device` that is unplugged at startup is recorded once it is
  plugged in. A screen that is added, removed or changes resolution is picked up by itself.
- The exit code says how it went: 0 when all went well, 1 when capture failed or the last
  recording stopped by itself (a write error, too little space; without the server or remote
  control, nobody could start it again, so the run ends then), 2 for a mistake in the options, 3
  when the port is in use. `capture --decrypt` has its own (see
  [Encrypted recordings](#encrypted-recordings)).

## The viewer

The capture client serves the viewer page on its own port: <http://localhost:8081/> (with the
token, if it has one: `http://localhost:8081/?token=…`; `https://` with a certificate). The page
connects back to the capture client that served it as soon as it opens, over `ws://`, or `wss://`
when it was served over `https://`. The page is built into `capture.exe`, so that it always
matches the program, and nothing needs installing in the browser. (How the page is made:
[docs/architecture.md](docs/architecture.md#the-viewer-page).)

It is dark or light as Windows (or the browser) is set for programs, until the sun or moon at the top
right picks one, which that browser remembers. The program's own windows (the phone, the card for a
call, callers' video) look the same way and follow Windows' setting; `--theme dark` or `--theme light`
(`"theme"`) keeps them in one. With Windows' high contrast on, they use its colours instead.

- **Screens**: one tile per stream, side by side in a grid in the order the screens run from left
  to right on the desktop, the cameras' last, in order. Each tile shows its size, frame rate and
  bit rate.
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
  with its [reason](#pauses), chosen beside the button; choosing another while paused changes it; a marker,
  with a label, for the event logs), the layout, the video
  method, the screens' frame rate, the H.264 bit rate of every stream (empty: worked out for each
  from its size and frame rate) and the JPEG quality. A new bit rate gives each stream a new
  encoder, whose video begins with a key frame; a recording carries on, in a new part only if the
  new encoder's stream headers differ (as a new frame rate's do). The panel always shows the
  capture client's actual state.
- **Redacting**: above the screens, choose what the redaction hides (**PCI**, **Sensitive** or
  **Display only**), how it looks (**Black**, **White**, **Gray** or **Blur**) and what it does to
  the sound (**Mute** or **Garble**; [Redactions](#redactions) says what each means), press
  **Redact an area**, and drag over a screen. The box shows tinted (or blurred) until you press
  **Redact** (or Enter); **Cancel** (or Esc) forgets it. From then on the area is hidden, with
  "REDACTED" across it, in the recording and for every viewer. Click a redaction to select it: drag
  it to move it, drag a corner or edge to resize it, and its bin (or Delete) removes it. Wheel zoom
  still works while drawing, for precise boxes; **Done redacting** (or Esc) stops drawing. Every
  viewer sees every redaction. On a region's tile (`--region`) a box drawn covers the same desktop
  pixels it does on a screen. A window's tile (`--window`) takes no drawing (its tooltip says why):
  the window moves and may be scaled down to fit, so a box drawn on it would not stay over what it
  covered. Redactions made otherwise (**Redact all**, `--redact`, privacy rules) cover it wherever
  it goes.
  With a region or a window the layout cannot be changed, and the list is greyed out.
- **Privacy**: pause one screen, the cameras (all together), the microphones or the speakers on
  their own, for the reason chosen there; **Redact all** hides a whole screen and **Redact
  everything** every screen, as chosen above the screens (Blur with Garble sound is a pause that
  keeps going: a picture and a voice, but nothing that can be read or understood); and the list of
  redactions, each with **Remove** (not those set with `--redact`), and **Remove all**. A badge
  over the screens says when the sound is muted or garbled, or something is paused.
- **Talk back**: sends your camera and microphone to the person at the capture PC, who sees and
  hears you; **Stop talking back** stops. See [Talking back](#talking-back).
- **Recorded files**: under Recording, the files this run of the capture client has recorded,
  newest first, each finished one a link that downloads it. Only those files are listed, never
  anything else in the folder, and only to a window that may control the capture.
- **Camera** (**Cameras** once there are several): for each camera, which camera it captures (or
  **Off**) and its frame rate, separate from the screens' and the other cameras'; a camera another
  one captures is greyed out in the list. Each camera captured appears under Watch and as a tile
  like a screen, and can be zoomed and popped out the same way. Under each: the mode the camera
  runs in and how it is encoded, or why it cannot be used. **Add a camera** captures another one
  as well, up to four; each camera after the first has a **Remove** button.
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
  page's origin (`--allow-origin`). A copy of the page served by another web server needs it (or
  `?sip=`, below): otherwise it takes the server it came from for the capture client. Opened as a
  file, the page does not run at all, since browsers do not load its scripts from files.
- `?sip=ws://host:8080/&call=capture` calls a capture client through a SIP server instead, on
  load: see [Watching through a SIP server](#watching-through-a-sip-server).
- In the browser console, `captureViewer.stats` and `captureViewer.state` hold the latest numbers.
  A JavaScript error the page did not handle is shown in its log as "Page error: …", and kept in
  `captureViewer.errors`.

### Talking back

Whoever watches can also be seen and heard at the capture PC: a viewer page sends its camera and
microphone, and a phone's call is two-way (see
[Watching through a SIP server](#watching-through-a-sip-server)). At the PC, each caller who sends
video gets a window of their own, named for them and opened without taking the focus; their sound
plays on a playback device that is not recorded. Nothing a caller sends is recorded, or sent to
anyone else, unless every playback device is recorded (below):

- their windows are left out of every screen capture, this program's own included (Windows 10
  version 2004 or later; on an older Windows a caller's video is not shown at all), so a screen
  they are on is recorded and watched without them;
- their sound is played where it is not recorded. Windows' default playback device, recorded as
  what it plays (`--audio-source desktop` or `both`, or the playback devices' **Default device**
  on the page), is recorded with all Windows plays but this program's own sound (Windows 10
  version 21H1 or later): the callers are heard on it, and everything else the PC plays is
  recorded as before. A playback device named by its ID is recorded with everything it plays, so
  while one is in the selection, every playback device in it is (the default one too, so that
  nothing is recorded twice), and callers are heard on a playback device that is not in the
  selection: Windows' default if it can be, or else the first one listed. With the default, the
  microphone alone, nothing is recorded either way.

If every playback device is recorded with all it plays (the only one there is, or all of them
named), callers are still heard, on the default one, and so they are recorded, and viewers hear
them. The capture PC says so plainly: each caller's window has a red band across the bottom,
"Callers' sound is being recorded: Speakers is recorded.", the tray icon's menu says it under
the state, and so does its notification when someone starts talking back; the log warns; and the
viewer page tells whoever talks back that their sound is recorded. On a Windows older than 21H1,
the default playback device can only be recorded with everything it plays, so the same applies
to it. To keep callers out of the recording then, record a microphone alone, or name only the
playback devices to record and leave another one (headphones, say) for the callers.

A microphone in the room hears the speakers, though, and what it hears is recorded: while anyone
talks back, the person at the PC is best on a headset.

The person at the PC closes a caller's window with its close button (until the caller stops and
starts again, or **Show the video from …** in the tray icon's menu opens it); its window menu (the
icon at its top left, or Alt+Space) and the tray icon's menu mute or unmute a caller. The tray
icon, its notifications and the console window's title say who is talking back ("Ada Admin in a
browser (talking back)", "(talking back, muted)"), and a notification each time someone starts. A
caller who sends nothing for 3 seconds no longer counts as talking back, and their window closes.

On the viewer page, **Talk back** (in the panel) asks the browser for the camera and microphone
(or either, if only one can be had), shows what it sends, and sends it on the page's WebRTC
connection; **Stop talking back** stops, and gives them back to the browser. Browsers give a page
the camera and microphone only over HTTPS or at `http://localhost`, so on another PC the button
waits for a page served over HTTPS (it says so); nor can it talk back while the window shows JPEG
pictures. The capture client decodes a page's VP8 or H.264 video and its Opus sound; a phone's
H.264 video and its Opus, G.711 (mu-law or A-law) or G.722 sound.

## Video methods

| | H.264 (`h264`) | VP8 (`vp8`) | JPEG (`jpeg`) |
|---|---|---|---|
| Transport | WebRTC (UDP) | WebRTC (UDP) | the WebSocket (TCP) |
| Video | H.264, one RTP track per stream: the recording's own encoder (or a second one for a slow network) | VP8, one RTP track per stream, from a VP8 encoder that runs while a VP8 viewer watches | one JPEG per picture |
| Audio | Opus, 48 kHz mono, 48 kbit/s (G.711 µ-law, 8 kHz, if the browser does not take Opus) | as H.264 | 16-bit PCM, 8 kHz |
| Use | normal viewing | a browser that cannot play H.264 | where WebRTC is not available |

JPEG pictures are far larger than H.264 frames: a full-size 2560×1440 screen at 10 fps is around
10–20 Mbit/s. Lower `--fps`, `--max-width` or `--jpeg-quality` to reduce it.

`--video-mode` (or the viewer's Video method) sets the method every viewer gets unless it chose
its own. A viewer window that cannot use WebRTC falls back to JPEG pictures by itself, whatever
the others get: in a browser without WebRTC from the start, otherwise after its WebRTC stream has
failed three times in a row, saying so in its log. Choosing a video method, or opening the page
again, tries WebRTC again. `http://host:8081/?video=jpeg` opens a window that asks for JPEG
pictures from the start, and `?video=vp8` one that asks for VP8; its pop-out windows do the same.

**VP8** is for a browser that cannot play H.264 over WebRTC (some Linux builds of Chromium and
Firefox without the codec, for instance): such a window gets VP8 by itself, whatever the
others get, when the capture client sends H.264. It knows from what the browser says it can
receive (`RTCRtpReceiver.getCapabilities`), or else from its answer turning H.264 down; it says so
in its log, and JPEG pictures stay the fallback for when WebRTC itself does not work.
`--video-mode vp8` sends VP8 to every viewer that has not chosen otherwise. The recording is H.264
whatever viewers get, from its own encoder, which VP8 never touches.

- Each stream has one VP8 encoder (libvpx), for all its VP8 viewers, started when the first one
  watches and stopped 10 seconds after the last has gone (the log says both). It shows exactly
  what the recording shows: the same pictures, with the same redactions and PAUSED card. While
  only VP8 viewers watch a stream and nothing records it, no H.264 is encoded for it.
- It starts at the stream's H.264 bit rate (`--bitrate`, or the one worked out for the stream). VP8
  at the same bit rate looks a little worse than H.264. On a slow network
  it follows the slowest of its VP8 viewers, as the second encoder does for H.264 (see
  [On a slow network](#on-a-slow-network)): lower bit rates, then half the size, then fewer frames.
- It costs CPU, on top of capturing and converting the pictures, which the stream does anyway:
  measured on the development PC (Ryzen 7 3700X, a synthetic busy screen of text scrolling and
  a moving picture, 30 fps, the default bit rate, a Release build), about 45% of one core for a
  1920×1080 stream and 80% for a 2560×1440 one, while a VP8 viewer watches it; the software H.264
  encoder took 65% and 85% on the same pictures. A stream that only VP8 viewers watch, and that
  is not recorded, encodes no H.264, so then VP8 takes the H.264 encoder's place rather than
  adding to it. A still screen costs about as much: the picture is encoded again at each frame,
  as for H.264, and the encoder spends the bit rate making it sharper. It does not use a hardware
  encoder or the GPU path (with `--gpu-path`, it reads its own copy of the pictures back).
- It needs libvpx (vpx.dll, which comes with the program and needs nothing else). Without it,
  the capture client offers H.264 and JPEG only, the viewer's Video method list leaves VP8 out,
  `--video-mode vp8` stops it at startup saying why, and a window that cannot play H.264 falls
  back to JPEG pictures.
- The tiles of a VP8 window say VP8, its Video panel shows the codec the browser reports, the
  state's `webRtc` has each stream's `codec`, `/metrics` has `capture_vp8_encoder`, and `--stats`
  notes a stream's VP8 encoder.

## Watching from another PC

The capture client listens only on this PC (`127.0.0.1`) unless told otherwise. To watch from
another PC, start it with `--bind 0.0.0.0` (or one of this PC's addresses). At startup it then
lists the addresses viewers can use, one per network adapter, each with a token:
`http://192.168.1.20:8081/?token=Xq3…`. On the watching PC, open that address in a browser:
nothing needs installing there. The token is what lets a viewer in; without it, or with the
wrong one, the page says it was turned away. It is made up afresh at each start unless you choose
one: `--token <secret>`, or better `"token"` in `capture.json`, which other users of the PC cannot
see the way they might see a command line. Use 8-128 letters, digits and `- . _ ~`. With a token
of your own, a bookmark of the address keeps working. What each token lets a client do is under
[Security](#security).

To let someone watch without controlling the capture or downloading recordings (a trainer, say),
give them a second token: `--view-token <secret>` (`"viewToken"` in `capture.json`), written the
same way and different from the first. At startup the capture client shows the address with each
token. A viewer with the view-only token sees the screens and hears the sound, chooses what it
watches and pops tiles out, but its page shows no controls, as with `--no-remote-control`.

Open the page by this PC's address (`192.168.1.20`) or its computer name. Under any other name
(one your router's DNS gives it, say) the capture client cannot tell the page from a web site
whose name was pointed at this PC, and turns it away; allow such a name with
`--allow-origin http://<that name>:8081` (`https://` with a certificate).

To watch several PCs on one page, open the overview, `/overview` on any capture client: see
[Overview of several PCs](#overview-of-several-pcs) below. Each PC it shows has to accept the overview's origin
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
`--no-remote-control` is given; with the view-only token, watch. To give each person a token of
their own instead, see [People with tokens of their own](#people-with-tokens-of-their-own) below.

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

### On a slow network

Over WebRTC, what each viewer is sent follows what its network takes; the recording is never
changed for a viewer. The capture client works this out for each viewer from what its browser
reports about the video it receives, about once a second: how much of it was lost, and the round
trip (the time from the capture client to the browser and back). When more than a tenth of the
packets are lost, or the round trip grows well beyond its lowest (a queue building up on the way,
as on a busy Wi-Fi or WAN link), in two reports in a row, the estimate goes down; when neither, it
goes up again by about 8% a second, up to what the streams take as they are recorded. One bad
report on its own changes nothing: a still screen sends few packets, so a report can cover only a
handful, and a moment's hold-up on a busy PC, at either end, looks the same.

A viewer on the capture PC itself (connected from `127.0.0.1` or `::1`, or from the PC's own
address) gets none of this: no network lies between them, so what its browser loses it loses to a
busy PC, and a second encoder would only make the PC busier. It is sent each stream as it is
recorded, as with `--no-congestion-control`.

- Each viewer's video goes out at a steady rate a little above that estimate, rather than each
  picture in one burst, so that a key frame does not overflow a slow link. A picture that would
  have to wait more than half a second is left out, and that stream starts again for the viewer
  at its next key frame, which is asked for.
- A viewer's browser that loses a packet on the way asks for a key frame (PLI), and gets one: of
  the recording's encoder at most every two seconds, of the encoders that serve only viewers every
  half second. Until then it shows the last picture it could decode. The Video panel's Key frames
  asked counts its requests. (This holds with `--no-congestion-control` too.)
- When a viewer's network cannot take a stream as it is recorded (the estimate falls below 85% of
  it), the capture client starts a second encoder for that stream, for the viewers that need it,
  at the lowest bit rate any of them takes. When the bit rate is low for the picture's size, it
  encodes at half the width and height, or a quarter; lower still, at half the frame rate, or a
  quarter. The viewer is switched to it at its next key frame, and back to the stream as it is
  recorded once its network has recovered: after at least 10 seconds, and twice as long each time
  the full stream proved too much again soon after. The second encoder shows exactly what the
  recording shows (the same redactions, the same PAUSED card), and stops 10 seconds after no
  viewer needs it. If it falls behind, it leaves pictures out; it never holds up the recording.
- The second encoder takes a hardware encoder if one is free, otherwise the software encoder,
  which costs CPU: for a busy 1920×1080 picture at 30 fps, measured on a development PC, about
  half a core while it encodes at the full size, a third at half the width and height, and an
  eighth at a quarter (it converts no picture of its own: it scales the stream's).
  `--max-live-encoders <n>` (`"maxLiveEncoders"`) caps how many run at once (one for each stream
  unless set); with 0, a viewer on a slow network gets the stream as it is recorded, paced, with
  pictures left out where they do not fit.
- The viewer's Video panel shows under Network what its network is reckoned to take of the
  streams it shows, and whether they are sent full or reduced; a tile sent reduced says so after
  its size and bit rate. The capture client's log says when a viewer is switched to a reduced
  stream and back.
- A viewer that gets VP8 has no second encoder: each stream's one VP8 encoder follows the slowest
  of its VP8 viewers instead, by the same rules (a new bit rate at most every two seconds down and
  five up, half the size and then fewer frames when the bit rate is low), starting from the
  stream's own bit rate. Its pictures are paced to each viewer's network as H.264's are, and a
  picture left out makes the VP8 encoder (never the recording's) send a key frame.
- `--no-congestion-control` (`"congestionControl": false`) turns all of this off: every viewer is
  sent each stream as it is recorded, as fast as it comes, which suits a LAN.

### People with tokens of their own

With one shared token, the logs can only say that "a viewer" did something. To have them say who,
give each person a token of their own in a people file, with a role: `view` (watch only, as with
the view-only token) or `control` (watch and control, as with the full token). The log then says
who connects and leaves (`Alice Smith connected from 10.0.0.5:50123 (control)`), the recordings'
event logs name whoever paused, redacted or put a marker in (in `from`, and on its own in
`person`), the viewer page shows the name beside its status, and `GET /health` lists who is
connected. It is a list kept for the capture client, not a Windows sign-in.

Make each person's token with `capture --new-token`. It prints a new random token, shown only this
once: give it to the person, who opens the capture client's address with `?token=<it>`. It also
prints the line for the file, which holds only the token's SHA-256:

```json
{
  "people": [
    { "name": "Alice Smith", "role": "control", "tokenSha256": "3f1c…" },
    { "name": "Training room", "role": "view", "tokenSha256": "9ab0…" }
  ]
}
```

Start the capture client with `--people <file>` (`"people"` in `capture.json`). As the file holds
no tokens, a copy of it lets nobody in, so it can be on every PC, or on a share that a whole team's
PCs point to: `--people \fileserver\capture\people.json`. Whoever can change the file can add
themselves, though, so let only those who decide who watches write to it. At startup the capture
client says how many people are in the file, never their hashes. Each name has to be different
(case does not count), at most 100 characters and without control characters, and each token
different too; a file that cannot be read or has a mistake in it stops the capture client at
startup with exit code 2, saying which person is wrong.

**Changing the file** takes effect while the capture client runs: it is read again soon after it
is saved, and looked at every 10 seconds besides, since a change on a share is not always
reported. Someone taken out of the file is disconnected at once, and so is someone whose role went
from `control` to `view` (they can connect again to watch); someone added can connect, and a new
name or a raised role applies to those already connected. That is how someone is revoked: take
them out of the file, or give them a new token. A change with a mistake in it is warned about once,
and the list from before stays in force until the file is put right. So does a file that is
deleted or cannot be read: deleting it revokes nobody, and to revoke everyone, leave the file
with nobody in it.

With a people file and no `--token` there is no shared token: none is made up at startup, even
when listening beyond this PC, so everyone needs a token of their own (the tray icon's **Open
viewer** then opens the page without one: add yours to the address). With `--token` or
`--view-token` as well, those keep working beside the people's tokens, and the logs say "a viewer"
for whoever uses them. A file with nobody whose role is `control` is allowed, for a team that only
watches, with a warning. The overview of several PCs takes a person's token like any other; one
whose role is `view` is the one to give it.

## Watching through a SIP server

A capture client can also be reached through a SIP server such as Kamailio, so that viewers need
not reach its own address at all. Start it with `--sip capture@10.1.10.39` (`"sip"` in
`capture.json`): it registers with the SIP server at `10.1.10.39` as the user `capture`, over TCP
(add `;transport=udp` for UDP, `;transport=tls` for TLS, `:5070` for another port), and renews the
registration every two minutes. For a server that asks for a password, give `--sip-password`, or better the
`CAPTURE_SIP_PASSWORD` environment variable or `"sipPassword"` in `capture.json`. The log says
when it is registered, and if it loses the registration.

The viewer page then comes from anywhere: copy `src/Capture/wwwroot` to any web server and open

```text
http://<that web server>/index.html?sip=ws://10.1.10.39:8080/&call=capture&token=<token>
```

`sip` is the SIP server's WebSocket (SIP over WebSocket, RFC 7118; `wss://` for a server with TLS,
which a page served over HTTPS needs), and `call` is the capture client's SIP user. The page calls
it, and the call carries one WebRTC data channel. Over that channel the page talks to the capture
client exactly as it would over the capture client's WebSocket: everything under
[The viewer](#the-viewer) works, pop-outs included, and the video and sound go directly between the
two as for any viewer (UDP, so the firewall note above applies). The SIP server carries only the
call's setting up and hanging up.

The token goes in a header of the call, so `--sip`, like `--bind`, makes a token a must: one is
made up at each start unless given. A call without the right token is refused (SIP 403), and so is
one past 16 clients (486); the page shows why. Two things are left out: the page lists no
recordings, since those are downloaded from the capture client's own web server, which such a page
need not reach; and it cannot answer a SIP server that asks *it* for a password (it only calls, and
never registers), so the server has to accept calls from the page without one.

**A SIP server on the internet.** Add `;transport=tls`, as in
`--sip 675309@voice.example.com;transport=tls` (port 5061 unless given), and everything between the
capture client and the server is encrypted: SIP goes over TLS, and the sound and video of calls to and from
phones are SRTP, whose keys are in the SIP. A call that offers them unencrypted is refused (488).

- The server has to prove who it is before it is sent anything, the password included: its
  certificate must be for the name after the @, in date, and from an authority Windows trusts, as
  Let's Encrypt is. If not, the capture client does not register, and the log says why. For a
  server with an authority of its own, give that authority's certificate with `--sip-ca <file>`
  (`"sipCa"`; a `.crt`, `.cer` or `.pem` file): it is then the only one believed about the SIP server.
- Nothing has to be opened in the router of the capture PC's network for calls. SIP uses the one
  connection the capture client makes, and the server has to relay the media (Kamailio with rtpengine, say).
  So that the router lets in what the server sends, the capture client sends a small packet on each of a
  call's media as it starts, and every 15 seconds on one that is otherwise idle.
- A viewer page's video and sound still go directly between the browser and the capture client. On
  different networks that takes a way through both routers, or a relay (TURN) that the page is given.
  Start the capture client with `--stun` for either: it finds the capture PC's own address on the
  internet, which a relay has to be told before it lets anything in from there. Most relays answer
  STUN themselves, on the same port: `--stun stun:voice.example.com`.

**A relay for the viewer page.** Give it after a `#` at the end of the page's address, which browsers
do not send to the web server, with the characters in each value encoded as in a query string:

```text
…/index.html?sip=…&call=…&token=…#relay=turn:voice.example.com:3478&relay-user=<name>&relay-password=<password>
```

`relay` may be there more than once, for the same relay over UDP and TCP (`?transport=tcp`, with its
`?` and `=` encoded). The page uses it only when it cannot reach the capture client directly, and
its pop-outs use it too. Use passwords that expire: whoever has the address has the password. The
capture client uses no relay itself.

**Phones.** A phone (a desk phone or a softphone) can watch too, through a PBX such as FreeSWITCH
that bridges its call to the capture client's SIP user, adding the token in an `X-Capture-Token`
header. The token is best a view-only one (`--view-token`): the PBX decides who may dial, and every
phone shares the token. For example, a FreeSWITCH extension that a phone dials:

```xml
<extension name="capture_watch">
  <condition field="destination_number" expression="^7100$">
    <action application="set" data="sip_h_X-Capture-Token=the-view-only-token"/>
    <action application="bridge" data="sofia/external/capture@kamailio:5060"/>
  </condition>
</extension>
```

The call is two-way: the phone is heard, and its camera seen, at the capture PC (see
[Talking back](#talking-back)). The phone hears the sound (Opus, G.711 mu-law or A-law, or
G.722, as its offer allows) and, if it offers H.264 video, sees the first screen
(`sip_h_X-Capture-Query=select=screen2` in the extension names another). Its video comes from that
stream's second, live encoder at 1.5 Mbit/s, smaller to suit: a 2560 x 1440 screen becomes
1280 x 720. It is sent as it comes, with no pacing for the phone's network. It has the stream's H.264 profile, so keep
`--profile baseline` (the default) for phones, which ask for that; and with `--max-live-encoders 0`
a phone gets no picture, only the sound. Media go over plain RTP
between the capture client and the PBX, unencrypted, so keep that on a network you trust; with
`;transport=tls` they are SRTP. A phone
counts as a viewer and a client (of the 16) while its call lasts, and the log says who called and
what they get.

**Letting the server decide.** A SIP server that checks its callers itself (it asks each phone for
its password, and lets through only phones in a group with the capture client, say) can decide who
may watch, with no token in the calls at all: start the capture client with `--sip-trust`
(`"sipTrust": true`). A call the server passes on without a token is then let in to watch, as with
the view-only token (no control, no recordings), if it is a viewer page's (it offers a data
channel) or the server marks it to watch with an `X-Capture-Watch: 1` header (a phone's `*9` call,
say); any other call from the server is a phone call, which rings at the PC (see
[The phone](#the-phone)). One with a token gets what its token allows, and a
wrong token is still refused. Anything sent to the capture client other than from the server (from
its address and port, over the connection it registered on) is refused (403), as it would get past
the server's checks. Register with a password then (`--sip 675309@10.1.10.39` and
`CAPTURE_SIP_PASSWORD`), so that nobody else can register as the capture client. Viewer pages
behind such a server need no `&token=` either, but the server has to let the page call without a
password, as above.

**Who is watching.** Such a server can also say who each caller is, for the person at the capture
PC, in an `X-Capture-Viewer` header on the call: a display name, percent-encoded UTF-8 as
JavaScript's `encodeURIComponent` makes it (`Ada%20Admin` for a person signed in to a web page,
`Front%20desk%20(400001)` for a phone). The capture client decodes it and nothing more, and believes
it only with `--sip-trust`, from the server. A call without it, or with one that cannot be read
(empty, not percent-encoded UTF-8, longer than 4096 characters, or more than one of them), is
named by its caller's SIP user (a phone's number; a viewer page's is `viewer`), or else "Someone";
and a token from the people file names its person instead. Names are shown as plain text, on one
line, cut to 100 characters. While anyone watches, the console window's title and the tray icon
say who, and how (in a browser or on a phone): see [Running unattended](#running-unattended).
Kamailio, say, would add it with `append_hf("X-Capture-Viewer: ...\r\n")`, after taking away any
the caller sent (`remove_hf("X-Capture-Viewer")`).

What the SIP server has to do: accept SIP over WebSocket; reach a WebSocket client (the page), and
a client behind NAT that registered over TCP or TLS (the capture client behind Docker, say), on the
connection each came from, for the rest of the call (for Kamailio, `add_contact_alias()` on their
requests and replies, and `handle_ruri_alias()` for requests within a call); and keep a TCP
connection open for at least the two minutes a registration lasts (Kamailio's
`tcp_connection_lifetime`). The address it gives for itself in a call (Kamailio's `Record-Route`, which
`advertise` sets) has to be the one the capture client registered at, port included: holding and
hanging up go there.

### The phone

With a SIP account (`--sip`), the capture client is a video phone too, on the same number: a call
to it rings at the PC, and the person there calls out from it.

A call that comes in rings aloud, on Windows' default output, with a warble of its own: what you
hear when you call someone and wait for them to answer is lower and much softer. A card comes up at
the bottom right of the screen you are working on, over every other window, with who calls and
**Answer** and **Decline**. It does not take the keyboard from what you are typing, and is left out of
recordings and what viewers see. It goes when the call is answered or the caller gives up.
**Answer** on it brings up the phone's window to talk in.

The window opens from the tray icon's **Phone…** item, and comes up by itself too, without taking the
focus, when a call rings. On its left are the number, the dial pad and the devices; on its right, the
video, with the call's own buttons in a row under it. It has:

- **Call for help**, at the top, which calls the help line of the capture PC's group: it dials 0,
  which the SIP server sends there (it holds the call with music until a helper answers). It is an
  ordinary call, with the same buttons; if a call is up, it is put on hold, as for a second call.
  **Call for help** in the tray icon's menu opens the window and calls in one step;
- the number to call, typed or keyed in on its dial pad, and **Call** (or Enter). In a call, the
  dial pad (and the keyboard's digits, * and #) sends tones instead (RFC 4733 telephone events),
  for a help line's menus;
- **Hang up**; and, while a call rings, a band across the top of the video that says who calls, with
  **Answer** and **Decline**;
- the other side's video, with their name and how long the call has been on it, and a small picture of
  what is sent to them in its corner; without video from them, their initials;
- **Mute**, which sends silence, and **Camera off**;
- **Screen**, which sends one of the screens instead of the camera, and **Stop screen**, which goes
  back to the camera;
- **Choose camera…** and **Choose mic…**, which offer the cameras and the microphones connected,
  the ones calls use ticked, before or during a call;
- **Hold** and **Resume**;
- a second call: it rings with a short tone every 10 seconds, and shows under the first.
  **Answer** puts the first on hold; **Decline** turns it away (486 Busy Here). A third is
  turned away;
- whether it is registered, so that calls reach it; and how the last call ended ("Missed call
  from …", "Call to 5551234: 404 Not Found").

Closing the window hides it; calls go on. **Do not disturb** in the tray icon's menu turns
calls to the phone away (486 Busy Here, and "Missed" in the window); calls to watch still go
through. It is off at each start.

Which calls ring needs the server to say ([Letting the server decide](#watching-through-a-sip-server),
`--sip-trust`): from the server, a call that offers sound and is not to watch (no `X-Capture-Watch`
header, no token, no data channel) rings; one to watch is answered at once, as before. Without
`--sip-trust` nothing rings: every call needs its token, as before.

Calls go to `sip:<number>@<server>`, over the registration's connection, from the account's own
number, with its password when the server asks (407). What a number reaches is the server's to
decide (a phone, a speed dial, the help line, 911, `*9` and a number to watch another capture
client); a number it refuses is said in the window, with the server's reason, after any
announcement it plays (early media is heard). What can be typed: digits, `*` and `#`; spaces,
dashes, dots and brackets are left out.

The media are plain RTP, as a desk phone's, or SRTP with `;transport=tls`: sound in G.722, G.711
(mu-law or A-law) or Opus, and H.264 video (packetization mode 1) from the stream's live encoder at 1.5 Mbit/s, as a phone that
watches gets. A call sends the first camera that is on (`--camera`, or switched on from the
viewer page). With none on, the phone switches one on for the call: the camera used last, else
the one `--camera` named, else the first connected. It is then on like any camera, so **it is
recorded while it is on**, and the window says so. Once no call wants it (hung up, on hold,
**Camera off**, or a screen sent instead), the phone switches it off again after a moment
(3 seconds, so that a call put on hold and resumed does not close and reopen it). A camera that
was on already, or that a viewer changes meanwhile, is left as it is. If no camera can be switched
on (none is connected, or another program has it), the call goes on without video, and the
window says why. Press **Camera off** before or during a call to send no video at all. Video is
sent whether or not the capture streams to viewers; a call is not a viewer, and is not counted as one. The microphone
is Windows' default communications recording device (a headset's), unless another is chosen, and is
open while a call is answered; there is no echo cancelling, so a headset is best.

**Choose mic…** changes the phone's microphone only, not what the recording takes. During a call the
new one takes over at once. If it cannot be opened, the call keeps the one it has and the window says
why; if the one chosen cannot be opened when a call is answered (it is unplugged), Windows' default
is used. **Choose camera…** with no camera on picks the one the next call switches on. With one on,
it replaces it for whoever watches and for the recording too, as a change on the viewer page does.
Another program may have a camera to itself: the window then says it cannot be used. Both
choices last until the capture client stops.

As with [talking back](#talking-back), the other side is heard where nothing records them, and
their video is shown in a window left out of every screen capture; if every playback device is
recorded, they are, and the window says so in red. What the person at the PC says goes into the
recording as their microphone does. The window and the log say who called, who was called, and
how each call ended.

## Overview of several PCs

A supervisor watching a team can see all their PCs on one page: every capture client also serves
the overview, at `/overview` (`http://<any capture client>:8081/overview`). It has a tile for each
PC listed: a small live picture (one picture a second), the PC's label, whether it is recording
(with a red dot, as on the tray icon; when paused, the reason and how long the recording is so
far), whether it is streaming, what is kept private there now (redactions and their kinds,
screens, the cameras, microphones or speakers paused on their own, the sound muted or garbled), how
many other viewers are connected, the free space where the recordings go, and its problems in
words (a stream that cannot be captured, a camera that cannot be used, a recording that stopped
by itself, an audio device lost, little room left, recordings waiting long to be moved off the
PC). **Open viewer** opens that PC's own viewer page, with its token, in a new tab. A line under
the title counts the PCs recording, paused, with problems and not connected.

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

**Tokens.** Give the overview each PC's view-only token (`--view-token`, see [Watching from another
PC](#watching-from-another-pc)): the overview only watches, and so does a viewer opened from its **Open viewer** link with that
token, so that the page and its links never carry the token that controls the PC. On a PC with a
[people file](#people-with-tokens-of-their-own), a token of the supervisor's own whose role is
`view` does the same, and the PC's log names them. A PC that turns
the token away (or has 16 clients already) says so on its tile, with **Try again**; the overview
does not keep trying it.

**Allowing the overview.** The overview served by one PC connects to the others' WebSockets, and a
capture client accepts only its own page unless told otherwise (see [Security](#security)). Start each PC's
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
(`select` with `maxFps`, see [the protocol](docs/protocol.md)), and no sound: its region or window if it captures one,
or the whole desktop, otherwise its primary screen (or the screen furthest left), a camera only
if there is nothing else. The overview counts as a viewer on each PC (its tray icon and console
title say it is watched). In the browser console, `captureOverview.tiles` says what each tile shows.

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
  file; one moved off the PC by `--copy-to` is listed with `movedTo` and answered `410`) are only
  the files this run of the capture client has recorded, never anything else in the folder. They,
  and control requests over HTTP (`POST /control`, see
  [the protocol](docs/protocol.md#http-control-requests)), are served only with a token that may
  control (the full token, or that of a person whose role is `control`; not the view-only one),
  only when viewers may control the capture (not with
  `--no-remote-control`), and only to a client that reached the capture client by an IP
  address, `localhost` or this PC's name, or to a page from an origin given with `--allow-origin`,
  as for the WebSocket. A page from another site cannot post control requests: its `Origin` is not
  allowed.
- `capture --pause` and `--resume` reach the capture client through a named pipe that only the
  same Windows user, in the same Windows session, can open.
- With a token (`--token`, or `"token"` in `capture.json`; how to choose and give one is under
  [Watching from another PC](#watching-from-another-pc)), a client has to give it in the
  address it connects to (`?token=…`); one without it, or with the wrong one, is told why and
  disconnected. Listening beyond this PC (a `--bind` other than localhost) always takes a token:
  if none was set, one is made up at each start and shown with the addresses (unless there is a
  people file, whose people bring their own). On localhost no
  token is needed unless one is set; setting one keeps out other users of the PC and other
  programs on it, which can otherwise connect like any client.
- A second token, `--view-token`, lets a client watch and no more: connect, get the state and
  the media, choose streams and ask for a new WebRTC session, and read `/health` and `/metrics`.
  Its requests to change the capture are refused, its state says `remoteControl: false`, and it
  gets neither the recordings nor `POST /control`. It has to differ from `--token`; with it, a
  full token is always needed (made up at each start if none was set, unless there is a people
  file). Tokens are compared in constant time.
- With a people file (`--people`), each person has a token of their own and a role, `view` or
  `control`, and the logs name them; see
  [People with tokens of their own](#people-with-tokens-of-their-own). The file holds only each
  token's SHA-256, so a copy of it gives nobody a token. A token given is hashed and compared with
  every person's, in constant time, whichever matches. Taking someone out of the file, or lowering
  their role, disconnects them while the capture client runs.
- At most 16 clients are connected at once (a viewer page uses one per window). A client that
  stops reading is disconnected: when its messages pile up, when its connection reports an
  error, or when one send to it has waited for 10 seconds (a suspended browser, a computer gone to
  sleep), so that it no longer keeps its screens captured.
- At startup the capture client warns about each setting that lets others see more: listening
  beyond this PC, doing so without TLS, `--allow-origin *`, and recordings saved or moved (`--copy-to`) to a shared folder, a network
  drive or cloud storage (unless they are encrypted). It also says when `capture.json` was found in the current folder, since whoever can put
  a file there can change the settings.
- With `--encrypt-to` the recordings and their event logs are encrypted on the disk to a
  certificate whose private key the capture PC need not have, so that only its holder can play
  them; see [Encrypted recordings](#encrypted-recordings) for what that does and does not protect.
- With a certificate (`--cert` with a `.pfx` file, or `--cert-thumbprint` for one in the Windows
  certificate store) the port serves HTTPS and WSS only: the page, the tokens, the state, JPEG
  pictures and their sound, and downloads are encrypted. Without one they cross the network in
  the clear, so watch from other PCs without a certificate only on a network you trust. The WebRTC
  media are encrypted (DTLS-SRTP) either way. The `.pfx` password can come from the
  `CAPTURE_CERT_PASSWORD` environment variable, which keeps it off the command line.
- The web server is ASP.NET Core's Kestrel, with its limits on request headers and bodies and
  its WebSocket handling; it logs nothing to the console itself (its errors reach the capture
  client's log as warnings).

## Notes and limits

- Rotated screens, and sessions without desktop duplication, are captured with GDI, which is much
  slower at high resolutions.
- HDR screens are captured as SDR: the recording and the stream are 8-bit SDR video. SDR content
  keeps exactly the colours it was drawn with. HDR content brighter than SDR white (HDR video,
  games, HDR photos) is toned down to fit, keeping its detail and its hues: the brightest light on
  the screen just reaches white, and while there is any, the brightest SDR content is dimmed a
  little to make room (never what has less than half of white's light). The brightness this
  follows rises within a tenth of a second and falls over about a second, so whites do not
  flicker as an HDR video starts or stops; a couple of seconds after HDR content has gone, SDR
  content is exact again.
  `--hdr-highlights clip` (`"hdrHighlights": "clip"`) clips it all to plain white instead, as
  earlier versions did, leaving SDR content exact even beside HDR content. Either way it is the
  screen's picture itself, the same in every recording and for every viewer; redactions are
  applied after it. A graphics adapter older than Direct3D 11 cannot run the conversion; the
  capture client then warns that the screen will look too bright and pale (`--capture gdi` avoids it).
- Measured on a 2560×1440 and a 1920×1080 screen, the cost per frame is mostly not capturing but
  what follows: copying the picture for the encoders, converting it to NV12 (the most), and
  encoding it. A picture that has not changed (a still screen, with the mouse pointer where it
  was; a camera slower than the frame rate) is therefore not copied or converted again: H.264
  encodes the previous picture again, so recordings and WebRTC keep their full, constant frame
  rate, and JPEG viewers keep the picture they have, with the same one sent again once a second.
  Every stream adds its share, and the desktop stream also pays for scaling when it is wider than
  4096 pixels.
- Capture runs above normal priority, so that other programs keeping every processor busy cannot
  starve the recording. Measured on an 8-core development PC while other programs kept every
  processor busy, a 4096×1316 recording with the software encoder got about 2 frames a second at
  normal priority, nearly 2 s behind, against 20 above normal (22 on a quiet PC), with the other
  programs still getting about 60% of the processors. The other side of it: a program that wants
  every processor itself, a game for instance, gets less of them while capture records.
  `--priority normal` (`"priority": "normal"`) runs capture as other programs run. Started at
  another priority (`start /low`, `start /high`), capture keeps that.
- The status line (`--stats`) shows, for each stream, the share of unchanged pictures and the
  time per frame of each step: `screen1 30.0 fps (65% unchanged), capture 3.6 ms, copy 2.0 ms,
  H.264 2385 kbit/s (convert 5.6 ms, encode 6.3 ms, deliver 0.1 ms, 20 ms behind)`. "deliver" is
  handing the frame to the recorder and the viewers; "behind" is how long after its capture a
  frame came out of the encoder. For JPEG it also counts pictures replaced by newer ones before
  the encoder could take them.
- Changes to the screens (a screen added or removed, moved, rotated or set to another resolution)
  are picked up within about two seconds: the streams are set up again, so a recording continues
  in new files and viewers get a new WebRTC session.
- **The GPU path** (`--gpu-path`, `"gpuPath"`; default `auto`): a screen stream's pictures can stay
  on the GPU from desktop duplication to the H.264 encoder: put together there, with the blank
  redactions, the PAUSED box of a screen paused on its own and the camera inset painted there
  (byte for byte what the CPU paints), and converted to NV12 by the graphics card's video processor
  (within one level of the CPU's conversion; see [How it works](docs/architecture.md#the-gpu-path---gpu-path)).
  `auto` does so while the stream's encoder is a hardware one that takes Direct3D 11 surfaces, and
  changes nothing on a PC without a hardware encoder or with `--encoder software`; `on` does so with
  the software encoder too, which Media Foundation then reads each NV12 picture back for (a third
  of the bytes of the screen's picture); `off` never. A picture with anything the GPU does not
  paint (a blurred redaction, the PAUSED card) goes the CPU path, as do a window's stream, the
  cameras, and screens that are not all on one graphics adapter; JPEG viewers, the PAUSED card and
  the encoder for slow networks get the pictures read back while they need them. If the GPU path
  fails it says so once and the stream goes on, on the CPU path. `--stats` says `GPU path ... fps`
  for a stream whose pictures take it, the state says it for each source (`gpuPath`), and
  `/metrics` has `capture_gpu_path` and `capture_frames_gpu_path_total`. **It has not run against a
  real hardware encoder**: the PC it was developed on has none, so the hardware route (handing the
  encoder the device, and then only surfaces) is tested with a simulated encoder only, and end to
  end with the software encoder (`on`). Measured on the development PC (Ryzen 7 3700X, GeForce GT
  1030, a 2560×1440 picture, software encoder, debug build): a picture that changed costs about
  55 ms of CPU time on the CPU path (reading it back 15 ms, converting it 19 ms, encoding 7 ms,
  the rest Media Foundation's own threads) and about 20-25 ms on the GPU path, where the GPU spends
  about 2 ms putting it together, painting and converting it (against 9 ms copying it for the CPU
  path) and the encoder's reading back of the NV12 takes the place of the CPU path's reading back
  and converting. On mostly still screens the two cost about the same, as a picture that has not
  changed costs little either way. With a hardware encoder that takes surfaces nothing is read back
  at all, but that has not been measured.
- **A window's own picture** (`--window-source window`) comes from Windows.Graphics.Capture:
  Windows hands over the window as it composes it, in a texture, and the newest one is read back
  to the CPU when the stream wants a picture. Windows 10 hands over a new picture whenever it
  composes the screen, changed or not, so each one read is compared with the last: an unchanged
  window costs reading it back, not converting and encoding it again. Measured on the development
  PC (GeForce GT 1030, debug build, a busy machine): taking and reading back a 1280×720 window
  takes 4-5 ms, nearly all of it waiting for the graphics card, with under 1 ms of CPU time, and
  comparing it 0.3 ms; a 1920×1080 window 9-10 ms, about 1.5 ms of it CPU time, and 1.2 ms. On a
  screen in HDR mode Windows gives the window's SDR content its own colours (checked to the
  level on the development PC's HDR screen), so nothing is converted, and `--hdr-highlights`
  does not apply: Windows makes the picture 8-bit itself, and what it does with HDR content
  brighter than SDR white in a window has not been checked. The capture client asks Windows for
  the window again when Windows says it has gone while it is still there. Windows 10 draws its yellow border around the window while it
  is captured; a program cannot turn that off there.
- Every audio device is reduced to mono, and the devices are added together (on their side, with
  `--audio-channels split`). A limiter keeps the sum from clipping, so several loud devices at once
  are turned down together rather than distorted; one device that is itself clipping stays so.
- A playback device is recorded as what Windows sends to it; a device nothing is playing on
  records silence.
- WebRTC congestion control (see [On a slow network](#on-a-slow-network)) works from the
  browsers' receiver reports, about once a second: it does not use transport-wide congestion
  control feedback or the browser's own estimate (REMB), and does not probe for more, so it reacts
  to a link that has become slower in a second or two, not at once, and comes back to the full
  stream by growing its estimate, not by measuring.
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
- Up to four cameras at a time, each captured, encoded and recorded on its own. A camera's
  picture is converted to RGB32 and back to NV12 on the CPU, like a screen's: cheap at 720p,
  noticeable at 1080p and above on a machine without a hardware encoder, and each camera adds its
  own share. A hardware encoder that takes only a few streams at once (as some graphics cards' do)
  leaves the streams it refuses to the software encoder. Several cameras on one USB hub or
  controller may not all get the bandwidth their modes need; the camera Windows will not open then
  says so. Only the first camera can go in the corner (`--camera-inset`); each new picture of it
  is also copied once and scaled once for each stream of the screens, on the CPU (a few
  milliseconds for a 1080p camera). A camera captured as one of the cameras cannot be chosen for
  another until it is switched off (or removed) where it is; one request can do both, and two
  cameras cannot swap in one.
- One region or one window at a time, in place of the screens' streams, not beside them: a screen
  can be duplicated only once at a time by one program. A window's stream keeps the size it began
  with: a window that grows past it is scaled down to fit, on the CPU, which costs more than a
  window that keeps its size. With `--window-source screen` (the default) the stream is the
  desktop where the window is, so what is in front of it shows too; `--window-source window`
  shows the window's own picture, but not its menus and other pop-ups, and Windows 10 marks the
  window with a yellow border while it is captured that way.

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
29 MB, which declares the whole Windows SDK, about 9 MB of the cloud storage SDKs `--copy-to`
uses, which a capture client that copies to a folder or a share never loads, and vpx.dll
(libvpx, 0.7 MB), for VP8 to viewers (see [Video methods](#video-methods)).
`capture --version` and the state's `version` say which commit a copy was built from.

## For developers

- [docs/architecture.md](docs/architecture.md): how it works: the streams and their one clock, audio
  devices, encoders, the camera, how the files are written, and how the viewer page is made.
- [docs/protocol.md](docs/protocol.md): the WebSocket protocol and the HTTP endpoints, for writing a
  client of your own.
- [docs/development.md](docs/development.md): the tests, the layout of the repository, the build
  checks, and what to change together when adding an option or a field of the protocol.

## Licence

MIT: see [LICENSE](LICENSE). The components below have licences of their own.

## Third-party components

- [TerraFX.Interop.Windows](https://github.com/terrafx/terrafx.interop.windows) (MIT): C# declarations
  of the Windows SDK, used for all the native calls (Media Foundation, Direct3D, Core Audio, Win32).
- [SIPSorcery](https://github.com/sipsorcery-org/sipsorcery) (WebRTC). Its licence is BSD 3-Clause
  with an additional use restriction; read its `LICENSE.md` before distributing.
- [libvpx](https://chromium.googlesource.com/webm/libvpx) 1.17.0 (vpx.dll; BSD 3-Clause, with
  Google's additional patent grant, both beside the program as libvpx-LICENSE.txt and
  libvpx-PATENTS.txt): the VP8 encoder for viewers whose browsers cannot play H.264, VP8 only (no
  VP9), built for the program by `native/libvpx/build.ps1` (see
  [docs/development.md](docs/development.md)).
- [Concentus](https://github.com/lostromb/concentus) (BSD 3-Clause, as the Opus reference library
  it is ported from): the Opus encoder for viewers' sound over WebRTC. SIPSorcery depends on the
  same version.
- System.Drawing.Common (GDI+ JPEG encoding).
- ASP.NET Core (MIT), part of .NET: Kestrel serves the viewer page, its WebSocket, the HTTP
  endpoints and TLS.
- For `--copy-to`'s cloud storage, each loaded only when it is used:
  [AWS SDK for .NET](https://github.com/aws/aws-sdk-net) (Apache 2.0: AWSSDK.S3),
  [Azure SDK for .NET](https://github.com/Azure/azure-sdk-for-net) (MIT: Azure.Storage.Blobs, and
  Azure.Core with its credentials), and the
  [Google Cloud client libraries for .NET](https://github.com/googleapis/google-cloud-dotnet)
  (Apache 2.0: Google.Cloud.Storage.V1), with what they depend on.
