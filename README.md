# Garden

Garden is software that works an Android phone the way a person does: it looks
at the phone's screen and touches it. You show it pictures of what to look for,
record the touches to make, and write in a small script what to do when. It
runs on one Windows computer with the phone plugged in by USB. No app is
installed on the phone, and nothing is asked of the app being worked: Garden
only sees what the screen shows. It has two ways in: one for a person at the
mouse, and one for an AI assistant doing the same work for them.

![A phone's screen on the left: the home screen, a game opening, its menus, then a list with one room in it. On the right the log of the run fills line by line, and at the end a Windows notification says a room can be joined](docs/media/watch.gif)

*One run of a script that watches a game's list of rooms and tells the person
at the computer when one can be joined. Left: the phone as the engine sees it,
with a green box on each thing the script has just found. Right: the lines the
engine and the script wrote to their logs during this run, and the notification
Windows showed.*

The film is a real run on a real phone, taken from the engine's own window. The
waits are cut out (the times in the log show where), the right side is put
together from the run's log files and the notification as it appeared on the
computer's screen, and a few places on the phone's screen are hidden.

## What you can do with it

- **Teach it a screen by showing it.** Drag a box on the engine's window around
  something that is only on that screen, and it is kept as an image to look
  for. Do a tap or a swipe on the phone's mirror window, and it is kept as an
  action to do again. An action is done where its image was found, so it still
  lands when the thing has moved.
- **Say what to do in a script**: a Lua file that looks, acts and waits with a
  handful of words (the next section). No word in it is about one app; the
  images and actions it names are yours.
- **Run several apps on one phone.** Each app's script is a folder of its own,
  with its own images, actions, saved facts and log. A script hands the engine
  pieces of phone work, called tasks, and the engine decides which one gets the
  phone. A task whose start time has come goes first. A task without one is
  fitted in only where it will be over before the next timed start, and how
  long a task takes is measured from its earlier runs.
- **Be told when something happens.** A script can send a Windows notification
  to the person at the computer, as in the film.
- **See afterwards what it saw.** Every look a script takes is written to its
  log with how well the image matched. The phone's video is kept all the time
  in a rolling record that holds hours, with every tap sent to the phone beside
  it, and the video of a task that failed is put aside.
- **Change it while it runs.** A saved script is picked up between two tasks,
  and a console command runs a line of Lua in the running script.
- **Hand the setting up to an AI assistant.** Go through an app once by hand
  and say what you want. The assistant makes the images, the actions and the
  script from what was kept ("Two ways in", below).

## A script

A script does not run a loop of its own. It has a function called `tasks()`
that says which tasks exist right now, and the engine asks it before every
pick. This is the heart of the script in the film, shortened: getting from the
game's first screen to the room list, and the checks that the list is the
right one, are left out.

```lua
local EVERY = 15    -- seconds from one press of the refresh button to the next

local function watch(to)
    local presses = math.floor((to - os.time()) / EVERY)
    local first = os.time()
    local had = 0
    for press = 1, presses do
        if not doIf("refresh", "tap", 2000) then    -- the button is seen: tap it
            log("the room list is gone")
            return false                            -- the task failed
        end
        local rooms = #roiFindAll("join")           -- every join button on screen
        if rooms > had then
            notify("A room can be joined")
        end
        had = rooms
        waitMs(math.max(0, first + press * EVERY - os.time()) * 1000)
    end
    return true
end

-- FROM and TO: the stretch of the day to watch, set at the top of the file
function tasks()
    local now = os.time()
    if now >= FROM and now < TO then
        task {
            name = "watch the room list, 10 min",
            run  = function() return watch(os.time() + 10 * 60) end,
        }
    end
end
```

`refresh` and `join` are images recorded from the game's screen; `tap` comes
with the engine. The task has no start time, so it never makes a timed task of
another script late: the engine starts a ten-minute round only where ten
minutes are free. Before a task the engine brings the phone to its home screen
and opens the script's app, and afterwards it goes back to the home screen,
through a script of the phone's own. So a task starts and ends on a screen
that has been seen.

Loops that could run forever (`while`, `repeat`, `goto`) are refused when a
script is loaded, because the engine never cuts a task off. Everything a script
can say is in the [manual](docs/manual.md#scripting).

## Two ways in: a person's and an AI's

More and more, people do not work their software themselves. They tell an AI
assistant what they want, and the assistant does the work. Software that can
only be worked by a hand on a mouse is closed to that. Garden is made on the
view that a program today needs a way in for an AI beside the one for a
person, and that the two should be one thing underneath, not two.

- **The same commands, in numbers.** Every command that waits for a drag or a
  click also takes the place as numbers. The mouse only turns a drag or a
  click into those numbers, so each thing is done in one way only.
- **A console another program can reach.** `Garden.exe --say "<command>"`
  sends a line to the running engine and prints what the console says.
- **Nothing has to be shown twice.** The phone's video is kept all the time,
  with every tap beside it. What a person did once by hand is there for the
  assistant to look at: an image can be cut from any frame of it, and an
  action made from the taps.

So the work divides: a person goes through the app once and says what they
want; the assistant looks at the video, cuts the images, makes the actions
and writes the script. The script in the film was made this way, from one
walk through the game and a conversation.

Where this goes next, and is not built yet: an assistant that works the phone
itself while it is talked to, looking at the screen and deciding each touch.

## How it works

```
Android phone ──USB──> scrcpy server ──TCP──> Garden
                          (H.264 video + control socket)
                                  │
                        ┌─────────┴─────────┐
                        ▼                   ▼
             ffmpeg (H.264 → BGR24)    video ring (raw H.264,
                        │              kept all the time)
                        ▼
             frames in the phone's own pixels (e.g. 1080×2400)
                   │                    │
            image matching        capture window
           (OpenCV templates,     (the picture in the film)
            Tesseract OCR)
                   │
                   ▼
              Lua scripts  ──> touches and keys ──> phone
                                (scrcpy control socket)
```

Everything is measured in the phone's own pixels, so nothing depends on the
computer's screen or on where a window sits.

## What you need

- Windows and git.
- The .NET 8 SDK, scrcpy (which brings adb) and ffmpeg on the PATH, and
  Tesseract's language files. `setup.ps1` installs them.
- An Android phone with USB debugging on, plugged in and authorised
  (`adb devices` shows `device`).

## Start it

1. Clone this repository and run `./setup.ps1`. It asks where your data folder
   is: answer with a copy of [`example/`](example/).
2. Run `dotnet run` from `src`. Two windows open: the phone's mirror and the
   engine's capture window.
3. Record three images as [Quick start](docs/manual.md#quick-start) says, then
   type `bot start`.

The [manual](docs/manual.md) has every console command, every word a script can
use, and how images, reading text, the logs and the video record work.

## Where things are in the code

| Where | What is in it |
|---|---|
| [`src/Bots/`](src/Bots) | Running scripts: the words a script can use ([`LuaBot.cs`](src/Bots/LuaBot.cs)), which task gets the phone ([`Scheduler.cs`](src/Bots/Scheduler.cs)), the home screen around every task ([`TaskLoop.cs`](src/Bots/TaskLoop.cs)), and the check that refuses a loop with no end ([`ScriptCheck.cs`](src/Bots/ScriptCheck.cs)). |
| [`src/FrameManager.cs`](src/FrameManager.cs), [`src/ScrcpyManager.cs`](src/ScrcpyManager.cs) | The phone's video: from scrcpy through ffmpeg to frames. |
| [`src/RoiDetector.cs`](src/RoiDetector.cs), [`src/RoiStore.cs`](src/RoiStore.cs), [`src/OcrReader.cs`](src/OcrReader.cs) | The images: finding one on a frame, keeping them, and reading text beside one. |
| [`src/RoiRecorder.cs`](src/RoiRecorder.cs), [`src/ActionRecorder.cs`](src/ActionRecorder.cs), [`src/ActionPlayer.cs`](src/ActionPlayer.cs) | Recording an image or an action, and doing an action again. |
| [`src/VideoRing.cs`](src/VideoRing.cs), [`src/MirrorInputs.cs`](src/MirrorInputs.cs), [`src/Logbook.cs`](src/Logbook.cs) | The records: the kept video, the inputs beside it, the logs. |
| [`src/CommandHandler.cs`](src/CommandHandler.cs), [`src/ConsolePipe.cs`](src/ConsolePipe.cs) | The console's commands, and the pipe another program reaches them through. |
| [`src/stdlib.lua`](src/stdlib.lua) | A few words built from the engine's own, loaded before every script. |
| [`example/`](example) | A data folder to start from: a phone script and one app script. |
| [`docs/`](docs) | The [manual](docs/manual.md), and the [design of tasks](docs/tasks-design.md). |

## What is hard here, and what Garden does about it

- **The picture a bot learns from must be the picture it later looks at.**
  Images are cut from the same decoded frames that are searched, whether from
  the live screen or from a frame of the kept video, so recording and looking
  cannot differ in how the picture was made.
- **Video is compressed, so the same screen is never the same pixels twice.**
  An image can have its own limit for how close a match must be. `roi tune`
  measures it on the screen, and the manual says what to check first: the
  nearest thing that looks alike.
- **A bot must not act on a screen it has not seen.** No task starts until the
  home screen has been seen, and the engine goes back to it after every task.
  Asking for an image that does not exist is an error, never "not there".
- **One phone, several scripts.** Scripts do not take the phone; they say what
  work exists and the engine picks. A running task is never ended to make
  room, so nothing is left half done on a screen nobody knows.
- **Nothing ends a task, so a task must end itself.** A script that could loop
  forever is refused when it is loaded, with the line and the reason, and the
  version before keeps running.
- **When it goes wrong at night, the only witness is the record.** Each
  script's log holds every look and its score. The video record holds what the
  screen showed, and where each touch landed, for hours back.
- **A picture that is late makes the bot act on the past.** ffmpeg decodes on
  one thread, because decoding on several holds frames back, and each frame is
  handed on as soon as it arrives.
- **What a person did on the phone is known one way only.** A recorded action
  and the kept inputs both come from the mirror's own report of what it sent,
  so they cannot disagree. Which character was typed is never kept.

## What kind of project this is

Garden is one person's tool, built for and run on one computer and one phone.
It is not a product. What you work with it is your own responsibility: many
apps do not allow automation in their terms.

## Rights

© 2025-2026 soh534. All rights reserved. This code is published to be read. No
licence is granted to use, copy, modify or distribute it.
