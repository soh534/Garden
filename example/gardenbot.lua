-- Starter script: tap one thing whenever it is on screen.
--
-- Copy this folder, point GARDEN_DATA at the copy, and record the two things
-- the script names (see "Quick start" in the README):
--
--     roi record target      an ROI called "target"
--     action record tap      an action called "tap" (one click)
--
-- The engine calls main() over and over. Each pass looks at the screen as it
-- is now and acts on what it finds, so the script can start from any state.
-- Edits to this file are picked up while the engine runs.

local taps = 0

function main()
    -- doIf (stdlib): if the ROI is visible, replay the action at its click
    -- point, wait, and return true
    if doIf("target", "tap", 2000) then
        taps = taps + 1
        log("tapped target (" .. taps .. " so far)")
        return
    end
    waitMs(500)
end
