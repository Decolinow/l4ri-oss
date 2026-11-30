namespace Lari.AI.Distribution.Redis.Billing;

/// <summary>
/// The Lua scripts of the Redis budget hold layer. Keys carry the hash tag <c>{tenant}</c> (<c>lari:budget:{t}:exp</c> sorted set of hold id by expiry
/// in milliseconds, <c>lari:budget:{t}:data</c> hash of hold id to <c>user US agent US unit US currency US amount US expiresMs</c> with US the unit
/// separator, <c>lari:budget:{t}:boot</c> the marker that the tenant's holds were loaded from the durable store), so every script touches one slot.
/// Amounts are scaled to integers before they reach a script (tokens by 1, currency by 1,000,000), because Redis numbers are doubles and a limit
/// check on decimals would misfire at the exact limit. A script runs in time proportional to the live holds of one tenant (tens to hundreds).
/// </summary>
internal static class RedisBudgetHoldScripts
{
    // A raw string literal drops its last line break, so this ends with an explicit one: without it the scripts built as
    // Split + """...""" fuse the last token of the helpers with the first of the body ("endlocal now = ...") and Redis
    // refuses every one of them with "'=' expected near 'now'".
    private const string Split = """
        local function split(s)
            local out, pos = {}, 1
            while true do
                local i = string.find(s, '\31', pos, true)
                if not i then out[#out + 1] = string.sub(s, pos); break end
                out[#out + 1] = string.sub(s, pos, i - 1)
                pos = i + 1
            end
            return out
        end
        local function purge(now)
            local expired = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', now)
            for _, id in ipairs(expired) do
                redis.call('ZREM', KEYS[1], id)
                redis.call('HDEL', KEYS[2], id)
            end
        end
        local function keep(ttl)
            for i = 1, 3 do
                if redis.call('PTTL', KEYS[i]) < ttl * 1000 then redis.call('EXPIRE', KEYS[i], ttl) end
            end
        end
        """ + "\n";

    /// <summary>
    /// KEYS exp, data, boot. ARGV: 1 now ms, 2 id, 3 user, 4 agent, 5 unit, 6 currency, 7 amount, 8 expires ms, 9 mode (0 exact, 1 up to), 10 minimum,
    /// 11 max live holds, 12 grace seconds, 13 constraint count, then per constraint 5 values: has user (0/1), user, has agent (0/1), agent, headroom.
    /// Returns {3} when the tenant has no boot marker (the layer rebuilds it), {2} when the tenant is at its hold limit, {0, index, held} when
    /// refused, {1, granted, roomAfter, constrained} when stored.
    /// </summary>
    internal const string TryHoldScript = Split + """
        if redis.call('EXISTS', KEYS[3]) == 0 then return {3} end
        local now = tonumber(ARGV[1])
        purge(now)
        local unit, currency = ARGV[5], ARGV[6]
        local amount = tonumber(ARGV[7])
        local n = tonumber(ARGV[13])
        local helds = {}
        for i = 1, n do helds[i] = 0 end
        local count = 0
        local entries = redis.call('HGETALL', KEYS[2])
        for k = 1, #entries, 2 do
            count = count + 1
            local f = split(entries[k + 1])
            if f[3] == unit and f[4] == currency then
                local a = tonumber(f[5])
                for i = 1, n do
                    local b = 14 + (i - 1) * 5
                    if (ARGV[b] == '0' or ARGV[b + 1] == f[1]) and (ARGV[b + 2] == '0' or ARGV[b + 3] == f[2]) then
                        helds[i] = helds[i] + a
                    end
                end
            end
        end
        local mode = ARGV[9]
        local tightest, tIdx, tHeld = nil, 0, 0
        for i = 1, n do
            local room = tonumber(ARGV[14 + (i - 1) * 5 + 4]) - helds[i]
            if mode == '0' and amount > room then return {0, i, helds[i]} end
            if tightest == nil or room < tightest then tightest = room; tIdx = i; tHeld = helds[i] end
        end
        local granted = amount
        if mode == '1' and n > 0 then
            granted = math.min(amount, tightest)
            if granted < 0 or granted < tonumber(ARGV[10]) then return {0, tIdx, tHeld} end
        end
        if count >= tonumber(ARGV[11]) then return {2} end
        local value = ARGV[3] .. '\31' .. ARGV[4] .. '\31' .. unit .. '\31' .. currency .. '\31' .. string.format('%.0f', granted) .. '\31' .. ARGV[8]
        redis.call('ZADD', KEYS[1], tonumber(ARGV[8]), ARGV[2])
        redis.call('HSET', KEYS[2], ARGV[2], value)
        keep(math.ceil((tonumber(ARGV[8]) - now) / 1000) + tonumber(ARGV[12]))
        local roomAfter = 0
        if tightest ~= nil then roomAfter = tightest - granted end
        local constrained = 0
        if n > 0 then constrained = 1 end
        return {1, granted, roomAfter, constrained}
        """;

