# How it works

What happens inside the capture client, for people changing it. What it does, and how to use it, is
in the [README](../README.md); the messages between it and its viewers are in
[protocol.md](protocol.md).

## From the screens and devices to the files and the viewers

```
for each stream (each screen, or the whole desktop):
  screen(s) ──► capture (DXGI desktop duplication per screen, GDI fallback) ──► BGRX frame
                  │
                  ├─► video processor MFT (BGRX → NV12, scaling) ─┬─► H.264 encoder MFT ─┬─► MP4 sink writer
                  │                                               │                      └─► WebRTC track (H.264 viewers)
                  │                                               └─► VP8 encoder (libvpx, while a VP8 viewer watches) ─► WebRTC track (VP8 viewers)
                  └─► JPEG encoder ──────────────────────────────────────────────────────► WebSocket

each camera chosen (up to four, each a stream of its own):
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
  in the stream. When the program stops, every file ends at the moment it was told to: what was
  captured before then still goes in as the encoders finish it, and nothing captured after, however
  long the streams take to stop (`Mp4Recorder.EndAt`).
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
  that part is copied into the middle of the stream's picture, pixel for pixel, with black around
  it (`DesktopView.FitWithin`); a window smaller than the stream is never enlarged. Only one larger
  than the stream (either way) is scaled down to fit, keeping its shape, on the CPU
  (`PictureScaler`): each pixel is the average of exactly its footprint, the part of the window it
  covers, the source pixels only partly inside it weighted by how much of them is (in fixed point,
  a pass down the rows and then one across: a few milliseconds for 2560 × 1440 into 1280 × 720).
  No weight reaches past a pixel's footprint, so a pixel takes nothing from a redacted area unless
  it is in that area's box (`DesktopView.ToPicture` rounds its edges outwards); a wider filter
  (bilinear, bicubic) would blend some of the area into the pixels beside the box. An odd width or
  height of the window as its stream begins makes the stream a pixel larger, so that the window
  fits and is not scaled. The mouse pointer is drawn as for a screen. Redactions and paused screens
  are placed on each picture where it shows them, so they follow the window and its scale.
- **A window's own picture** (`--window-source window`, `GraphicsCaptureWindow`) is captured with
  Windows.Graphics.Capture instead of the screens, so that what is in front of the window is left
  out. The program has no WinRT projection (the Windows SDK's would add some 25 MB of DLLs): the
  handful of interfaces it uses are declared by hand in `Interop/GraphicsCapture.cs`, with their
  vtables and ids as the Windows SDK headers have them, and activated with
  `RoGetActivationFactory`; Windows' Closed event comes to a small COM object made by hand that
  only sets a flag. For each window followed there is an item (`IGraphicsCaptureItemInterop.CreateForWindow`),
  a free-threaded frame pool of two textures on a Direct3D 11 device of its own (no thread of
  Windows' calls in for each frame: the capture thread takes the newest frame when it wants a
  picture, closing the older ones), and a session; the pool is made again at the window's new size
  when it changes size. The newest frame is copied into a staging texture, and read from there into
  the stream's picture, placed and scaled as above (`FitWithin`, `PictureScaler`) at the size of
  the frame, where the window is on the desktop (the frame is the window's visible frame, which is
  the window's place as `DesktopWindows` reads it). Windows 10 hands over a frame whenever it
  composes the screen, so the picture read is compared with the last, and an unchanged window
  counts as unchanged (`IFrameSource.Changed`), unless it moved: then the boxes over it are in
  other places. The view (`DesktopView`) names the window: a
  privacy rule's box covers the whole picture when it is that window's, wherever the window is: a
  rule's box is cut to the screens, but one whose window has too little on them keeps the whole
  window (`PrivacyControl.Placed`), so that it still covers that window's picture. Every other box (a
  redaction, a paused screen, a rule's box over another window) is placed as for the screens.
  Another window's box is kept although that window is not drawn in the picture, as a rule: on
  Windows 10 an ordinary window the captured one owns (a dialog) is drawn in its picture while
  it lies wholly within it (seen on the development PC; one reaching past its edge, and owned
  tool windows, are not). A window Windows will not capture (a tool window or an
  owned one, which `CreateForWindow` refuses as an invalid argument; one of a program with higher
  rights, access denied), or one whose first picture does not come within five seconds, shows the
  card "WINDOW CANNOT BE CAPTURED" with the reason, and is tried again every five seconds; the
  screens are never captured in its place. The capture is stopped while nobody wants pictures (and
  Windows' border goes with it), kept while the window is only minimized, and stopped when the window
  closes. `WindowCapturer` takes the window's picture through `IWindowContent`, so that its
  rules are tested with a stand-in (`WindowOwnPictureTests`); `GraphicsCaptureWindowTests` captures
  a window of the test's own, covered by another, for real.
- **The camera inset** (`--camera-inset`): each new picture of the first camera (or its PAUSED
  card) is copied once for the screens' streams; each stream scales it once to its own corner, on the
  CPU, and copies that into every picture it sends, after the redactions. A screen that has not
  changed is sent again when the camera's picture has. With the inset the camera is captured
  whenever a stream of the screens is (it is no longer recorded on its own), and only the
  viewers that watch the camera's own stream make it be encoded. The other cameras are never in
  the corner: they are recorded on their own as usual.
- **HDR screens.** In HDR mode Windows composes the desktop in 16-bit floating point (scRGB), with
  SDR content scaled up to the *SDR content brightness* setting. The 8-bit picture desktop
  duplication normally hands over makes no allowance for that and looks far too bright and pale.
  For a screen in HDR mode the capture client takes the 16-bit picture instead and converts it back
  on the GPU (`HdrToSdrConverter`, compute shaders): divide by the SDR white level, encode as
  sRGB. SDR content comes out with the values it was drawn with. HDR content brighter than SDR
  white (HDR video, games) is tone mapped (`--hdr-highlights compress`, the default) in three
  dispatches on the duplication's own device context, with nothing read back to wait for: the
  first finds the picture's brightest light L = max(r, g, b) / white (a group reduction, then one
  `InterlockedMax` per group on the float's bits in a small UAV buffer); the second, one thread,
  follows it with a peak P kept in that buffer from picture to picture, in log2, rising with a
  time constant of 0.04 s and falling with one of 0.4 s, by the real time between pictures (the
  first picture takes its own peak); the third converts. Above a knee k = clamp(1 − ¼·log2 P,
  ½, 1) the light is bent by an extended Reinhard curve on the excess, which leaves the knee
  with slope 1 and reaches 1 at P; each pixel is scaled as a whole (rgb·f(L)/L), so hues stay.
  With P at SDR white (within 0.4 %) the curve is min(L, 1), and the picture is byte for byte
  what clipping gives. A still screen is converted again while the peak is still moving (the
  converter copies its state to a staging buffer each time, and the next look at it does not
  wait), so it ends up exact once HDR content has gone. `--hdr-highlights clip` runs the one
  clipping shader instead. Redactions, the PAUSED card and the camera inset are painted later, on
  the BGRX picture (or, on the GPU path, on the picture put together on the GPU), so none of this touches them. The white level is read again every two
  seconds, so moving the slider takes effect while running, and switching HDR on or off is picked
  up by itself.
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
  [Recording](../README.md#recording)). Setting the layout also looks the screens up again, so it picks up
  screens that were added, removed or rearranged. The cameras' streams are not touched. With a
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
  the rest of the time. When nothing records or watches it any more, it stays open three seconds
  more, so that a viewer moving it to a window of its own and back, or starting its session over,
  does not close and open it again; nothing it sees in those seconds is used, and a pause closes
  it at once. Each time it is opened, its stream starts with the camera's first picture, not
  black or a picture from the last time. If it is unplugged or another program holds it, the
  stream repeats the last picture, the viewer says why, and the camera is opened again every two
  seconds until it delivers. A change of the camera's frame rate keeps its mode when that still
  fits, and replaces only the encoder, as for the screens; otherwise the camera's stream is set up
  again in the better mode. Switching the camera on, off or to another one is a change of streams
  for the viewers watching the camera, who get a new WebRTC session; the others keep theirs, and
  a recording carries on with the screens' files untouched (see [Recording](../README.md#recording)).
  The new stream is set up before the old one is taken down, so a camera that cannot be used is
  refused and the one before carries on. If the camera's stream fails (its encoder, say), the
  capture carries on without it and the viewer says why; a screen's failure still ends the
  capture. Its sound is not part of the stream: a camera's microphone is one more recording device
  under Audio devices.
- **Several cameras** (`CameraStreams`): up to four, each a `CameraStream` of its own in its place
  (`CameraSlot`), which gives its stream id and number: the first is `camera` (100), as when only
  one camera could be captured, then `camera2` to `camera4` (103 to 105, since 101 and 102 are a
  region's and a window's). Everything above is per camera: each has its own pipeline, frame rate,
  recording files, problem and failure, so one camera refused, unplugged or failing leaves the
  others and the screens alone. The first camera is always there, captured or off; the others
  from when they are wanted until a viewer removes them, keeping their place (and their problem)
  while off. A camera is captured in one place at a time: a change that would capture it in a
  second place, or move it without switching it off where it is, is refused before anything is
  applied; in one request, switching off (or removing) comes first, so a camera can be moved by
  switching it off in one place and choosing it in another. `--camera-fps` and
  `--camera-max-height` apply to each; only the first goes in the corner (`--camera-inset`). The
  cameras' pause (privacy) is one for all of them: every camera's stream shows the card.
- **Above normal priority** (`ProcessPriorities`, `--priority`). While it records and streams,
  the capture client raises its process to above normal priority, unless it was started at
  another (then someone chose that). It is the process, not only its own threads, because most of
  the work is on threads it does not make: Media Foundation's video processor and software H.264
  encoder have their own, as libvpx has. With 24 busy processes on the 8 processors of the
  development PC, a 4480×1440 desktop at normal priority was captured at 5 pictures a second
  instead of 30, converting one took about 190 ms instead of 22 while copying it stayed fast, and
  2 frames a second were encoded, nearly 2 s behind. Raising only the pipeline's own threads
  brought capturing back to 30 but left encoding at 1 or 2 a second. With the process above
  normal, 20 frames a second were encoded (22 on a quiet PC), 150 ms behind, and the busy
  processes still had about 60% of the processors.

## The GPU path (`--gpu-path`)

Without it, every picture of a screen is copied from the GPU to memory (a staging texture), has
its privacy painted there, is converted to NV12 by the Media Foundation video processor on the CPU,
and is handed to the encoder in memory. The GPU path keeps a screen stream's picture on the GPU
all the way to the encoder:

```
screen images (duplicated on the stream's device; HDR ones converted first)
  ──► GpuComposer: the stream's picture, one B8G8R8A8 texture (copies; an HDR image's channels swapped back), the pointer drawn
  ──► GpuPrivacyPainter: a copy with the blank boxes and the camera inset copied over it
  ──► GpuNv12Converter: ID3D11VideoProcessor, BGRA → NV12 (and scaling) into a texture of SurfacePool
  ──► a DXGI-surface sample ──► H.264 thread ──► encoder
