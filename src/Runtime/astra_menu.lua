-- ASTRA Converter | Mafia II Classic | In-Game Auto-Garage, Stability-Gated F5 Spawner & Crash-Free Cockpit Module
-- Loaded once per gameplay Lua VM on Mafia II's main thread by ASTRA dinput8.dll proxy.
-- Stage 18: Automatically registers verified ASTRA vehicles into the Garage upon entering a valid gameplay session.
-- Stage 19: Exposes vehicles in the F5 Car Menu only after confirming SDS presence & C_GarageManager stability.
-- Stage 10: Crash-free native Driver Cockpit View via C_CarCameraHood (0x6D) (zero EnableFPV calls).

if not (game and game.game and game.gui and game.garage and game.cameramanager and CommandBuffer and DelayBuffer) then
    return false, "Mafia II Classic gameplay Lua context unavailable"
end

local TXT = {
    garage      = "0059120024", -- Garage
    changeCar   = "0059120011", -- Change car
    takeCar     = "0059120012", -- Take the car
    cancel      = "0059000008", -- Cancel
    nextPage    = "0059000015", -- Next
    view        = "0059050006", -- View
    failed      = "0059100007", -- Failed
}

local M = ASTRA_MENU or {
    busy = false,
    pendingSpawn = nil,
    pendingViewToggle = false,
    driverHidden = false,
    sessionReady = false,
}
M.busy = false

local function formatTextId(id)
    if type(id) == "string" then
        if string.len(id) == 10 then
            return id
        end
        local digits = string.gsub(id, "[^0-9]", "")
        if string.len(digits) > 0 and string.len(digits) <= 10 then
            return string.rep("0", 10 - string.len(digits)) .. digits
        end
        return TXT.garage
    end
    if type(id) == "number" then
        return string.format("%010d", math.floor(id + 0.5))
    end
    return TXT.garage
end

