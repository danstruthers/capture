# Development

Building, testing and changing the capture client. What it does is in the [README](../README.md),
how it works in [architecture.md](architecture.md), and its protocol in [protocol.md](protocol.md).

```powershell
dotnet build                # the capture client and the tests; warnings are errors
```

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

Both scripts check a real capture client, which falls behind when other programs keep every
processor busy (fewer frames, later replies), so they watch how busy the PC is throughout. Before
starting they wait, up to `-MaxWaitMinutes` (10; 0 not to wait), for it to be under 60% busy. A
check that waits for something waits up to three times as long while it is over 85%. Each failed
check says how busy the PC was, and the end says how busy it was on the whole and how many checks
failed while it was over 90%: run those again on a quieter PC before taking them as the program's.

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

The GPU path (`--gpu-path`) is tested in layers. Its rules (`GpuPathRulesTests`) need no GPU: every
mode, encoder, failure and combination of paint, and tests that fail when `StreamPrivacy` gains a
part, `PrivacyPaint` a kind or a redaction a look that `GpuPathRules.PaintedOnGpu` does not
decide. Its pictures (`GpuPictureTests`) run on WARP, so on any machine: the screens put together,
the pointer drawn and the privacy painted on the GPU are compared byte for byte with the CPU's for
the same inputs (boxes of every colour, a paused screen, a window's boxes moving and scaled, the
camera inset). What needs a GPU's video processor (`VideoProcessor` for `CAPTURE_TEST_REQUIRE`;
WARP and a CI runner have none) is skipped without one: the NV12 against the CPU's video processor
(`GpuNv12ConverterTests`, which print how far apart they are), the texture pool, and a running
pipeline with a stand-in screen (`FakeGpuScreen`) and the software encoder or the simulated
hardware encoder, which can say it takes Direct3D 11 surfaces and counts what it is handed
(`GpuPathPipelineTests`): the redaction in the decoded video whichever path each picture took,
no key frame for switching, failures falling back once, JPEG and the live encoder. A screen
capture test puts this PC's own screens together on the GPU and checks the picture read back.
`./tests/EndToEnd.ps1` runs two capture clients side by side, `--gpu-path on` and `off`, and
compares their videos in the viewer.

VP8 for viewers is tested with the libvpx the program ships (`native/libvpx/x64/vpx.dll`): the
tests project references SIPSorceryMedia.Encoders for its VP8 decoder (which hands pictures over
as BGR), through that same library, copied beside the tests as vpxmd.dll, the name the package
looks for, and not the package's own libvpx 1.9 (`ExcludeAssets="build"`).
`Vp8EncoderTests` check the structs and constants `Interop/Vpx.cs` declares against
`native/libvpx/x64/layout.txt`, what `layout.c` printed from the library's headers when it was
built (a new libvpx whose layout moved fails there first), NV12 to I420 and
the BT.709 to BT.601 conversion against the two matrices worked out exactly, and that the
encoder's frames decode to its picture; `Vp8LiveEncoderTests` run a pipeline (no H.264 while only
VP8 is wanted, the retune rules on a moved clock, key frames, the redactions and PAUSED card in the
decoded VP8, a recording that stays H.264, a VP8 encoder that falls behind);
`Vp8PacketizerTests` the RFC 7741 payloads; and `WebRtcVp8Tests`, with stand-in browsers that take
VP8 or H.264, the offers, a VP8 and an H.264 viewer at once, key frames asked of the VP8 encoder,
and the VP8 encoder following the slowest VP8 viewer. `./tests/EndToEnd.ps1` plays every screen in
VP8 in Edge beside an H.264 window, makes one Edge window say it cannot receive H.264 (by replacing
`RTCRtpReceiver.getCapabilities`) to see it take VP8 by itself, and checks the recording is H.264
at full size. A browser that really cannot play H.264 has not been tried.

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
People with tokens of their own (`PeopleTests`) are tested the same way: what the people file
holds and refuses, who a token is beside the shared tokens, the file read again as it changes,
someone taken out of it or given a lower role being disconnected, and the state and the requests
of a person naming them.
The sound over WebRTC is tested too: the Opus encoder (a sound comes back from Concentus's
decoder as it went in), the offer (Opus first, as `opus/48000/2`, then G.711), and, with a
SIPSorcery peer on 127.0.0.1 in the browser's place, that a session whose browser takes Opus is
sent Opus packets 960 apart in RTP time, and one whose browser takes only G.711 is sent G.711.

