-- Starter phone script: the phone's own screens.
--
-- The engine hands the phone to a task at the home screen and takes it back
-- at the home screen, and this script owns both ends. It defines two
-- functions:
--
--     home()       from whatever is showing, get to the home screen; true
--                  only when the home screen has been seen
--     open(name)   on the home screen, open the app of the script called
--                  `name`; true only when its image was seen and tapped
--
-- Record, on the home screen, into this script (`script use phone`; see
-- "Quick start" in docs/manual.md):
--
--     roi record home        something that is only on the home screen
--     roi record watch       the icon of the app the script "watch" works in
--
-- "tap" comes with the engine and needs no recording.
--
-- This starter only presses HOME. It does not unlock the phone and it leaves
-- the app running behind the home screen: add what your phone needs (a swipe
-- for the lock screen, closing the app from recent apps) as you record it.

function home()
    for look = 1, 3 do
        if roiVisible("home") then
            return true
        end
        pressHome()
        waitMs(2000)
    end
    return roiVisible("home")
end

function open(name)
    return doIf(name, "tap", 5000)
end