-- Only return cars verified as stable by dinput8.dll (SDS verified on disk + C_GarageManager table row validated)
local function getStableCars()
    local out = {}
    if type(ASTRA_CARS) == "table" then
        for i = 1, #ASTRA_CARS do
            local c = ASTRA_CARS[i]
            if c and c.stable ~= false then
                out[#out + 1] = c
            end
        end
    end
    return out
end

local function tell(textId)
    if game.hud then
        pcall(function()
            game.hud:MessageShowQuick(formatTextId(textId), 3)
        end)
    end
end

local function getPlayer()
    local p = game.game:GetActivePlayer()
    if p and p:IsValid() and p:IsActive() then
        return p
    end
    return nil
end

local function getSeatedCar()
    local p = getPlayer()
    if not p then
        return nil, nil
    end
    local ok, owner = pcall(function() return p:GetOwner() end)
    if ok and owner and owner:IsValid() and owner:IsActive() then
        return owner, p
    end
    return nil, p
end

-- Returns true when the player is actively spawned inside a valid playable world session
function ASTRA_IsValidPlaySession()
    local p = getPlayer()
    if not p then
        return false
    end
    local ok, pos = pcall(function() return p:GetPos() end)
    if not ok or not pos then
        return false
    end
    local x = tonumber(pos.x)
    local y = tonumber(pos.y)
    local z = tonumber(pos.z)
    if not (x and y and z) then
        return false
    end
    return true
end

function ASTRA_GetSeatedCarId()
    local car = getSeatedCar()
    if not car then
        return -1
    end
    local ok, cid = pcall(function() return car:GetCarTableId() end)
    if ok and type(cid) == "number" then
        return cid
    end
    return -1
end

function ASTRA_SetDriverVisible(visible)
    local p = getPlayer()
    if not p then
        M.driverHidden = false
        return false
    end
    local show = (visible ~= false)
    pcall(function()
        p:ShowModel(show)
    end)
    M.driverHidden = not show
    return true
end

function ASTRA_RequestCockpitToggle()
    local car = getSeatedCar()
    if not car then
        tell(TXT.failed)
        return false
    end
    M.pendingViewToggle = true
    return true
end

function ASTRA_PopViewToggle()
    if M.pendingViewToggle then
        M.pendingViewToggle = false
        return true
    end
    return false
end

function ASTRA_SpawnCar(model)
    if type(model) ~= "string" or string.len(model) == 0 then
        tell(TXT.failed)
        return false
    end
    local ok, added = pcall(function()
        return game.garage:CheatAddCar(model, true)
    end)
    if ok and added ~= false then
        tell(TXT.garage)
        return true
    end
    tell(TXT.failed)
    return false
end

function ASTRA_StreetSpawnCar(model, carId, textId)
    if type(model) ~= "string" or string.len(model) == 0 then
        tell(TXT.failed)
        return false
    end
    local car, p = getSeatedCar()
    if not p then
        tell(TXT.failed)
        return false
    end

    local ok, payload = pcall(function()
        local pos = assert(p:GetPos())
        local dir = assert(p:GetDir())
        local fx = tonumber(dir.x) or 0.0
        local fy = tonumber(dir.y) or 1.0
        local len = math.sqrt(fx * fx + fy * fy)
        if len < 0.01 then
            fx, fy = 0.0, 1.0
        else
            fx, fy = fx / len, fy / len
        end
        local dist = car and 7.8 or 5.8
        local sx = pos.x + fx * dist
        local sy = pos.y + fy * dist
        local sz = pos.z + 0.35
        local dx = -fy
        local dy = fx
        local dz = 0.0
        local cid = tonumber(carId) or 0
        local tid = formatTextId(textId)
        return string.format("%d|%s|%s|%.4f|%.4f|%.4f|%.4f|%.4f|%.4f", cid, model, tid, sx, sy, sz, dx, dy, dz)
    end)

    if not ok or type(payload) ~= "string" or string.len(payload) == 0 then
        tell(TXT.failed)
        return false
    end

    M.pendingSpawn = payload
    return true
end

function ASTRA_PopStreetSpawn()
    local req = M.pendingSpawn
    M.pendingSpawn = nil
    if type(req) == "string" then
        return req
    end
    return ""
end

function ASTRA_NotifyText(textId)
    tell(textId)
end

local function ask(drawFn, onAnswer, forceReset)
    if M.busy and not forceReset then
        return false
    end
    M.busy = true
    local gen = (M.dialogGen or 0) + 1
    M.dialogGen = gen

    local function recover()
        if M.dialogGen == gen then
            M.busy = false
        end
        tell(TXT.failed)
    end

    local ok = pcall(function()
        assert(getPlayer())
        DelayBuffer:Insert(function(ctx)
            if M.dialogGen ~= gen then
                return
            end
            local queued = pcall(function()
                CommandBuffer:Insert(ctx, {
                    function()
                        if M.dialogGen ~= gen then
                            return
                        end
                        local shown, cmd = pcall(drawFn, game.gui)
                        if not shown or cmd == false then
                            recover()
                            return
                        end
                        return cmd
                    end,
                    function()
                        if M.dialogGen ~= gen or not M.busy then
                            return
                        end
                        M.busy = false
                        local handled = pcall(function()
                            local answer = game.gui:GetQuestionScreenAnswer()
                            if answer and answer > 0 then
                                onAnswer(answer)
                            end
                        end)
                        if not handled then
                            recover()
                        end
                    end
                })
            end)
            if not queued then
                recover()
            end
        end, nil, 60, 1, false)
    end)
    if not ok then
        recover()
    end
    return ok
end

function M.open(page, fromHotkey)
    local cars = getStableCars()
    local count = #cars
    if count == 0 then
        tell(TXT.failed)
        return false
    end

    local forceReset = (fromHotkey == true)

    if count == 1 then
        local c = cars[1]
        local carLabel = formatTextId(c.textId)
        return ask(function(ui)
            return ui:ShowQuestionScreen4(
                TXT.takeCar,
                carLabel, 1,
                TXT.view, 2,
                TXT.garage, 3,
                TXT.cancel, 4
            )
        end, function(choice)
            if choice == 1 then
                ASTRA_StreetSpawnCar(c.model, c.id, c.textId)
            elseif choice == 2 then
                ASTRA_RequestCockpitToggle()
            elseif choice == 3 then
                ASTRA_SpawnCar(c.model)
            end
        end, forceReset)
    end

    if count <= 3 then
        local c1 = cars[1]
        local c2 = cars[2]
        local c3 = cars[3]
        local l1 = formatTextId(c1.textId)
        local l2 = formatTextId(c2.textId)
        local l3 = c3 and formatTextId(c3.textId) or TXT.view
        return ask(function(ui)
            return ui:ShowQuestionScreen4(
                TXT.takeCar,
                l1, 1,
                l2, 2,
                l3, 3,
                TXT.cancel, 4
            )
        end, function(choice)
            if choice == 1 then
                ASTRA_StreetSpawnCar(c1.model, c1.id, c1.textId)
            elseif choice == 2 then
                ASTRA_StreetSpawnCar(c2.model, c2.id, c2.textId)
            elseif choice == 3 then
                if c3 then
                    ASTRA_StreetSpawnCar(c3.model, c3.id, c3.textId)
                else
                    ASTRA_RequestCockpitToggle()
                end
            end
        end, forceReset)
    end

    local perPage = 2
    local totalPages = math.ceil(count / perPage)
    local p = tonumber(page) or 1
    if p < 1 or p > totalPages then
        p = 1
    end
    local idx1 = (p - 1) * perPage + 1
    local idx2 = idx1 + 1
    local c1 = cars[idx1]
    local c2 = cars[idx2]
    local l1 = formatTextId(c1.textId)
    local l2 = c2 and formatTextId(c2.textId) or TXT.view

    return ask(function(ui)
        return ui:ShowQuestionScreen4(
            TXT.takeCar,
            l1, 1,
            l2, 2,
            TXT.nextPage, 3,
            TXT.cancel, 4
        )
    end, function(choice)
        if choice == 1 then
            ASTRA_StreetSpawnCar(c1.model, c1.id, c1.textId)
        elseif choice == 2 then
            if c2 then
                ASTRA_StreetSpawnCar(c2.model, c2.id, c2.textId)
            else
                ASTRA_RequestCockpitToggle()
            end
        elseif choice == 3 then
            local nextP = p + 1
            if nextP > totalPages then
                nextP = 1
            end
            M.open(nextP, false)
        end
    end, forceReset)
end

if not ASTRA_HEARTBEAT then
    ASTRA_HEARTBEAT = true
    local function astraHeartbeat()
        if DelayBuffer then
            pcall(function()
                DelayBuffer:Insert(astraHeartbeat, nil, 100, 1, false)
            end)
        end
    end
    astraHeartbeat()
end

ASTRA_MENU = M
return true
