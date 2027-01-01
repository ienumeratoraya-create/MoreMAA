#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MoreMAA;

// Adapter for the Windows client's config/gui.new.json v1. Never edit the original
// installation or patch an open client's on-disk cache. All writes are atomic.
internal static class MaaConfig
{
    private const string FormatError = "MAA 配置格式无法识别。请用官方窗口核对配置，暂未派发任务。";
    private const string Changed = "该副本的连接或安全设置已变化。请退出此副本，再从 MoreMAA 启动。";
    private static readonly Dictionary<string, string> Names = new()
    {
        ["StartUp"]="唤醒", ["Fight"]="作战", ["Infrast"]="基建", ["Recruit"]="公招",
        ["Award"]="领奖", ["Mall"]="信用", ["Roguelike"]="肉鸽", ["CloseDown"]="关闭游戏",
        ["OperProgress"]="干员培养", ["DepotMaintain"]="库存", ["UserDataUpdate"]="更新数据",
        ["SwitchTheme"]="主题", ["OperBox"]="干员识别", ["Depot"]="仓库",
        ["Custom"]="自定义", ["Copilot"]="自动战斗", ["SSSCopilot"]="保全派驻", ["SingleStep"]="单步"
    };

    private static string PathOf(string dir) => Path.Combine(dir, "config", "gui.new.json");
    private static InvalidDataException Invalid() => new(FormatError);
    private static JsonObject Obj(JsonObject parent, string key) => parent[key] as JsonObject ?? throw Invalid();
    private static JsonArray ListOf(JsonObject parent, string key) => parent[key] as JsonArray ?? throw Invalid();
    private static string Str(JsonObject parent, string key) =>
        parent[key] is JsonValue value && value.TryGetValue<string>(out var s) ? s : throw Invalid();
    private static JsonObject Current(JsonObject root) => Obj(Obj(root, "Configurations"), Str(root, "Current"));

