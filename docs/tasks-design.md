# Tasks: one phone, many scripts

Design draft. Steps 1 to 3 of "Steps" are built: tasks and the scheduler, the
phone script around every task, and a folder per script. "Built so far" at the end says exactly
what exists. Everything else in this document is not built yet.

## The idea

The phone can do one thing at a time. Today the engine runs one script forever,
and that script assumes the phone is its own.

In this design a script does not run a loop. It **issues tasks**: pieces of
phone work, some with a time they start at. The engine holds every script's
tasks in one pile and decides which one gets the phone. A task always runs to
its own end: the engine never ends one.

## Words

| Word | Meaning |
|---|---|
| **script** | One folder: a Lua file, its screen images, its recorded actions, its saved facts. Usually one per app you automate. |
| **task** | One unbroken piece of phone work. It starts with the phone in the known state and ends with the phone back in it. |
| **known state** | The home screen, seen on the screen by the phone script, with no app left open. |
| **phone script** | The one script that knows the phone's own screens (lock screen, home screen, recent apps) and how to get from any of them to the home screen. |
| **fact** | Something a script saw on the screen and saved (for example "planted at 16:03"). |
| **scheduler** | The part of the engine that picks which task runs next. |

A task is as large as the work that hangs together on the screen. A script
that signs in, looks at what is there, acts on it and signs out does all of
that in one task, because each step depends on what the step before showed.
Whatever is decided by looking at the screen is decided inside the task.

## What a script looks like

A whole script for a simple app:

```lua
function tasks()
    task { name = "check in",   at = lastDone("check in") + DAY, run = checkIn }
    task { name = "play round", run = playRound }
end
```

A script whose tasks depend on what has happened so far:

```lua
function tasks()
    local visit = nextVisit()          -- who, and when, worked out from saved facts
    task {
        name = "visit",
        at   = visit.time,
        run  = function() return doVisit(visit.account) end,
    }
end
```

A task that is known from the beginning is a plain `task` line. A task that is
generated is the same line inside an `if` or a loop. There is one word.

| Field | Meaning | If left out |
|---|---|---|
| `name` | The kind of work, as it is called in the log. The engine keeps how long each run took under this name. | required |
| `run` | The function that does the work. Returning `false`, or an error, means it failed. | required |
| `at` | When it should start. | It has no time of its own; it takes the phone when there is room. |

There are two kinds of task and no third: one that should start at a time, and
one that takes the phone when there is room.

## Three rules the engine enforces

These are errors raised by the engine, not conventions.

1. **Tasks are issued only inside `tasks()`.** Calling `task` anywhere
   else, including inside a running task, is an error. A task cannot create a
   task.
2. **`tasks()` cannot touch the phone.** Inside it, reading the screen,
   tapping, waiting and saving are errors. The list depends only on the clock
   and the script's saved facts.
3. **Only the engine calls `run`**, one task at a time, with the phone in the
   known state.

So "it depends on the situation" is split in two, and each half has one home:

| The situation is... | Decided in | Example |
|---|---|---|
| known before touching the phone (the clock, saved facts) | `tasks()`: which tasks exist, and when | "A crop is planted, so a harvest visit exists at 08:03." |
| only visible on the screen | inside the task | "The plot is already empty, so plant instead of harvest." |

A task changes the list only by saving facts. It cannot add to the list
directly.

## How the list changes over time

The engine asks every script for its tasks again before every pick: ten times
a second while the phone is idle, and again as soon as a task ends. The list is
never stored, so it cannot go stale.

- **Depends on another task finishing:** the task is not in the list until the
  fact it needs has been saved.
- **Recurring:** its `at` is worked out from when it was last done
  (`lastDone(name)`, which the engine keeps), so it returns by itself.
- **One-off:** it is in the list until its fact says it is done.
- **Timing turned out wrong:** the task saves what the screen really showed
  and ends. The next list has the corrected time.

A script lists what it can foresee. What depends on a task's outcome appears
once that outcome is known. This is enough for the scheduler, because it only
has to see the next start time of each script and any firm deadlines.

## How the engine picks

1. Collect every script's tasks.
2. **A timed task** (it has `at`) starts at its time if the phone is free. If
   another task has the phone, it starts when that task ends. A late start is
   accepted; a task is never ended to make room.
3. **A spare-time task** (no `at`) starts only if its expected length ends
   before the next timed start. Otherwise the phone stays idle.
4. When a task ends, the list is rebuilt and the engine picks again.

### How long a task takes

Nobody writes this down. The engine measures it: every run's length is kept
under the task's name, and the expected length of a task is taken from its own
past runs. The figure used is a cautious one (the longest of its recent runs,
not the typical one), because its purpose is to keep timed tasks from starting
late.