```

- **One device per stream** (`GpuDeviceSlot`, `GpuDevice`): with `--gpu-path` auto or on, a
  stream's screens on the adapter of its first screen are duplicated on one Direct3D 11 device
  (made for video, multithread protected, as Media Foundation uses it from its own threads), and
  each screen's image stays in a texture there (`DesktopDuplication.Image`) instead of being copied
  to staging. A picture is put together on the GPU only when every screen it needs has an image on
  that device; otherwise (a screen on another adapter, one copied with GDI while duplication is
  lost) it is put together in memory as before. Each capture runs inside the device's lock
  (`ID3D11Multithread`), so no other thread's calls come between the duplications' and the composer's.
  `auto` on a PC without a hardware encoder, or with `--encoder software`, is `off`
  (`GpuPathRules.ForSession`): the screens are then captured exactly as without the option.
- **Byte for byte.** The composer copies each image as it is; an HDR screen's converted image
  (R8G8B8A8 holding BGRA bytes) is drawn through a pixel shader that only swaps two channels back,
  which gives every 8-bit value back exactly. The mouse pointer is drawn as in memory: the part of
  the picture under it is read back into a small DIB, drawn on with `DrawIconEx` clipped to the
  screens as the whole bitmap is, and written back (`ScreenCapturer.DrawIcon`). The blank boxes
  and the inset are the very pixels the CPU drew once for them, uploaded once and copied over each
  picture. Tests compare all of this with the CPU's pictures byte for byte (`GpuPictureTests`).
- **The privacy rule.** A picture takes the GPU path only if everything `StreamPrivacy` paints on
  it is painted on the GPU too. What it paints is a `PrivacyPaint` (flags: the PAUSED card, blank
  boxes, blurred boxes, the inset), worked out for each picture (`StreamPrivacy.PaintFor`, after the
  boxes are placed for it), and the CPU's copies paint from the same answer. Whether the GPU
  paints each kind is one table (`GpuPathRules.PaintedOnGpu`): blank boxes (blank redactions, and
  the black PAUSED box over a screen paused on its own) and the inset yes; blurred redactions (worked
  out from the picture) and the PAUSED card no; a kind not in the table counts as no. The one
  decision for a picture is `GpuPathRules.TakesGpuPath`: the mode allows it (auto only while the
  encoder takes surfaces), the stream's GPU path has not failed, the source put this picture
  together on the GPU, and every kind of paint it needs is painted there. Tests fail when
  `StreamPrivacy` gains a part, or `PrivacyPaint` a kind, or a redaction a look, that the table
  does not decide (`GpuPathRulesTests`). A window's stream (scaled on the CPU) and the cameras
  never take the GPU path.
- **Read back only when needed.** The picture in memory (`ScreenCapturer.Pixels`) is read back from
  the GPU the first time it is asked for after a picture was put together there: for JPEG viewers,
  for the PAUSED card (made from the last picture), and for a picture that goes the CPU path (a
  blur on it). A capture in memory after one on the GPU reads the GPU picture back first, so that
  what it does not read again (a screen GDI could not copy) is the picture before, as without
  the GPU path. If reading back fails the picture in memory is black, never an older one.
- **The encoder and the two paths.** The software encoder is handed the surfaces as they are:
  it locks each one, and Media Foundation copies the NV12 texture back for it (half the bytes of a
  BGRA picture); a CPU-path picture is handed to it in memory, and it takes either from one
  picture to the next. A hardware encoder that says it takes Direct3D 11 surfaces
  (`MF_SA_D3D11_AWARE`) is given the stream's device (`MFT_MESSAGE_SET_D3D_MANAGER`, before its
  media types; its self-test runs without it) and from then on is handed surfaces only: a CPU-path
  picture is converted as before and then copied into a texture of the pool (`GpuFrames.Upload`).
  So switching paths needs no key frame and no new encoder. Textures are bound as the encoder asks
  (`MF_SA_D3D11_BINDFLAGS`). A hardware encoder that does not take surfaces gets everything in
  memory (with `on`, surfaces are read back for it). Repeated pictures share the last picture's
  surface (for an encoder that takes surfaces), as they share its buffer on the CPU path; for one that
  does not, the picture is read back once when it is first repeated, and the repeats share that, so a
  still screen is not read back at every frame.
- **The pool** (`SurfacePool`) holds up to ten NV12 textures. One is written into only when nothing
  holds it but the pool, which its reference count says (a sample, or any buffer taken from one,
  holds a reference; views do not): never while the encoder, a repeated picture or the live encoder
  still has it. When all ten are held the picture is dropped, as for an encoder that cannot keep up.
- **The live encoder** for slow networks, and the VP8 encoder for VP8 viewers, each get the same
  surface in a buffer of their own (Media Foundation refuses to lock one surface buffer from two
  threads at once) and read it back on their own threads, so pictures are read back for them only
  while they run.
- **Failures.** Any failure of the GPU path (the device lost, no video processor, a texture that
  cannot be made, the device replaced after a loss) is said once, and from then on the stream's
  pictures go the CPU path; the encoder is no longer offered the device (one that took it is
  replaced, starting with a key frame). Capture never stops for it. A failure to put the picture
  together on the GPU is said once by the capturer, which puts it together in memory from then on.
- **NV12.** The video processor is set up as the CPU path's video processor MFT is: full-range RGB
  in, limited range (16-235) out, BT.709 from 720 lines up and BT.601 below, progressive, no
  processing of the driver's own. At the same size its NV12 is within one level of the CPU's in
  every sample (on average 0.0-0.07 in luma and 0.06-0.26 in chroma, on the development PC's GeForce GT 1030;
  `GpuNv12ConverterTests`), as the two round differently. Scaled, smooth content is within two
  levels; one-pixel lines differ by filter (about ten levels on average), and the GPU's is the
  nearer to an exact average of the pixels each sample covers (0.2-2.9 levels off it, against 4.9-10
  for the CPU's video processor). Other GPUs' video processors may round or filter differently.
- **Not run against a real hardware encoder.** The development PC has none: the hardware route
  (device manager, surfaces only, uploads, bind flags) is tested against the simulated
  asynchronous encoder only (`GpuPathPipelineTests`), and with the software encoder end to end.

## WebRTC viewers on slow networks

A stream has one encoder, whose frames go to the recording and to every WebRTC viewer as they are.
Congestion control (off with `--no-congestion-control`) changes only what each viewer is sent,
never that encoder, its settings or what the recording gets:

```
capture thread ─► H.264 queue ─► H.264 thread: convert to NV12 ─┬─► the stream's encoder ─┬─► MP4
  (redactions,                                                  │                         └─► WebRTC viewers that take it
   PAUSED card)                                                 └─► live encoder (while a viewer needs it): its own thread,
                                                                    scaled NV12 → H.264 at a lower bit rate ──► the other viewers
