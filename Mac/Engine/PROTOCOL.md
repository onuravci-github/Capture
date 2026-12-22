# capture-helper: the protocol

`capture-helper` (one Swift file) records the screen and the sound for Capture on the Mac. The app starts it when it is first needed
and keeps it running. Client: `Mac/Engine.cs`. A stand-in that speaks the same protocol with generated pictures and sound, for tests on
any system: `Mac/FakeHelper.cs`.

- One JSON object per line, UTF-8. Requests on stdin, answers on stdout, free text for the log on stderr.
- Every request has `id` (a number) and `cmd`. The answer repeats `id` and has `ok`. If `ok` is false: `code` (for the app) and `message` (for the log).
- Requests are handled one after the other. Lines without `id` are events.
- When stdin closes, the helper cancels a running recording and ends.

| cmd | parameters | answer |
|---|---|---|
| `hello` | | `version` (1) |
| `permissions` | | `screen` (bool), `mic` (`granted`, `denied`, `ask`) |
| `askScreen` | | `screen`; macOS shows its own question the first time |
| `askMic` | | like `permissions`, after the user answered |
| `windows` | `pid` | `windows`: `id`, `app`, `title`, `x`, `y`, `w`, `h` (points); front window first, without the app's own |
| `mics` | | `mics`: `id`, `name` |
| `shot` | `dir`, `cursor`, `pid` | `images`: one per display: `display`, `file`, `width`, `height` (pixels), `x`, `y`, `w`, `h` (points) |
| `start` | see below | `width`, `height`, `mic`, `sys` (what is really recording), `hidden`, `delays` (as in `stop`, by kind), `warnings` (`what`, `code`, `message`) |
| `refresh` | | looks for the app's own windows again and hides them |
| `stop` | | `duration`, `video`, `width`, `height`, `fps`, `audio`: `kind` (`mic`, `sys`), `file`, `delay`, `seconds` |
| `cancel` | | |

Event: `{"event":"stopped","code":…,"message":…}`: macOS ended the capture (Stop Sharing in the menu bar, a display was unplugged). Code `encoder`: the video can't be written any more (full disk). The app then sends `stop`.

Event: `{"event":"slow","fps":…,"wanted":…}`: this Mac writes clearly fewer pictures than asked for (once per recording, measured over 2 s).

`start`: `source` (`all`, `display`, `area`, `window`, `audio`), `displays` (ids; empty = all), `rect` (`[x, y, w, h]`, points from the top left
of the display), `window` (id), `fps`, `kbps`, `cursor`, `mic`, `micId` (empty = default), `sys`, `dir` (existing folder for the files), `pid`.

- `pid` is the app's process: all of its windows and its own sound are left out of pictures and recordings.
- `hidden` false: the app had no window yet, so there was nothing to leave out. Send `refresh` after opening one.
- Coordinates are macOS' global points: origin at the top left of the main display.
- `shot` files are raw BGRA, `width * 4` bytes per row, sRGB. The app deletes them.
- The video is H.264 in a .mov with a constant frame rate (places can be missing on a slow Mac) and a key frame every second, at most 4096 pixels on a side and 4096 × 2304 pixels in all. The sound files are 16-bit PCM in .caf.
- The pictures are 420v (8 bit, video range) all the way from the screen to the encoder, also when several displays are put together. The file is marked as BT.709.
- `stop` also has `report`: `encoder`, `hardware`, `writeMs`, `writeMsWorst` (handing a picture over to AVAssetWriter), `busyTicks`,
  `busyMsWorst` (the encoder took no more pictures), `paintMs`, `paintMsWorst` (several displays in one picture, or a copy for the software encoder), `stallMs` (the longest
  time the writer itself did not run), `waitingMost`, `waitedMsWorst` (pictures waiting for the encoder), `finishMs` (writing the rest after the end),
  `newPerSecond` (different pictures in every second), `slots` = `written` + `skipped`, `repeated`, `longestGap` (slots), `origin` and per source `offered` = `shown` +
  `pushedOut` (the writer was late) + `passedOver` (more pictures than places in the video) + `left` (after the end), `firstTime`, `lastTime` (Mac clock, seconds).
- Pictures wait in memory (up to 5 s or 384 MB) while the encoder is busy, so a slow start costs nothing. `stop` writes the rest, which can take some seconds, 50 at most.
- A Mac that can't keep up leaves out every 2nd, 3rd… picture: those that are written are evenly spread and at their right time, and the length stays right.
- `source` `audio`: `width` and `height` are 0 and `stop` answers with `audio` only. `delays` in `start` has only the tracks whose first sound has arrived.
- `delay`: seconds from the first video frame to the start of the sound (negative: the sound started earlier).

Codes: `noScreenPermission`, `noMicPermission`, `noMic`, `noWindow`, `noDisplay`, `noFrames`, `noSource`, `encoder`, `timeout`, `busy`, `notRecording`, `unknown`, `failed`.
