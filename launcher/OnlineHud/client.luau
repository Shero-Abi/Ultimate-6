local visible, native, web = false, false, false
local population, capacity, expires, nextRefresh = nil, nil, 0, 0
local function number(n, low, high)
    return type(n) == "number" and n >= low and n <= high and n % 1 == 0
end

net.on("u6hud:population", function(count, limit)
    if not number(limit, 2, 32) or not number(count, 1, limit) then return end
    population, capacity, expires = count, limit, now() + 8
end)

local function hide()
    if native then ui.hide("hud") end
    if web then SendNUIMessage({type="u6hud", show=false}) end
    native, web = false, false
end

on("resource_stopping", hide)
on("tick", function()
    if input.pressed("f3") and not input.overlay_busy() then
        visible = not visible
        nextRefresh = 0
        if not visible then hide() end
    end
    if not visible then return end

    local t = now()
    if t < nextRefresh then return end
    nextRefresh = t + 0.5
    local self = me()
    if not self then
        hide()
        visible, expires = false, 0
        return
    end
    if input.overlay_busy() then hide(); return end

    local quality = roster_session()
    local latency, jitter, loss = quality.latency, quality.jitter_ms, quality.loss_permille
    if not number(jitter, 0, 99999) then jitter = nil end
    if not number(loss, 0, 1000) then loss = nil end
    if not number(latency, 0, 99999) then latency = nil end
    local online = if t < expires then population else nil
    if type(IsNuiReady) == "function" and IsNuiReady() then
        if SendNUIMessage({type="u6hud", show=true, id=self.id, count=online, limit=capacity, ms=latency, jitter=jitter, loss=loss}) then
            if native then ui.hide("hud"); native = false end
            web = true
            return
        end
    end

    if web then hide() end
    local count = (online or "-") .. "/" .. (capacity or "-")
    local ping = (latency or "-") .. " ms"
    local rows = {{spans={
        {0, "U6 ONLINE", {255,145,191}}, {11, count, "text"},
        {18, ping, "text"}, {29, "ID " .. self.id, "dim"}
    }}}
    if jitter or loss then
        local percent = if loss then string.format("%.1f%%", loss / 10) else "-"
        table.insert(rows, {spans={{0,"JITTER", "dim"}, {8,(jitter or "-") .. " ms", "text"}, {19,"LOSS TX","dim"}, {28, percent, "text"}}})
    end
    native = ui.show("hud", 44, rows)
end)