each viewer's WebRTC session:
  browser's RTCP receiver reports ─► CongestionController ─► estimate ─► VideoPacer rate, TrackSwitch wanted
  frames of either encoder ─► TrackSwitch (one encoder per track, switching at key frames) ─► VideoPacer ─► pacing thread ─► RTP
```

- **The estimate** (`CongestionController`, one per viewer's session in `WebRtcPeer`) comes from
  what the browser sends back about the video: each RTCP receiver report's share of packets lost
  and the round trip (from the LSR and DLSR of the report, RFC 3550 6.4.1); a report about several
  of the viewer's tracks counts once, with the worst loss among them. More than 10% lost in
  two reports in a row cuts the estimate by half the lesser share of the two, a round trip far
  above the lowest of the last 30 seconds in two reports in a row cuts it by 15% (each at most once
  a round trip and 300 ms); one such report alone only stops it growing, since a report can cover
  a handful of packets and a busy PC looks like a slow link for a moment. Under 2% lost with the
  round trip not rising, it grows by 8% a second. A viewer on this PC (`HttpRequests.FromThisPc`:
  loopback, or the address it connected to) gets no congestion control at all
  (`CongestionSettings.For`), unless `ThisPcToo`, which tests and `--test-rtcp-loss` set. It
  stays between 150 kbit/s and the ceiling: the bit rates of the streams the viewer is sent, and
  64 kbit/s for the sound. Each stream's share of it is in proportion to its bit rate.
  Neither REMB nor transport-wide congestion control feedback (TWCC) is used. SIPSorcery 10.0.17
  parses both, but sends no transport-wide sequence numbers (its offer lists `transport-cc` without
  the header extension), so TWCC never comes. Browsers do send REMB when the offer asks for it
  (`goog-remb`), but their REMB follows what they receive: it starts near 300 kbit/s and sinks to
  the little a still screen is sent, and only a sender that probes for more can use it. Taken as a
  cap, even only when below what was sent, it brought viewers on the same PC down to the floor.
- **Pacing** (`VideoPacer`): each frame is packetized when it comes, and its packets queued; a
  thread of the session's own sends them at 1.5 times the estimate (less the sound), at most 10 ms'
  worth at a time. A frame that would wait more than 500 ms behind those queued is dropped, with
  what its track has waiting, and the track waits for a key frame (`TrackSwitch.WaitingForKeyFrame`,
  as after a pause), which is asked for: of a live encoder at most every half second, of the
  stream's own encoder at most every two seconds, as each costs the recording a key frame. A key
  frame is never dropped, and takes the place of what its track has waiting.
- **Key frames a browser asks for**: the offer asks each browser to send PLI and FIR when it has
  lost a picture (`a=rtcp-fb:<pt> nack pli` and `ccm fir` for each video format, which SIPSorcery
  cannot be told to offer, so `WebRtcPeer.WithKeyFrameRequests` adds them to its offer). Without
  them a browser that lost a packet showed a broken or frozen picture until the stream's next key
  frame, up to `--gop` later. Generic `nack` (send that packet again) is not offered: nothing here
  keeps packets to send twice. A request goes to the encoder the track carries, with congestion
  control or without, and as often as the limits above allow: the recording's at most every two
  seconds, a live or VP8 encoder every half second. The limits hold for each stream's encoders
  whatever the number of viewers asking (`ViewerKeyFrames`), not only for each viewer: six viewers
  on poor networks would otherwise put three key frames a second into the recording. The viewer
  page's Video panel counts them (Key frames asked).
- **The live encoder** (`LiveEncoder`, a `SecondaryEncoder` as the VP8 encoder is, through
  `VideoPipeline.SetLiveTarget`): when the estimate of
  a viewer falls below 85% of its ceiling, its session wants the reduced streams
  (`WebRtcPeer.LiveTargets`). The capture session's update thread asks the server about once a
  second for the lowest share any such viewer has of each stream (`StreamServer.LiveTargets`), and
  starts or retunes that stream's live encoder, up to `--max-live-encoders` streams. It is fed the
  NV12 picture the stream's own encoder gets, in a sample of its own around the same buffer, by the
  H.264 thread, which never waits for it: one picture waits at most, and the rest are dropped. So
  it has exactly the redactions and the PAUSED card the recording has (`StreamPrivacy` paints them
  on the capture thread, before the H.264 queue). It encodes at the bit rate asked for, at half
  the width and height (or a quarter) when that gives fewer than 0.035 bits a pixel a frame, then
  at half the frame rate (`LiveEncoding`); it takes a new bit rate at most every two seconds down
  and every five seconds up, and only a change of a fifth or more, each with a new encoder (and so a
  key frame). It chooses its encoder as the stream's does (`H264EncoderSlot`: hardware if one
  works, else software, with the same fallback); if it fails, it says so once, and its viewers stay
  on the stream as it is, paced. It stops ten seconds after no viewer wants it.
- **Switching** (`TrackSwitch`): a viewer's track keeps its SSRC and payload type, and carries the
  frames of one encoder at a time: it goes over to the other at a key frame of it, whose SPS and
  PPS (`ParameterSets` puts them in every key frame) start the browser's decoder afresh at the
  other size. Its RTP time is the capture time, as before, but never goes back: a live encoder's
  first frames can be a frame behind the stream's own. Back to the full stream takes the estimate
  at 95% of the ceiling for at least 10 seconds after the switch, twice that each time the full
  stream proved too much again within 30 seconds (up to a minute). A track whose live encoder
  no longer runs (stopped, or failed) goes back to the full stream at its next key frame; one
  whose live encoder only pauses (while a new one is set up for another bit rate) stays, unless
  nothing comes of it for ten seconds.
- **What it says**: each viewer's state has `webRtc` (see [protocol.md](protocol.md)), which the
  page shows in its Video panel; the log says when a track is switched, each way; `/metrics` has
  `capture_live_encoder` for each stream, and `--stats` says when a stream has one.

## VP8 for viewers (`--video-mode vp8`)

A viewer in VP8 mode (the capture client's `--video-mode vp8`, or its own choice: `?video=vp8`,
the select's `video`, or the page's automatic choice for a browser that cannot play H.264) gets a
WebRTC session like an H.264 viewer's, with VP8 in place of H.264. The recording is H.264
whatever viewers get, and VP8 never touches its encoder:

```
capture thread ─► H.264 queue ─► H.264 thread: convert to NV12 ─┬─► the stream's H.264 encoder (only while H.264 is wanted) ─► MP4, H.264 viewers
  (redactions,                                                  ├─► live encoder (H.264 viewers on slow networks)
   PAUSED card)                                                 └─► VP8 encoder (while a VP8 viewer watches): its own thread,
                                                                    [read back] → [scale] → I420 (BT.601) → libvpx ──► VP8 viewers
