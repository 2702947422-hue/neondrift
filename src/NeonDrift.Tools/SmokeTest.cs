using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NeonDrift.Tools;

/// <summary>对运行中的接口走一遍核心链路：榜单、账号、点券、好友、私信、车手身份、房间、邀请。</summary>
internal static class SmokeTest
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static string _url = "";
    private static int _failures;
    /// <summary>已绑定的 pid 的凭证，发请求时自动带上。</summary>
    private static readonly Dictionary<string, (string Name, string Value)> Credentials = [];

    public static async Task<int> RunAsync(string baseUrl)
    {
        _url = baseUrl.TrimEnd('/') + "/lbapi";
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var stamp = (now % 100_000).ToString("D5");
        var (userA, userB) = ("车手A" + stamp, "车手B" + stamp);
        var (pidA, pidB) = ("pid-a-" + now, "pid-b-" + now);
        var (keyA, keyB, keyC, keyD) = (NewKey(), NewKey(), NewKey(), NewKey());

        var r = await Call(new { op = "list", track = "neon" });
        Check("读取榜单", r["scores"] is JsonArray, r);

        r = await Call(new { op = "authregister", username = userA, password = "secret123", secq = "我的车？", seca = "911" });
        Check("A 注册并返回 token", Ok(r) && r["token"] is not null, r);
        var token = Text(r["token"]);
        r = await Call(new { op = "authsave", token, data = new { v = 1, ts = now, keys = new { nd_name = userA } } });
        Check("A 云存档上传", Ok(r), r);
        r = await Call(new { op = "authload", token });
        Check("A 云存档恢复", Ok(r) && Text(r["save"]?["keys"]?["nd_name"]) == userA, r);
        r = await Call(new { op = "authregister", username = userB, password = "secret123", secq = "城市？", seca = "长治" });
        Check("B 注册", Ok(r), r);
        r = await Call(new { op = "authlogin", username = userA, password = "secret123" });
        Check("A 密码登录", Ok(r) && r["token"] is not null, r);
        r = await Call(new { op = "authsecq", username = userA });
        Check("读取密保问题", Text(r["q"]) == "我的车？", r);
        r = await Call(new { op = "authreset", username = userA, seca = "911", password = "newpass123" });
        Check("密保重置密码", Ok(r), r);
        r = await Call(new { op = "authlogin", username = userA, password = "newpass123" });
        Check("新密码登录", Ok(r), r);

        token = Text(r["token"]);
        r = await Call(new { op = "recharge_balance", token });
        Check("点券钱包（失败多半是没执行 recharge.sql）", Ok(r) && (long?)r["cp"] == 0, r);
        if ((bool?)r["mockEnabled"] == true)
        {
            r = await Call(new { op = "recharge_create", token, amountYuan = 6 });
            Check("点券下单", Ok(r) && (long?)r["cp"] == 600, r);
            var orderNo = Text(r["orderNo"]);
            r = await Call(new { op = "recharge_pay_mock", token, orderNo });
            Check("演示支付到账", Ok(r) && (long?)r["cp"] == 600, r);
            r = await Call(new { op = "recharge_pay_mock", token, orderNo });
            Check("重复支付不重复到账", (bool?)r["idempotent"] == true && (long?)r["cp"] == 600, r);
        }

        // 旧页面：pid 从没绑定过，也不带凭证
        var pidOld = "pid-old-" + now;
        r = await CallRaw(new { op = "social", pid = pidOld, name = "旧" });
        Check(Denied(r) ? "未绑定的 pid 已关闭放行（IDENTITY_ALLOW_UNBOUND=0）" : "未绑定的 pid 不带凭证先放行", Ok(r) || Denied(r), r);
        r = await CallRaw(new { op = "social", pid = pidOld, key = NewKey(), name = "旧" });
        Check("没绑定的密钥不算凭证", Denied(r), r);
        r = await CallRaw(new { op = "dmpoll", pid = pidOld, after = 0 });
        Check("没绑定过的 pid 读不到私信（失败多半是没执行 player_keys.sql）", Denied(r), r);

        r = await Call(new { op = "pidclaim", pid = pidA, key = keyA });
        Check("A 绑定密钥", Ok(r), r);
        r = await Call(new { op = "pidclaim", pid = pidA, key = keyA });
        Check("同一把密钥重复绑定也算成功", Ok(r), r);
        r = await Call(new { op = "pidclaim", pid = pidA.ToUpperInvariant(), key = keyB });
        Check("别的密钥抢不走 A 的 pid", !Ok(r) && Text(r["error"]).Contains("已经绑定"), r);
        await Call(new { op = "pidclaim", pid = pidB, key = keyB });
        Credentials[pidA] = ("key", keyA);
        Credentials[pidB] = ("key", keyB);

        r = await Call(new { op = "social", pid = pidA, name = "A" });
        Check("A 分配好友码", Ok(r) && Text(r["code"]).Length == 6, r);
        r = await Call(new { op = "social", pid = pidB, name = "B" });
        Check("B 分配好友码", Ok(r) && Text(r["code"]).Length == 6, r);
        r = await Call(new { op = "friendadd", pid = pidA, target = Text(r["code"]) });
        Check("A 添加 B 为好友", Ok(r) && Any(r["friends"], "pid", pidB), r);
        r = await Call(new { op = "social", pid = pidB, name = "B" });
        Check("B 的好友列表出现 A（双向）", Any(r["friends"], "pid", pidA), r);

        var cid = "cid-" + now;
        foreach (var op in new[]
        {
            "dmsend", "dmpoll", "dmread", "social", "friendadd", "frienddel", "invite", "inviteack", "roomcreate", "roomjoin",
            "roompoll", "roomlive", "roomstart", "roomrematch", "roomtrack", "roomkick", "roomleave",
        })
        {
            r = await CallRaw(new { op, pid = pidA, to = pidB, peer = pidB, target = pidB, code = "ABCDE", text = "冒充" });
            Check($"{op} 不带凭证被拒绝", Denied(r), r);
            r = await CallRaw(new { op, pid = pidA, key = keyB, token, to = pidB, peer = pidB, target = pidB, code = "ABCDE", text = "冒充" });
            Check($"{op} 带别人的凭证被拒绝", Denied(r), r);
        }

        r = await Call(new { op = "dmsend", pid = pidA, key = keyA, to = pidB, name = "A", text = "晚上跑山？", cid });
        Check("A 给 B 发私信（失败多半是没执行 dm.sql）", Ok(r), r);
        r = await Call(new { op = "dmsend", pid = pidA, key = keyA, to = pidB, name = "A", text = "晚上跑山？", cid });
        Check("重发同一条也算成功", Ok(r), r);
        r = await Call(new { op = "dmpoll", pid = pidB, key = keyB, after = 0 });
        Check("B 只收到一条，未读 1", r["msgs"]?.AsArray().Count == 1 && Text(r["msgs"]?[0]?["m"]) == "晚上跑山？" && (int?)r["unread"]?[pidA] == 1, r);
        var lastId = (long?)r["maxId"] ?? 0;
        await Call(new { op = "dmread", pid = pidB, key = keyB, peer = pidA });
        r = await Call(new { op = "dmpoll", pid = pidB, key = keyB, after = lastId });
        Check("已读后没有新消息和未读", r["msgs"]?.AsArray().Count == 0 && r["unread"]?.AsObject().Count == 0, r);
        r = await Call(new { op = "dmsend", pid = pidA, key = keyA, to = "pid-c-" + now, name = "A", text = "你好" });
        Check("不是好友不能发私信", Text(r["error"]).Contains("好友"), r);

        r = await Call(new { op = "pidbind", pid = pidA, key = keyA, token });
        Check("A 登录后，游客 pid 归账号", Ok(r) && Text(r["pid"]) == pidA && (int?)r["friends"] == 0, r);
        foreach (var op in new[] { "dmpoll", "social" })
        {
            r = await CallRaw(new { op, pid = pidA, key = keyA, after = 0 });
            Check($"归账号后，原来的游客密钥作废（{op}）", Denied(r), r);
        }
        Credentials[pidA] = ("token", token);
        r = await Call(new { op = "dmpoll", pid = pidA, token, after = 0 });
        Check("凭登录令牌读到自己的私信", r["msgs"]?.AsArray().Count == 1, r);

        // A 换一台设备：那边的游客 C 已经有一位好友 D
        var (pidC, pidD) = ("pid-guest-c-" + now, "pid-guest-d-" + now);
        await Call(new { op = "pidclaim", pid = pidC, key = keyC });
        await Call(new { op = "pidclaim", pid = pidD, key = keyD });
        Credentials[pidC] = ("key", keyC);
        Credentials[pidD] = ("key", keyD);
        await Call(new { op = "social", pid = pidC, name = "C" });
        r = await Call(new { op = "social", pid = pidD, name = "D" });
        await Call(new { op = "friendadd", pid = pidC, target = Text(r["code"]) });
        r = await Call(new { op = "authlogin", username = userA, password = "newpass123" });
        var token2 = Text(r["token"]);
        r = await Call(new { op = "pidbind", pid = pidC, key = keyC, token = token2 });
        Check("A 在新设备登录，沿用原来的 pid", Text(r["pid"]) == pidA && (int?)r["friends"] == 1, r);
        r = await Call(new { op = "pidmerge", pid = pidC, key = keyC, token = token2, name = "A" });
        Check("把新设备上的好友并进账号", Ok(r), r);
        r = await Call(new { op = "social", pid = pidA, name = "A" });
        Check("A 同时有 B 和 D 两位好友", Any(r["friends"], "pid", pidB) && Any(r["friends"], "pid", pidD), r);
        r = await Call(new { op = "social", pid = pidD, name = "D" });
        Check("D 的好友里也有 A，游客 C 还在", Any(r["friends"], "pid", pidA) && Any(r["friends"], "pid", pidC), r);
        r = await CallRaw(new { op = "social", pid = pidA, token = token2, name = "A" });
        Check("新设备凭登录令牌看到好友", Ok(r), r);
        await Call(new { op = "authlogout", token = token2 });
        foreach (var op in new[] { "dmpoll", "social" })
        {
            r = await CallRaw(new { op, pid = pidA, token = token2, after = 0 });
            Check($"新设备退出登录后立刻失效（{op}）", Denied(r), r);
        }
        r = await Call(new { op = "dmpoll", pid = pidA, token, after = 0 });
        Check("原来那台设备不受影响", r["msgs"]?.AsArray().Count == 1, r);

        r = await Call(new { op = "roomcreate", pid = pidA, name = "A", track = "neon", laps = 3 });
        var room = Text(r["room"]?["code"]);
        Check("A 创建房间", Ok(r) && room.Length > 0, r);
        r = await Call(new { op = "roomjoin", pid = pidB, name = "B", code = room });
        Check("B 加入房间", Ok(r) && r["players"]?.AsArray().Count == 2, r);
        r = await Call(new { op = "roompoll", pid = pidB, code = room, prog = 0.42, lap = 2 });
        Check("大厅里的心跳不写比赛进度", (double?)Player(r, pidB)?["prog"] == 0, r);
        r = await Call(new { op = "roomlist", pid = pidA, limit = 24 });
        Check("公共房间列表", Any(r["rooms"], "code", room), r);

        r = await Call(new { op = "invite", pid = pidA, name = "A", code = room, to = new[] { pidB } });
        Check("A 邀请 B", (int?)r["sent"] == 1, r);
        r = await Call(new { op = "social", pid = pidB, name = "B" });
        Check("B 收到邀请", Any(r["invites"], "code", room), r);
        r = await Call(new { op = "inviteack", pid = pidB });
        Check("邀请全部已读", Ok(r), r);

        r = await Call(new { op = "submit", track = "smoke", name = userA, total = 82000, best = 40100, drift = 1200, ts = now });
        Check("成绩上报", Any(r["scores"], "name", userA), r);
        await Call(new { op = "submit", track = "smoke", name = userA, total = 82000, ts = now });
        r = await Call(new { op = "list", track = "smoke", limit = 50 });
        Check("重复成绩幂等", r["scores"]?.AsArray().Count(s => Text(s!["name"]) == userA) == 1, r);

        r = await Call(new { op = "roompoll", pid = pidB, code = room, ready = false, look = "f-race", title = "新手车手", busy = true });
        Check("房间里能看到 B 的人物和状态", Text(Player(r, pidB)?["look"]) == "f-race" && (bool?)Player(r, pidB)?["busy"] == true, r);
        await Call(new { op = "roomjoin", pid = pidB, name = "B", code = room, page = "p1" });
        await Call(new { op = "roomjoin", pid = pidB, name = "B", code = room, page = "p2" });
        r = await Call(new { op = "roompoll", pid = pidB, code = room, page = "p1" });
        Check("同一车手在另一页进房后，旧的那页退出", Text(r["error"]).Contains("另一个页面"), r);
        await Call(new { op = "roomleave", pid = pidB, code = room, page = "p1" });
        r = await Call(new { op = "roompoll", pid = pidB, code = room, page = "p2", ready = false });
        Check("旧的那页离开不影响新的那页", Ok(r) && Player(r, pidB) is not null, r);
        await Call(new { op = "social", pid = pidB, name = "B", room });
        await Call(new { op = "social", pid = pidB, name = "B", room = "" });
        r = await Call(new { op = "social", pid = pidA, name = "A" });
        Check("另一台设备停在菜单，不会冲掉 B 的房间", Text(r["friends"]?.AsArray().FirstOrDefault(f => Text(f!["pid"]) == pidB)?["room"]) == room, r);
        r = await Call(new { op = "roomstart", pid = pidA, code = room });
        Check("有人没准备时不能开始", Text(r["error"]).Contains("没准备"), r);
        await Call(new { op = "frienddel", pid = pidA, target = pidB });
        r = await Call(new { op = "friendadd", pid = pidA, player = pidB, code = room });
        Check("同房间直接加好友，不用好友码", Ok(r) && Any(r["friends"], "pid", pidB), r);
        r = await Call(new { op = "friendadd", pid = pidA, player = "pid-c-" + now, code = room });
        Check("不在房间里的人不能这样加", !Ok(r), r);
        r = await Call(new { op = "roompoll", pid = pidB, code = room, ready = true });
        Check("B 已准备", Player(r, pidB)?["ready"]?.GetValue<bool>() == true, r);
        r = await Call(new { op = "roomtrack", pid = pidA, code = room, laps = 5 });
        Check("只改圈数时赛道不变", (int?)r["room"]?["laps"] == 5 && Text(r["room"]?["track"]) == "neon", r);
        r = await Call(new { op = "roomtrack", pid = pidA, code = room, mode = "item" });
        Check("切到道具赛，赛道和圈数不变", Text(r["room"]?["mode"]) == "item" && (int?)r["room"]?["laps"] == 5 && Text(r["room"]?["track"]) == "neon", r);
        r = await Call(new { op = "roomstart", pid = pidA, code = room });
        var race = (long?)r["room"]?["start_at"] ?? 0;
        Check("A 开始对战", Text(r["room"]?["state"]) == "race", r);
        r = await Call(new { op = "roompoll", pid = pidB, code = room, lap = 3, prog = 3, t_ms = 9000, fin = true });
        Check("发车前的旧完赛标记不生效", (bool?)Player(r, pidB)?["fin"] == false, r);
        await Call(new { op = "roomlive", pid = pidA, code = room, p = new[] { 1.5, 0, 2, 0.1, 30, 0 }, prog = 0.1 });
        r = await Call(new { op = "roomlive", pid = pidB, code = room });
        Check("B 看到 A 的实时位置", (double?)r["players"]?[0]?["p"]?[0] == 1.5, r);

        r = await Call(new { op = "roomlive", pid = pidA, code = room, race, ev = new[] { new { id = 1, k = "missile", to = pidB, v = new[] { 0.5 } } } });
        Check("A 的道具事件已送达", (int?)r["ack"] == 1, r);
        r = await Call(new { op = "roomlive", pid = pidB, code = room, race, since = 0 });
        Check("B 收到 A 的道具事件", Text(r["events"]?[0]?["k"]) == "missile" && Text(r["events"]?[0]?["to"]) == pidB, r);

        await Task.Delay(5_200);   // 等倒计时走完
        await Call(new { op = "roompoll", pid = pidB, code = room, lap = 3, prog = 3, t_ms = 9000, fin = true });
        r = await Call(new { op = "roompoll", pid = pidB, code = room, lap = 1, prog = 0.5, t_ms = 12000, fin = false });
        Check("冲线后成绩不再变", (bool?)Player(r, pidB)?["fin"] == true && (long?)Player(r, pidB)?["t"] == 9000, r);
        r = await Call(new { op = "roomrematch", pid = pidA, code = room });
        Check("回到大厅", Text(r["room"]?["state"]) == "lobby", r);

        r = await Call(new { op = "roomleave", pid = pidB, code = room });
        Check("B 离开房间", Ok(r), r);
        r = await Call(new { op = "roomleave", pid = pidA, code = room });
        Check("A 离开后空房关闭", (bool?)r["closed"] == true, r);

        Console.WriteLine(_failures == 0 ? "\n全部冒烟测试通过" : $"\n{_failures} 项失败");
        return _failures == 0 ? 0 : 1;
    }

    private static JsonNode? Player(JsonNode r, string pid) =>
        (r["players"] as JsonArray)?.FirstOrDefault(p => Text(p!["pid"]) == pid);

    private static Task<JsonNode> Call(object payload)
    {
        var request = JsonSerializer.SerializeToNode(payload)!.AsObject();
        if (!request.ContainsKey("key") && !request.ContainsKey("token")
            && Credentials.TryGetValue(Text(request["pid"]), out var credential)) request[credential.Name] = credential.Value;
        return CallRaw(request);
    }

    private static async Task<JsonNode> CallRaw(object payload)
    {
        using var response = await Http.PostAsJsonAsync(_url, payload);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync()) ?? new JsonObject();
    }

    private static void Check(string label, bool passed, JsonNode response)
    {
        if (!passed) _failures++;
        Console.WriteLine(passed ? $"PASS {label}" : $"FAIL {label}  {response.ToJsonString()}");
    }

    private static bool Ok(JsonNode r) => (bool?)r["ok"] == true;

    /// <summary>因为身份不对被拒绝，而不是别的错误。</summary>
    private static bool Denied(JsonNode r) => Text(r["error"]).Contains("身份");

    private static string NewKey() => RandomNumberGenerator.GetHexString(64, lowercase: true);

    private static string Text(JsonNode? node) => node?.ToString() ?? "";

    private static bool Any(JsonNode? list, string key, string value) =>
        list is JsonArray items && items.Any(x => Text(x?[key]) == value);
}
