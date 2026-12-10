# Capture: review and plan

1 December 2026, at commit 2146ac0.

## How the review was done

- **Readers.** Eighteen agents read the code: one for each of the 8 subsystems, and 10 for cross-cutting concerns:
  - architecture, concurrency, security, consistency and reliability;
  - performance, product, protocol, native interop, and build and repository.
- **Checks.** Another agent checked every finding against the code. Each high-severity defect claim got two more independent checks.
- **Results.**
  - 160 findings were reported and 1 was refuted.
  - Merging duplicates left 117: 3 high, 60 medium and 54 low severity.
  - 35 were confirmed as stated. 82 are "partly": true, but with the scope or severity corrected.
- **Where the details are.** The ids below (for example `shell-4`) refer to [findings.md](findings.md). It gives each finding's files, evidence and recommendation, in the checked wording.
- **Limits.** Nobody ran the program. A few claims rest on documentation or on reading library binaries, and are marked *verify by hand*.

Effort: S is an hour or two, M is about a day, L is several days.

## Overall assessment

The code is in good shape at the line level:

- The interop declarations match the SDK layouts.
- COM lifetimes are released explicitly on almost every path.
- Thread ownership is written down where it applies, and the code follows it.

Few reviewers found local bugs. The weaknesses are structural, and fall into five themes:

1. **Failure and change.** Most failures on a stream's threads end the stream, and for a screen, the whole capture. A screen that changes mode is captured at its old rectangle, without a word. Sign-out, a stalled viewer, a stalled console or a full disk can each cost the recording.
2. **Problems are visible only on the capture PC's console.**
   - The viewer is never told about:
     - a screen's capture problem;
     - a failed recording;
     - a lost WebRTC session.
   - The log has no file, no dates and no stack traces.
3. **Audio timing at the edges.**
   - After a stall, the MP4's audio is laid out by sample count, so the rest of the file plays early.
   - About 0.1 s of audio is lost at every change of file.
   - Clock drift is corrected in 40 ms jumps.
4. **Tests are concentrated on pure code and hardware happy paths.** Several parts have no tests:
   - CaptureSession;
   - ViewerConnection;
   - the recorder's state machine;
   - every failure path.

   The reason is that these parts construct hardware objects directly. A handful of seams would open most of them up (Phase 3).
5. **Platform.**
   - .NET 8 went out of support on 2026-11-10.
   - There is no CI and no dependency alerting.
   - No version is reported anywhere.

## Keep as it is

The reviewers singled these out as strengths. The plan should not "fix" them:

- **IFrameSource as the pipeline's only view of a source.** It has a stated rule about who owns the source.
- **The interop style.**
  - Vtable slot calls with the method named above each one.
  - `Release(ref)`, which zeroes the pointer.
  - Nested try/finally on every exit.
- **Desktop duplication.**
  - Each device is created on the adapter that drives the screen.
  - Duplications are claimed atomically.
  - The copies of all screens are queued before any is read.
  - GDI stands behind it, so losing duplication never faults a screen.
- **The HDR path.** An exact inverse of Windows' SDR composition on the GPU, tested on WARP.
- **Encoding.**
  - Key frames are found by parsing NAL units.
  - SPS/PPS go into every key frame.
  - `RetireEncoder` drains while still subscribed.
- **Audio.** Device timelines are stamped by capture time, the mixer reads behind real time, and a supervisor owns device lifetime.
- **Project layout.** One project whose layering already holds: Video, Audio and Interop never reference Output (architecture-7). Write the rule down; don't split assemblies.
- **The viewer.** No build step and no framework. `format.js` and `protocol.js` are already pure modules.

## Suggested order

| Step | What | Rough size |
|---|---|---|
| 1 | Add the test seams that the first fixes need: the recorder's file factory and a fake frame source (Phase 3, items 1 and 2) | 2 days |
| 2 | Phase 1: defects and data loss | 5–6 days |
| 3 | Retarget to .NET 10, add Directory.Build.props and CI (Phase 5, items 1–3) | 1–2 days |
| 4 | Phase 2: make problems visible and recoverable; the product quick wins from Phase 6 | 1–2 weeks |
| 5 | Instrument (Phase 7, step 1), then do whichever optimisations the numbers support | as measured |
| 6 | Phase 4 refactors: do each one when a change touches that area, not as a separate project | ongoing |

## Phase 1: defects and data loss

The order is by consequence.