each VP8 viewer's session: frames ─► TrackSwitch (key frames only) ─► Vp8Packetizer ─► VideoPacer ─► RTP
```

- **libvpx** (`Interop/Vpx.cs`, `Vp8Encoder`): libvpx 1.17.0, VP8 only, 64-bit, built with
  Visual C++ by `native/libvpx/build.ps1` (vcpkg at a fixed commit, its recipe made 1.17.0 and VP8
  only, as a static library with the C runtime inside (/MT), then linked into vpx.dll with
  libvpx's own export lists, so that it imports from KERNEL32.dll alone) and kept in the
  repository, `native/libvpx/x64`, with its licence and patent grant, which go beside the program.
  It is called directly. The structs are declared for libvpx 1.17 on 64-bit Windows (a C `long` is
  32 bits), with only the fields used named; a test checks them, and the constants, against what
  `native/libvpx/layout.c` printed from the same headers when the library was built
  (`Vp8EncoderTests`). Whether the library loads (only a missing or broken file stops it) is
  looked at once (`Vp8Support`); without it the state's `video.modes` leaves `vp8` out,
  `--video-mode vp8` stops the capture client at startup, and a request for VP8 is refused saying
  why.
- **Settings**: real time (`VPX_DL_REALTIME`, no look-ahead), a fixed speed of 12
  (`VP8E_SET_CPUUSED` -12: a positive value lets libvpx change speed to fit a share of each
  frame's time instead), constant bit rate with WebRTC's buffer (500/600/1000 ms, undershoot 100%,
  overshoot 15%), quantizer 2-56, key frames at most nine times a frame's share of the bit rate
  (`VP8E_SET_MAX_INTRA_BITRATE_PCT`), screen content (`VP8E_SET_SCREEN_CONTENT_MODE` 1 and a
  static threshold of 100, WebRTC's for screen sharing), no noise reduction, error resilient, and a
  key frame at least as often as the stream's own (`--gop`). No picture is left out to keep to
  the rate (`rc_dropframe_thresh` 0): on a scrolling page, leaving pictures out made the motion
  between those encoded larger than VP8's real-time search looks for, so that each cost as much as
  a key frame and the stream fell to two pictures a second; the quality drops instead. Two threads
  up to 2560×1440 and four above (one below 640×480), never more than half the processors: two
  take half the time of one, four little less than two for more CPU time in all and a slightly
  worse picture. Measured with a synthetic busy screen (a page of text scrolling 6 pixels a frame
  and a moving picture in a corner) at the stream's default bit rate, on the development PC
  (Ryzen 7 3700X), libvpx alone (1.9 and 1.17 alike, to within a few percent): at speed 12 on
  two threads a 1920×1080 picture takes about 14 ms
  of CPU (8 ms of time), a 2560×1440 one about 26 ms (15 ms). Speed 8 costs a few percent more
  for much the same picture (PSNR within half a dB); speed 16 a tenth less, and loses up to
  0.6 dB, on text. One thread takes 25 ms of the 33 a frame has at 2560×1440; four take 11 ms
  against two's 15, for a sixth more CPU time and a picture 1-2 dB worse. In the pipeline, the
  VP8 encoder costs about 45% of a core at 1920×1080 and 80% at 2560×1440, 30 fps (Release build;
  the software H.264 encoder on the same pictures 65% and 85%; capturing and converting them, which
  the stream does for any viewer, 45% and 85%). On a busy screen it overshoots the bit rate by about
  a tenth.
- **Threads starved on a busy PC fall back to one, until it is calm** (`Vp8ThreadWatch`,
  `Vp8ThreadHold`). libvpx's VP8 threads each take rows of the picture and wait for the row above
  by yielding (`Sleep(0)`) until it is done, so when other programs keep the processors busy, one
  thread that is not running holds up the others.
  With 24 busy processes on the 8 processors of the development PC, a 1920×1080 picture took 150
  to 450 ms on two threads instead of 10 (2 to 7 frames a second, at up to twice the bit rate),
  while the calling thread used under 25 ms of CPU; on one thread it kept 25 to 30 frames a second
  at the right bit rate. So the stream's VP8 encoder times each frame against its own thread's CPU
  time: after two 2-second windows in a row in which encoding took longer than a frame lasts and
  more than three times that CPU time, it goes on with one thread (a new encoder, so a key frame),
  and logs that. On a quiet PC the calling thread's time is most of the encoding's, and it never
  happens. After 30 seconds on one thread it looks every 5 seconds at how much of the processors'
  time other programs took (`OtherProgramsLoad`: `GetSystemTimes` less idle and less this
  process's own), and once that is under half, goes back to its usual threads (a new encoder
  again) and logs that. Starved again within a minute of going back, it stays on one twice as
  long the next time, up to 10 minutes: a PC that is busy on and off costs a key frame and a few
  slow seconds now and then. Those measurements were at normal priority. Above it (the default,
  see [Above normal priority](#from-the-screens-and-devices-to-the-files-and-the-viewers)), with
  the same load, a 4096×1316 stream's VP8 kept 8 frames a second on its 4 threads, and never fell
  back (14 on a quiet PC; at normal priority 1, even on one thread). So the fallback is mostly for
  when capture runs at normal priority, or other programs run above it too.
- **One VP8 encoder per stream** (`Vp8LiveEncoder`, through `VideoPipeline.SetVp8Target`), for all
  its VP8 viewers. The capture session's update thread asks the server about once a second
  (`StreamServer.Vp8Targets`) which streams VP8 viewers receive and the lowest bit rate any of them
  takes of each (`WebRtcPeer.Vp8TargetBps`: its share of the viewer's estimate, capped by the
  stream's own bit rate; the stream's own for a viewer without congestion control), starts the
  stream's VP8 encoder, and tells the pipeline's demand that VP8 is wanted. It stops ten seconds
  after no VP8 viewer watches; the log says when it starts and stops. A stream whose VP8 encoder
  failed gets no other (`VideoPipeline.Vp8Failed`): it is not captured for VP8 viewers any more,
  and their state gives the stream a `problem` saying so (`StreamServer.Vp8FailedProblem`; others
  are not told, their pictures being fine). While only VP8 viewers want
  a stream (no recording, no H.264 viewer), the H.264 thread converts its pictures for the VP8
  encoder and encodes no H.264. The H.264 thread hands each converted picture (the same NV12 as
  the stream's own encoder, so the same redactions and PAUSED card) to it in a sample of its own,
  never waiting: one waits at most, and the rest are dropped and counted. On its own thread it
  reads a GPU-path surface back, scales the picture down when its bit rate calls for it
  (`LiveEncoding.Choose`: half the size, a quarter, then fewer frames; the video processor scales
  and converts to BT.601 in one pass), and converts NV12 to I420 (`Nv12ToI420`). VP8 cannot say
  which colour matrix it is in, and browsers show it as BT.601, so a stream that is BT.709 (from
  720 lines up) is converted on the way, eight colour pairs at a time with SSSE3 (under a
  millisecond at 2560×1440). Its bit rate follows its target by the live encoder's rule
  (`LiveBitrate`: at most every two seconds down and five up, a change of a fifth or more); a new
  bit rate is set on the encoder running (`vpx_codec_enc_config_set`), without a key frame; a new
  size or frame rate takes a new encoder. The thread count and size of a running libvpx encoder are
  never changed, the least tried of what libvpx does (CVE-2023-5217 was there, fixed in 1.13.1). It is not a second,
  reduced encoder: there is one VP8 encoding of a stream, and H.264's `TrackSwitch` switching does
  not apply to VP8 tracks.
- **Key frames**: a VP8 viewer's PLI or FIR, a new VP8 viewer, a frame its pacer drops, and a
  selection or streaming that starts again ask the VP8 encoder for one (`EncodedStream.RequestVp8KeyFrame`),
  at most every half second for a track, as of a live encoder; never the recording's encoder.
- **RTP** (`Vp8Packetizer`, RFC 7741): a four-byte descriptor on each packet (X; S on a frame's
  first packet; partition index 0 throughout, which the RFC allows; I with a 15-bit picture ID that
  goes up by one for each frame of a track), the frame cut at 1,200 bytes a packet, the marker on
  its last. SIPSorcery's own VP8 sending (`SendVideo`) would packetize too, but sends at once with
  RTP times of its own; these payloads go through the pacer as H.264's do. The SDP offers VP8 only
  in a VP8 session, and H.264 only in an H.264 one; each track's payload type is the one the
  browser agreed to. A viewer whose mode changes from one to the other gets a new session.
- **What it says**: a VP8 viewer's `webRtc` entries have `codec` `vp8`, and `reduced` while the
  VP8 encoder's bit rate is below the stream's own; the page's tiles say VP8 and its Video panel
  shows the browser's codec; `/metrics` has `capture_vp8_encoder` for each stream, and `--stats`
  says when a stream has one.

## The recordings' files

The fragmented MP4 files (`--container fmp4`, the default) are written by the program itself, box
by box (`src/Capture/Output/FragmentedMp4Writer.cs`, laid out by `FragmentedMp4Layout.cs`): Media
Foundation's fragmented writer put key frames part way through fragments and gave them no start
time, and Windows' own players then played the frames after such a key frame late, out of step with
the sound. The usual layout (`--container mp4`) is written by Media Foundation's sink writer
(`Mp4FileWriter.cs`). What the files hold, and what is left of them after a crash, is under
[Recording](../README.md#recording) in the README.

The fragmented writer hands its bytes to an `IRecordingSink` (`RecordingSink.cs`): it adds bytes
at the end as it goes, then, when the file is finished, patches the lengths into the header, and
finishes. `PlainFileSink` writes to the file as it is. `EncryptedFileSink` (with `--encrypt-to`)
never writes anything twice: each piece is a record of an encrypted file (`EncryptedFile.cs`),
the patches are kept, and finishing writes them as the file's last record, which decrypting
applies. An encrypted file:

```
header   "CAPENC", version 1
         SHA-256 thumbprint of the certificate (32 bytes): how capture --decrypt finds the key
         key wrap 1 (RSA-OAEP with SHA-256), the wrapped key's length (2 bytes) and the wrapped key:
           a random AES-256 key made for this file alone
         nonce prefix (7 random bytes)
