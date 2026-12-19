-- Count all zones, including clients outside each other's streaming range.
local capacity = __U6_CAPACITY__
local function publish()
    local count = #players()
    if count > 0 then
        net.emit(-1, "u6hud:population", count, capacity)
    end
end

on("player_joined", function() set_timeout(150, publish) end)
on("player_left", function() set_timeout(150, publish) end)
-- Also catch late-loading clients and resource restarts.
set_interval(3000, publish)