| # | Problem | Change | Ids | Effort |
|---|---|---|---|---|
| 1 | `Log.Write` writes to the console synchronously on the capture, recorder and control threads. A QuickEdit selection in the console stalls them all: remote requests, new viewers, and the recorder at its next file. | Put log lines on a bounded queue, written by one background thread; when the queue is full, drop lines and count them. Add `Log.Flush(timeout)` at exit. Clear `ENABLE_QUICK_EDIT_MODE` at startup. | shell-4 | S |
| 2 | Shutdown disposes the viewer server before the recorder, with no time limit. A JPEG viewer that is alive but no longer reading can hang shutdown before the MP4s are finalized. | Dispose the recorder first. Run the server's closes on a worker thread with a time limit of about 2 s. In `Dispose`, use `Monitor.TryEnter(_layoutLock, 2 s)`. | streaming-1, concurrency-4 | S |
| 3 | Sign-out and shutdown probably never reach the terminate handler (the process loads user32), so the open files are lost. The comment in Program.cs claims otherwise. | *Verify by hand* (sign out during a recording). Add a hidden-window `SessionEndWatcher`: on `WM_QUERYENDSESSION` it calls `ShutdownBlockReasonCreate`, requests a stop and waits for the files to be finalized. Correct the comment and the README. | shell-1, reliability-1 | M |
| 4 | After a mixer stall of more than 2 s, the MP4's audio plays early for the rest of the file. | In `Mp4Recorder.WriteAudioLocked`, re-align on every frame: pad with silence, or drop. Then remove `AudioResyncPending`. | audio-1, reliability-1 | S |
| 5 | About 0.1 s of audio is lost at each new segment, part, stream change and stop. | Keep the outgoing segment open as `Closing` until audio reaches the new key frame's time. Add `WantsAudio` for pauses. | recording-3 | M |
| 6 | There is no free-space check. An unsegmented file on a full disk is lost entirely. | Check free space on the update thread. Below a reserve of about 500 MB, stop recording while the files can still be finalized. In `OnTerminate`, stop the recorder before the session is disposed. | recording-1 | S |
| 7 | When a hardware encoder fails to construct after its probe passed, the code uses an activation object it has already released, and the software fallback is skipped. | Don't release `_activate` in the constructor's failure path. | encode-3 | S |
| 8 | A JPEG-only failure, or a failed encoder replacement on a frame-rate change, ends the capture. | In `JpegLoop`, catch per picture and recreate the encoder. In `FollowFrameRate`, fall back to software, or to the previous rate. | encode-1, encode-9 | M |
| 9 | A lost wake-up can hang `VideoPipeline.Dispose` while `_layoutLock` is held. `H264Encoder.Close` frees the transform even after a join that timed out. | Make the idle wait bounded (`Wait(250)` in a loop). Join with time limits. Skip freeing what a live thread still uses. Add one `Threads.Stop(thread, timeout, name)` helper. | encode-10, concurrency-3 | S |
| 10 | A socket that closes during `Add`, or a send that fails, leaves a phantom connection that keeps every stream and the microphone captured. | Call `Close` from `SendLoop` when a send fails. Make `_connection` volatile, and check the socket after `Add`. | streaming-2 | S |
| 11 | The camera reader can't be aborted, never notices a stall, ignores a change of media type, and copies 2D buffers without checking the pitch. | Keep the reader in a field and give it an `Abort()`. Add a watchdog. Treat a media-type change as a failure. Check the pitch and length before copying. | sources-2 | M |
| 12 | An audio device that opens and then fails at its first read is reopened every 2 s, with no backoff. | Wait for the first sample, or an error, in the constructor. Hold back the "recorded again" line until the device has run for about 10 s. | audio-4 | S |
| 13 | Small defects. | Fix each one (details below). | (see below) | S each |

The small defects in row 13:

- **StatusLine** shows a negative fps after a stream is rebuilt with the same id. Key its figures by pipeline instead (tests-9, encode-12, shell-10).
- **Segment split.** A forced key frame that lands microseconds short of the segment length makes the segment run on for a whole GOP. Streams also split independently of one another (recording-9).
- **The DXGI block-copy fast path** can overrun the bottom row. Add `rowBytes == destinationStride` to its condition (sources-9).
- **The JPEG-mode PCM player** stays about 0.6 s behind for good after a burst (audio-11).
- **Mute** leaves the capture PC's audio devices open. Send `audio:false` when the viewer mutes (viewer-11).
- **The command line:**
  - `--help` fails when capture.json is broken;
  - a JSON value of the wrong type gives a misleading error;
  - a long `--duration` throws after the capture has started.

  All three are in shell-10.
- **A rising frame rate** waits out the old interval (encode-12).