records  length of the plaintext (4 bytes, big-endian, at most 1 MiB)
         type: 1 data, 2 patches (only ever the last); 0x80 added on the last record
         AES-256-GCM ciphertext, then its 16-byte tag
           nonce: prefix, the record's number from 0 (4 bytes), 1 on the last record or else 0
           associated data: SHA-256 of the header, the type byte, the length
patches  how many (4 bytes), then each one's offset (8 bytes), length (4) and bytes
```

So no nonce is used twice under a key; a record cannot be changed, moved, retyped or put under
another file's header without failing to authenticate; and a file cut short (the program killed,
the power cut) lacks its last record and decrypts as unfinished, up to the last record that
authenticates. Decrypting takes a record that fails as such an end, not as damage, when it is the
last in the file or only zeros follow it (a power cut leaves what Windows had not written to the
disk as zeros), or when its length runs past the end of the file: none of these gives someone who
changes the file more than cutting it short would. The event log (`RecordingJournal.cs`) is
written whole at each change, so with encryption each write is a whole encrypted file of its own,
with a new key: one data record, which is also the last. The capture PC has only the
certificate's public key (`EncryptionRecipient.cs`), so it cannot read either; `--copy-to` tells
whether a file an earlier run left was finished from the types of its records alone
(`EncryptedFile.IsComplete`). `capture --decrypt` (`DecryptCommand.cs`) needs nothing of Media
Foundation or the rest of the capture client.

## Moving the recordings off the PC

`--copy-to` is two parts. `RecordingOffload.cs` decides everything that does not depend on the
destination: it queues each file the recorder finishes, and at startup those an earlier run
finished and left; it works on a thread of its own, holds the files back while the destination
cannot be reached and tries them again after a growing wait (`Backoff`), chooses each file's name
there (its own, or `name (2).mp4` when a different file has it), logs, reports its state to
`/health` and `/metrics`, and deletes the local files only once the copy has been checked.
Everything about the destination is behind `IRecordingStore` (`Output/Storage/`), one class for
each kind:

```
IRecordingStore
  Description, Kind     where the files go and what kind of place it is, for the log and /health;
                        never a password, key or SAS
  Where(name)           an object's full path or address, for the log and GET /recordings
  Check, Reach          whether it can be written to now (at startup), or reached (before each round)
  Find(name)            an object's size, and the SHA-256 kept with it (null for a folder)
  Sha256Of(name)        a folder's way to tell: read the file back
  ReadLog(name)         a small object, an event log, for the checks below
  Store(name, file)     a new object, never over one there: Stored, or NameTaken
  StoreLog(name, bytes) an event log beside it, replacing one of its name

