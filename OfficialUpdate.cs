#nullable enable
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MoreMAA;

/// <summary>Only full, stable, official Windows x64 distributions. No process is stopped or launched here.</summary>
internal static class OfficialUpdate
{
    private sealed record Release(Version Version, Uri Url, long Size, string? Digest, Uri? Alternate = null,
        string? BaseDir = null, Version? BaseVersion = null, Release? Full = null);
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 8 * 1024 * 1024
    };
    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly string[] Repos = { "MaaAssistantArknights", "MaaRelease" };
    private static readonly string[] Hosts = { "api.maa.plus", "api2.maa.plus" };
    private static readonly string[] Cdn = { "release-assets.githubusercontent.com", "objects.githubusercontent.com", "github-releases.githubusercontent.com" };

    static OfficialUpdate() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("MoreMAA/1.2");

    public static async Task<string> InstallAsync(string root, IProgress<string> progress, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(async ()=>
            {
                var destination=Path.Combine(root,"MAA");
                if(Packages.IsSource(destination))return destination;
                if(Directory.Exists(destination)||File.Exists(destination))throw new IOException("安装位置已被占用，未覆盖。请在设置中选择 MAA.exe。");
                string cache=Path.Combine(root,"updates");
                Directory.CreateDirectory(cache);
                for(DirectoryInfo? d=new(cache);d!=null;d=d.Parent)
                    if(d.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new IOException("安装目录不能位于链接中。");
                var stage=Path.Combine(root,"maa-install-"+Guid.NewGuid().ToString("N"));
                try
                {
                    progress.Report("正在查询 MAA 官方稳定版…");
                    var full=await Latest(Array.Empty<string>(),ct);
                    if(full.BaseDir!=null)throw new InvalidDataException("首次安装仅接受官方完整包");
                    await Obtain(full,stage,cache,progress,ct);
                    progress.Report("核实安装清单…");
                    Packages.VerifyInstallation(stage,ct);
                    ct.ThrowIfCancellationRequested();
                    Directory.Move(stage,destination);
                    return destination;
                }
                finally
                {
                    if(Directory.Exists(stage) && Path.GetDirectoryName(stage)==root)
                        TryClean(()=>Directory.Delete(stage,true));
                }
            },ct).ConfigureAwait(false);
        }
        finally{Gate.Release();}
    }

    public static async Task<string> SyncAsync(string source, string[] dirs, string cacheRoot, IProgress<string> progress, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await Task.Run(() => Sync(source, dirs, cacheRoot, progress, ct), ct).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    private static async Task<string> Sync(string source, string[] dirs, string cacheRoot, IProgress<string> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var idle = new List<string>();
        int busy = 0, updated = 0, same = 0, failed = 0;
        string? reason = null;
        foreach (string dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Packages.IsManaged(dir) || Packages.VersionOf(dir) == "") { failed++; reason = "实例目录或版本异常"; }
            else if (Packages.IsRunning(dir)) busy++;
            else idle.Add(dir);
        }
        if (idle.Count == 0)
            return busy > 0 ? "未中断运行中的实例。请先从托盘退出各副本的 MAA，再点更新。" :
                failed > 0 ? "未找到可更新的受管实例，请检查实例目录。" : "首次添加实例后即可更新。";

        progress.Report("正在检查 MAA 官方稳定版…");
        Version.TryParse(Packages.VersionOf(source), out var local);
        Release? remote = null;
        string? extracted = null;
        string package = source;
        string? offline = null;
        try
        {
            try
            {
                remote = await Latest(idle.Append(source).ToArray(),ct);
                if (remote.Version != local && idle.Any(d => Version.TryParse(Packages.VersionOf(d), out var v) && v < remote.Version))
                {
                    Directory.CreateDirectory(cacheRoot);
                    for (DirectoryInfo? f = new(cacheRoot); f != null; f = f.Parent)
                        if (f.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("更新缓存不能位于链接目录。");
                    extracted = Path.Combine(Path.GetFullPath(cacheRoot), "extract-" + Guid.NewGuid().ToString("N"));
                    try { await Obtain(remote, extracted, cacheRoot, progress, ct); }
                    catch(Exception e) when(remote.Full!=null && !ct.IsCancellationRequested &&
                         e is IOException or HttpRequestException or InvalidDataException)
                    {
                        progress.Report("增量包不适用，改用官方完整包…");
                        if(Directory.Exists(extracted))Directory.Delete(extracted,true);
                        remote=remote.Full;
                        await Obtain(remote,extracted,cacheRoot,progress,ct);
                    }
                    package = extracted;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or
                OperationCanceledException or JsonException or InvalidDataException or UnauthorizedAccessException or BadImageFormatException)
            {
                offline = ex is HttpRequestException http ? "官方网络请求失败（"+(http.StatusCode?.ToString()??http.GetBaseException().GetType().Name)+"）" :
                    ex is OperationCanceledException ? "连接官方源超时" :
                    ex is UnauthorizedAccessException or IOException ? "更新文件读写失败" : "官方包校验未通过";
                if (local == null) return offline + "，已保留现有版本。";
                remote = null;
                package = source;
            }
            ct.ThrowIfCancellationRequested();
            var target = remote?.Version ?? local!;
            foreach (var dir in idle)
            {
                ct.ThrowIfCancellationRequested();
                if (Packages.IsRunning(dir)) { busy++; continue; }
                if (Version.TryParse(Packages.VersionOf(dir), out var current) && current >= target) { same++; continue; }
                progress.Report($"同步 MAA {target} · {Path.GetFileName(dir)}");
                try
                {
                    await Packages.PrepareAsync(package, dir, ct);
                    if (!Version.TryParse(Packages.VersionOf(dir), out var installed) || installed < target)
                        throw new IOException("未能确认同步后的版本");
                    updated++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    failed++;
                    reason ??= Path.GetFileName(dir) + "：" + ex.Message;
                }
            }
            var info = new List<string> { offline == null ? $"官方稳定版 {target}" : $"{offline}，仅比较本机原版 {target}" };
            if (updated > 0) info.Add($"已更新 {updated} 个");
            if (same > 0) info.Add($"{same} 个无需更新");
            if (busy > 0) info.Add($"{busy} 个运行中，退出副本后可再试");
            if (failed > 0) info.Add($"{failed} 个未更新（{reason}）");
            return string.Join(" · ", info);
        }
        finally
        {
            if (extracted != null && Path.GetDirectoryName(extracted) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot)))
                TryClean(() => { if (Directory.Exists(extracted)) Directory.Delete(extracted, true); });
        }
    }

    private static void TryClean(Action cleanup)
    {
        try { cleanup(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static async Task<JsonDocument> Json(string url, int seconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        using var response = await Http.GetAsync(url, timeout.Token);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
    }

    private static Release ReadRelease(JsonElement json, bool github,Version? from=null)
    {
        string tag = json.GetProperty(github ? "tag_name" : "version").GetString() ?? "";
        if (!Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") || !Version.TryParse(tag[1..], out var version))
            throw new InvalidDataException("稳定版版本号无效。");
        string expected = from==null?$"MAA-{tag}-win-x64.zip":$"MAAComponent-OTA-v{from}_{tag}-win-x64.zip";
        var assets = (github ? json : json.GetProperty("details")).GetProperty("assets");
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != expected) continue;
            string url = asset.GetProperty("browser_download_url").GetString() ?? "";
            if (!Repos.Any(r => url == $"https://github.com/MaaAssistantArknights/{r}/releases/download/{tag}/{expected}")) continue;
            if (!asset.GetProperty("size").TryGetInt64(out long size) || size < 1024 * 1024 || size > 1024L * 1024 * 1024) continue;
            string? digest = asset.TryGetProperty("digest", out var hash) ? hash.GetString() : null;
            if (digest == "") digest = null;
            if (digest != null && !Regex.IsMatch(digest, @"\Asha256:[0-9a-fA-F]{64}\z"))
                throw new InvalidDataException("文件摘要格式异常。");
            var alternate = assets.EnumerateArray().FirstOrDefault(a =>
                a.TryGetProperty("name",out var name) && name.GetString()==expected &&
                a.TryGetProperty("size",out var len) && len.TryGetInt64(out var length) && length==size &&
                a.TryGetProperty("browser_download_url",out var link) && link.GetString()!=url &&
                Repos.Any(r=>link.GetString()==$"https://github.com/MaaAssistantArknights/{r}/releases/download/{tag}/{expected}"));
            return new Release(version, new Uri(url), size, digest?[7..],alternate.ValueKind==JsonValueKind.Object?
                new Uri(alternate.GetProperty("browser_download_url").GetString()!):null);
        }
        throw new InvalidDataException("未找到官方 x64 完整包。");
    }

    private static async Task<Release> Latest(string[] sources,CancellationToken ct)
    {
        Exception? failure = null;
        foreach (var host in Hosts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = await Json($"https://{host}/MaaAssistantArknights/api/version/stable.json", 24, ct);
                var full=ReadRelease(doc.RootElement,false);
                Release best=full;
                foreach(var folder in sources)
                {
                    if(!Version.TryParse(Packages.VersionOf(folder),out var v) || v>=full.Version)continue;
                    try
                    {
                        var patch=ReadRelease(doc.RootElement,false,v);
                        if(patch.Size<best.Size)best=patch with{BaseDir=folder,BaseVersion=v,Full=full};
                    }
                    catch(InvalidDataException){ }
                }
                return best;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or
                InvalidDataException or KeyNotFoundException or InvalidOperationException) { failure = e; }
        }
        ct.ThrowIfCancellationRequested();
        if (failure is HttpRequestException or OperationCanceledException) throw new HttpRequestException("检查版本失败。", failure);
        throw new InvalidDataException("官方版本信息不完整。", failure);
    }

    private static async Task<string?> Digest(Release release, CancellationToken ct)
    {
        if (release.Digest != null) return release.Digest;
        var repo = release.Url.Segments[2].TrimEnd('/');
        Release github;
        try
        {
            using var doc = await Json($"https://api.github.com/repos/MaaAssistantArknights/{repo}/releases/tags/v{release.Version}", 6, ct);
            github = ReadRelease(doc.RootElement, true,release.BaseVersion);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or
            JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException)
        {
            // The GitHub metadata API is rate-limited. A direct TLS download from the pinned release URL remains available.
            return null;
        }
        if (github.Size != release.Size || github.Url != release.Url) throw new InvalidDataException("两处官方发布信息不一致。");
        return github.Digest;
    }

    private static async Task Obtain(Release release, string extract, string root, IProgress<string> progress, CancellationToken ct)
    {
        var digest = await Digest(release, ct);
        string cache = Path.Combine(root, "maadesk-official-x64.zip");
        string part = Path.Combine(root, "download-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            progress.Report($"核对 MAA {release.Version} {(release.Full!=null?"增量包":"完整包")} · {release.Size/1048576.0:F1} MB");
            if(digest!=null && File.Exists(Path.Combine(root,release.Url.Segments[^1])))
            {
                using var local=File.OpenRead(Path.Combine(root,release.Url.Segments[^1]));
                if(local.Length==release.Size && await Matches(local,digest,ct))
                {
                    Unpack(local,extract,release,progress,ct);
                    return;
                }
            }
            if (digest != null && File.Exists(cache) && new FileInfo(cache).Length == release.Size)
            {
                using var old = File.OpenRead(cache);
                if (await Matches(old, digest, ct))
                {
                    Unpack(old, extract, release, progress, ct);
                    return;
                }
            }
            using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 131072, true))
            {
                for(int attempt=0; ; attempt++)
                {
                    try
                    {
                        var use=attempt==1 && release.Alternate!=null?release with { Url=release.Alternate }:release;
                        await Download(use, file, progress, ct);
                        break;
                    }
                    catch(Exception e) when(!ct.IsCancellationRequested && attempt<2 &&
                        e is HttpRequestException or IOException or OperationCanceledException)
                    {
                        progress.Report("连接中断，尝试官方备用下载线路…");
                        await Task.Delay(1500,ct);
                        file.SetLength(0);file.Position=0;
                    }
                }
                if (digest != null && !await Matches(file, digest, ct)) throw new InvalidDataException("安装包摘要不匹配。");
                Unpack(file, extract, release, progress, ct);
            }
            // Only reuse downloads which can be checked against an upstream digest on the next update.
            if (digest != null) TryClean(() => File.Move(part, cache, true));
        }
        finally { TryClean(() => File.Delete(part)); }
    }

    private static async Task<bool> Matches(Stream file, string digest, CancellationToken ct)
    {
        file.Position = 0;
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        return string.Equals(digest, actual, StringComparison.OrdinalIgnoreCase);
    }

    private static bool AllowedRedirect(Uri next) => next.Scheme == Uri.UriSchemeHttps && next.IsDefaultPort &&
        next.UserInfo.Length == 0 && Cdn.Contains(next.IdnHost, StringComparer.OrdinalIgnoreCase) &&
        next.AbsolutePath.StartsWith("/github-production-release-asset", StringComparison.Ordinal);

    private static async Task Download(Release release, Stream output, IProgress<string> progress, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        var token = deadline.Token;
        Uri uri = release.Url;
        for (int hop = 0; hop < 4; hop++)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,uri);
            request.Headers.ConnectionClose=true;
            using var connect=CancellationTokenSource.CreateLinkedTokenSource(token);
            connect.CancelAfter(TimeSpan.FromSeconds(45));
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connect.Token);
            connect.CancelAfter(Timeout.Infinite);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location is not {} redirect || !Uri.TryCreate(uri, redirect, out var next) || !AllowedRedirect(next))
                    throw new InvalidDataException("拒绝非官方安装包跳转。");
                uri = next;
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || (response.Content.Headers.ContentLength is long length && length != release.Size))
                throw new InvalidDataException("下载大小与官方记录不一致。");
            await using var input = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[131072];
            long count = 0, last = -1;
            int n;
            while ((n = await input.ReadAsync(buffer.AsMemory(), token)) > 0)
            {
                count += n;
                if (count > release.Size) throw new InvalidDataException("下载超出预期大小。");
                await output.WriteAsync(buffer.AsMemory(0, n), token);
                long percent = count * 100 / release.Size;
                if (percent != last) progress.Report($"下载 MAA {release.Version} · {percent}%");
                last = percent;
            }
            if (count != release.Size) throw new InvalidDataException("安装包下载不完整。");
            return;
        }
        throw new InvalidDataException("下载重定向次数异常。");
    }

    private static string SafePath(string root, string name)
    {
        var parts = name.Replace('/', '\\').TrimEnd('\\').Split('\\');
        var invalid = Path.GetInvalidFileNameChars();
        if (parts.Any(x => x.Length == 0 || x.EndsWith('.') || x.EndsWith(' ') || x.IndexOfAny(invalid) >= 0 ||
            Regex.IsMatch(x, @"\A(?:CON|NUL|PRN|AUX|COM[0-9]|LPT[0-9])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new InvalidDataException("安装包路径不安全。");
        var target = Path.GetFullPath(Path.Combine(root, string.Join('\\', parts)));
        if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包路径越界。");
        return target;
    }

    private static void Unpack(Stream file, string root, Release release, IProgress<string> progress, CancellationToken ct)
    {
        Version version=release.Version;
        progress.Report("校验并展开官方安装包…");
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, true);
        if (zip.Entries.Count is < 6 or > 60000) throw new InvalidDataException("文件数量异常。");
        long total = 0;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[131072];
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var path = SafePath(root, entry.FullName);
            int attr = entry.ExternalAttributes;
            if (!paths.Add(path) || (attr & (int)FileAttributes.ReparsePoint) != 0 ||
                ((attr >> 16) & 0xf000) is not (0 or 0x4000 or 0x8000) ||
                entry.Length > 640L * 1024 * 1024 || (total += entry.Length) > 2L * 1024 * 1024 * 1024)
                throw new InvalidDataException("安装包含重复路径、链接或过大文件。");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = entry.Open();
            using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long remaining = entry.Length;
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                if ((remaining -= n) < 0) throw new InvalidDataException("解压大小异常。");
                output.Write(buffer, 0, n);
            }
            if (remaining != 0) throw new InvalidDataException("文件损坏。");
        }
        if (release.BaseDir!=null)
        {
            progress.Report("正在合并增量更新，将原版文件复制到临时目录…");
            Packages.CompletePatch(release.BaseDir,release.BaseVersion!,root,ct);
        }
        if (Packages.VersionOf(root) != version.ToString() || !File.Exists(Path.Combine(root, "filelist.txt")))
            throw new InvalidDataException("版本或文件清单不符。");
        foreach (var name in new[] { "MAA.exe", "MaaCore.dll", "MAA.Updater.exe" })
        {
            using var stream = File.OpenRead(Path.Combine(root, name));
            using var pe = new PEReader(stream);
            if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64) throw new InvalidDataException("需要 x64 版本。");
        }
    }
}
