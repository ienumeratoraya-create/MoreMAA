using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MoreMAA;

// MAA polls its own opaque endpoint. No OS URL reservations, wildcard binding or browser API.
internal sealed class Loopback : IDisposable
{
    private readonly TcpListener _listener;
    private readonly SemaphoreSlim _clients = new(24);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string,string,JsonObject, JsonObject?> _route;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public Loopback(int port, Func<string,string,JsonObject, JsonObject?> route)
    {
        _route = route;
        _listener = new(IPAddress.Loopback,port) { ExclusiveAddressUse = true };
        _listener.Start(32);
        _ = Listen();
    }

    private async Task Listen()
    {
        var token = _stop.Token;
        while(!token.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                if (!_clients.Wait(0)) { client.Dispose(); continue; }
                _ = Handle(client);
            }
            catch when (token.IsCancellationRequested) { break; }
            catch (SocketException) { await Task.Delay(300).ConfigureAwait(false); }
        }
    }

    private async Task Handle(TcpClient client)
    {
        using var ttl = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        ttl.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = ttl.Token;
        using (client)
        try
        {
            using var raw = client.GetStream();
            using var input = new BufferedStream(raw,8192);
            async Task<string> Line()
            {
                var line = new StringBuilder();
                byte[] b = new byte[1];
                while (line.Length < 4096 && await input.ReadAsync(b,ct).ConfigureAwait(false) != 0)
                {
                    if (b[0] == 10) return line.ToString().TrimEnd('\r');
                    line.Append((char)b[0]);
                }
                throw new IOException();
            }

            var line = (await Line().ConfigureAwait(false)).Split(' ');
            if (line.Length != 3 || line[0] != "POST") return;
            string[] p = line[1].Split('/');
            if(p.Length!=4 || p[0]!="" || p[1]!="maa" || p[2].Length!=32 || p[3] is not ("get" or "report" or "notify")) return;
            Dictionary<string,string> h = new(StringComparer.OrdinalIgnoreCase);
            for (int count=0;;count++)
            {
                if(count>=45) return;
                string next=await Line().ConfigureAwait(false);
                if(next.Length==0) break;
                int i=next.IndexOf(':');
                if(i<=0 || !h.TryAdd(next[..i],next[(i+1)..].Trim())) return;
            }
            if (h.GetValueOrDefault("Host") != $"127.0.0.1:{Port}" || h.ContainsKey("Origin") ||
                h.GetValueOrDefault("Content-Type")?.StartsWith("application/json",StringComparison.OrdinalIgnoreCase)!=true) return;
            if(h.ContainsKey("Expect")) await raw.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(),ct);
            using var body = new MemoryStream();
            async Task ReadPart(int n)
            {
                if (n<0 || body.Length+n>(p[3]=="report"?16*1024*1024:262144)) throw new IOException();
                byte[] bytes=new byte[n];
                await input.ReadExactlyAsync(bytes.AsMemory(),ct).ConfigureAwait(false);
                body.Write(bytes);
            }
            if(h.TryGetValue("Transfer-Encoding",out var encoding))
            {
                if(!encoding.Equals("chunked",StringComparison.OrdinalIgnoreCase)||h.ContainsKey("Content-Length")) return;
                for(int k=0;;k++)
                {
                    if(k>256) return;
                    int n=int.Parse((await Line().ConfigureAwait(false)).Split(';')[0],NumberStyles.HexNumber);
                    await ReadPart(n).ConfigureAwait(false);
                    if((await Line().ConfigureAwait(false)).Length!=0) return;
                    if(n==0)break;
                }
            }
            else await ReadPart(int.Parse(h["Content-Length"],CultureInfo.InvariantCulture)).ConfigureAwait(false);
            if (JsonNode.Parse(body.ToArray()) is not JsonObject request) return;
            var response=_route(p[2],p[3],request);
            var content = Encoding.UTF8.GetBytes(response?.ToJsonString() ?? "{}");
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {(response==null?"403 Forbidden":"200 OK")}\r\nConnection: close\r\nCache-Control: no-store\r\nContent-Type: application/json\r\nContent-Length: {content.Length}\r\n\r\n");
            await raw.WriteAsync(header,ct);
            await raw.WriteAsync(content,ct);
        }
        catch (Exception) { /* Malformed or abandoned local requests never start work. */ }
        finally { _clients.Release(); }
    }
    public void Dispose() { _stop.Cancel(); _listener.Stop(); }
}

internal enum RunResult { Clean, Error, Unknown, Lost, Stopped }
internal sealed record Outcome(RunResult Result, string Detail);