    private static JsonObject Parse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || root["ConfigVersion"]?.GetValue<int>() != 1)
                throw Invalid();
            _ = Current(root);
            return root;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw Invalid();
        }
    }

    private static JsonObject Read(string dir) => Parse(File.ReadAllText(PathOf(dir)));

    public static string Client(string dir) =>
        Str(Obj(Obj(Current(Read(dir)), "Gui"), "RuntimeSettings"), "ClientType");

    public static string Inspect(string dir)
    {
        var selected = ListOf(Current(Read(dir)), "TaskQueue")
            .OfType<JsonObject>().Where(t => t["IsEnable"]?.GetValue<bool>() == true)
            .Select(t => Names.GetValueOrDefault(Str(t, "TaskType"), "其他")).ToArray();
        return selected.Length == 0 ? "未勾选任务" : string.Join(" · ", selected);
    }

    public static void Configure(string dir, int index, string address, string adb, string manager,
        string endpoint, string user, string device, string? client = null, bool minimize = true)
    {
        if (!Packages.IsManaged(dir)) throw new IOException("仅允许配置 MoreMAA 专属副本。");
        if (Packages.IsRunning(dir)) throw new IOException("MAA 或更新程序正在运行，请退出该副本后再试。");
        var file = PathOf(dir);
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("请勿使用配置文件链接。");
        var text = File.ReadAllText(file);
        var root = Parse(text);
        var marker = Path.Combine(dir, "config", ".maadesk-new");
        bool first = File.Exists(marker);
        var global = Obj(root, "Gui");
        global["UseTray"] = true;
        global["MinimizeToTray"] = minimize;
        global["MinimizeOnStartup"] = minimize;
        global["HideCloseButton"] = false;
        // An empty dictionary recreates MAA's default global shortcuts.
        global["HotKeys"] = new JsonObject { ["ShowGui"] = null, ["LinkStart"] = null };
        var update = Obj(root, "Update");
        update["VersionType"] = "Stable";
        update["AllowNightlyUpdates"] = false;
        update["CheckOnStartup"] = true;
        update["AutoDownloadUpdatePackage"] = true;
        update["AutoInstallUpdatePackage"] = true;
        update["DoNotShowUpdate"] = false;
        if (first)
        {
            // A pending package can point outside the copy. A managed instance's own
            // pending OTA on subsequent starts must survive until official restart.
            update["UpdatePackage"] = "";
            update["IsFirstBoot"] = false;
            update["UpdateSource"] = "GitHub";
            update["GitHubToken"] = "";
            update.Remove("GitHubTokenExpiresAt");
            update["MirrorChyanCdk"] = "";
            update["MirrorChyanCdkExpiredTime"] = 0L;
            update["Proxy"] = "";
        }
        Bind(root, index, address, adb, manager, endpoint, user, device, client, false);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(root, new JsonSerializerOptions { WriteIndented = true });
        var verify = Parse(Encoding.UTF8.GetString(bytes));
        Bind(verify, index, address, adb, manager, endpoint, user, device, client, true);
        var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (Packages.IsRunning(dir) || File.ReadAllText(file) != text)
                throw new IOException("MAA 已启动或配置刚被修改，未覆盖。请稍后重试。");
            File.Move(tmp, file, overwrite: true);
            if (first) File.Delete(marker);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    // Check live settings again before dispatch. A configuration change made in the
    // official window must never be silently repaired while its process is running.
    public static void Check(string dir, int index, string address, string adb, string manager,
        string endpoint, string user, string device, string? client = null)
    {
        if (!Packages.IsManaged(dir)) throw new IOException("该目录不是 MoreMAA 专属副本。");
        var root = Read(dir);
        Bind(root, index, address, adb, manager, endpoint, user, device, client, true);
        if (!ListOf(Current(root), "TaskQueue").OfType<JsonObject>().Any(t =>
            t["IsEnable"]?.GetValue<bool>() == true && Str(t, "TaskType") is not ("StartUp" or "CloseDown")))
            throw new InvalidDataException("请先在「调整任务」里勾选至少一项日常。");
    }

    private static void Bind(JsonObject root, int index, string address, string adb, string manager,
        string endpoint, string user, string device, string? client, bool check)
    {
        endpoint = endpoint.TrimEnd('/');
        if (index < 0 || !address.StartsWith("127.0.0.1:", StringComparison.Ordinal)
            || !int.TryParse(address[10..], out var port) || port is <= 0 or > 65535 || address != $"127.0.0.1:{port}"
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Host != "127.0.0.1"
            || uri.Scheme != "http" || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != ""
            || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(device)
            || !Path.IsPathFullyQualified(adb) || !Path.IsPathFullyQualified(manager))
            throw new InvalidDataException("MuMu 或本机通信地址不正确。请刷新模拟器列表。");
        var home = Directory.GetParent(Path.GetDirectoryName(manager)!)?.FullName ?? throw Invalid();
        bool enhanced = new[] { @"nx_device\15.0\shell\sdk", @"nx_device\12.0\shell\sdk", @"shell\sdk" }
            .Any(p => File.Exists(Path.Combine(home, p, "external_renderer_ipc.dll")));
        // In ordinary non-bridge mode MaaCore derives the native rendering index
        // from the port. Never substitute generic ADB input on the shared emulator.
        int k = (port - 16384) / 4;
        if (!enhanced || port < 16384 || (((k & 7) << 5) | (k >> 3)) != index)
            throw new InvalidDataException("MuMu 增强组件缺失或端口与实例编号不符。请检查模拟器并刷新。");

        void Set<T>(JsonObject fields, string key, T value) where T : notnull
        {
            if (!check) fields[key] = JsonValue.Create(value);
            else if (fields[key] is not JsonValue v || !v.TryGetValue<T>(out var actual)
                || !EqualityComparer<T>.Default.Equals(value, actual))
                throw new InvalidDataException(Changed);
        }
        // The official Windows client protects all four remote fields and
        // CustomWebhook strings with DPAPI (UTF-8, CurrentUser, no entropy).
        void Secret(JsonObject fields, string key, string plain)
        {
            try
            {
                if (!check)
                    fields[key] = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
                else if (Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Str(fields, key)), null, DataProtectionScope.CurrentUser)) != plain)
                    throw new InvalidDataException(Changed);
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                throw new InvalidDataException("本机通信配置不可用，请在原 Windows 用户下重新启动该副本。");
            }
        }

        var timers = Obj(root, "Timers");
        Set(timers, "ForceScheduledStart", false);
        Set(timers, "ScheduledWakeUp", false);
        foreach (var timer in ListOf(timers, "List")) Set(timer as JsonObject ?? throw Invalid(), "IsEnabled", false);
        foreach (var pair in Obj(root, "Configurations"))
        {
            var profile = pair.Value as JsonObject ?? throw Invalid();
            var gui = Obj(profile, "Gui");
            var connect = Obj(gui, "ConnectSettings");
            if (!connect.ContainsKey("Address") || !connect.ContainsKey("AutoDetect")) throw Invalid();
            Set(connect, "Config", "MuMuEmulator12");
            Set(connect, "AutoDetect", false);
            Set(connect, "AlwaysAutoDetect", false);
            Set(connect, "AllowAdbRestart", false);
            Set(connect, "AllowAdbHardRestart", false);
            Set(connect, "KillAdbOnExit", false);
            Set(connect, "AdbPath", adb);
            Set(connect, "Address", address);
            Set(connect, "TouchMode", "MumuExtras");
            if (!check)
            {
                connect["AddressHistory"] = new JsonArray(JsonValue.Create(address));
                connect["AdbReplaced"] = false;
            }
            var extra = Obj(Obj(connect, "Extras"), "MuMuEmulator12");
            Set(extra, "EmulatorPath", home);
            Set(extra, "IsEnabled", true);
            Set(extra, "EnableBridgeConnection", false);
            Set(extra, "InstanceIndex", index);

            var run = Obj(gui, "RuntimeSettings");
            var target = client ?? Str(run, "ClientType");
            if (target is not ("Official" or "Bilibili" or "EN" or "JP" or "KR" or "Txwy")) throw Invalid();
            Set(run, "ClientType", target);
            // The manager has already launched and checked the exact Android display.
            // Do not let StartUpTask reopen, move, or restart either game after that check.
            Set(run, "StartGame", false);
            Set(run, "PreRunScript", "");
            Set(run, "PostRunScript", "");
            Set(run, "ExecuteScriptOnCopilot", false);
            Set(run, "ExecuteScriptOnManualStop", false);
            var start = Obj(gui, "StartUpSettings");
            Set(start, "RunDirectly", false);
            Set(start, "SkipStartupAutoRunAfterUpdate", true);
            Set(start, "StartEmulator", false);
            Set(start, "StartPcClient", false);
            Set(start, "RestartEmulatorWhenAdbFailed", false);
            Set(start, "RestartPcClientWhenConnectFailed", false);
            Set(gui, "PostActions", "None");
            if (!check)
            {
                var label = target switch { "Official" => "官服", "Bilibili" => "B服", _ => target };
                gui["WindowTitlePrefix"] = $"MoreMAA · MuMu {index} · {label}";
                start["EmulatorPath"] = "";
                start["EmulatorAddCommand"] = "";
                start["PcClientPath"] = "";
                start["PcClientAddCommand"] = "";
            }
            var third = Obj(gui, "ThirdParty");
            Set(third, "ReportToPenguin", false);
            Set(third, "ReportToYituliu", false);
            Set(third, "OperBoxUseYituliuApi", false);
            Set(third, "EnableOperBoxAssist", false);
            if (!check) { third["PenguinId"] = ""; third["YituliuOpenApiToken"] = ""; }

            var remote = Obj(gui, "RemoteControl");
            if (!remote.ContainsKey("RemoteControlGetTaskEndpointUri")) throw Invalid();
            Secret(remote, "RemoteControlGetTaskEndpointUri", endpoint + "/get");
            Secret(remote, "RemoteControlReportStatusUri", endpoint + "/report");
            Secret(remote, "RemoteControlUserIdentity", user);
            Secret(remote, "RemoteControlDeviceIdentity", device);
            Set(remote, "RemoteControlPollIntervalMs", 1000);

            var external = Obj(gui, "ExternalNotification");
            var hooks = ListOf(external, "Configs");
            if (!check)
            {
                hooks.Clear();
                hooks.Add(new JsonObject { ["$type"] = "CustomWebhook", ["Headers"] = "" });
            }
            if (hooks.Count != 1 || hooks[0] is not JsonObject hook || Str(hook, "$type") != "CustomWebhook")
                throw new InvalidDataException(Changed);
            Secret(hook, "Url", endpoint + "/notify");
            Secret(hook, "Body", JsonSerializer.Serialize(new { user, device, title = "{title}", content = "{content}", time = "{time}" }));
            var delivery = Obj(external, "Delivery");
            Set(delivery, "Enable", true);
            Set(delivery, "SendWhenComplete", true);
            Set(delivery, "SendWhenError", true);
            Set(delivery, "SendWhenStalled", true);
            Set(delivery, "SendBeforeScheduledStart", false);
            Set(delivery, "SendAfterLogCount", false);
            Set(delivery, "SendWhenContentMatches", false);
            Set(delivery, "IncludePreviousLogs", false);
            Set(Obj(gui, "Notification"), "EnableStallTimeout", true);

            var queue = ListOf(profile, "TaskQueue");
            var startups = queue.OfType<JsonObject>().Where(t => Str(t, "TaskType") == "StartUp").ToArray();
            if (startups.Length > 1) throw Invalid();
            if (check)
            {
                if (startups.Length != 1 || queue[0] != startups[0]) throw new InvalidDataException(Changed);
            }
            else if (startups.Length == 0)
            {
                queue.Insert(0, new JsonObject { ["$type"] = "StartUpTask", ["Name"] = "", ["TaskType"] = "StartUp" });
                profile["TaskSelectedIndex"] = 0;
            }
            else if (queue[0] != startups[0])
            {
                queue.Remove(startups[0]);
                queue.Insert(0, startups[0]);
                profile["TaskSelectedIndex"] = 0;
            }
            foreach (var item in queue)
            {
                var task = item as JsonObject ?? throw Invalid();
                string type = Str(task, "TaskType");
                if (!Names.ContainsKey(type) || Str(task, "$type") != type + "Task") throw Invalid();
                switch (type)
                {
                    case "StartUp":
                        Set(task, "IsEnable", true);
                        Set(task, "AccountSwitchEnabled", false);
                        Set(task, "AccountName", "");
                        break;
                    case "Fight":
                        Set(task, "UseStone", false);
                        Set(task, "StoneCount", 0);
                        Set(task, "UseStoneAllowSave", false);
                        break;
                    case "DepotMaintain":
                        Set(task, "UseStone", false);
                        foreach (var plan in ListOf(task, "PlanList"))
                        {
                            var p = plan as JsonObject ?? throw Invalid();
                            Set(p, "UseStone", false);
                            Set(p, "StoneCount", 0);
                        }
                        break;
                    case "Award":
                        Set(task, "FreeGacha", false);
                        foreach(var name in new[]{"GreenTicketStore","YellowTicketStore","RedTicketStore"})
                            if(task.ContainsKey(name))Set(task,name,false);
                        break;
                    case "Custom": case "Copilot": case "SSSCopilot": case "SingleStep":
                        Set(task, "IsEnable", false);
                        break;
                }
            }
        }
    }
}