Talking back is tested without this PC's camera or microphone, and without showing a
window: the decoders on pictures and sounds made in the test (`VideoDecoderTests`: VP8 through
the shipped libvpx, H.264 through Media Foundation, the YUV conversion; `CallerAudioDecoderTests`:
a tone through Opus, G.711 and G.722 and back), the mix (`CallerMixTests`), the speakers against a
stand-in stream (`CallerSpeakersTests`), the windows hidden (`CallerWindowsTests`: one per caller,
left out of screen capture, closing and Mute), the callers' state on a moved clock
(`TalkBackCallersTests`), where callers are heard (`CallerPlaybackTests`: a playback device that
is not recorded, Windows' default first; the default when all are, with the warning), which
playback devices are recorded with this program's own sound (`AudioDeviceSupervisorTests`), and
the default playback device recorded without it through process loopback (`ProcessLoopbackTests`,
the one test that needs this PC's speakers, on Windows 10 21H1 or later). End to end, a stand-in
browser (`TalkBackWebRtcTests`: the offers' sections, Opus and VP8 to the output, stopping) and a
stand-in phone (`SipEndpointTests`: answered both ways, PCMU, PCMA and G.722, H.264) send to a
stand-in output.
The page's side is in `tests/web/talk-back.test.mjs`.

SIP over TLS is tested against the stand-in SIP server with a certificate (`SipTlsTests`;
`TestAuthority` issues them): which certificates are taken (its name, dates and authority, with and without
`--sip-ca`) and that nothing is sent to a server that is refused, calls both ways and watching with SRTP
offered and answered, plain RTP refused, and the packets that keep a call's media open.

That a viewer's call is answered with the address STUN gives, and without it once a STUN server that
says nothing has had its time, is in `SipEndpointTests`, with `StandInStunServer`. The page's side of a
relay is in `tests/web/relay.test.mjs` and `sip-socket.test.mjs`.

Against a real SIP server, `SipServerTests` register two capture clients with stand-in devices: one
calls the other, with sound and a screen both ways and a hold from each side, watches it (`*9` and
its number), and calls a number that does not exist. They run only when the environment names the two accounts,
and are skipped otherwise; the server has to let each call and watch the other:

```powershell
$env:CAPTURE_TEST_SIP = '675309@voice.example.com;transport=tls'   # as --sip
$env:CAPTURE_TEST_SIP_PASSWORD = '...'
$env:CAPTURE_TEST_SIP_OTHER = '675310@voice.example.com;transport=tls'
$env:CAPTURE_TEST_SIP_OTHER_PASSWORD = '...'
$env:CAPTURE_TEST_SIP_CA = 'C:\certs\authority.crt'   # as --sip-ca; leave out for a certificate Windows trusts
dotnet test --filter SipServerTests
```

`SipServer` in `CAPTURE_TEST_REQUIRE` makes a missing account a failure instead of a skip. Use accounts of
their own: a capture client that is registered with one gets the tests' calls too.

A viewer page that calls through the SIP server is tested with a stand-in STUN server
(`StandInStunServer`) that answers, late or not at all, or refuses; `SipStunWarningTests` has what
the log says when the page could not be told this PC's address on the internet.

The phone (R37) is tested against SIPSorcery user agents behind a stand-in SIP server
(`SipStandIns.cs`: `StandInRegistrar`, `StandInPhone` that calls, `StandInCallee` that is called,
challenges with 407, rings, plays early media, answers or refuses), with a stand-in output and
microphone (`FakeMicrophone`). `PhoneLineTests`: what rings and what watches, Do not disturb,
Decline and missed calls, dialing through the server with its challenge, early media and refusals,
an answer that makes no sense (it costs that call at most), cancelling, hold both ways and changed
before it is answered, tones, mute, a second call waiting and a third busy, Call for help
(0, holding the call that is up), and the video
sent (the camera's live encoder, a screen instead, Camera off), and a camera switched on for a
call when none is on (`FakePhoneCamera`, on a `ManualClock`: off again only after the moment, left
alone when on already, and why when it cannot be). `CaptureSessionTests` has which camera the
session switches on for the phone, and that it switches off only its own. `PhoneTonesTests` measures
the tones: the ring's notes and loudness, and that it has none of the ringback's. `PhoneViewTests` has
what the window says and offers for each state, and `CallCardTests` where the card for a call goes;
`PhoneWindowTests` works the window and the card, hidden, through its
own buttons, and has it draw itself in each look. `LookTests` reads the look from `theme.css` (every
value the windows use, dark, light and high contrast, and that words can be read on what is behind
them), and `PaintTests` draws the parts and looks at the pixels. `TrayViewTests` has the tray's phone items, and who is one watcher in several windows.

Congestion control is tested in layers, on clocks the tests move themselves. The estimate
(`CongestionControllerTests`): loss and round trips give the expected cuts and growth, the floor
and the ceiling, and the hysteresis between the full and the reduced streams. The
pacer (`VideoPacerTests`): a key frame spread out at the pacing rate, frames that would wait too
long dropped with what their track had waiting, key frames never. The switch between the two
encoders (`TrackSwitchTests`): only at a key frame of the one gone to, back on recovery, and back to
the full stream when the live encoder stops. The live encoder (`LiveEncoderTests`, with the real
converter and software encoder, decoding what it makes with the Microsoft H.264 decoder,
`TestDecoder`): the size and frame rate for a bit rate; that it starts, follows the bit rate and
stops after its delay, while the stream's own encoder and the file recorded from it stay as they
were; that a redaction and the PAUSED card reach it; and that when it falls behind it drops
pictures and holds up neither the capture nor the recording. A viewer's session
(`WebRtcCongestionTests`): RTCP receiver reports, made as a browser sends them, drive the estimate
with their loss and their round trip; and, with a SIPSorcery peer in the browser's place, a viewer
reported to lose packets gets the live encoder's frames from its key frame on, and the full ones
again from a full key frame once it has recovered. The end-to-end test runs a capture client of
its own with `--test-rtcp-loss 50`, an option for tests only that the help does not show (every
receiver report from the browser counts as saying half the video was lost), and checks that Edge
is switched to a smaller stream and goes on decoding it, and that the recording has the stream at
its full size. Another capture client of its own runs with `--test-drop-video 0.5`, also for tests
only (0.5% of the video packets are never sent, each still taking its sequence number, so the
browser sees the gap), and `--gop 30`: an H.264 window and a VP8 window each lose packets, ask for
key frames (PLI), get more than the stream makes by itself, and go on decoding.

The capture session is tested on a stand-in machine (`FakeSessionHost`: screens and cameras that
exist only in the test, with the real encoder and recorder; a test can make a camera one that
cannot be opened): a layout change, and the recording carrying on in new files; a layout that
cannot be set up being refused with nothing changed; a camera that fails being dropped while the
screens and the other cameras carry on; several cameras, each a stream with files of its own,
added, switched off and on, removed, and the changes that are refused (the same camera in two
places, more than four, a camera not connected or that cannot be used) changing nothing; screens
that fail ending the capture, said once; and shutting down saving playable files and letting go
of every source. The end-to-end test cannot capture several cameras without a machine that has
several: there is no stand-in camera in `capture.exe`.

Camera modes are chosen, cameras found by number and name, and a camera's picture copied out of
Media Foundation's buffers (top-down, bottom-up, padded rows, buffers too small to hold it), in
tests that need no camera;
with a real camera, tests check that it delivers pictures only while they are wanted and that its
stream is encoded at its own frame rate.

Some tests need things not every machine has: an interactive desktop, desktop duplication, two
screens, audio devices, a camera, Media Foundation (Windows Server and N editions can lack it), a GPU's video processor.
Without them those tests are reported as skipped, with the reason; they never pass without
checking.

A skip can also hide a fault: if finding the camera broke, the camera tests would quietly skip.
On a PC that has these things, say so, and they become failures instead:

```powershell
$env:CAPTURE_TEST_REQUIRE = 'Screen,TwoScreens,DesktopDuplication,AudioDevices,Camera,MediaFoundation,VideoProcessor'
dotnet test                     # a test that needs one of them runs even if it seems to be missing
./tests/EndToEnd.ps1 -Require   # a check that would be skipped fails instead
```

The hardware tests check what their names say: that desktop duplication really read every screen
(not GDI standing in for it), that a camera is opened only when its pictures are wanted, and that
each recording device's audio lands at the present on the session clock.

Moving recordings off the PC (`--copy-to`) is tested in three layers. What `RecordingOffload`
decides is tested against a store that exists only in the test (`FakeRecordingStore`): the order of
storing, storing the event log and deleting, a failure and the wait before the next try, a
destination that cannot be reached, a name taken (before, or while the file was stored), a file
there already and the same, a file that is not the one its event log recorded, an encrypted file,
and stopping in the middle of an upload. The folder store is tested with real files in temporary
folders (`FileSystemStoreTests`, and `RecordingOffloadTests` with the recorder), a share's other
account through a stand-in for WNetAddConnection2. Each cloud store is tested against a stand-in
for its SDK's client (an `IAmazonS3` made with `DispatchProxy`; subclasses of Azure's
`BlobContainerClient` and `BlobClient`, and of Google's `StorageClient`), which keeps objects in
memory and refuses what the service refuses: the object's name, its metadata, the create-only
condition, the checksums, a name taken, and that no secret reaches a description or an error.

Against the real services, `CloudStorageTests` move a recording (in parts, for S3) to each kind of
cloud storage, find it there by its size and SHA-256, check that its name is not taken over and
that another file of that name gets a number, and delete what they stored. They run only when the
environment names somewhere to test against, and are skipped otherwise; each run works under a
prefix of its own (`capture-test-<guid>/`) below the one given. Use a bucket or container meant
for testing:

```powershell
$env:CAPTURE_TEST_S3 = 's3://my-test-bucket/capture'   # with the AWS SDK's credentials (AWS_ACCESS_KEY_ID ..., or a profile)
$env:CAPTURE_TEST_S3_REGION = 'eu-west-1'              # if the SDK does not know it
$env:CAPTURE_TEST_S3_ENDPOINT = 'http://localhost:9000' # S3-compatible storage instead (MinIO, ...); leave out for Amazon S3
$env:CAPTURE_TEST_AZURE = 'https://myaccount.blob.core.windows.net/test-container/capture'
$env:CAPTURE_TEST_AZURE_SAS = 'sv=...&sig=...'         # read, create, write, list and delete; without it, DefaultAzureCredential
$env:CAPTURE_TEST_GCS = 'gs://my-test-bucket/capture'  # with Application Default Credentials
dotnet test --filter CloudStorageTests
```

Setting `CAPTURE_TEST_REQUIRE` to `S3`, `AzureBlobStorage` or `GoogleCloudStorage` makes a missing
variable a failure instead of a skip. The credentials need, besides what `--copy-to` needs (see the
README), permission to list and delete under the prefix, for the clean-up.

The end-to-end test also chooses screens, zooms, pops a screen out into its own window and back,
opens the overview of several PCs (this capture client with its token, with a wrong token and,
on localhost, by another name whose origin it does not accept) and checks each tile, 
ticks and unticks audio devices, switches between the two layouts, and (with a camera) captures
the camera at its own frame rate, records it, shows it as JPEG and switches it off. It runs the capture client
with an empty configuration file, so a local `capture.json` does not change what it tests. When a
check fails it shows the logs and keeps its output folder.

Before that it runs the capture client on its own: `--help` and `--list-devices`, and a recording
with no server that stops by itself (`--duration 5 --segment 2`), checking the exit code, that
every segment was saved and said so, and the status line; one with `--copy-to` a folder, checking
that each finished file and its event log are moved there, matching the SHA-256 recorded, and
nothing is left behind; and one with a people file, whose
people get their tokens from `capture --new-token`, checking that one whose role is view may not
control and that the event log names the one who paused. It also checks the page's own helpers
(`format.js`, `protocol.js`), that viewers which vanish without closing are let go, and that the
page met no JavaScript error in the whole run.

## The build and continuous integration

GitHub builds every push to `main` and every pull request and runs `dotnet test` and the viewer
page's Node tests (`.github/workflows/build.yml`). Its runners have no screen, camera or audio device, so the tests
that need them are skipped there; the end-to-end test runs only on a desktop. Warnings fail the
build, as do the code style rules marked as enforced in `.editorconfig` (file-scoped namespaces,
braces, `_camelCase` private fields). Shared project settings are in `Directory.Build.props`,
which also has NuGet check every package, including those that come through other packages,
against the published advisories. Dependabot proposes package updates weekly.

libvpx is not a package, so neither NuGet's advisories nor Dependabot see it. Instead the libvpx
workflow (`.github/workflows/libvpx.yml`) looks every Monday, and when asked (`gh workflow run
libvpx`), for a release (<https://chromium.googlesource.com/webm/libvpx>, its tags) newer than the
version in `native/libvpx/port/vcpkg.json`. When there is one it opens an issue, "libvpx X is out",
once: not again while that issue is open. It builds and changes nothing. The build
does not make it; `native/libvpx/x64` holds the library as `native/libvpx/build.ps1` made it, which
needs Git and Visual Studio's C++ workload and takes about 15 minutes. For a newer libvpx: set its
version and the SHA-512 of its GitHub archive in `native/libvpx/port` (`vcpkg.json`,
`portfile.cmake`) and in `build.ps1`, run it, and run the tests: `Vp8EncoderTests` compare
`Interop/Vpx.cs` with the new `layout.txt`, and fail where a struct or `VPX_ENCODER_ABI_VERSION`
moved, which libvpx's releases that say they are "ABI incompatible" do.

## Layout

```
Capture.sln               the solution: src/Capture and tests/Capture.Tests
Directory.Build.props     settings every project shares: the version, warnings as errors, doc comments, NuGet audit
.editorconfig             code style; the rules the build enforces are marked so
.gitattributes            how Git treats line endings
.github/                  the build workflow (workflows/build.yml), the weekly look for a newer libvpx
                          (workflows/libvpx.yml) and Dependabot settings (dependabot.yml)
docs/                     these documents: architecture.md, protocol.md, development.md
native/libvpx/            libvpx as the program ships it: build.ps1 (with vcpkg), its recipe (port/, triplets/),
                          layout.c, and what they make, in x64/: vpx.dll, layout.txt, LICENSE, PATENTS
review/                   the 2026-12-05 review, its findings, the gaps found and the plan worked from
src/Capture/              the capture client
  Capture.csproj          the project: its packages; wwwroot built in, capture.json and vpx.dll copied beside capture.exe
  capture.json            the configuration file that ships with it, every setting commented out
  Program.cs              startup: the options, the one-shot commands (--stop, --pause, ...), the exit codes
  Options.cs              the option table behind the parser, the help text and capture.json
  CaptureSession.cs       wires everything together and applies what viewers ask; SessionHost.cs is its seam
  CameraStreams.cs        the cameras: each in its place (CameraStream.cs), switched on, off, added and removed
  SessionState.cs         the state viewers are sent
  PrivacyControl.cs       redactions and things paused on their own; Privacy.cs, PrivacyRules.cs,
                          PrivacyRuleWatcher.cs and PauseTimeline.cs beside it
  StartupNotices.cs       what is said at startup: addresses, warnings, room on the disk
  ConsolePresence.cs      the console window's title, and keeping the PC awake while recording
  ConsoleKeys.cs          the console window's keys (R, P, N, Q)
  StatusLine.cs           the status line (--stats)
  TrayIcon.cs             the notification-area icon; TrayView.cs decides what it shows
  LogonTask.cs            --install-logon-task and --uninstall-logon-task
  ControlPipe.cs          the named pipe behind capture --pause, --resume and --mark
  StopSignal.cs           the named event behind capture --stop
  DecryptCommand.cs       capture --decrypt
  NewTokenCommand.cs      capture --new-token
  PauseHotkey.cs          --pause-key
  SessionEndWatcher.cs    finishes the files when Windows signs out or shuts down
  DesktopWindows.cs       the windows on the desktop, for --window and the privacy rules (WindowMatch.cs)
  MediaClock.cs           the one clock every frame and sound is stamped by
  Log.cs, Threads.cs      the log; starting and stopping worker threads
  Video/                  screens, regions and windows (CaptureArea, ScreenCapturer, WindowCapturer),
                          desktop duplication and GDI, HDR conversion, cameras (CameraCapturer,
                          CameraReader), conversion and scaling, H.264 encoders and JPEG, the video
                          pipeline (VideoPipeline.cs) and its live encoder for slow networks (LiveEncoder.cs),
                          the GPU path (--gpu-path: GpuPath.cs has its rules; GpuDevice.cs, GpuComposer.cs,
                          GpuPrivacyPainter.cs, GpuNv12Converter.cs, SurfacePool.cs, GpuFrames.cs),
                          the PAUSED card, redaction boxes and blur; decoders for callers' video (Vp8Decoder.cs,
                          H264Decoder.cs, YuvToBgra.cs)
  Audio/                  audio devices and their selection (AudioDeviceSupervisor.cs), recording-device and
                          loopback sources, the timeline, the mixer (AudioMixer.cs), the limiter, the
                          resampler, the garbler, the AAC, Opus and G.722 encoders
  Output/                 the MP4 recorder (Mp4Recorder.cs) and its files (fragmented MP4 written box by box;
                          the usual layout through Media Foundation), event logs (RecordingJournal.cs),
                          names, retention and --copy-to (RecordingOffload.cs), encryption (--encrypt-to:
                          EncryptedFile.cs, RecordingSink.cs, EncryptionRecipient.cs); the web server
                          (StreamServer.cs: Kestrel; ServerCertificate.cs: TLS), the HTTP endpoints, one connection per viewer
                          (ViewerConnection.cs), WebRTC sessions (WebRtcPeer.cs) and RTP, congestion control
                          (CongestionController.cs, VideoPacer.cs, TrackSwitch.cs); the protocol (ViewerProtocol.cs,
                          ViewerMessages.cs, ViewerRequests.cs); tokens and origins (ViewerAccess.cs); the
                          people file (PeopleList.cs, read again as it changes by PeopleFile.cs); viewers
                          and phones through a SIP server (SipEndpoint.cs, SipViewerCall.cs, SipPhoneCall.cs), over
                          TLS too (SipServerTrust.cs: its certificate; SipMedia.cs: SRTP; SipKeepAlive.cs);
                          who is watching, by name, for the person at the PC (Watchers.cs)
  Phone/                  the SIP account as a phone (PhoneLine.cs, a PhoneCall.cs each): ringing, dialing
                          (DialString.cs), hold, tones (PhoneTones.cs), the microphone (PhoneMicrophone.cs),
                          the window (PhoneWindow.cs, drawing PhoneView.cs, with PhonePreview.cs), the
                          card for a call that rings (CallCard.cs) and
                          where calls are heard and seen (PhoneOutput.cs)
  Appearance/             how the program's own windows look, read from wwwroot/theme.css (ThemeFile.cs,
                          Look.cs), and drawn: Fonts.cs, Icons.cs, Paint.cs, HotButton.cs
    Storage/              where --copy-to puts the files: IRecordingStore and a store for each kind
                          (FileSystemStore, S3Store, AzureBlobStore, GcsStore), the --copy-to address
                          (StoreAddress.cs), RecordingStores.cs, which makes the store
  TalkBack/               callers who talk back (TalkBackCallers.cs, a CallerFeed.cs each): their sound decoded
                          (CallerAudioDecoder.cs) and played (CallerMix.cs, CallerSpeakers.cs), their video shown
                          (CallerWindows.cs) on a playback device that is not recorded (CallerPlayback.cs);
                          CallerOutput.cs puts the speakers and windows together
  Interop/                helpers over TerraFX's declarations: COM, Media Foundation, Direct3D, Core Audio
                          (Wasapi.cs, and ProcessLoopback.cs: all Windows plays but this program's sound),
                          display configuration, Win32, HRESULTs
  wwwroot/                the viewer page (index.html, viewer.js and its modules, protocol.js, cameras.js,
                          talk-back.js and its panel) and the overview of several PCs (overview.html,
                          overview.js); its look (theme.css, a copy: see architecture.md, "How it looks"; theme.js,
                          dark or light; viewer.css, overview.css), built into capture.exe
tests/Capture.Tests/      unit and round-trip tests, with their stand-ins (Fake*.cs) and helpers
tests/web/                tests of the page's modules that need no page (node --test)
tests/EndToEnd.ps1        the capture client and the viewer in headless Edge, driven through every control
tests/Churn.ps1           a few hundred viewers come and go
tests/TestCommon.ps1      what the two scripts share
tools/drive-claude.mjs    runs Claude Code through the Agent SDK (npm install in tools/ first)
```

## Changing the code

Some changes touch several files. These tests check that some of them agree:

- `OptionsTests.Every_option_in_the_help_is_one_the_parser_knows`: the help text and the option table.
- `OptionsTests.The_shipped_configuration_file_loads_and_every_example_in_it_is_a_valid_setting`
  and `OptionsTests.The_shipped_configuration_file_mentions_every_setting_it_can_hold`: the shipped
  `capture.json` and the option table.
- `ViewerProtocolTests.The_state_has_the_names_and_values_the_viewer_reads`: the state's JSON names
  and values, against a list in the test of what the page reads (the test does not read the page).
- `StreamServerTests.Every_file_of_the_page_is_built_in_and_nothing_else_is_served`: `wwwroot` and
  what `capture.exe` serves.
- `GpuPathRulesTests`: what `StreamPrivacy` paints (`PrivacyPaint`), and what `GpuPathRules.PaintedOnGpu`
  decides the GPU paints: a new kind of paint, or a new part of `StreamPrivacy`, has to be decided there.
- `LookTests` and `tests/web/theme.test.mjs`: the values in `theme.css` and those the windows and the
  stylesheets use.
- In `tests/web/protocol.test.mjs`, "the page offers every value of each list it fills": the page's
  lists of choices and the values in `protocol.js`.

Nothing checks the README's and these documents' tables, that `protocol.js`'s values match the C#
enums, or that the page's modules send what the capture client reads; the end-to-end test covers
much of the last.

Adding an option:

1. `Options.cs`: an entry in the option table (name, help text, parser) and its property; a check
   in `Validate` if it depends on other options.
2. `capture.json`: a commented-out line with an example, or, where an example would clash with
   another (as `screens` does with `region`), a mention in the words. A test checks that every key
   the file can hold is there, and that the examples together are valid.
3. README: Configuration, and Useful variations if it is a common need.
4. `OptionsTests`: the command line, the `capture.json` key, and what is refused.
5. If viewers can change it while running: the steps for a field of the protocol below as well.

Adding a field to the protocol:

1. `ViewerMessages.cs` (the state) or `ViewerRequests.cs` (a request): the record and its doc
   comment. JSON names are the property names in camelCase. A new request type also goes in
   `ViewerRequest.Read`.
2. `CaptureSession`: `GetState` fills the state; a `configure` setting is checked in `Check` before
   `Configure` applies anything.
3. `protocol.js`: the header comment, and a helper if the page sends it; the module of the part of
   the page that shows it reads it (`state-changes.js` logs what changes).
4. [protocol.md](protocol.md): its tables.
5. `ViewerProtocolTests`: the list of names in the state test, and what is refused.
6. `EndToEnd.ps1`, if the page does something with it.

A request that cannot be carried out throws `RefusedException`, whose message is written for the
person who asked and goes back to the viewer as the error. The remarks at the top of
`CaptureSession` say which threads do what; the session's update thread is the only one that acts
on changes.

## Releases

A release sets `<Version>` in `Directory.Build.props` and is tagged `v<Version>` (`v1.0.0`).
