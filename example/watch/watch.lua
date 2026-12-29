-- Starter script: in one app, tap one thing whenever it is on screen.
--
-- A script is a folder holding a Lua file of its own name: this one is the
-- script "watch". Before each of its tasks the phone script (../phone) brings
-- up the home screen and opens this script's app by tapping the image called
-- "watch"; afterwards it goes back to the home screen. Record the one thing
-- this script names, inside the app and into this script (`script use watch`;
-- see "Quick start" in docs/manual.md):
--
--     roi record target      an ROI called "target"
--
-- "tap" comes with the engine and needs no recording.
--
-- A script does not run a loop of its own. It issues tasks -- pieces of phone
-- work -- and the engine decides when each one gets the phone. This script
-- issues one task with no time of its own, so the engine runs it again and
-- again. Edits to this file are picked up while the engine runs.

local taps = 0

-- One task: watch the screen for about a minute. Each look acts on what is
-- there now, so it does not matter what the screen showed before.
local function watch()
    for look = 1, 60 do
        -- doIf (stdlib): if the ROI is visible, replay the action at its click
        -- point, wait, and return true
        if doIf("target", "tap", 2000) then
            taps = taps + 1
            log("tapped target (" .. taps .. " so far)")
        else
            waitMs(1000)
        end
    end
end

-- The engine asks for this list before every pick.
function tasks()
    task { name = "watch", run = watch }
end
