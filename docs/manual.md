# Garden: the manual

How to set Garden up, every console command, everything a script can say, and
how the engine finds things on the screen, reads them and keeps its records.
What Garden is and what it looks like is on the [front page](../README.md).

## Setup

```powershell
./setup.ps1      # installs .NET 8, scrcpy, ffmpeg; sets env vars; downloads tessdata
cd src
dotnet run
```

### Quick start

Garden keeps the engine and your automation apart: the engine is this repo, and
everything specific to what you automate lives in one data folder
(`GARDEN_DATA`):

```
GARDEN_DATA/
  phone/                 the phone script: the lock screen, the home screen, opening an app
    phone.lua
    rois/                its ROI templates (.png) + roi_metadata.json
    actions/             its recorded touch actions (.json)
  watch/                 a script: one app's work
    watch.lua
    rois/
    actions/
  images/                the engine's own: screenshots, the video ring, OCR debug crops
```

A **script** is a folder holding a Lua file of its own name, and everything it
uses is inside that folder: adding the folder is the whole deployment, and a
folder can be handed to someone else as it is. The engine creates `rois/` and
`actions/` as you record. To try it:

1. Copy [`example/`](../example/) somewhere and answer `setup.ps1`'s
   `GARDEN_DATA` prompt with that copy.
2. Connect the phone and run `dotnet run` from `src`. Two windows open: the
   scrcpy mirror and the capture window.
3. Type `script use phone`. With the phone on its home screen, type
   `roi record home` and drag a box around something that is only there. Then
   `roi record watch`: a box around the icon of the app to automate, and a
   click on the icon.
4. Type `script use watch`. Open the app by hand, type `roi record target`,
   drag a box around something in it, then click the point inside it that
   should be tapped.
5. Type `bot start`. The bot goes to the home screen, opens the app, taps
   `target` whenever it is on screen for a minute, goes back to the home
   screen, and starts over.