FileSystemStore   a folder or a share (--copy-user: WNetAddConnection2 through IShareConnector)
S3Store           Amazon S3 and S3-compatible storage (AWSSDK.S3)
AzureBlobStore    Azure Blob Storage (Azure.Storage.Blobs)
GcsStore          Google Cloud Storage (Google.Cloud.Storage.V1)
```

A store reads the local file through `VerifyingFileStream`, which works out the file's SHA-256 as
it is read and checks it against the one expected (from the event log; for an encrypted file,
worked out from the file first) before it hands over the file's last bytes: an upload of anything
else is never completed, and the store throws `LocalFileChangedException`. Each store then has the
destination confirm the copy as it can (a folder's copy is read back; the cloud services check a
checksum of each request), and makes the object only with its service's create-only condition
(`If-None-Match: *`, `ifGenerationMatch=0`, a rename that does not overwrite), so that a name
another file took meanwhile is answered `NameTaken` rather than replaced. The cloud stores keep the
SHA-256 as the object's metadata `sha256`, from which `Find` tells that a file an interrupted run
stored is there already. Every failure at the destination is a `StoreException`, whose message has
been through `StoreErrors.Redact` (no query strings, no values named like secrets, none of the
credentials the store was given). Each call takes the offload's cancellation token, which stopping
cancels once its wait (10 seconds) is up.

`--copy-to`'s value is read into a `StoreAddress` (`FolderAddress`, `S3Address`,
`AzureBlobAddress`, `GcsAddress`) when the options are read, and `RecordingStores.Create` makes the
store at startup with the credentials the environment gives; a mistake in either stops the capture
client with exit code 2. Each SDK's types appear only in its own store class, and
`RecordingStores` makes each kind in a method of its own, so that a capture client copying to a
folder or a share never loads an SDK.

## Viewers through a SIP server (`--sip`)

`SipEndpoint` (owned by `StreamServer`, started and disposed with it) is a SIPSorcery user agent:
it registers with the SIP server (`SIPRegistrationUserAgent`, every 120 s, retrying while the server
cannot be reached) over one TCP connection, which the server sends calls back on, so NAT or Docker
in between does not stop them. Over TLS the connection is a `SIPTLSChannel` that takes none of its
own, and `SipServerTrust` checks the server's certificate before anything is sent: Windows' verdict, or with
`--sip-ca` a chain to that file's authorities alone (`X509ChainTrustMode.CustomRootTrust`), and always the
name and the dates. A call whose offer has a WebRTC data channel is a viewer page's. It
is checked as a WebSocket is (`StreamServer.Admit`: the token from `X-Capture-Token`) before it is
answered, and refused with a SIP status that carries the reason. With `--sip-trust` (`SipAccount.TrustsServer`) a call without that header is `ClientIdentity.SipServer`, watch-only, which `StreamServer.Open` takes in place of a token's identity; and `OnRequest` refuses (403) an INVITE or OPTIONS that is not from the server (`SipEndpoint.IsServer`: its address, resolved if a name, its port and the transport registered on, which over TCP is the registration's own connection), since that would skip the server's checks. Then `SipViewerCall` answers it
with an `RTCPeerConnection` of its own, through a `SIPUserAgent` for that call.

The data channel the page opens becomes an `IViewerSocket` (`DataChannelViewerSocket`), which
`StreamServer.Open` makes a viewer exactly as it does a WebSocket: the query values come from
`X-Capture-Query`, its address is where ICE settled on the page's side, and it counts as on this PC
when that address is one of this PC's. So nothing past the socket knows the difference: the media
sessions are offered, answered and given candidates over the channel, and run as separate WebRTC
sessions as they do for any viewer. Ending is one step whichever side starts it
(`SipViewerCall.End`, once): a BYE from the page, the channel or the connection closing, or the
viewer let go (whose socket's `Disconnect` ends the call) closes the viewer, hangs up and closes the
connection.

A call that offers plain RTP sound (`RTP/AVP`) instead is a phone's, as FreeSWITCH bridges one:
`SipPhoneCall` answers it with a SIPSorcery `RTPSession` (no ICE, no DTLS; `SipMedia.Session`, which over
TLS makes one with SRTP, its keys in the SDP, and `SipMedia.OffersSound` then takes only `RTP/SAVP`), with the viewers' audio
formats and, if the offer takes H.264, one H.264 track. Once answered it is one of the server's
clients (`StreamServer.AddPhone`), counted among the viewers. Its stream counts as wanted in H.264
(`WantsH264`), so the stream is captured. Its live encoder is set to `SipPhoneCall.VideoBitrateBps`
(`LiveTargets`, with or without congestion control), which `LiveEncoding.Choose` makes smaller to
suit. `SendVideo` gives it that encoder's frames, from a key frame on, packetized as for WebRTC
(`H264Packetizer`), and `SendAudio` gives it the sound in the codec it agreed on, from the same
Opus or G.711 the WebRTC viewers get. A PLI or FIR from the phone asks the live encoder for a key
frame, through the same limit as viewers' (`StreamServer.RequestKeyFrame`).

Over TLS, the server is taken to be on the internet, with a router in between, and to relay the media. Both
have to see a packet come out before they send any in: the router lets nothing else in, and rtpengine
guesses the port until then. So a medium this end sends nothing on (the video of a call without a camera, an
announcement before the answer) would never come. `SipKeepAlive`, one for each call's session, sends
something the far end ignores on each medium as the media start, every second for five seconds since
the first packets of an answered call overtake its `200`, and then on any medium idle for 15 seconds. It
goes by the session's count of packets sent, under the call's send lock, and ends with the session. A call
on plain RTP has none.

Each call is named for the person at the capture PC before it is answered
(`SipEndpoint.ViewerName`, `ViewerNames.ForCall` in `Watchers.cs`): with `--sip-trust`, by the
server's `X-Capture-Viewer` header, percent-decoded strictly (only what `encodeURIComponent`
leaves, a `%` with two hex digits, strict UTF-8) and only when there is exactly one; otherwise by
the From address's user, or "Someone". `ViewerNames.Clean` makes every name one line of plain text
(control characters become spaces, format characters such as U+202E go) of at most 100 UTF-16
units, cut between text elements. A viewer page's name reaches its `ViewerConnection` as the data
channel socket's `CallerName`; a phone's is `SipPhoneCall.CallerName`. A person's name from the
people file, when the call gave their token, comes first (`WatcherName`).

`StreamServer.Watchers` lists who is being sent media (as `ViewerCount` counts them: viewers whose
`ReceivesAnything`, and phones while streaming), each a `Watcher` with a name, a kind (browser or
phone) and the number the client was given when it came (`_joined`, kept as the value in
`_connections` and `_phones`), in that order. The session's update thread puts the list in
`PresenceState`, whose equality compares the lists' contents, so the tray icon is told only of a
change. `ConsolePresence.Title` and `TrayView` (the tooltip, fitted to 127 characters by cutting the
names; a greyed menu line for each viewer; `NoticeFor`, a notification for each viewer whose number
is higher than the last one announced) turn it into words. Because a viewer keeps its number while
it stops being sent media (a pause, a new WebRTC session), it is announced only once. Someone who
watches in several windows of a browser (the page's pop-outs, each a connection of its own) is one
watcher: the session lists `Watcher.OnePerPerson(server.Watchers)` (browsers by the same name are
one, except those that talk back, each with its own Mute), and `NoticeFor` is given who was
watching at the tray's last look (`watchingBefore`), so that a second window of someone already
there, or the window left when the first closes, is not announced.

The page's side, `sip-socket.js`, is a `SipSocket` that looks like a WebSocket (`readyState`,
`onopen`, `onmessage`, `onclose`, `send`, `close`). It speaks just enough SIP over WebSocket to
call: the INVITE with its offer, once its candidates are gathered; the ACK along the route the
answer recorded; BYE and CANCEL; and answers to the server's BYE and OPTIONS. `connection.js` makes
one instead of a WebSocket for an address with `?call=`. Its connection, and those of the media
sessions (`webrtc.js`), get the relay (TURN) named after the `#` of the page's address, if any, from
`relay.js`. The capture client has no part in a relay but to say where it is: `SipViewerCall` waits
for its address from `--stun` before it answers (`StunPatience`), since an answer has no second part.

## Talking back

