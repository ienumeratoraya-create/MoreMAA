#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MoreMAA;

// Offline integration checks. Use a fresh TCP port, two fictional MAA identities,
// no proxy, no redirects and no access to live profiles, screenshots or processes.
internal static class ProtocolTests
{
    private sealed class Peer
    {
        internal readonly string Key = Guid.NewGuid().ToString("N");
        internal readonly string User = Guid.NewGuid().ToString("N");
        internal readonly string Device = Guid.NewGuid().ToString("N");
        internal readonly Channel Link = new();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("MAA 协议自测失败 · " + message);
    }

    public static async Task RunAsync()
    {
        // Do not depend on a WPF dispatcher if invoked from a synchronous test entry.
        await Task.Run(ExerciseAsync).WaitAsync(TimeSpan.FromSeconds(35)).ConfigureAwait(false);
    }

    private static async Task ExerciseAsync()
    {
        Peer a = new(), b = new();
        JsonObject? Route(string key, string op, JsonObject request)
        {
            var peer = key == a.Key ? a : key == b.Key ? b : null;
            if (peer == null || request["user"]?.ToString() != peer.User ||
                request["device"]?.ToString() != peer.Device) return null;
            return peer.Link.Accept(op, request);
        }
        using var server = new Loopback(0, Route);
        using var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/maa/"),
            Timeout = TimeSpan.FromSeconds(10)
        };
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = lifetime.Token;

        async Task<JsonObject> Post(Peer peer, string op, JsonObject data,
            bool chunked = false, bool wrongDevice = false)
        {
            data["user"] = peer.User;
            data["device"] = wrongDevice ? b.Device : peer.Device;
            using var message = new HttpRequestMessage(HttpMethod.Post, peer.Key + "/" + op)
            {
                Content = new StringContent(data.ToJsonString(), Encoding.UTF8, "application/json")
            };
            if (chunked) message.Headers.TransferEncodingChunked = true;
            using var response = await client.SendAsync(message, ct);
            Require(response.StatusCode == (wrongDevice ? HttpStatusCode.Forbidden : HttpStatusCode.OK),
                $"请求 {op} 返回 {(int)response.StatusCode}");
            var text = await response.Content.ReadAsStringAsync(ct);
            return JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("本机协议回包不是对象");
        }
        async Task<JsonArray> Poll(Peer peer, bool chunked = false) =>
            (await Post(peer, "get", new(), chunked))["tasks"] as JsonArray
                ?? throw new InvalidDataException("本机协议没有返回任务列表");
        static string Identify(JsonArray list, string type)
        {
            var ids = list.OfType<JsonObject>().Where(t => t["type"]?.ToString() == type)
                .Select(t => t["id"]?.ToString() ?? "").ToArray();
            Require(ids.Length == 1 && ids[0].Length > 0, type + " 的任务编号异常");
            return ids[0];
        }
        Task Report(Peer peer, string id, string payload = "", string status = "SUCCESS") =>
            Post(peer, "report", new() { ["task"] = id, ["status"] = status, ["payload"] = payload });
        Task Notify(Peer peer, string title, string content = "") =>
            Post(peer, "notify", new()
            {
                ["title"] = "[MAA] " + title, ["content"] = content, ["time"] = "2026-01-01 08:00:00"
            });
        static async Task Result(Task<Outcome> task, RunResult expected, string step)
        {
            var outcome = await task.WaitAsync(TimeSpan.FromSeconds(2));
            Require(outcome.Result == expected, step + " 得到 " + outcome.Result);
        }