From there, grow the scripts: more ROIs, more actions, and the bindings under
[Scripting](#scripting).

Offline harnesses run the live pipelines on saved images and exit, with no phone
or console (their debug output goes to a temp folder, never the live recorder):

```powershell
Garden.exe --ocr-read <png|dir> [lang]   # OCR each crop exactly as a read-area would
Garden.exe --find-all <script> <roi> <png|dir>   # every match of one of a script's ROIs per frame, with its reads
```

Environment variables:

- `GARDEN_DATA` — your data folder: the scripts, ROIs, actions (see
  [Quick start](#quick-start))
- `TESSDATA_PREFIX` — directory holding `tessdata/` (`jpn` and `eng` are used)
- `GARDEN_STATE_DIR` *(optional)* — where runtime state lives (each script's
  `<script>/state.json` and `<script>/log.txt`, the engine's `tasks.json` and `log.txt`). Unset, it is the data folder. Point it at a synced
  folder (e.g. OneDrive) to share bot state between machines — data is
  durable and versioned; state is mutable runtime memory.

A phone with USB debugging enabled and authorized must be connected
(`adb devices` should show `device`, not `unauthorized`).

### Auto-start at logon

`launch.bat` is the one thing a machine starts: it waits for the phone
(`adb wait-for-device`), runs `dotnet run` from `src` (rebuilds if the source
changed; `bot.autoStart` arms the bot), and relaunches 30s after a crash. A
typed `quit` ends it. To install, drop a shortcut to it (minimized) in
`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup`. The file is
CRLF + ASCII on purpose (`.gitattributes` pins `*.bat`): bare-LF lines make
`cmd` on a CP932 console eat leading characters.

### config.json

Optional, and yours: `config.json` in the repo root is git-ignored and copied
next to the executable when it exists. Without it every key takes its default.
To change one, copy `config.example.json` to `config.json` and edit:

```json
{
    "scale": 1.0,
    "windowPositions": { "topLeft": { "x": 50, "y": 50 }, "spacing": 50 },
    "ocr": { "lang": "jpn" },
    "bot": { "autoStart": false }
}
```

| Key | Default | Meaning |
|-----|---------|---------|
| `scale` | `1.0` | scrcpy window scale |
| `windowPositions` | none | where the scrcpy and capture windows are placed |
| `ocr.lang` | `jpn` | default Tesseract language for read-areas that don't name their own |
| `bot.autoStart` | `false` | arm the bot on launch, exactly as `bot start` would — leave `false` for a recording session |

## Interactive commands

Typed into the console while running. `roi`, `action` and `lua` apply to the
**working script**: the one chosen with `script use`, at first the first by
name.

| Command | Description |
|---------|-------------|
| `roi record <name>` | Record an ROI by dragging a box on the capture window |
| `roi record fixed <name>` | Record a fixed-location ROI (matched in place, no search — for small/ambiguous targets) |
| `roi stop` | Cancel ROI recording |
| `roi list` | List the working script's ROIs |
| `roi remove <name>` | Delete an ROI and its image |
| `roi rename <old> <new>` | Rename an ROI (image + metadata) |
| `roi fixed <name>` | Toggle an ROI's fixed-location flag |
| `roi clickpoint <name>` | Re-set the click point (then click the target) |
| `roi box <name>` | Re-draw the box (then drag); re-crops the template, keeps click point and read-areas |
| `roi threshold <name> <v\|off>` | Per-ROI detection threshold override |
| `roi tune <name>` | Sample the on-screen ROI ~3s and set its threshold to 3× the worst score (capped 0.05, floored at the global) |
| `roi readarea <name> add` | Add an OCR read-area (drag, then name it) |
| `roi readarea <name> remove <area>` | Remove a read-area |
| `ocr read <png\|dir> [lang]` | Run the live OCR pipeline on saved crops — verify a read-area offline against known values |
| `action record <name>` | Record a touch action: do it on the mirror window (linear clicks) |
| `action record path <name>` | The same, keeping the path of each drag (freehand path — required for swipes/gestures) |
| `action record [path] <name> from <time> to <time>` | The same from what was already done on the mirror window: the inputs the video ring kept from one time to the other (see [Video ring](#video-ring)) |
| `action reset` | Clear the current recording buffer |
| `action stop` | Stop recording and save |
| `action replay <name> [<x> <y>]` | Replay an action where it was recorded, or with its first touch at the place given (phone pixels) |
| `action replay touch <x> <y> <ms> <x> <y> [<ms> <x> <y> ...]` | A touch without a recording: down at the first place, at each next one after its time, up at the last |
| `action list` | List the working script's actions |
| `action remove <name>` | Delete an action |
| `image save <file.png>` | Save a screenshot of the current frame |
| `script` / `script use <name>` | List the scripts / choose the working script |
| `script new <name>` | Make a script: a folder with a starter file. It becomes the working script |
| `lua <code>` | Run Lua in the working script's live state (REPL; runs on the bot thread, between tasks) |
| `abort` | Cancel a running `lua` eval |
| `scan on` / `scan off` | Toggle the background detection scan / overlay (default off) |
| `bot start` / `bot stop` | Start/stop bot automation |
| `bot pause` / `bot resume` | Hold at the next relative wait -- mid-script, Lua stack intact -- and continue from that exact statement. Never lands mid-action or inside a `waitUntil` poll; absolute time (schedule, `os.time()`) keeps running |
| `tasks` | Show the tasks the scripts have issued: when each is due and how long it is expected to take |
| `help` | Show command help |
| `quit` | Exit |

### Without the mouse

Every `roi` command that waits for a drag or a click also takes the place as
numbers, in the phone's own pixels. Leave the numbers out and it waits for the
mouse; give them and it acts at once.

| With the mouse | With numbers |
|----------------|--------------|
| `roi record [fixed] <name>` | `roi record [fixed] <name> <x> <y> <w> <h>` |
| `roi box <name>` | `roi box <name> <x> <y> <w> <h>` |
| `roi clickpoint <name>` | `roi clickpoint <name> <x> <y>` |
| `roi readarea <name> add` | `roi readarea <name> add <area> <x> <y> <w> <h>` |

A box is cut from the screen as it is now. End the command with
`from <picture.png>` or `from <recording> frame <n>` to cut it from a saved
picture, or from one frame of a recording, instead: for example a segment of
the video ring, which holds the phone's screen exactly as the engine saw it. A
name that is not a full path is looked for in `GARDEN_DATA/images`, where
`image save` and the video ring put theirs.

An action is what a person does on the mirror window. Leave the time out and
`action record` takes it as it happens, until `action stop`; end the command
with `from <time> to <time>` and it takes what was done in that stretch from
the video ring's input log, at once. The same inputs make the same action
either way.

`action replay <name>` plays an action, and the numbers after the name are the
part of its path the action does not know itself, in the phone's own pixels. A
recording knows all of it: with no numbers it plays where it was recorded, and
with `<x> <y>` its first touch is at that place. `tap` knows only how long it
presses, so it needs its place: `action replay tap 540 1200`. `touch` knows
nothing, so its whole path is given, with the time in milliseconds from each
place to the next:

| | |
|---|---|
| `action replay touch 540 1200 800 540 1200` | a press of 0.8 s at one place |
| `action replay touch 540 1800 1500 540 800` | a drag up the screen in 1.5 s |
| `action replay touch 540 1800 1500 540 800 300 540 800` | the same, resting 0.3 s before the finger lifts |

A touch whose path leaves the screen is refused and nothing is sent.

### From another program

The console can also be reached through a named pipe on the same computer,
open only to the user who runs the engine. A line sent in is a command exactly
as if it had been typed, and is shown on the console; everything the engine
prints goes out to whoever is connected.

```
Garden.exe --say "roi list"
Garden.exe --say "roi tune some_button" 5
```

`--say` sends one line to the running engine and prints what its console says
for the next second, or for the number of seconds given. It never starts an
engine.

## Scripting

A script does not run a loop of its own. It **issues tasks** — pieces of phone
work — from a function called `tasks()`, and the engine decides which task gets
the phone. A task always runs to its own end: the engine never cuts one off.

```lua
local function checkIn()
    if roiVisible("some_button") then
        queueActionAt("tap", "some_button")   -- replay "tap" at the ROI's click point
        waitMs(1000)
    end
end

local function playRound()
    for look = 1, 30 do
        if roiVisible("some_icon") then
            queueAction("swipe")              -- replay "swipe" at its recorded position
        end
        waitMs(1000)
    end
end

function tasks()
    task { name = "check in",   at = lastDone("check in") + 24 * 3600, run = checkIn }
    task { name = "play round", run = playRound }
end
```

| Field | Meaning | If left out |
|-------|---------|-------------|
| `name` | The kind of work, as the log calls it. Run lengths are kept under this name | required |
| `run` | The function that does the work. Returning `false`, or an error, means it failed | required |
| `at` | When it should start, in seconds as `os.time()` gives them | it has no time of its own and takes the phone when there is room |

Inside a task, a typical script is a cascade of independent
`if roiVisible(...)` checks, each acting on what the screen shows now — so the
work can pick up from any state. No state machine required.

**How the engine picks.** It asks every script's `tasks()` for its list before
every pick and never keeps it, so the lists are always what the clock and the
scripts' saved facts say right now.

- A task whose time has come goes first, the earliest time first. If another
  task is running it starts when that one ends — late, but nothing is ended to
  make room.
- A task with no time starts only if its expected length ends before the next
  timed start. The expected length is measured: the longest of the task's last
  10 runs, kept in `tasks.json` in the state folder. A task that has never run
  has no figure yet, so its first run is the measurement.
- A task that failed is still in the list, so it is started again. After 3
  failures in a row nothing of that script starts for 16 minutes, and the video
  of the attempt is kept (`video_ring/saved/<time>_task_failed/`). Other
  scripts' tasks go on. Saving the script file ends its rest.

**Several scripts, one phone.** Every folder in the data folder that holds a
Lua file of its own name is a script (`farm/farm.lua` is the script `farm`).
Each runs in a Lua state of its own and sees only its own images
(`farm/rois`) and actions (`farm/actions`), so two scripts can both define
`login()` and both have an image called `okbutton` without meeting; each has
its own saved facts and its own log.

**A name that does not exist is an error.** Asking for an image or action the
script does not have stops the task with an error naming the script line and
the name; it never reads as "not visible". A typo or a misplaced file is seen
the first time it is reached.

**Three actions come with the engine** and need no recording: `tap` (a short
press; in a script, use it with a place, `queueActionAt("tap", roi)`), `back`
(the Android BACK key) and `touch` (a press or a drag given in numbers on the
console, see [Without the mouse](#without-the-mouse)). A recording cannot take
any of these names. Which scripts exist is answered by looking in the folder: there is no
list to edit, and a folder added or removed while the engine runs is picked up.

**The phone script.** The script called `phone` owns the phone's own screens.
It defines two functions, and the engine calls them around every task:

```lua
-- phone/phone.lua
function home()       -- from whatever is showing, get to the home screen
    ...               -- true only when the home screen has been seen
end

function open(name)   -- on the home screen, open the app of the script `name`
    ...               -- true only when its image was seen and tapped
end
```

`home()`, then `open(<the task's script>)`, then the task, then `home()` again
— however the task ended. So a task begins on its app's first screen and an
app script holds nothing about the lock screen, the home screen or closing
apps; the image that opens an app is recorded in the phone script, under the
app script's name. No task
starts from a screen that has not been seen: if `home()` does not return true,
nothing starts, and it counts as a failure of the phone script (3 in a row:
nothing starts for 16 minutes). If `open` does not return true the task is not
run, and that counts as a failure of the task's script. `pressHome()` exists
only in the phone script.

**Two rules the engine enforces** (each is an error, with the script line):

1. `task` is called only inside `tasks()`. A running task cannot issue a task;
   it changes the list only by saving facts that `tasks()` reads.
2. `tasks()` cannot look at, touch or wait for the phone, or save. What
   depends on the screen is decided inside a task; `tasks()` decides which
   tasks exist, and when, from the clock and saved facts alone.

### Lua API (engine bindings)

| Function | Description |
|----------|-------------|
| `roiVisible(name)` → bool | True if the ROI is currently detected (also runs its OCR read-areas) |
| `queueAction(name)` | Replay an action at its recorded coordinates (`"back"`: the BACK key) |
| `queueActionAt(name, roi)` | Replay an action offset to the ROI's click point (`"tap"`: a tap there) |
| `roiFindAll(name)` → list | Every place the ROI matches, top to bottom: `{x, y, score, clickX, clickY, read = {area = text}}`, each with its read-areas OCR'd **at that match** — for lists of repeated rows |
| `queueActionAtPoint(name, x, y)` | Replay an action offset to an arbitrary point (e.g. a `roiFindAll` match's click point) |
| `getRoiScore(name)` → number | Raw match score (lower = better match) |
| `getOcrInt(key)` → int | Digits of this script's last OCR read of `"roiName/areaName"`; −1 if no digits or never read |
| `getOcrStr(key)` → string | The raw OCR text (for mixed text such as dates) |
| `waitMs(ms)` | Block the bot thread (cancellable by `quit`/`bot stop`/`abort`) |
| `queueWait(ms)` | Enqueue a pause in the action queue |
| `pressHome()` | Android HOME key via the control socket (in the phone script only) |
| `log(msg)` | Print `[bot] msg` to the console and the detection log |
| `notify(msg)` | Tell the person at the computer: a Windows notification headed by the script's name, and the same words as a line of the script's log. An error if Windows does not take it, and inside `tasks()` |
| `stateSave(table)` | Persist a Lua table as JSON, atomically (temp file + rename) |
| `stateLoad()` → table\|nil | Load the persisted state (see the float caveat below) |
| `saveVideoEvidence(tag)` → path | Copy the newest video-ring segments into `video_ring/saved/<time>_<tag>/` |
| `task { name, run, at }` | Issue a task (only inside `tasks()`; see above) |
| `lastDone(name)` → seconds | When the task of that name last ended successfully; `0` if it never has. Makes a recurring task: `at = lastDone("x") + period` |

### stdlib (engine-shipped Lua combinators)

`stdlib.lua` loads before the user script — generic idioms composed from the
primitives above. Action names are parameters, never assumptions:

| Function | Description |
|----------|-------------|
| `doIf(roi, action, ms)` → bool | If the ROI is visible: replay action at it, wait, return true |
| `repeatUntilVisible(action, roi, tries, ms)` | Repeat an action until a target ROI appears (capped) |
| `drainWhileVisible(roi, action, ms, tries)` → bool | Repeat an action while an ROI remains visible, up to `tries` times (default 20); false, with a log line, if it is still there |
| `waitUntil(ms, fn)` | Poll `fn` until it returns non-nil, up to `ms` of real time; nil on timeout. `bot pause` never lands inside one |

Scripts hot-reload — a saved file is picked up live, between tasks, without
restarting, and only that script is reloaded. Every load runs in a fresh Lua state, so nothing of the version
before lingers (script-local variables and globals start over); a file that is
refused or fails while loading changes nothing, and the version before keeps
running. `roi_metadata.json` hot-reloads too, so thresholds, read-areas and
languages take effect on the running engine. Both `quit` and `bot stop` cleanly
unwind a running task even from inside a loop (via a cancellation exception
threaded through the bindings).

### Loops must end

The engine never cuts a script off, so a script must not be able to run forever.
This is checked when the script is loaded, before any of it runs:

- `while`, `repeat` and `goto` are refused. Write a loop with a count:
  `for round = 1, 20 do ... end`, with `break` for the normal way out.
- `for ... in` is accepted only over `pairs()` and `ipairs()`.
- Functions that call each other in a circle are refused.

Every wait already has a maximum, so what is left can only run as long as it
says. A refused script changes nothing: the engine prints each line and reason,
and keeps running the last version that loaded. The check guards against
accidents (a screen that never changes); it does not stop a count that is huge
on purpose, or a circle that goes through a table of functions.

## State persistence

`stateSave`/`stateLoad` give each script crash-safe memory of its own: a single
JSON file (`<script>/state.json` in `GARDEN_STATE_DIR`, or in the data folder), written atomically
on every save so a kill mid-write can never corrupt it. Disk is always current,
so a hot-reload or restart resumes from up-to-date state.

**Float caveat:** numbers come back from `stateLoad` as Lua floats. Table
lookups with numeric keys are unaffected (Lua normalizes integral floats), but a
string built from a loaded number gets a trailing `.0` — `"k" .. loadedTime`
forks into a second key after every reload. `math.floor()` numbers before
concatenating them into keys.

## Detection

Templates are matched with `TM_SQDIFF_NORMED` (0 = perfect). A detection is
`score < threshold`, where the threshold is the ROI's own `threshold` from
`roi_metadata.json` if set, else the global 0.005.

**Why per-ROI thresholds exist.** The video path re-encodes every frame, so a
template cut from one frame still scores ~0.003 against other frames of the
same screen — an irreducible noise floor. Any template sits only ~40% under the
global gate and drifts over it as encoding conditions shift, so re-recording
"a fresher variant" holds for about a week. When a score sits just above the
gate at the same location every time, the template is right and the gate is
too tight: `roi tune` measures and sets it. Loosen only after checking the
nearest *confusable sibling* (a different item drawn in the same frame style)
scores well above the new gate — otherwise the bot clicks the wrong thing.

**Reading scores:** a miss just above the threshold is a near-miss (the thing
is on screen); a high score (≳0.15) means genuinely absent.

## OCR read-areas

An ROI can carry named read-areas — rectangles relative to the ROI — that are
OCR'd whenever the ROI is detected. Each entry in `roi_metadata.json` is
`{ name, x, y, width, height, lang? }`. Scripts read results via
`getOcrInt("roiName/areaName")` / `getOcrStr(...)`.

Pipeline: 3× cubic upscale → grayscale → Otsu binarize → pad with a margin in
the image's own page colour → Tesseract `SingleWord` → circled/fullwidth
numerals normalized to ASCII digits. There is no character whitelist; callers
interpret the raw text.

**Language is per read-area.** The jpn model is right for mixed text (a date
with 年/月/日) and wrong for bare digits, where it hallucinates kana; give
digit-only areas `"lang": "eng"`. **Draw digit boxes tight** — the digits and
nothing else. Background caught inside the box (a badge's rounded corner, a
neighbouring glyph) is read as a character, and a wrong *digit* is worse than
no read: `getOcrInt` returns −1 on garbage, which a script can skip.

**Lists of repeated rows:** don't read rows through boxes at fixed screen
positions — rows land at different heights as the list scrolls or the screen
re-lays out. Record one searchable ROI on something every row shares, give it a
read-area on the varying part, and call `roiFindAll`: each row is found and read
in place.

Verify a read-area before trusting it: cut crops from the video ring, name
them by their true value, and run `ocr read <dir> [lang]`. Every keyed read
also drops what Tesseract saw (gray over binary, tagged `@lang=result`) into
`images/ocr_ring/` — 64 slots, so read soon after the event.

## Logs

```
GARDEN_STATE_DIR/
  log.txt              the engine: what it picked, what comes next, each task's start, end and result
  tasks.json
  farm/   log.txt   state.json     a script: what it said and what it saw
  phone/  log.txt
```

Every `roiVisible` result (HIT/miss + score) and every `log()` line is appended
to the log of the script that asked — its decision trail. The engine's own
decisions go to the engine's log, which is the timeline of the whole phone.
What the engine merely notices (a stalled video, a reload, a pause) goes to
the log of whoever has the phone at that moment. Every line is written once.

Consecutive repeats of the same (roi, outcome) collapse into a `repeated xN`
line so poll loops don't flush real history. Each log rotates at 8MB into
`log.old.txt` (weeks of history), so a busy script cannot push another's
history out; a blocked rotation is logged, never fatal. Read these first when
the bot misbehaves — the answer is usually already on disk.

## Video ring

The raw H.264 packets are also teed into rolling segments under
`images/video_ring/` (~27MB / 30–45s each on a busy screen; 185 kept ≈ 5GB,
hours of active footage). Every segment plays standalone. Retention is derived
from the directory at startup, so it spans restarts. `saveVideoEvidence(tag)`
copies the newest segments into `saved/<time>_<tag>/` and remuxes them to
.mp4; the archive keeps 30 days (100-directory storm backstop). Any IO failure
disables the ring, never the stream. This is the ground truth for anything the
recorder can't settle: what a screen actually showed when a read went wrong.

Every input sent to the phone is kept with the pictures. Beside a segment sits
`<segment>.inputs`, one JSON line per input sent while that segment was the
open one:

```json
{"time":"2026-03-14T09:26:53.589+09:00","frame":212,"who":"mirror","what":"down","x":540,"y":1210}
```

- `time`: when it was sent -- the whole instant, with its year and time zone,
  to the millisecond.
- `who`: `bot` for the engine's own inputs, `mirror` for a person's on the
  mirror window.
- `what`: `down` / `move` / `up` for a touch, `scroll` (with `h` and `v`),
  `key down` / `key up` with the key's `name` (`home`, `back`, ...), `typed`
  for a character, `other` with the mirror's word for it.
- `x`, `y`: phone pixels.
- `frame`: the index, in that segment, of the picture that was the newest when
  the input was sent.

Which character was typed is never kept, only that one was. The engine's
inputs are recorded where it sends them. A person's come from the mirror's own
report of what it sent (it runs with `--verbosity=verbose` for this), so
nothing listens to the mouse or the keyboard of the computer. The file is made
at a segment's first input, and is copied and deleted with its segment.

So going through an app by hand on the mirror window leaves, with no command,
the video and where each press landed; `roi record <name> <x> <y> <w> <h> from
video_ring/<segment> frame <n>` then cuts an image around one, and `action
record path <name> from <time> to <time>` makes an action of a swipe, the two
times being those of its first and last lines. The stretch must hold whole
touches: one that begins or ends in the middle of a touch makes no action.

## Capture resilience

The capture session rebuilds itself when the video stream ends or stalls
(input was injected but no frame followed for 30s). Rendering and scanning
gate on real frame arrival, so a static screen costs almost nothing — a frozen
capture window on a static screen is by design; "the phone changed but the
capture didn't" is the wedge signature.

## Live overlay

With `scan on`, the capture window shows every ROI's current match score,
updated by a background scan thread independent of bot state. Detected ROIs
are colored and boxed, with OCR read-area results and click points drawn, so
you can tune templates and thresholds in real time. Off by default — the bot's
own detection does not depend on it.

## Key design notes

- **Single detection pipeline** — ROI recording and detection both run on the
  same ffmpeg-decoded frames, so template scores are consistent by construction.
- **Fixed-location ROIs** — for small or ambiguous targets, record with
  `roi record fixed`: the template is matched only at its recorded position,
  eliminating false positives from whole-frame search. Position is identity.
- **Input types** — in a recording, left-click replays as a phone touch event
  and right-click as an Android `BACK` key; the engine's own `tap` and `back`
  are the same two without a recording. All go directly through the scrcpy
  control socket. Gestures (swipes, holds) must be recorded with `action record path` —
  linear recordings carry no movement events and won't register as gestures.
- **One report of what a person did** — a recorded action is made from the
  mirror's own report of the inputs it sent, the report the video ring keeps,
  so the two cannot disagree; recording as it happens and recording from the
  ring's log afterwards feed the same maker. The mouse of the computer is listened to only
  while an ROI is being recorded, and only on the capture window, which has no
  other way to say where it was clicked.
- **Single-threaded ffmpeg decode (`-threads 1`)** — frame-threading buffers
  frames and adds latency proportional to thread count; single-threaded decode
  emits each frame immediately, keeping detection in lock-step with the phone.
- **The loop that picks and runs tasks lives in C#** — it is the one checkpoint
  where hot-reload is applied between tasks and where `quit`/`bot stop` can
  cancel. A script never loops forever on its own.

## Tech stack

- .NET 8.0 (Windows), C#
- OpenCvSharp 4.11.0 — template matching (`TM_SQDIFF_NORMED`)
- NLua 1.7.3 — Lua-scripted bot logic
- Tesseract.NET 5.2.0 — OCR (one engine per language, created on demand)
- NLog 6.0.4
- ffmpeg, scrcpy, adb — external, must be on PATH