## Phase 2: make problems visible and recoverable

**One way to report a problem.** The camera and the audio devices already carry a `problem` in the state. Do the same for screens and recordings, and stop filing connection-level errors under "Remote control".

- A screen's capture problem, carried in `SourceInfo.Problem` and shown on its tile. Translate access denied to "the PC is locked or showing a secure prompt" (sources-4).
- `RecordingInfo.Problem`. Create the folder before starting, so a failure there is refused with its reason. A record-only run whose recording failed exits with 1 (recording-2).
- A WebRTC failure is shown on the stage, not as "Starting the stream…". Add a `code` to unsolicited errors and a `restart` message (viewer-1, protocol-2, viewer-7).

**Reconnecting.**

- The viewer reconnects with backoff after the connection drops. Pop-outs stay open. A connection that has sent no state for about 10 s counts as lost (viewer-2).
- WebRTC offers carry a session number that answers and candidates echo. Close the peer with an explicit message, not by inferring it from the state (protocol-3, streaming-10).
- A change of streams restarts WebRTC only for the viewers it concerns (protocol-3).

**Screens that change** (this lifts a limit the README accepts):

- Re-scan the screens about once a second on the update thread, and rebuild when the layout has differed for two ticks running (sources-1).
- Reject a rotated output, or one that changed size, before creating a device. Mark that failure as lasting, and back other failures off to about 30 s (sources-3).

**Running unattended:**

- `--log-file`, dated time stamps, full exception text in the file, and a first log line with the version and PID (reliability-3, build-5).
- Keep the PC awake while recording with `SetThreadExecutionState` (reliability-1).
- Console keys: R records or stops, P pauses or resumes, N starts a new file, Q quits (product-5).
- Graceful stopping and exit codes:
  - `capture --stop` signals a named event;
  - "Port N is in use" gets exit code 3;
  - a failed recording exits non-zero.

  All three are in reliability-6.
- An audio device named at startup may be unplugged; it is picked up when it comes back (audio-10).
- The console title shows the recording state and the number of viewers. The camera opening and closing is logged at Info. Control characters are removed from client text before it is logged (security-5).

**Protocol hygiene:**

- `configure` validates everything before it applies anything, as the README already promises (shell-8).
- A `select` is parsed strictly. An unknown message type gets an error reply (streaming-10, protocol-4).
- Optionally, a `result` reply for requests that carry an id (protocol-2).

## Phase 3: test seams and tests

A few seams open up most of the untested logic. Each seam is an optional constructor parameter whose default is the real call, like the encoder factory that VideoPipeline already takes.

1. **A FakeFrameSource in the tests.** It scripts `Capture` and `HasPicture` results and records `SetActive` calls. The pipeline tests then stop needing a screen. Add tests for no output before the first picture, for repeating the last frame on failure, and for demand (sources-5, architecture-6).
2. **`IRecordingFile` plus a `createFile` factory in Mp4Recorder.** This gives table-driven tests over sequences of events with fixed time stamps: the part change, `FailLocked`, pause and stop, and late audio. It is needed before Phase 1, items 4 and 5 (recording-7).
3. **A `SessionHost` record of factories for CaptureSession**: displays, screens, the camera, the camera list, audio endpoints and the encoder. The first tests cover:
   - layout rebuild and refusal;
   - a camera failure being dropped;
   - a screen fault raising `Faulted` once;
   - `Dispose` leaving playable files (shell-6).
4. **`IViewerSocket` in front of ViewerConnection**, so that selection, demand, queue limits, refusals and `Close` can be tested without a socket. Also test that the real `WebRtcPeer.Offer()` maps every stream (streaming-9).
5. **A test clock.** MediaClock takes a tick source. AudioMixer gets an internal `MixNext()`. AudioDeviceSupervisor takes a time source and its timeouts. Then test the mixer's skip, clipping, backoff and open timeout. Make the fake audio devices keep filling their timeline (audio-6, tests-7).
6. **List overloads** for `AudioDevices.Find` and `DisplayInfo.Select`, as `CameraDevices.Find` has (tests-12).
7. **Hardware tests that mean what they say:**
   - `CAPTURE_TEST_REQUIRE` turns a skip into a failure on the development PC, and `EndToEnd.ps1 -Require` does the same (tests-6).
   - `CompareMethods` checks after the loop that duplication was really used. A camera test asserts that the camera was opened (tests-8).
   - A real device's audio lands near the present on the timeline (audio-7).