A task that has never run has no measured figure yet. See "Not decided yet".

A script that could use any amount of time (playing rounds of a game) issues
one round as one task. The engine starts another round whenever one fits.

### How a task ends

A task ends only by returning from its own `run`. It is never paused, and the
engine never ends it: there is no universal way to bring the phone back from
the middle of an app, so the only safe end is the one the script wrote.

That makes one thing necessary: a task must be unable to run forever. The
engine checks this when it loads a script, before anything runs:

- every wait has a maximum (this is already true of the waiting words);
- a loop without a built-in end (`while`, `repeat`) is refused. A loop is
  written with a count: `for _ = 1, 20 do ... end`.

A script that fails this check is not loaded, and the engine says which line.

Example with two scripts:

| Time | Phone | Why |
|---|---|---|
| 07:40 | game: one round (expected 6 min) | spare time; fits before the visit at 08:03 |
| 07:46 | game: one round | still fits |
| 07:52 | game: one round | still fits |
| 07:58 | idle | a round would not end before 08:03 |
| 08:03 | farm: visit | timed |
| 08:11 | game: one round | the next visit is at 09:15 |

Two timed tasks can ask for overlapping times. The engine sees this in the
list ahead of time, logs it, and runs the earlier one first; the other starts
late.

In scheduling terms this is run-to-completion scheduling: nothing is
preempted, timed work goes first, and spare work is fitted into the gaps using
run lengths learned from history.

When a task fails, it stays in the list, because its facts did not change. The
engine retries it twice, then rests that script for 16 minutes and keeps the
video of the attempt. Saving the script file ends the rest: the failures were
counted against the code before it.

## State is seen, never remembered

One rule holds at every level: the state is whatever is on the screen right
now, recognised by a recorded image. Nothing acts on a state it has not seen.

| Level | Knows these screens | Its base |
|---|---|---|
| **phone script** | lock screen, home screen, app drawer, recent apps | the home screen |
| **app script** | the app's own screens | its own, for example a hub screen |
| **engine** | none: it knows time and which task has the phone | |

Every level covers its own screens, so together they cover all of them. The
phone script treats anything it does not recognise as "an app is in front"
and closes it through the recent-apps screen.

## The phone script

All input is touch input replayed through the mirror, recorded from a real
hand. The engine does not drive the phone with Android shell commands.

`phone/` is a script folder like any other. Its images and actions are
recorded once per phone. Its Lua file defines two functions:

```lua
-- phone/phone.lua
function home()
    -- from whatever is showing, get to the home screen.
    -- returns true only when the home screen has been seen.
end

function open(name)
    -- on the home screen, tap the image called `name`.
    -- returns true only when that image was seen and tapped.
end
```

The engine calls `home()` before every task and after every task, however the
task ended. If it does not return true, nothing starts: that is a failure of
the phone script, counted like any script's (two more tries, then a 16-minute
rest with the video kept), and `home()` is tried again before anything else.
No task is ever started from a screen that has not been seen.

Everything a person sets up on their own phone belongs to the phone script:
the wallpaper, the lock screen, and where each app's icon sits. That includes
the image for opening an app. It is recorded into `phone/rois` under the app
script's name, so opening `farm` means tapping the image called `farm`, and no
list connects the two. Before a task runs, the engine calls `home()` and then
`open(<the task's script>)`. From the app's first screen on, every screen is
the app script's own to recognise.

An app script therefore holds nothing about the home screen.

## Folders

```
GARDEN_DATA/
  phone/
    phone.lua
    rois/          lock screen, home screen, recent apps, one image per app to open
    actions/       the phone's own swipes
  farm/
    farm.lua
    rois/
    actions/
  game/
    game.lua
    rois/
    actions/
```

- Any folder holding a Lua file of the same name is a script. Adding the
  folder is the whole deployment: there is no list to edit.
- Each script runs in its own Lua state, so two scripts can both define
  `login()` and both have an image called `okbutton`.
- A script sees its own images and actions and no others, so a name lives in
  exactly one place and a script folder is complete on its own. Asking for a
  name the script does not have is an error at the script line, never "not
  visible".
- The two plain gestures every script needs come with the engine instead of
  being recorded into each folder: `tap` (a short press at a place) and `back`
  (the BACK key). A recording cannot take either name.
- Saved facts and logs: one folder per script, under the state folder (below).
- The shared helpers (`doIf`, `waitUntil`, ...) load into every script.
- Saving a script file reloads that script only, between tasks.

