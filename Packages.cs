#nullable enable
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MoreMAA;

/// <summary>Read the original distribution only. Publish complete, independently updatable instances.</summary>
internal static class Packages
{
    private const string Marker = @"config\.maadesk-instance";
    private const string Settings = @"config\gui.new.json";
    private const string Manifest = "filelist.txt";
    private static readonly StringComparer Case = StringComparer.OrdinalIgnoreCase;
    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly string[] UserFolders = { "config", "data", "cache", "debug", "achievement" };
    private static readonly string[] Required = { "MAA.exe", "MAA.dll", "MaaCore.dll", "MAA.Updater.exe", @"resource\config.json" };

    private static string Full(string dir) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
    private static bool Within(string child, string parent) =>
        Case.Equals(child, parent) || child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static string VersionOf(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";
        try
        {
            var exe = Path.Combine(dir, "MAA.exe");
            if (File.Exists(exe) && Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion, out var v))
                return v.ToString();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception) { }
        return "";
    }

    // null means a process is present but inaccessible. It cannot be assumed safe to overwrite.
    private static List<string?> ProcessDirs(string name)
    {
        var dirs = new List<string?>();
        foreach (var p in Process.GetProcessesByName(name))
        {
            using (p)
            {
                try
                {
                    var exe = p.MainModule?.FileName;
                    if (exe != null) dirs.Add(Path.GetDirectoryName(exe));
                    else if (!p.HasExited) dirs.Add(null);
                }
                catch (InvalidOperationException) { /* exited */ }
                catch (System.ComponentModel.Win32Exception) { dirs.Add(null); }
            }
        }
        return dirs;
    }

    private static bool Busy(string dir, string process) =>
        ProcessDirs(process).Any(x => x == null || Case.Equals(Full(x), dir));

    public static bool IsRunning(string dir) => !string.IsNullOrWhiteSpace(dir) &&
        (Busy(Full(dir), "MAA") || Busy(Full(dir), "MAA.Updater"));

    public static bool Updating(string dir) => !string.IsNullOrWhiteSpace(dir) && Busy(Full(dir),"MAA.Updater");

    public static List<string> FindRunning() => ProcessDirs("MAA").OfType<string>()
        .Where(d => !File.Exists(Path.Combine(d, Marker))).Distinct(Case).ToList();

    public static bool IsSource(string dir) =>
        !string.IsNullOrWhiteSpace(dir) && Path.IsPathFullyQualified(dir) &&
        !File.Exists(Path.Combine(dir, Marker)) && File.Exists(Path.Combine(dir, Manifest))
        && File.Exists(Path.Combine(dir, "MaaCore.dll"))
        && VersionOf(dir) != "";

    public static bool Configured(string dir) => IsSource(dir) && File.Exists(Path.Combine(dir,Settings));

    public static void VerifyInstallation(string dir,CancellationToken ct)
    {
        CheckRoot(dir);
        if(!IsSource(dir))throw new InvalidDataException("没有找到完整的官方 MAA 程序。");
        _=ReadList(dir,File.ReadAllBytes(Path.Combine(dir,Manifest)),ct);
    }

    public static string Locate()
    {
        var live = FindRunning().FirstOrDefault(IsSource);
        if (live != null) return live;
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[] { desktop, Path.Combine(home, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), home, AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))??"" }
            .Concat(DriveInfo.GetDrives().Where(d=>d.DriveType==DriveType.Fixed).Select(d=>d.RootDirectory.FullName));
        var candidates = new HashSet<string>(Case);
        foreach (var root in roots.Where(Directory.Exists))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "MAA*", SearchOption.TopDirectoryOnly))
                    if (IsSource(dir)) candidates.Add(dir);
                if(Case.Equals(root,desktop))
                {
                    foreach(var sub in Directory.EnumerateDirectories(root).Take(100))
                    try
                    {
                        if((File.GetAttributes(sub)&FileAttributes.ReparsePoint)!=0)continue;
                        foreach(var dir in Directory.EnumerateDirectories(sub,"MAA*"))
                            if(IsSource(dir)) candidates.Add(dir);
                    }
                    catch(Exception e) when(e is UnauthorizedAccessException or IOException){}
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        }
        // Only read MAA shortcuts. Never run a shortcut or its arguments.
        if (Directory.Exists(desktop))
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType != null)
                {
                    dynamic shell = Activator.CreateInstance(shellType)!;
                    foreach (var link in Directory.EnumerateFiles(desktop, "*MAA*.lnk"))
                    {
                        string path = shell.CreateShortcut(link).TargetPath;
                        if (Case.Equals(Path.GetFileName(path), "MAA.exe") && Path.GetDirectoryName(path) is {} dir && IsSource(dir))
                            candidates.Add(dir);
                    }
                }
            }
            catch (Exception e) when (e is COMException or UnauthorizedAccessException or IOException or NotSupportedException) { }
        }
        return candidates.OrderByDescending(Configured).ThenByDescending(d => Version.TryParse(VersionOf(d), out var v) ? v : null).FirstOrDefault() ?? "";
    }

    private static void CheckPlain(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("为保护原文件，不在链接或联接目录中部署 MAA。");
    }

    private static void CheckRoot(string path)
    {
        for (DirectoryInfo? d = new(path); d != null; d = d.Parent)
            if (d.Exists || d.LinkTarget != null) CheckPlain(d.FullName);
    }

    // Store ownership under config so MAA's full-package updater preserves it.
    private static string Stamp(string dir) => "MaaDesk/1:" + Path.GetFileName(dir);
    private static bool Owned(string path, string dir)
    {
        var marker = Path.Combine(path, Marker);
        if (!File.Exists(marker)) return false;
        CheckRoot(path);
        CheckPlain(Path.Combine(path, "config"));
        CheckPlain(marker);
        return new FileInfo(marker).Length < 1024 && Case.Equals(File.ReadAllText(marker), Stamp(dir));
    }

    public static bool IsManaged(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        try { return Owned(Full(dir), Full(dir)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    public static async Task PrepareAsync(string source, string dir, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try { await Task.Run(() => Prepare(source, dir, ct), ct).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    private static void Prepare(string source, string dir, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dir)) throw new ArgumentException("未指定实例目录。");
        dir = Full(dir);
        if (Path.GetDirectoryName(dir) == null) throw new IOException("不能将磁盘根目录用作实例。");
        CheckRoot(dir);
        string backup = dir + ".previous", stage = dir + ".preparing";
        bool hasSource = !string.IsNullOrWhiteSpace(source);
        if (hasSource)
        {
            source = Full(source);
            if (new[] { dir, backup, stage }.Any(d => Within(source, d) || Within(d, source)))
                throw new IOException("原版 MAA 与实例目录必须相互独立。");
        }
        if (File.Exists(dir)) throw new IOException("目标路径已被文件占用。");
        // If the manager was interrupted between the two same-volume renames, restore the last working folder.
        if (!Directory.Exists(dir) && Directory.Exists(backup))
        {
            if (!Owned(backup, dir) || IsRunning(backup)) throw new IOException("发现无法恢复的旧版目录，请检查备份。");
            Directory.Move(backup, dir);
        }
        bool existing = Directory.Exists(dir);
        if (existing && !Owned(dir, dir)) throw new IOException("该目录不属于本管理器，已保留原文件。");
        var incoming = hasSource ? VersionOf(source) : "";
        if (existing)
        {
            if (!Version.TryParse(VersionOf(dir), out var current) || Required.Any(x => !File.Exists(Path.Combine(dir, x))))
                throw new IOException("实例文件不完整，请检查上次升级及 .previous 备份。");
            foreach (var required in Required) CheckPlain(Path.Combine(dir, required));
            if (!Version.TryParse(incoming, out var next) || next <= current) return;
            if (IsRunning(dir)) throw new IOException("请先退出此实例的 MAA，稍后再更新。");
        }
        if (!hasSource || incoming.Length == 0) throw new IOException("请选择可用的原版 MAA.exe。");
        CheckRoot(source);
        if (Busy(source, "MAA.Updater")) throw new IOException("原版 MAA 正在更新，请稍后重试。");
        var manifest = Path.Combine(source, Manifest);
        if (!File.Exists(manifest)) throw new IOException("原版缺少 filelist.txt，请选择官方完整安装目录。");
        CheckPlain(manifest);
        var list = File.ReadAllBytes(manifest);
        var files = ReadList(source, list, ct);
        string config = Path.Combine(existing ? dir : source, Settings);
        CheckPlain(Path.GetDirectoryName(config)!);
        if (!File.Exists(config)) throw new IOException("请先打开一次原版 MAA，完成初始配置。");
        CheckPlain(config);
        byte[] snapshot = File.ReadAllBytes(config);
        using var parsed = JsonDocument.Parse(Encoding.UTF8.GetString(snapshot).TrimStart('\uFEFF'));
        if (parsed.RootElement.ValueKind != JsonValueKind.Object) throw new IOException("MAA 配置文件不完整。");
        ct.ThrowIfCancellationRequested();
        ClearSlot(stage, dir);
        Directory.CreateDirectory(Path.Combine(stage, "config"));
        File.WriteAllText(Path.Combine(stage, Marker), Stamp(dir));
        try
        {
            File.WriteAllBytes(Path.Combine(stage, Manifest), list);
            foreach (var folder in files.Select(f => Path.GetDirectoryName(f.Name)!).Distinct(Case))
                if (folder.Length != 0) Directory.CreateDirectory(Path.Combine(stage, folder));
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                File.Copy(Path.Combine(source, file.Name), Path.Combine(stage, file.Name));
            }
            if (existing)
            {
                foreach (var folder in UserFolders)
                    CopyUserFolder(Path.Combine(dir, folder), Path.Combine(stage, folder), ct);
            }
            else
            {
                File.WriteAllBytes(Path.Combine(stage, Settings), snapshot);
                File.WriteAllText(Path.Combine(stage, "config", ".maadesk-new"), "1");
            }
            // Do not publish a mix of two releases if the original was being updated during the copy.
            if (Busy(source, "MAA.Updater") || VersionOf(source) != incoming || VersionOf(stage) != incoming ||
                !File.ReadAllBytes(manifest).SequenceEqual(list) ||
                !File.ReadAllBytes(Path.Combine(stage, Settings)).SequenceEqual(snapshot) ||
                files.Any(f => !f.Unchanged(source)))
                throw new IOException("复制期间 MAA 正在更新或配置有变化，请稍后重试。");
            ct.ThrowIfCancellationRequested();
            if (existing)
            {
                // Only a full replacement invalidates a queued OTA from the previous build.
                // The original config, including the old package name, stays in .previous.
                if (parsed.RootElement.TryGetProperty("Update", out var update) && update.ValueKind == JsonValueKind.Object &&
                    update.TryGetProperty("UpdatePackage", out var queued) && queued.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrEmpty(queued.GetString()))
                {
                    var nextConfig = JsonNode.Parse(parsed.RootElement.GetRawText())!;
                    nextConfig["Update"]!["UpdatePackage"] = "";
                    File.WriteAllBytes(Path.Combine(stage, Settings), JsonSerializer.SerializeToUtf8Bytes(nextConfig));
                }
                if (IsRunning(dir) || !File.ReadAllBytes(config).SequenceEqual(snapshot))
                    throw new IOException("实例已启动或设置已更改，未替换原文件。");
                ClearSlot(backup, dir);
                ct.ThrowIfCancellationRequested();
                if (IsRunning(dir) || !File.ReadAllBytes(config).SequenceEqual(snapshot))
                    throw new IOException("实例已启动或设置已更改，未替换原文件。");
                Directory.Move(dir, backup);
            }
            try { Directory.Move(stage, dir); }
            catch
            {
                if (existing && !Directory.Exists(dir)) Directory.Move(backup, dir);
                throw;
            }
        }
        catch
        {
            try { ClearSlot(stage, dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private sealed record Entry(string Name, long Length, DateTime LastWrite)
    {
        public bool Unchanged(string root)
        {
            var f = new FileInfo(Path.Combine(root, Name));
            return f.Exists && f.Length == Length && f.LastWriteTimeUtc == LastWrite;
        }
    }

    private static List<Entry> ReadList(string source, byte[] list, CancellationToken ct)
    {
        var entries = new List<Entry>();
        var unique = new HashSet<string>(Case);
        var folders = new HashSet<string>(Case);
        var invalid = Path.GetInvalidFileNameChars();
        using var reader = new StringReader(new UTF8Encoding(false, true).GetString(list).TrimStart('\uFEFF'));
        while (reader.ReadLine() is {} line)
        {
            ct.ThrowIfCancellationRequested();
            if (line.Length == 0) continue;
            var name = line.Replace('/', '\\');
            var parts = name.Split('\\');
            if (parts.Any(x => x.Length == 0 || x.EndsWith('.') || x.EndsWith(' ') || x.IndexOfAny(invalid) >= 0) ||
                UserFolders.Contains(parts[0], Case) || !unique.Add(name) || Case.Equals(name, Manifest))
                throw new IOException("MAA 文件清单包含重复条目、用户目录或不安全路径。");
            var path = source;
            for (int i = 0; i < parts.Length - 1; ++i)
            {
                path = Path.Combine(path, parts[i]);
                if (folders.Add(path)) CheckPlain(path);
            }
            var file = new FileInfo(Path.Combine(source, name));
            if (!file.Exists) throw new IOException("原版 MAA 缺少清单文件：" + name);
            CheckPlain(file.FullName);
            entries.Add(new(name, file.Length, file.LastWriteTimeUtc));
        }
        if (!Required.All(unique.Contains)) throw new IOException("请选择包含完整运行文件的官方 MAA 安装包。");
        return entries;
    }

    public static void CompletePatch(string from,Version expected,string stage,CancellationToken ct)
    {
        CheckRoot(from);CheckRoot(stage);
        if(VersionOf(from)!=expected.ToString() || Busy(Full(from),"MAA.Updater"))throw new IOException("增量包基础版本已变化");
        if(!(File.Exists(Path.Combine(stage,"changes.json")) || File.Exists(Path.Combine(stage,"removelist.txt"))))
            throw new InvalidDataException("缺少增量更新说明");
        var manifest=Path.Combine(from,Manifest);
        CheckPlain(manifest);
        var old=File.ReadAllBytes(manifest);
        var files=ReadList(from,old,ct);
        string next=Path.Combine(stage,Manifest);
        if(!File.Exists(next)) throw new InvalidDataException("无新版完整清单");
        var requested=new HashSet<string>(File.ReadAllLines(next).Select(x=>x.Replace('/','\\')),Case);
        foreach(var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if(!requested.Contains(file.Name))continue;
            var target=Path.Combine(stage,file.Name);
            if(File.Exists(target))continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(from,file.Name),target);
        }
        if(VersionOf(from)!=expected.ToString() || Busy(Full(from),"MAA.Updater") ||
            !old.SequenceEqual(File.ReadAllBytes(manifest)) || files.Any(f=>!f.Unchanged(from)))
            throw new IOException("增量包合并期间源文件已变更");
        _=ReadList(stage,File.ReadAllBytes(next),ct);
    }

    private static void CopyUserFolder(string from, string to, CancellationToken ct)
    {
        if (!Directory.Exists(from)) return;
        CheckPlain(from);
        Directory.CreateDirectory(to);
        foreach (var path in Directory.EnumerateFileSystemEntries(from))
        {
            ct.ThrowIfCancellationRequested();
            CheckPlain(path);
            var dest = Path.Combine(to, Path.GetFileName(path));
            if (Directory.Exists(path)) CopyUserFolder(path, dest, ct);
            else if (!Case.Equals(Path.GetFileName(path), ".maadesk-instance")) File.Copy(path, dest);
        }
    }

    private static void ClearSlot(string path, string dir)
    {
        if (!Directory.Exists(path)) return;
        if ((!Case.Equals(path, dir + ".preparing") && !Case.Equals(path, dir + ".previous")) ||
            !Owned(path, dir) || IsRunning(path))
            throw new IOException("临时目录或备份目录被占用，未覆盖任何文件。");
        Directory.Delete(path, recursive: true);
    }
}