8. **Hardware encoders.** Add `Needs.HardwareEncoder` and tests of `H264Encoders.Create`. Give the simulator several pending requests, error events and stream changes (encode-2). This is the only way the hardware path gets exercised on the owner's PC.
9. **The end-to-end run:**
   - Let capture exit by itself (`--no-server --duration 4 --segment 2`), then check the exit code, the files and `--list-devices` (tests-9).
   - Add page `error` and `unhandledrejection` hooks, and assert that there were no errors (viewer-4).
   - Test the pure JavaScript (`format.js`, `protocol.js`) through `Get-Js`, with no new tooling (tests-11).
   - Add `#Requires -Version 7` and save the page state when the run fails (tests-10).
   - Add a churn script: 200 connections, then compare handle and thread counts (reliability-7).
   - Add a test that loads the shipped capture.json (shell-7).

## Phase 4: refactoring for modularity and consistency

Do each item when work touches that area. None is worth doing on its own.

**Structure:**

- **A `CameraStream` class** takes the camera's fields and its six methods out of CaptureSession. IFrameSource exposes `Number` and `Kind`, which removes the seven type tests (architecture-1).
- **A state builder** beside `AudioDeviceList`: pure functions from snapshots to `SourceInfo` and `CameraState` (architecture-6).
- **Merge `RecordingSource` and `StreamSource`** into one descriptor that Publish builds once (architecture-2).
- **AudioDeviceSupervisor** keeps one `DeviceSlot` per device instead of five collections kept in step by hand, plus a small `ProblemLog` (audio-8). This also fixes a recovery that was never logged.
- **The viewer derives its status line and sound button from the session in `render()`.** Today they are pushed from 13 and 6 places (viewer-6).
- **`VideoSettings`** loses `Fps`, `DrawCursor` and `CaptureMethod`. An `Options.ToVideoSettings()` builds it, with named arguments (shell-9).

**Consistency:**

- One policy for stopping threads (concurrency-3), and one for a consumer that throws: a per-frame try/catch in `AudioMixer` and `JpegLoop` (concurrency-5).
- One `HResults.Describe`. The five private `Check` helpers share it (consistency-4).
- Shared interop helpers (`Slot`, `Release(ref IntPtr)`). Delete the unused `Mf.Release<T>` (native-3).
- Device lookup:
  - one rule for number, id and name, for both audio and cameras;
  - capture.json suggests names, because numbers change when devices change (consistency-2).
- Protocol values the page compares against are exported once from `protocol.js` (viewer-3). The page's duplicated range checks and audio labels are removed (consistency-5).
- Recording seconds count across files, as bytes already do (recording-10).
- Changing the camera no longer cuts every screen's file. Match the recorder's tracks by stream id (recording-8).

**Not recommended for now:**

- Splitting the project (architecture-7).
- A dependency-injection container, a plugin system or a front-end framework.
- A full worker-thread framework (concurrency-3).
- Making the protocol's camera fields plural before a second camera is planned (architecture-4).
- Replacing MediaFoundation.NET (build-7). Write down that it is frozen at 3.1.0, and when each interop style applies. Keep CsWin32 for the next new native API.

## Phase 5: build, platform and repository

1. **Retarget to .NET 10.** .NET 8 has been out of support since 2026-11-10, and `capture.exe` won't start on a PC that has only .NET 10. Update System.Drawing.Common and xunit, and stop hard-coding the target framework in `EndToEnd.ps1` (build-1). Time-bound: medium severity, but do it early.
2. **Directory.Build.props** for the shared settings, with warnings as errors, plus an `.editorconfig` that records the existing style (consistency-6).
3. **CI.** A `windows-latest` workflow that builds and runs the hardware-free tests. Add `dependabot.yml`, which matters because SIPSorcery issues security fixes. Add `Needs.MediaFoundation`, so that a runner without Media Foundation skips those tests instead of failing them (build-2).
4. **NuGet audit.** Set `<NuGetAuditMode>all</NuGetAuditMode>`, and suppress the two transitive 4.3.0 advisories with a comment explaining why (build-4, security-8).
5. **Versioning.**
   - Add `--version` and log the version at startup.
   - Put a `version` in the state.
   - Let the viewer host find `wwwroot` from its own folder.
   - Add a framework-dependent publish profile: not trimmed or single-file, because of the LGPL.
   - Tag releases.

   All of this is build-5.
6. **A LICENSE file.** Your choice of licence (security-8).

## Phase 6: usefulness

Ranked by value for effort.