    /// <summary>KEYS exp, data. ARGV 1 id. Removes the hold from both structures.</summary>
    internal const string ReleaseScript = """
        redis.call('ZREM', KEYS[1], ARGV[1])
        redis.call('HDEL', KEYS[2], ARGV[1])
        return 1
        """;

    /// <summary>KEYS exp, data, boot. ARGV 1 id, 2 new expires ms, 3 grace seconds, 4 now ms. Moves the expiry later, never earlier.</summary>
    internal const string ExtendScript = Split + """
        local current = redis.call('ZSCORE', KEYS[1], ARGV[1])
        if not current or tonumber(current) >= tonumber(ARGV[2]) then return 0 end
        local value = redis.call('HGET', KEYS[2], ARGV[1])
        if not value then return 0 end
        local f = split(value)
        f[6] = ARGV[2]
        redis.call('HSET', KEYS[2], ARGV[1], table.concat(f, '\31'))
        redis.call('ZADD', KEYS[1], tonumber(ARGV[2]), ARGV[1])
        keep(math.ceil((tonumber(ARGV[2]) - tonumber(ARGV[4])) / 1000) + tonumber(ARGV[3]))
        return 1
        """;

    /// <summary>
    /// KEYS exp, data, boot. ARGV: 1 now ms, 2 has user, 3 user, 4 has agent, 5 agent, 6 unit, 7 currency. Returns -1 without a boot marker, otherwise the
    /// scaled sum of the live holds that count toward a budget of that scope.
    /// </summary>
    internal const string SumScript = Split + """
        if redis.call('EXISTS', KEYS[3]) == 0 then return -1 end
        local now = tonumber(ARGV[1])
        local total = 0
        local entries = redis.call('HGETALL', KEYS[2])
        for k = 1, #entries, 2 do
            local f = split(entries[k + 1])
            if tonumber(f[6]) > now and f[3] == ARGV[6] and f[4] == ARGV[7]
                and (ARGV[2] == '0' or ARGV[3] == f[1]) and (ARGV[4] == '0' or ARGV[5] == f[2]) then
                total = total + tonumber(f[5])
            end
        end
        return total
        """;

    /// <summary>KEYS exp, data, boot. ARGV 1 now ms. Returns {0} without a boot marker, otherwise {1, id, value, id, value, ...} of the live holds.</summary>
    internal const string ListScript = Split + """
        if redis.call('EXISTS', KEYS[3]) == 0 then return {0} end
        local now = tonumber(ARGV[1])
        local out = {1}
        local entries = redis.call('HGETALL', KEYS[2])
        for k = 1, #entries, 2 do
            local f = split(entries[k + 1])
            if tonumber(f[6]) > now then
                out[#out + 1] = entries[k]
                out[#out + 1] = entries[k + 1]
            end
        end
        return out
        """;

    /// <summary>
    /// KEYS exp, data, boot. ARGV: 1 now ms, 2 grace seconds, 3 count, then per hold 3 values: id, value, expires ms. Loads the tenant's live holds from the
    /// durable store (idempotent) and sets the boot marker.
    /// </summary>
    internal const string LoadScript = Split + """
        local now = tonumber(ARGV[1])
        local n = tonumber(ARGV[3])
        local latest = now + 3600000
        for i = 1, n do
            local b = 4 + (i - 1) * 3
            redis.call('ZADD', KEYS[1], tonumber(ARGV[b + 2]), ARGV[b])
            redis.call('HSET', KEYS[2], ARGV[b], ARGV[b + 1])
            if tonumber(ARGV[b + 2]) > latest then latest = tonumber(ARGV[b + 2]) end
        end
        redis.call('SET', KEYS[3], '1')
        keep(math.ceil((latest - now) / 1000) + tonumber(ARGV[2]))
        return n
        """;
}