One setting, `GARDEN_DATA`, names the data folder. Which scripts exist is
answered by looking in it, so there is no setting per script and no list of
scripts. The folder can be one repository, or each script folder its own.

## What can be shared with another person

A script folder has two parts with different reach.

| Part | What it is | Who can use it |
|---|---|---|
| the Lua file | what to do, written in names | anyone |
| images and actions | what those names look like | phones with the same screen size, app version and language |
| `phone/` | one person's phone | nobody else |

Images are compared pixel by pixel at the phone's own size, and an app lays
its screens out differently on a differently shaped screen, so images are not
resized to fit. Someone with another screen records the images again, using
the shared ones as the reference for what each name means.

Proposed, to keep that honest:

- A check that lists every image and action name a script uses that has no
  recording yet.
- Each image folder states the screen size it was recorded at, so a mismatch
  is said plainly instead of showing up as every image missing.

## Saved facts and logs

One setting, `GARDEN_STATE_DIR`, names the state folder. It mirrors the data
folder: one folder per script. There are no per-script settings.

```
GARDEN_STATE_DIR/
  log.txt   log.old.txt   tasks.json          the engine's own
  farm/      state.json   log.txt   log.old.txt
  game/      state.json   log.txt   log.old.txt
  phone/     log.txt
```

The engine's own files sit at the top of the state folder, so no script name
is reserved for them.

- **A script's lines go to its own log**: its messages and its image checks,
  whichever of its functions is running (a task, or the phone script's
  `home()` and `open()` around it).
- The engine's own lines (what it picked, what is planned next, each task's
  start, end, duration and result) go to the engine's log.
- What the engine merely notices (a frozen video, a reload, a pause) goes to
  the log of whoever has the phone at that moment, and to its own while
  nobody has.
- Every line is written once. The engine's log is the timeline of the whole
  phone; a script's log is the full detail of its own tasks.
- Each log rotates by its own size, so a busy script cannot push another
  script's history out.

## Making a new script

The console always has one **working script**. Every recording and editing
command applies to it. (Shown in the prompt in the sketch below; the console
has no prompt yet, so `script` shows which one it is.)

```
> script new game            creates game/ with a starter game.lua
[game]> roi record playbutton     saved to game/rois
[game]> action record swipeup     saved to game/actions
[game]> lua playRound()           try a function on the live phone
[game]> tasks                     see where its tasks land in the timetable
> script use farm            switch to another script
```

The scheduler holds between tasks while a recording is in progress, so the
phone is not taken away mid-recording.

## What the person sees

- One log per script, plus the engine's timeline: one line per decision (what
  it picked, and what comes next and when) and per task start and end.
- Console: `tasks` prints the planned timetable. `bot start`, `stop`, `pause`
  and `resume` apply to the scheduler. `roi`, `action` and `lua` apply to the
  working script.

## What goes away

Done means the old path is deleted.

- `main()` and the engine loop that calls it. A script that wants to act
  continuously issues one task with no `at`.
- The fixed script name. Any folder holding a Lua file of its own name is a
  script.
- The single shared `rois/`, `actions/` and `state.json`.
- In app scripts: their own unlock, stray-screen escapes and app-closing
  swipes (these move to the phone script), and their own retry and back-off
  counters (these move to the engine).

## The five questions

**1. Is anything named too narrowly, or defined twice?**
A task is one word for timed, untimed, recurring, one-off and generated work.
Leaving out `at` or `by` is a point on the same line, not a mode. No script is
special to the engine. "Who has the phone" is defined once, in the scheduler;
"what state the phone is in" once, in the phone layer; an image name once, in
its script's folder.

**2. What is trusted rather than derived?**
The list is derived from facts each time and never stored. The three rules are
enforced by the engine, so a script cannot touch the phone outside its task or
grow the list from inside one. The known state is seen on the screen before
and after each task, not assumed. A task's length is measured, never declared.
That a task ends at all is checked when its script is loaded.

**3. Can the path be traced, and is this the lowest layer?**
Screen → task saves a fact → `tasks()` → pile → pick → `run` → new fact.
Picking belongs in the engine because the phone is the engine's: it already
owns the video, the input, pause and stop. Unlocking and closing apps belong
to the phone script because those screens are the phone's, not any one app's.

**4. Who else reads this?**