        // A cross-wired credential must not consume a pending command or mark peer A online.
        var pa = a.Link.ProbeAsync(ct);
        var pb = b.Link.ProbeAsync(ct);
        bool startBlocked = false;
        try { _ = a.Link.Submit(); } catch (InvalidOperationException) { startBlocked = true; }
        Require(startBlocked, "预检期间误发启动指令");
        await Post(a, "get", new(), wrongDevice: true);
        Require(!a.Link.Online, "设备不匹配的轮询被接收");
        var captures = await Task.WhenAll(Poll(a), Poll(b, chunked: true));
        var ca = Identify(captures[0], "CaptureImage");
        var cb = Identify(captures[1], "CaptureImage");
        Require(ca != cb && a.Link.Online && b.Link.Online, "两个实例未隔离");
        Require((await Poll(a)).Count == 0, "预检被重复派发");
        await Report(a, cb, "iVBORw0KGgo=");
        Require(!pa.IsCompleted && !pb.IsCompleted, "错误预检编号影响状态");
        // Channel checks the PNG signature only. Model a multi-megabyte capture
        // response without reading or decoding any user's real screenshot.
        string payload = "iVBORw0KGgoA" + new string('A', 4 * 1024 * 1024);
        await Task.WhenAll(Report(a, ca, payload), Report(b, cb, "iVBORw0KGgo="));
        await Task.WhenAll(pa, pb).WaitAsync(TimeSpan.FromSeconds(3));
        var invalid = b.Link.ProbeAsync(ct);
        await Report(b, Identify(await Poll(b), "CaptureImage"), "no-image");
        bool rejected = false;
        try { await invalid.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (IOException) { rejected = true; }
        Require(rejected, "错误的截图回报通过预检");
        using (var cancel = new CancellationTokenSource())
        {
            var probe = b.Link.ProbeAsync(cancel.Token);
            cancel.Cancel();
            try { await probe; } catch (OperationCanceledException) { }
            Require(probe.IsCanceled && (await Poll(b)).Count == 0, "已取消的预检仍在派发");
        }

        // Simultaneous polls from one instance can consume LinkStart only once.
        Require(a.Link.StopLocalRun() && b.Link.StopLocalRun(),"手动任务按钮不可用");
        Require(!a.Link.StopLocalRun(),"重复手动停止未被拦截");
        var external=await Task.WhenAll(Poll(a),Poll(b));
        var aStop=Identify(external[0],"StopTask");
        var bStop=Identify(external[1],"StopTask");
        Require(aStop!=bStop && (await Poll(a)).Count==0 && (await Poll(b)).Count==0,"手动任务错误重发");
        await Task.WhenAll(Report(a,aStop),Report(b,bStop));
        Require(a.Link.LocalStopDelivered && b.Link.LocalStopDelivered && !a.Link.Active && !b.Link.Active,"误派发手动开始任务");
        a.Link.ClearLocalStop();b.Link.ClearLocalStop();
        Require(a.Link.StopLocalRun(),"清除旧停止失败");
        a.Link.ClearLocalStop();
        Require((await Poll(a)).Count==0,"任务结束后发出迟到停止");
        var left = a.Link.Submit();
        var right = b.Link.Submit();
        bool duplicate = false;
        try { _ = a.Link.Submit(); } catch (InvalidOperationException) { duplicate = true; }
        Require(duplicate, "重复开始未被拦截");
        var polls = await Task.WhenAll(Poll(a), Poll(b), Poll(a), Poll(b));
        Require(polls.Sum(p => p.Count) == 2 && polls[0].Count + polls[2].Count == 1, "并发轮询重复派发");
        var aid = Identify(polls[0].Count == 1 ? polls[0] : polls[2], "LinkStart");
        var bid = Identify(polls[1].Count == 1 ? polls[1] : polls[3], "LinkStart");
        Require(aid != bid && a.Link.Active && b.Link.Active, "并行任务编号或运行状态异常");
        await Task.WhenAll(Report(a, bid), Report(b, aid));
        a.Link.Tick(DateTime.UtcNow.AddSeconds(16));
        b.Link.Tick(DateTime.UtcNow.AddSeconds(16));
        Require(!left.IsCompleted && !right.IsCompleted, "跨实例任务回报被误认");
        await Task.WhenAll(Notify(a, "任务已全部完成！\n(用时 1m)"), Report(b, bid));
        await Task.WhenAll(Report(a, aid), Notify(b, "任务已结束，以下任务出现错误", "本轮任务出现以下错误：基建"));
        a.Link.Tick(DateTime.UtcNow);
        b.Link.Tick(DateTime.UtcNow);
        await Result(left, RunResult.Clean, "正常完成");
        await Result(right, RunResult.Error, "错误通知");

        var unknown = a.Link.Submit();
        await Report(a, Identify(await Poll(a), "LinkStart"));
        a.Link.Tick(DateTime.UtcNow);
        Require(!unknown.IsCompleted, "没有完成通知就提前结算");
        a.Link.Tick(DateTime.UtcNow.AddSeconds(20));
        await Result(unknown, RunResult.Unknown, "仅 SUCCESS 回报");
        var failed = b.Link.Submit();
        await Report(b, Identify(await Poll(b), "LinkStart"), status: "FAILED");
        await Notify(b, "任务已全部完成！");
        b.Link.Tick(DateTime.UtcNow.AddSeconds(20));
        await Result(failed, RunResult.Error, "失败回报优先级");

        var cancelled = a.Link.Submit();
        a.Link.Stop();
        await Result(cancelled, RunResult.Stopped, "派发前取消");
        Require((await Poll(a)).Count == 0, "取消后仍然开始任务");
        var stopped = a.Link.Submit();
        var runningId = Identify(await Poll(a), "LinkStart");
        a.Link.Stop();
        a.Link.Stop();
        var stops = await Poll(a);
        await Report(a, Identify(stops, "StopTask"));
        Require(!stopped.IsCompleted, "将停止请求的接收回执当成已停止");
        await Report(a, Identify(stops, "HeartBeat"));
        await Result(stopped, RunResult.Stopped, "停止心跳确认");
        await Report(a, runningId);
        Require(!a.Link.Active && (await Poll(a)).Count == 0, "迟到回报导致重放");

        var lost = b.Link.Submit();
        _ = Identify(await Poll(b), "LinkStart");
        b.Link.Tick(DateTime.UtcNow.AddMinutes(2));
        await Result(lost, RunResult.Lost, "连接中断");
        Require((await Poll(b)).Count == 0, "掉线后任务被重新派发");
        var unconfirmed = a.Link.Submit();
        _ = Identify(await Poll(a), "LinkStart");
        a.Link.Stop();
        _ = Identify(await Poll(a), "StopTask");
        a.Link.Tick(DateTime.UtcNow.AddMinutes(1));
        await Result(unconfirmed, RunResult.Lost, "未确认停止");
    }
}