// Exactly one LinkStart per submitted run. Lost replies never cause an automatic replay.
internal sealed class Channel
{
    private readonly object _gate = new();
    private DateTime _seen, _issued, _lastBeat, _reported, _notify, _stopAt;
    private string _run="", _beat="", _stop="", _error="";
    private string _test="";
    private TaskCompletionSource<bool>? _probe;
    private bool _testSent;
    private DateTime _manualDeadline;
    private bool _manualSent;
    // A local Link Start does not own a remote task id. Only the matching
    // core log can confirm that such a run ended; an empty heartbeat cannot.
    public bool StopLocalRun()
    {
        lock(_gate)
        {
            if(_completion!=null || _probe!=null || !Online || _manualDeadline>Now)return false;
            _manualDeadline=Now.AddSeconds(6); _manualSent=false; return true;
        }
    }
    public void ClearLocalStop(){lock(_gate){_manualDeadline=default; _manualSent=false;}}
    public bool LocalStopDelivered {get{lock(_gate)return _manualSent;}}
    private bool _stopRequested, _sent, _confirmed, _clean;
    private TaskCompletionSource<Outcome>? _completion;
    private static DateTime Now => DateTime.UtcNow;
    private static string Id()=>Guid.NewGuid().ToString("N");
    public bool Online { get { lock(_gate) return Now-_seen < TimeSpan.FromSeconds(14); } }
    public bool Active { get { lock(_gate) return _completion!=null; } }
    public string Progress {get {lock(_gate) return _stopRequested?"等待停止确认":_reported!=default?"核对完成通知":!_sent?"等待接收":_confirmed?"日常执行中":"已下发，等待确认";}}
    public void ResetPoll(){lock(_gate){_seen=default;}}
    public async Task ProbeAsync(CancellationToken ct)
    {
        TaskCompletionSource<bool> probe=new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock(_gate)
        {
            if(_probe!=null || _completion!=null) throw new InvalidOperationException("正在连接或运行");
            _probe=probe; _test=Id(); _testSent=false;
        }
        try
        {
            if(!await probe.Task.WaitAsync(TimeSpan.FromSeconds(95),ct)) throw new IOException("MAA 连接测试未通过，请检查模拟器");
        }
        finally {lock(_gate){_probe=null;_test="";}}
    }
    public Task<Outcome> Submit()
    {
        lock (_gate)
        {
            if (_completion!=null || _probe!=null) throw new InvalidOperationException("已有任务在运行");
            _run=Id(); _beat=_stop=_error=string.Empty;
            _lastBeat=_reported=_notify=_stopAt=default;
            _sent=_confirmed=_clean=_stopRequested=false;
            _issued=Now;
            _completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _completion.Task;
        }
    }
    public void Stop()
    {
        lock(_gate)
        {
            if (_completion==null || _stopRequested) return;
            if (!_sent) { Finish(RunResult.Stopped,"已取消"); return; }
            _stopRequested=true; _stopAt=Now; _lastBeat=default; _beat="";
        }
    }
    private void Finish(RunResult result,string detail)
    {
        _completion?.TrySetResult(new(result,detail)); _completion=null;
    }
    public void Tick(DateTime now)
    {
        lock(_gate)
        {
            if (_completion==null) return;
            if(_stopRequested)
            {
                if (now-_stopAt>TimeSpan.FromSeconds(30)) Finish(RunResult.Lost,"停止未确认，请在原版窗口检查");
                return;
            }
            if (_reported!=default && (_notify!=default || now-_reported>TimeSpan.FromSeconds(12)))
            {
                if (_error!="") Finish(RunResult.Error,_error);
                else if (_clean) Finish(RunResult.Clean,"MAA 已报告完成");
                else Finish(RunResult.Unknown,"任务已结束，未核实结果");
            }
            else if(now-_seen>TimeSpan.FromSeconds(65) || (!_sent && now-_issued>TimeSpan.FromSeconds(40)))
                Finish(RunResult.Lost,"连接中断，请检查任务");
            else if(now-_issued>TimeSpan.FromHours(6)) Finish(RunResult.Lost,"长时间未结束，请检查原版窗口");
        }
    }

    public JsonObject Accept(string op, JsonObject input)
    {
        lock(_gate)
        {
            if(op=="get")
            {
                _seen=Now;
                var tasks=new JsonArray();
                void Add(string type,string id)=>tasks.Add(new JsonObject{["type"]=type,["id"]=id});
                if(_completion==null && _probe==null && !_manualSent && Now<_manualDeadline)
                {Add("StopTask",Id());_manualSent=true;}
                if(_probe!=null && !_testSent){ Add("CaptureImage",_test); _testSent=true; }
                if (_completion!=null)
                {
                    if(_stopRequested && _stop==""){_stop=Id(); Add("StopTask",_stop);}
                    if(!_sent){Add("LinkStart",_run); _sent=true;_lastBeat=Now;}
                    else if(Now-_lastBeat>TimeSpan.FromSeconds(4))
                    { _lastBeat=Now; _beat=Id(); Add("HeartBeat",_beat); }
                }
                return new JsonObject{["tasks"]=tasks};
            }
            string Get(string key)=>input[key]?.ToString()??"";
            if(op=="report" && _probe!=null && _testSent && Get("task")==_test)
            {
                _probe.TrySetResult(Get("status")=="SUCCESS" && Get("payload").StartsWith("iVBOR",StringComparison.Ordinal));
                return new();
            }
            if(_completion==null || !_sent) return new();
            if(op=="report")
            {
                var id=Get("task");
                if (id==_run)
                {
                    _reported=Now;
                    if(_stopRequested) Finish(RunResult.Stopped,"已结束");
                    else if(Get("status")!="SUCCESS") _error="MAA 返回失败";
                }
                else if(id!="" && id==_beat && Get("status")=="SUCCESS")
                {
                    string payload=Get("payload");
                    if(payload==_run)_confirmed=true;
                    if(_stopRequested && _stop!="" && payload=="" && input.ContainsKey("payload"))
                        Finish(RunResult.Stopped,"已停止");
                }
            }
            else if (op=="notify")
            {
                var title=Get("title");
                string content=Get("content");
                if(title.Contains("错误")||title.Contains("失败")||title.Contains("停滞")||title.Contains("卡死")||
                   title.Contains("分钟无更新")||title.Contains("日志输出已超过")||
                   content.Contains("本轮任务出现以下错误")||title.Contains("error",StringComparison.OrdinalIgnoreCase))
                {
                    _error="任务出现异常，查看原版记录"; _notify=Now;
                }
                else if(title.Contains("任务已全部完成")||title.Contains("全部任务已完成")||title.Contains("All tasks completed",StringComparison.OrdinalIgnoreCase))
                { _clean=true; _notify=Now; }
            }
            return new();
        }
    }
}