Callers who talk back (a viewer page that sends its camera and microphone, and every phone) are
`TalkBackCallers` (`TalkBack/`), owned by the session and given to `StreamServer` as its
`TalkBack`. Each client gets a `CallerFeed` as it is let in (`StreamServer.Open`, `AddPhone`), by
the same number as its `Watcher`, and gives it up as it leaves. A feed decodes what comes:

- sound, on the network thread it comes on, with `CallerAudioDecoder`: Opus (Concentus), G.711
  mu-law and A-law, and G.722 (SIPSorcery's codecs), all made 48 kHz mono (8 and 16 kHz by
  straight lines between samples);
- video, on a thread of its own per caller fed by a short queue (a full queue is emptied and a key
  frame asked for): VP8 with libvpx's decoder (`Vp8Decoder`), H.264 with Media Foundation's
  (`H264Decoder`, low latency), each picture made BGRA (`YuvToBgra`, BT.601). A frame that cannot
  be decoded asks the sender for a key frame (`KeyFrameWanted`: a PLI from the `WebRtcPeer` or
  `SipPhoneCall`, at most every 500 ms).

What a feed decodes goes to an `ITalkBackOutput`, and nowhere else: never to the recorder, the
mixer or another client. The session's is `CallerOutput`: `CallerSpeakers` adds the callers' sound
together (`CallerMix`: 40 ms is waited for before a caller is heard, and over 200 ms waiting is
cut) and plays it through WASAPI on the playback device `Playback` names, opened while there is
sound and closed 5 s after (and at once when the device changes, for the next sound to open the
new one); `CallerWindows` shows each caller's newest picture in a Win32 window of its own on a
thread of its own (`StretchDIBits`, letterboxed), each window `WDA_EXCLUDEFROMCAPTURE` so that no
screen capture has it. Calls to the output only queue work, never wait for it, and a feed makes
them under its own lock, so that showing and closing a window reach it in the order they
happened.

Callers' sound is kept out of the recording by where it is played, not by what is mixed:

- The audio supervisor resolves the default playback device's entry as `WithoutOwnSound` while no
  playback device is named by its ID in the selection. `SystemEndpoints` then records it through
  Windows' process loopback (`ProcessLoopback`: `ActivateAudioInterfaceAsync` on
  `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK`, excluding this process's tree, Windows 10 21H1 or
  later), in 48 kHz stereo 16-bit PCM that Windows converts to, read when its event is set
  (`LoopbackSource`). Such a stream is not of one device, and probably holds every device's sound,
  so while a playback device is named, every playback entry is an ordinary loopback stream
  instead, so that nothing is recorded twice. A device's slot is keyed by how it is recorded, so a
  change of rule reopens it. Where process loopback cannot be opened (an older Windows), the
  device is recorded as an ordinary loopback stream after all, and its source says so
  (`LeavesOutOwnSound` false).
- `PlaybackRecordedWithOwnSound` names the playback devices of the selection recorded with all
  they play, whether or not anything is being recorded now. Each update, the session chooses
  where callers are heard from it and the devices listed for the state (`CallerPlayback.Choose`):
  Windows' default first, then the others listed, the first that is not recorded; if all are, the
  default anyway, `Recorded`. Then `CallerOutput` logs a warning, and the warning (`Warning`) is in
  every caller's window as a red band across the bottom (`CallerWindows.Notice`), in the tray
  icon's menu and notification while someone is heard (`PresenceState.CallersRecorded`), and in
  the state as `talkBack.recordedOn`, which the viewer page shows whoever talks back.

A feed counts as talking back while sound or video has come in the last 3 s (`TalkBackState`);
each start gets a new number, larger than any before, which `TrayView.NoticeFor` announces once.
The person at the PC mutes a caller (`Mute`: their sound is dropped as it comes) or closes their
window (`HideVideo`: it stays closed until `ShowVideo`, or until they stop and start again) from
the tray icon's menu or the window's own; `Tick`, on the session's update thread, closes the
windows of callers whose video stopped.

A viewer page asks with `select`'s `talkBack`. `ViewerConnection.HandleSelect` restarts its WebRTC
session when that changes (and stops its feed when it ends), and `WebRtcPeer` makes the audio
section `SendRecv` (or `RecvOnly`) and adds a `RecvOnly` video section, VP8 then H.264, after the
streams', which is in no `sources`. Its `OnRtpPacketReceivedByIndex` gives the sound to the feed by
payload type (Opus, PCMU), and `OnVideoFrameReceivedByIndex` the camera's frames as SIPSorcery
puts them together. A phone's call (`SipPhoneCall`) is answered `SendRecv` with the phone formats
(`WebRtcAudio.PhoneFormats`: Opus, PCMU, PCMA, G.722; the capture client sends in whichever the
call agreed, G.722 through `G722StreamEncoder`), and its video section `RecvOnly` when there is no
stream to send. On the page, `talk-back.js` has the rules (which sections take what, what to ask
the browser for) and `talk-back-panel.js` the panel; `acceptOffer` calls `attachTalkBack` between
`setRemoteDescription` and `createAnswer`, which sets the sections' directions and
`replaceTrack`s the microphone and camera onto them.

## The phone (R37)

The SIP account is a phone too (`Phone/`). `SipEndpoint` makes a `PhoneLine` as it is made, and
attaches it to the server (`StreamServer.AttachPhone`); with `--sip-trust`, `OnInvite` hands it an
INVITE from the server that is not a viewer page's (no data channel), has no token and no
`X-Capture-Watch` header (`PhoneLine.Ring`). Each call is a `PhoneCall`: a SIPSorcery
`SIPUserAgent` and `RTPSession` of its own (from `SipMedia.Session`, as above; G.722, PCMU, PCMA, Opus and telephone-event; H.264 at
payload type 96), both ways. An incoming one is accepted (`AcceptCall`) and rings (`180`); one
placed (`PhoneLine.Dial`, `DialString.Clean`) goes to `sip:<dialed>@<server>` with a
`SIPCallDescriptor` that carries the account's credentials, which SIPSorcery uses for a `401` or
`407`, over the transport the registration uses. `PhoneCallInfo` is each call's state, replaced as
a whole under the call's lock; `PhoneState` is the line's, for the window and the tray. At most two
calls (`MaxCalls`); a third, and any while Do not disturb is on, gets `486`.

The other side's sound and video go through a `TalkBackCallers` of the line's own (labelled
"Phone" in the log, by negative ids, never a viewer's) to `PhoneDevices.Output`: at the PC a
`PhoneOutput`, which plays on `CallerOutput`'s speakers (the same not-recorded device as callers
who talk back) and shows pictures in the `PhoneWindow`. The line's tones (ring, call waiting,
ringback: `PhoneTones`) play on its own thread, paced by a stopwatch, as `PhoneLine.ToneCaller`.
The ring is a warble of 784 and 988 Hz, at five times the level of the ringback (440 and 480 Hz): with the
same notes, as it once had, a call ringing here was taken for one ringing at the far end.
The microphone (`PhoneDevices.OpenMicrophone`; at the PC `PhoneMicrophone`, a
`RecordingDeviceSource` of the device chosen, or Windows' default communications device, read in
20 ms frames) is open while a call is answered; each frame goes to the call talked on, encoded by
`PhoneAudioEncoder`, or silence while muted. `PhoneLine.ChooseMicrophone` during a call opens the
new one before it lets go of the old. Each microphone counts its timestamps from its own start, so
`OnMicrophone` shifts the new one's to go on from the last frame sent by the time that has passed:
the RTP timestamps never jump. A microphone or camera that is chosen and cannot be used is
`PhoneState.DeviceProblem`, which the window shows (`PhoneView.DeviceNotice`).

