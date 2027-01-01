using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MoreMAA;

internal sealed record Device(int Index, string Name, string Address, bool Running)
{
    // A deleted slot can later be reused for another account.
    public long Created { get; init; }
    public bool Starting { get; init; }
}

/// <summary>Adapter for the official MuMuManager CLI. Never guesses a live ADB port.</summary>
internal static class MuMu
{
    private const string Exe = "MuMuManager.exe";
    private static readonly SemaphoreSlim CreateLock = new(1, 1);

    public static string Locate()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayer";
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var sub = root.OpenSubKey(key);
                if (sub?.GetValue("InstallLocation") is string dir && !string.IsNullOrWhiteSpace(dir))
                {
                    var path = Path.Combine(dir.Trim('"'), "nx_main", Exe);
                    if (File.Exists(path)) return path;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        foreach (var process in Process.GetProcessesByName("MuMuNxMain"))
        {
            using (process)
            {
                try
                {
                    if (Path.GetDirectoryName(process.MainModule?.FileName) is string path &&
                        File.Exists(Path.Combine(path, Exe))) return Path.Combine(path, Exe);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return string.Empty;
    }

    public static string Adb(string manager) =>
        Path.GetDirectoryName(manager) is string folder && folder.Length > 0 ? Path.Combine(folder, "adb.exe") : "";

    private static string Slot(int index) => index >= 0
        ? index.ToString(CultureInfo.InvariantCulture)
        : throw new ArgumentOutOfRangeException(nameof(index));

    private static string Get(JsonElement obj, string field) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(field, out var v) ? v.ToString() : "";

    private static bool Flag(JsonElement obj, string field) =>
        Get(obj, field) is "True" or "true" or "1";

    private static void Check(JsonElement reply)
    {
        foreach (var key in new[] { "errcode", "error_code" })
        {
            if (int.TryParse(Get(reply, key), out int code) && code != 0)
                throw new InvalidOperationException($"MuMu 返回错误 {code}，请在多开器中检查设备。");
        }
    }

    private static async Task<string> RunAsync(string manager, int seconds, CancellationToken ct, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(manager) || !File.Exists(manager) ||
            !string.Equals(Path.GetFileName(manager), Exe, StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("找不到 MuMuManager.exe，请检查模拟器安装位置。");
        var info = new ProcessStartInfo(manager)
        {
            WorkingDirectory = Path.GetDirectoryName(manager)!,
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("无法启动 MuMu 管理命令。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(), output, error).WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Never kill a virtual device or interrupt disk creation on a timeout.
            if (args[0] != "create")
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException(args[0] == "create"
                ? "创建设备仍未返回，请先在多开器查看，勿重复创建。" : "MuMu 响应超时，请稍后刷新。");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"MuMu 管理命令未完成（{process.ExitCode}），请检查多开器。");
        return output.Result.Trim().TrimStart('\uFEFF');
    }

    // Only an offline hint for the configuration screen. Never used for a running device.
    private static int OfflinePort(string manager, int index)
    {
        try
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manager)!, "..", "vms"));
            var paths = Directory.EnumerateDirectories(root, "MuMuPlayer-*-" + Slot(index)).Take(2).ToArray();
            if (paths.Length != 1) return 0;
            using var vm = JsonDocument.Parse(File.ReadAllText(Path.Combine(paths[0], "configs", "vm_config.json")));
            var node = vm.RootElement;
            foreach (var name in new[] { "vm", "nat", "port_forward", "adb" }) node = node.GetProperty(name);
            return int.TryParse(Get(node, "host_port"), out var port) ? port : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or KeyNotFoundException
                                   or InvalidOperationException or JsonException) { return 0; }
    }

    internal static List<Device> ParseDevices(string manager, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Check(root);
        IEnumerable<JsonElement> rows = root.ValueKind switch
        {
            JsonValueKind.Array => root.EnumerateArray(),
            JsonValueKind.Object when root.TryGetProperty("index", out _) => new[] { root },
            JsonValueKind.Object => root.EnumerateObject().Select(p => p.Value),
            _ => throw new InvalidDataException("无法识别 MuMu 设备列表。")
        };
        var result = new List<Device>();
        foreach (var row in rows)
        {
            if (!int.TryParse(Get(row, "index"), out var index) || index < 0) continue;
            var name = Get(row, "name");
            bool ready = Flag(row, "is_android_started");
            bool starting = !ready && Flag(row, "is_process_started");
            long.TryParse(Get(row, "created_timestamp"), out var created);
            int.TryParse(Get(row, "adb_port"), out var port);
            if (!ready && !starting && port <= 0) port = OfflinePort(manager, index);
            string address = Get(row, "adb_host_ip") is ("" or "127.0.0.1" or "localhost") && port is > 0 and <= 65535
                ? $"127.0.0.1:{port}" : "";
            result.Add(new Device(index, string.IsNullOrWhiteSpace(name) ? $"MuMu {index}" : name,
                                  address, ready) { Created = created, Starting = starting });
        }
        if (result.Select(x => x.Index).Distinct().Count() != result.Count ||
            result.Where(x => x.Running && x.Address.Length != 0).GroupBy(x => x.Address).Any(g => g.Count() > 1))
            throw new InvalidDataException("MuMu 报告了重复的编号或地址，请先核对多开器。");
        return result.OrderBy(x => x.Index).ToList();
    }

    public static Task<List<Device>> DiscoverAsync(string manager) => DiscoverAsync(manager, CancellationToken.None);

    public static async Task<List<Device>> DiscoverAsync(string manager, CancellationToken ct) =>
        ParseDevices(manager, await RunAsync(manager, 15, ct, "info", "-v", "all").ConfigureAwait(false));

    public static async Task StartAsync(string manager, int index, CancellationToken ct)
    {
        var output = await RunAsync(manager, 45, ct, "control", "-v", Slot(index), "launch").ConfigureAwait(false);
        if (!output.StartsWith('{')) return; // The caller polls info until Android is ready.
        using var reply = JsonDocument.Parse(output);
        Check(reply.RootElement);
        if (reply.RootElement.TryGetProperty(Slot(index), out var item)) Check(item);
    }

    public static async Task<bool?> HasGameAsync(string manager, int index, string packageName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(packageName) || !packageName.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_'))
            return null;
        try
        {
            var output = await RunAsync(manager, 12, ct, "control", "-v", Slot(index), "app", "info",
                                        "-pkg", packageName).ConfigureAwait(false);
            using var reply = JsonDocument.Parse(output);
            var item = reply.RootElement;
            Check(item);
            if (item.TryGetProperty(Slot(index), out var nested)) item = nested;
            Check(item);
            return Get(item, "state") switch
            {
                "running" or "stopped" => true,
                "not_installed" => false,
                _ => null
            };
        }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    private const string Official = "com.hypergryph.arknights";
    private const string Bili = "com.hypergryph.arknights.bilibili";
    public static async Task ConnectAdbAsync(string manager, int index, CancellationToken ct)
    {
        await RunAsync(manager, 12, ct, "adb", "-v", Slot(index), "-c", "connect").ConfigureAwait(false);
    }

    public static async Task ActivateGameAsync(string manager, int index, string packageName, CancellationToken ct)
    {
        if (packageName is not (Official or Bili)) throw new ArgumentException("不支持的游戏包名。", nameof(packageName));
        var output = await RunAsync(manager, 20, ct, "control", "-v", Slot(index), "app", "launch",
                                    "-pkg", packageName).ConfigureAwait(false);
        if (!output.StartsWith('{')) return;
        using var reply = JsonDocument.Parse(output);
        Check(reply.RootElement);
        if (reply.RootElement.TryGetProperty(Slot(index), out var item)) Check(item);
    }

    public static async Task<bool> KeepAliveAsync(string manager, int index, CancellationToken ct)
    {
        try
        {
            var output = await RunAsync(manager, 8, ct, "setting", "-v", Slot(index), "-k", "app_keptlive")
                .ConfigureAwait(false);
            using var reply = JsonDocument.Parse(output);
            var item = reply.RootElement;
            Check(item);
            if (item.TryGetProperty(Slot(index), out var nested)) item = nested;
            Check(item);
            return Flag(item, "app_keptlive");
        }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }

    // The app-info "stopped" state can mean a tab is in the background. Check Android's
    // actual per-display Activity records instead. No package name is supplied to a shell.
    public static async Task<Dictionary<string, int>> GameDisplaysAsync(string manager, int index, CancellationToken ct)
    {
        const string query = "shell dumpsys activity activities | grep -E '^Display #|topResumedActivity=|mResumedActivity[=:]'";
        try
        {
            var output = await RunAsync(manager, 8, ct, "adb", "-v", Slot(index), "-c", query).ConfigureAwait(false);
            return ParseGameDisplays(output);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return new(); }
    }

    internal static Dictionary<string, int> ParseGameDisplays(string output)
    {
        var byDisplay = new Dictionary<int, HashSet<string>>();
        int display = -1;
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Display #", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"^Display #(\d+)\b");
                display = int.TryParse(match.Groups[1].Value, out int id) ? id : -1;
                continue;
            }
            if (display < 0 || !Regex.IsMatch(line, @"^(?:topResumedActivity|mResumedActivity)[=:]")) continue;
            var activity = Regex.Match(line, @"\bu\d+\s+([\w.]+)/");
            if (!activity.Success) continue;
            if (!byDisplay.TryGetValue(display, out var packages))
                byDisplay[display] = packages = new(StringComparer.Ordinal);
            packages.Add(activity.Groups[1].Value);
        }
        var games = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in new[] { Official, Bili })
        {
            var displays = byDisplay.Where(x => x.Value.Contains(name)).ToArray();
            if (displays.Length == 1 && displays[0].Value.Count == 1)
                games[name] = displays[0].Key;
        }
        return games;
    }

    public static async Task<bool?> IsForegroundAsync(string manager, int index, string packageName, CancellationToken ct)
    {
        if (packageName is not (Official or Bili)) return null;
        const string query = "shell dumpsys window | grep -E 'Display: mDisplayId=|mCurrentFocus=|mTopFocusedDisplayId='";
        try
        {
            var output = await RunAsync(manager, 8, ct, "adb", "-v", Slot(index), "-c", query).ConfigureAwait(false);
            var top = Regex.Match(output, @"\bmTopFocusedDisplayId=(\d+)\b");
            if (!top.Success) return null;
            bool current = false;
            foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var header = Regex.Match(line, @"^Display: mDisplayId=(\d+)\b");
                if (header.Success) current = header.Groups[1].Value == top.Groups[1].Value;
                if (!current || !line.StartsWith("mCurrentFocus=", StringComparison.Ordinal)) continue;
                var app = Regex.Match(line, @"\bu\d+\s+([\w.]+)/");
                return app.Success ? app.Groups[1].Value == packageName : null;
            }
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    // Explicit user action only. Neither copy an existing account nor retry a create command.
    public static async Task<int> CreateAsync(string manager, CancellationToken ct)
    {
        if (!await CreateLock.WaitAsync(0, ct)) throw new InvalidOperationException("正在创建另一台设备。");
        try
        {
            var before = await DiscoverAsync(manager, ct).ConfigureAwait(false);
            var ids = before.Select(x => x.Index).ToHashSet();
            var output = await RunAsync(manager, 150, ct, "create", "-n", "1").ConfigureAwait(false);
            if (output.StartsWith('{'))
            {
                using var reply = JsonDocument.Parse(output);
                Check(reply.RootElement);
            }
            for (int attempt = 0; attempt < 30; attempt++)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                var now = await DiscoverAsync(manager, ct).ConfigureAwait(false);
                var added = now.Where(x => !ids.Contains(x.Index)).ToArray();
                if (added.Length == 1 && now.Count == before.Count + 1) return added[0].Index;
                if (added.Length > 1) break;
            }
            throw new InvalidOperationException("无法确认新设备编号，请先刷新设备列表，勿重复创建。");
        }
        finally { CreateLock.Release(); }
    }
}