| Fact | Readers today | What happens to each |
|---|---|---|
| script path and name | `Runner`, `LuaBot` (load, file watcher, reload, messages), README, `example/`, `setup.ps1` | all move to "one folder per script" |
| `main()` | `LuaBot.Run` | replaced by the scheduler |
| image and action folders | `Runner`, `RoiDetector`, `RoiRecorder`, `ActionPlayer`, the `ocr`/`roi`/`action` console commands | use the working script's folder; a lookup sees the asking script's folder only |
| saved facts | `LuaBot` state path, `GARDEN_STATE_DIR` | `<script>/state.json` under the state folder |
| the flight recorder (one file) | `RoiDetector` (writes it), anyone reading it | one log per script plus the engine's own |
| `bot ...`, `lua ...`, `bot.autoStart` | console, config | apply to the scheduler; `lua` names a script |

A rig runs the scheduler on random task piles with a virtual clock and
asserts: a timed task starts at its time whenever the phone is free, a
spare-time task starts only when its expected length fits before the next timed
start, and a single script alone gets exactly the runs it would have got from
its own loop.

**5. What does it cost the person?**
Writing a script: one `task` line per piece of work, two functions to know.
Watching: one log line per decision and one command to see what is planned.
Waiting: a timed task waits only for a task that is already running. The
planned timetable is visible ahead of time, including any two timed tasks that
overlap.

## Steps

Each step leaves the running script working and is checked before the next.

1. **Tasks and the scheduler, with one script, files where they are.** The
   script's loop becomes `tasks()` plus `run`. Checked off the phone by
   running old and new against the same random states, then watched live.
2. **The phone script.** Unlocking, stray-screen escapes and closing apps move
   out of the app script into `phone/`, each step checked by sight.
3. **A folder per script.** The existing data moves into `<name>/` and `phone/`;
   every image and action name the script uses is checked to still resolve.
4. **A second script.**

## Built so far

Step 1. In the engine: `task { name, run, at }` and `lastDone(name)`; the two
enforced rules (a task only inside `tasks()`; `tasks()` cannot touch the phone
or save); the pick (timed first, spare time only if the expected length fits);
run lengths measured and kept in `tasks.json`; three failures in a row, then a
16-minute rest with the video kept; every load of a script file in a fresh Lua
state; the `tasks` console command.

Step 2. A script is a folder holding a Lua file of its own name, found by
looking (added and removed folders are picked up while running); each script
has a Lua state, saved facts (`<script>/state.json`), run records and a
failure count of its own, and a save reloads that script only. The script
called `phone` defines `home()` and `open(name)`; the engine calls `home()`,
`open(<the task's script>)`, the task, `home()`; it also calls `home()` first
of all after starting, and again before anything else whenever the last
`home()` did not return true. `pressHome()` exists in the phone script only.
`script` and `script use <name>` choose the script `lua` runs in.

Step 3. Each script's images (`<script>/rois`, with the whole-screen frame each
was cut from in `rois/frames`) and actions (`<script>/actions`) are its own:
every word that names one means the asking script's, and a name it does not
have is an error. `tap` and `back` come with the engine. One log per script and
the engine's own, each rotating by its own size. The console's `roi`, `action`
and `lua` commands and the overlay scan apply to the working script;
`script new <name>` makes a script. One class (`Scripts`) answers which scripts
exist and where each one's files are; everything else asks it.

Not built, though described above:

- The working script shown in the prompt, and the scheduler holding between
  tasks while a recording is in progress.
- The check that lists every image and action name a script uses that has no
  recording yet, and the screen size stated per image folder. A missing name
  is found when it is reached, not before.
- `home()` does not check that no app is left running behind the home screen.
  It closes the app that is in front.
- Logging two timed tasks that ask for overlapping times ahead of time.
- The first figure for a spare-time task that has never run. Its first run is
  the measurement.

Choices made while building that are still the owner's to change:

- A `home()` that fails is retried under the same rule as a failing task,
  rather than stopping the scheduler until a person looks.

- Of several spare-time tasks that fit, the one that ran longest ago goes
  first.
- A task that is already due says so with `at` set to the present moment, so
  the log cannot show how late it started.
- The expected length is the longest of the last 10 runs.

## Decisions that are the owner's

- Which tasks are timed and which take spare time.
- Which figure from a task's past runs is its expected length.
- Whether one failure rule for every script (two retries, then a 16-minute
  rest) is right.

## Not decided yet

- A spare-time task that has never run has no measured length. Proposed: its
  first figure is the sum of the waits written in the functions it can reach,
  and from its first run on the measured figure replaces it. On the one real
  script this was tried on, the sum of every written wait came to 9.9 minutes
  against measured visits of 5.0 (typical) and 10.1 (longest). One script is
  one data point; a task dominated by a loop would be undercounted.
- Two spare-time scripts at once: how long one plays before the other gets a
  turn.
- Screens that several apps share (for example an account chooser): where
  that code and its images live.
- Whether another phone of the same screen size shows identical pixels. Not
  tested.