A phone server may offer sound and video by the same payload number: each has its own port, so it
is allowed, and FreeSWITCH does it (Opus and H.264 both as 102). SIPSorcery sorts what comes by
`a=ssrc`, or without it by the number alone, sound first, and would play the video as sound.
`SipMedia.KeepApart` therefore takes a shared number out of the offer before it is answered: out of
the sound if that has another codec (or if it was only telephone events), else out of the video,
which is refused (port 0) if it has no other.

Video goes only to the call talked on (answered, held by neither side). `PhoneLine.UpdateSending`
chooses its stream (the screen chosen, else the first camera unless Camera off) and asks for a key
frame; `StreamServer.WantsH264` and `LiveTargets` include `PhoneLine.SourcesSent` whether or not
the server is streaming, so the stream is captured and its live encoder runs at
`SipPhoneCall.VideoBitrateBps`; `StreamServer.SendVideo` gives the line every frame before its
own streaming check. A call is not a viewer: it is not in `Watchers` or `ViewerCount`. The frames
sent are also raised as `VideoSent`, which the window's `PhonePreview` decodes for its corner.

When the call talked on wants the camera (no screen chosen, not Camera off) and none is on, the
line asks for one once (`UpdateCameraWanted`), through `PhoneDevices.Camera`, an `IPhoneCamera`:
at the PC the session's (`CaptureSession.PhoneCamera`), which takes the layout lock as a viewer's
change of cameras does and calls `CameraStreams.TurnOnForPhone`. That leaves any camera on as it
is; otherwise it switches the first on with the camera captured last (`_lastUsed`), else the first
named at the start, else the first connected, and remembers it as the phone's (`PhoneHasCamera`)
until a viewer changes the first camera. Publishing the new stream reaches the line through
`StreamServer.SetSources` (`PhoneLine.OnSourcesChanged`), which sends it. Once no call wants it,
`PhoneLine.Tick` switches the phone's camera off (`TurnOffForPhone`) after
`PhoneDevices.KeepCameraOpen` (`CameraTimings.KeepOpen`, 3 s), on `PhoneDevices.Time`. Both run on
the thread pool, one at a time (`SyncCamera`), and check again that they are still wanted.
`PhoneLine.ChooseCamera` (`CameraStreams.ChooseForPhone`) replaces the first camera that is on,
which stays the phone's if it was; with none on, it only becomes the one used last, and is switched
on at once if a call is going without video. A
camera that cannot be switched on is `PhoneState.CameraProblem`, which the window shows
(`PhoneView.CameraNotice`), as it does a camera on for the call (`CameraForCalls`).

`PhoneWindow` is Win32 on a thread of its own, like `CallerWindows`, left out of screen capture
(WDA_EXCLUDEFROMCAPTURE). Its buttons are Windows' own, so that the keyboard and screen readers work
them, but it draws them (BS_OWNERDRAW, `Paint.Button`), as it does the rest: see
[How it looks](#how-it-looks). It draws
`PhoneView`, which is pure (labels, which buttons can be pressed, a line per call), and does the
buttons' work on the thread pool. The cameras and microphones are listed there too, as that can take
a while, and then offered in a menu by the window's thread (`Offer`). It comes up for a call that rings, with a `CallCard`: a
window of the same thread's, over every other one (WS_EX_TOPMOST), which never takes the focus
(WS_EX_NOACTIVATE) and is left out of screen capture too. It opens on the screen of the window in the
foreground, goes when the call stops ringing, and is announced to screen readers
(EVENT_SYSTEM_ALERT). The tray's **Phone…** shows the window; **Do not disturb** is `PresenceState.Phone`, a checked menu item. **Call for help**, in
the window (across the panel, at the top) and in the tray's menu (`CaptureSession.CallForHelp`, which
shows the window first), is `PhoneLine.CallForHelp`: `Dial(PhoneLine.HelpLine)`, "0", which the
server sends to the group's help line. It holds a call that is up, as dialing would.

## How it looks

One file, `wwwroot/theme.css`, has every colour, font and size of type, for a dark mode and a light
one. It is a copy of the look of the phone system's admin UI, made by a tool in that project, so that
the two look alike: change it there and copy it again, not here. The viewer pages use it as a
stylesheet; `viewer.css` and `overview.css` have shapes and places only, and take every value from it
(`tests/web/theme.test.mjs`). `theme.js` runs before a page is drawn and sets its mode (`data-theme`).
Where the admin UI shows the viewer page in a frame, on its own site, both remember the mode under one
name, so the page follows the admin UI's switch and hides its own.

The program's own windows read the same file, as built into `capture.exe` (`Appearance/ThemeFile.cs`):
`Look` is one mode's values by what they are for (`Card`, `Accent`, `OnVideo`), `Look.Current` picks
the mode (`--theme`, or Windows' setting for programs), and with Windows' high contrast on the colours
are the system's. A value the file no longer has stops `LookTests`, not a call: they read them all.
`Fonts` makes a window's fonts at its DPI, the first installed of each list in the file; `Paint` draws
the parts (page, card, buttons, faces) with GDI, and GDI+ where edges are round or slanted; `Glyph` and
`Icons` have the pictures on buttons, as SVG paths. The windows ask for their look again when Windows
says its settings changed (WM_SETTINGCHANGE). `HotButton` follows the mouse, as a button that a program
draws is not told of it. Menus stay Windows' own.

## Who may connect

A client gives a token in the address it connects to (`?token=`). `ViewerAccess.IdentityOf` says
who that makes it (`ClientIdentity`): whoever has the shared token (`--token`) or the view-only
token (`--view-token`), or a person in the people file (`--people`, `PeopleList.cs`), with a name
and a role, view or control. The file holds only the SHA-256 of each person's token: a token given
is hashed, and the hash compared with every person's with `CryptographicOperations.FixedTimeEquals`,
whichever matches, as the shared tokens are compared. A connection keeps its identity
(`ViewerConnection.Identity`): the state it is sent says who it is (`you`) and whether it may
control (`remoteControl`), and its requests are carried out as coming from the person
(`RequestContext.Asking(from, person)`), which is how the recordings' event logs name them
(`RecordingEvent.From` and `Person`). `POST /control`, the downloads and `/health` work out the
identity for each request.

`PeopleFile.cs` reads the file again when it changes: a FileSystemWatcher says when it may have,
and its time and size are looked at every 10 seconds besides, since a watcher misses changes on a
network share; a burst of changes is read once, half a second after the last. A valid change
replaces the list, and the server (`StreamServer.OnPeopleChanged`) disconnects each client whose
person is gone or whose role went down, and gives the others their new name or role. A change
with a mistake in it is warned about once and changes nothing. `capture --new-token`
(`NewTokenCommand.cs`) makes a token the way the capture client makes up its own, and prints its
SHA-256 for the file.

## The viewer page

The viewer is one static page in `src/Capture/wwwroot`: HTML, CSS and a few JavaScript modules,
with no build step or dependencies, built into `capture.exe` so that the page always matches the
program. `viewer.js` puts the page together and starts it; each
other module holds one part (its header comment says which), and `protocol.js` has the messages.
The modules that need no page (`protocol.js`, `format.js`, `page.js`, `connection-status.js`,
`pending-requests.js`, `relay.js`, `stats.js`, `render-scheduler.js`, and the overview's `overview-list.js` and
`overview-status.js`) have tests of their own in `tests/web`. The same files hold the overview of
several PCs (`overview.html`, `overview.js`; see [the README](../README.md#overview-of-several-pcs)).
The page's lists of choices (pause reasons, redaction kinds and looks, layouts, video methods) are
filled at startup from `protocol.js`, which has each list of values once, beside the names of the
C# enums they come from.