| # | Change | Ids | Effort |
|---|---|---|---|
| 1 | Record to `Videos\Capture` by default, not TEMP. At startup, log the total rate and the GB per hour. Warn when less than about an hour's worth of space is free. | product-1 | S |
| 2 | Add a README section "Watching from another PC", with both recipes and a firewall note. Print one address per network interface at startup. Include all interfaces in WebRTC's candidates. | product-3, streaming-6 | S |
| 3 | Put the recording folder in the state and show it in the viewer. Later, list and download this session's files. | product-7 | S, then M |
| 4 | A one-day spike on fragmented MP4 (`--container fmp4`). If an abandoned file still plays, make it the default: a kill, a crash or a power cut would then lose seconds, not the whole recording. | recording-6 | M |
| 5 | The video method is chosen per viewer: a viewer that can't use WebRTC falls back to JPEG on its own. | streaming-7 | M |
| 6 | The bit rate and JPEG quality can be changed from the viewer. The encoder replacement that already exists does the work. | architecture-5 | M |
| 7 | The camera gets its own size limit (default 1080). `--list-devices` shows each camera's modes. Screens get their monitor names. | sources-8 | M |
| 8 | `capture.exe` serves the viewer page itself, which removes the second process and its setup. For now, add the `frame-ancestors` header to the viewer host. | viewer-5, security-6 | M |
| 9 | Optional `--token`, required for any address other than loopback. Fix the origin check (`loopback` as a host name). Warn when the settings widen exposure. Cap the number of connections and each connection's queue. | security-1, security-3, security-4, security-2 | S each |
| 10 | Mix audio at 48 kHz and downsample only for the stream. The recording already pays for full-band AAC. | audio-9 | L |

Later, when wanted:

- capturing a region of a screen (M–L: CaptureArea can only describe whole screens today);
- hotkeys or a tray icon;
- capturing a window;
- several cameras.

## Phase 7: measure, then optimise

Nothing has been measured. Instrument first:

- **Video timing.**
  - Time the frame copy separately.
  - Time delivery apart from encoding: for the software encoder, today's "encode" time includes recording and the RTP fan-out.
  - Measure capture-to-output latency.
  - Count superseded JPEG pictures.

  All of this is in performance-4 and encode-5.
- **Audio.** Count late audio writes and re-anchors for each device (audio-3).

Then decide from the numbers:

| Candidate | Expected gain | Ids |
|---|---|---|
| Skip copying, converting and encoding when the source reports an unchanged picture, with a refresh every second | Large on still screens. The likeliest big win. | encode-4 |
| Copy for JPEG only when the previous picture was taken; then a buffer pool | Saves a 33 MB allocation per frame at 4K | encode-5 |
| Ask the camera for NV12, then a GPU BGRX-to-NV12 shader for unscaled screens | Less read-back and CPU conversion | performance-5 |
| Limit RTCP-driven key frames to about one per second | Protects the recording's quality from one lossy viewer | encode-8 |
| Packetize once per frame, not once per viewer | Matters with many viewers | performance-1 |
| Drop the oldest frame when the H.264 queue is full, not the newest | Lower latency under overload | performance-6 |
| Hold the 1 ms timer only while capturing; sleep instead of spinning | Power when idle; a few % of a core | performance-7 |
| Smooth clock drift one sample at a time | No 40 ms holes in long runs | audio-2 |
| MMCSS for the audio readers; single-array JPEG messages; a cached device catalog | Only if the counters show a need | concurrency-6, performance-8, protocol-7 |

Also, advertise `nack pli` and `ccm fir` in the offer, and make the RTP time arithmetic safe from overflow (streaming-8). For later, consider replacing the 2019 websocket-sharp fork with `TcpListener` plus `WebSocket.CreateFromStream`, which give timeouts and abort. For now, the stopgaps: allow forwarded requests, surface the library's errors, and bound the text queue (streaming-3).

## Documentation fixes

These can all be done in one sitting:

- The README says the tiles follow the desktop arrangement, the example names `demo.mp4`, and it says `--screens 1` gives a single plain file. All three are wrong with several streams or a camera. The help text still says "records the desktop" (product-10).
- Encoders take over at run time only with `--encoder auto`. With `hardware`, a failure ends the capture (encode-9).
- The viewer shows file names, not full paths (recording-10, product-7).
- Sign-out and shutdown (after Phase 1, item 3 is verified). WebRTC media uses UDP on all interfaces (streaming-6).
- A short "Changing the code" section with two checklists: adding an option, and adding a protocol field. Say that the end-to-end tests need a build, a desktop session, Edge and PowerShell 7 (product-11, tests-10).
- Clients ignore unknown binary types and unknown fields. The stream `number` is an opaque handle (protocol-6).
