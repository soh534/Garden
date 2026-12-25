-- Garden stdlib: generic combinators over the engine primitives.
-- Loaded before the user script. Everything here is pure composition of
-- roiVisible / queueAction / queueActionAt / waitMs / log — no engine state,
-- no references to any user-recorded action or ROI names. A script binds
-- conveniences of its own, e.g. with the engine's own "tap" action:
--     function tapIf(name, ms) return doIf(name, "tap", ms) end

-- If roiName is visible: replay actionName offset to it, wait, return true.
function doIf(roiName, actionName, ms)
    if not roiVisible(roiName) then return false end
    queueActionAt(actionName, roiName)
    waitMs(ms or 3000)
    return true
end

-- Repeat actionName until targetRoi appears (checked before each repeat),
-- up to tries times. Returns true as soon as the target is seen.
-- No trailing check: the call sequence is check, action, wait — exactly N times at most.
function repeatUntilVisible(actionName, targetRoi, tries, ms)
    for i = 1, (tries or 4) do
        if roiVisible(targetRoi) then return true end
        queueAction(actionName)
        waitMs(ms or 3000)
    end
    return false
end

-- While roiName stays visible: replay actionName at it, wait -- up to tries
-- times. Returns true as soon as it is gone. If it is still being answered
-- after the last try, says so in the log and returns false.
function drainWhileVisible(roiName, actionName, ms, tries)
    for i = 1, (tries or 20) do
        if not roiVisible(roiName) then
            return true
        end
        queueActionAt(actionName, roiName)
        waitMs(ms or 3000)
    end
    log("drainWhileVisible: stopped at " .. (tries or 20) .. " tries on " .. roiName)
    return false
end

-- Poll fn until it returns non-nil, for up to ms of REAL time. A timed poll
-- tracks the real game (a screen loading), so `bot pause` never lands inside
-- one: it takes effect at the first ordinary wait after the poll ends.
-- fn returns nil to keep polling; any other value (including false) ends the
-- poll and is returned. Returns nil on timeout.
function waitUntil(ms, fn)
    _pollEnter()
    local deadline = os.time() + ms / 1000
    local r = nil
    while r == nil and os.time() < deadline do
        r = fn()
    end
    _pollExit()
    return r
end
