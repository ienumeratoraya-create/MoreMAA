using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace MoreMAA;
internal static class Guard
{
    // Read only connection evidence from the current process. Never store screenshots.
    public static int Pid(string dir)
    {
        foreach(var p in Process.GetProcessesByName("MAA"))
        using(p)
        {
            try { if(string.Equals(Path.GetDirectoryName(p.MainModule?.FileName),dir,StringComparison.OrdinalIgnoreCase))return p.Id; }
            catch (Exception e) when(e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return 0;
    }
    public static bool CheckLog(string dir,int pid,string package,int display,ref long mark,bool initial)
    {
        if(pid<=0 || display<0) return false;
        var path=Path.Combine(dir,"debug","asst.log");
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        var end=stream.Length;
        var start=initial ? Math.Max(0,end-12*1024*1024) : end<mark?0:mark;
        if(start==end)return !initial;
        if(end-start>16*1024*1024)return false;
        stream.Position=start;
        var bytes=new byte[(int)(end-start)];
        stream.ReadExactly(bytes);
        int total=Array.LastIndexOf(bytes,(byte)'\n')+1;
        if(total==0)return !initial;
        mark=start+total;
        bool screen=!initial, input=!initial, capture=!initial;
        var stamp=$"[Px{pid}]";
        foreach(var raw in Encoding.UTF8.GetString(bytes,0,total).Split('\n'))
        {
            if(!raw.Contains(stamp))continue;
            if(raw.Contains("MuMu package[")) {screen=input=capture=false;}
            if(raw.Contains("MuMu display id["))
                screen=raw.Contains($"[id={display}]") && raw.Contains($"[package_name_={package}]");
            if(raw.Contains("MuMu extras input is ready")) input=true;
            if(raw.Contains("The fastest way is ")) capture=raw.Contains("The fastest way is MumuExtras ");
            if(raw.Contains("fallback to minitouch",StringComparison.OrdinalIgnoreCase) ||
               raw.Contains("Failed to get display id") || raw.Contains("display id (not cached)")) screen=false;
            if(!initial && (!screen || !input || !capture))return false;
        }
        return screen && input && capture;
    }

    public static bool Isolated(IEnumerable<Row> rows,Dictionary<string,int> map)
    {
        var used=new HashSet<int>();
        return rows.All(r=>map.TryGetValue(r.Package,out var id) && id>=0 && id==r.Display && used.Add(id));
    }
}

internal sealed class Runner
{
    readonly Desk _desk;
    readonly Action<string> _say;
    readonly Action _refresh;
    string Manager=>_desk.Options.Manager;
    public bool Running {get;private set;}
    public Runner(Desk desk,Action<string> say,Action refresh){_desk=desk;_say=say;_refresh=refresh;}
    public void Stop()
    {
        foreach(var r in _desk.Rows.Where(r=>r.Busy)) r.RequestStop();
        _say("已请求停止。等待 MAA 确认，不会强制结束游戏。");
    }
    public async Task Run(IEnumerable<Row> chosen)
    {
        if(Running)return;
        var rows=chosen.ToArray();
        if(rows.Length==0) throw new IOException("请先勾选要运行的客户端。");
        if(_desk.OriginalConflict())throw new IOException("请先退出原来单独打开的 MAA，再点开始。MuMu 和两个游戏都可以保持打开。");
        if(rows.Any(r=>r.Active || r.S.Pending))throw new IOException("有正在执行或尚未确认的任务，请检查对应的 MAA 窗口。");
        Running=true;
        try
        {
            foreach(var r in rows){r.Busy=true;r.Aborted=false;r.Cancel=new();r.Set("等待开始","正在排队",3);}
            _refresh();
            foreach(var batch in rows.Chunk(Math.Clamp(_desk.Options.Parallel,1,8)))
            {
                var groups=batch.Where(r=>!r.Aborted).GroupBy(r=>r.S.Index);
                await Task.WhenAll(groups.Select(g=>Group(g.ToArray())));
            }
            _say($"本轮结束　{rows.Count(r=>r.Status=="已完成")} 个已完成，{rows.Count(r=>r.Status=="已停止")} 个已停止，{rows.Count(r=>r.Status is "待确认" or "需检查")} 个需检查。");
        }
        finally
        {
            Running=false;
            foreach(var r in rows)
            {
                if(r.Busy && r.Aborted)r.Set("已停止","已取消排队");
                r.Busy=false;r.Cancel?.Dispose();r.Cancel=null;r.Changed();
            }
            _desk.Save(); _refresh();
        }
    }
    async Task Group(Row[] rows)
    {
        var index=rows[0].S.Index;
        var jobs=new Dictionary<Row,Task<Outcome>>();
        string problem="";
        try
        {
            using var batch=CancellationTokenSource.CreateLinkedTokenSource(rows.Select(r=>r.Cancel!.Token).ToArray());
            var ct=batch.Token;
            _say("正在确认游戏画面与触控，验证通过后开始日常。");
            foreach(var r in rows)
            {
                r.Set("准备模拟器","核对客户端",3);
                await _desk.ReadyDevice(r,ct);
            }
            if(rows.Length>1 && !await MuMu.KeepAliveAsync(Manager,index,ct))
            {
                _say("未检测到后台保活，本次改为按顺序运行。");
                foreach (var r in rows)
                {
                    if(rows.Any(x=>x.S.Pending))throw new IOException("上个任务的状态还未确认");
                    if(!r.Aborted)await Group(new[]{r});
                }
                return;
            }
            var displays=await MuMu.GameDisplaysAsync(Manager,index,ct);
            if(displays.Count==0)
            {
                await MuMu.ConnectAdbAsync(Manager,index,ct);
                displays=await MuMu.GameDisplaysAsync(Manager,index,ct);
            }
            foreach(var r in rows)
            {
                if(!displays.ContainsKey(r.Package))
                {
                    r.Set("启动游戏","等待独立画面",3);
                    await MuMu.ActivateGameAsync(Manager,index,r.Package,ct);
                    for(int retry=0;retry<35;retry++)
                    {
                        await Task.Delay(1700,ct);
                        displays=await MuMu.GameDisplaysAsync(Manager,index,ct);
                        if(displays.ContainsKey(r.Package))break;
                    }
                }
            }
            await Task.Delay(1100,ct);
            displays=await MuMu.GameDisplaysAsync(Manager,index,ct);
            foreach(var r in rows) r.Display=displays.GetValueOrDefault(r.Package,-1);
            if(!Guard.Isolated(rows,displays)) throw new IOException("未分离游戏画面，请打开两个游戏并检查 MuMu 后台保活");
            await Task.WhenAll(rows.Select(async r=>{
                await _desk.Connect(r,ct);
                r.Set("核对画面",$"屏幕 {r.Display} · 连接测试",3);
                for(int attempt=0;;attempt++)
                {
                    try { await r.Link.ProbeAsync(ct); break; }
                    catch(IOException) when(attempt<2 && r.Link.Online)
                    {
                        r.Set("等待核心就绪","重新核对画面",3);
                        await Task.Delay(3300,ct);
                    }
                }
                r.Pid=Guard.Pid(r.Dir);
                bool valid=false;
                for(int k=0;k<5;k++)
                {
                    await Task.Delay(800,ct);
                    if(Guard.CheckLog(r.Dir,r.Pid,r.Package,r.Display,ref r.LogPosition,true)){valid=true;break;}
                }
                if(!valid)throw new IOException("未确认 MuMu 增强截图与触控，请退出副本再重试");
                r.Set("已核实画面","屏幕 "+r.Display,1);
            }));
            displays=await MuMu.GameDisplaysAsync(Manager,index,ct);
            if(!Guard.Isolated(rows,displays) || _desk.OriginalConflict())throw new IOException("连接已变化，请确认只运行 MoreMAA 的 MAA");
            foreach(var r in rows)
            {
                if(r.Pid!=Guard.Pid(r.Dir) || !r.Link.Online) throw new IOException("MAA 正在重启，等待更新完成后重试");
                _desk.Check(r);
            }
            ct.ThrowIfCancellationRequested();
            await _desk.Observe(true);
            ct.ThrowIfCancellationRequested();
            if(rows.Any(r=>r.Observed?.Live==true))throw new IOException("发现 MAA 正在运行，未重复派发。");
            foreach(var r in rows){r.S.Pending=true;r.RequestedAt=DateTime.Now.AddSeconds(-1);}
            _desk.Save();
            foreach(var r in rows){ jobs.Add(r,r.Link.Submit());r.Set("等待接收","屏幕 "+r.Display,3); }
            _say(rows.Length>1?"双服已分配独立画面，正在并行执行。":"正在执行 MAA 日常任务。");
            while(jobs.Any(x=>!x.Value.IsCompleted))
            {
                await Task.Delay(2400);
                var active=jobs.Where(x=>!x.Value.IsCompleted && !x.Key.Aborted).Select(x=>x.Key).ToArray();
                foreach(var j in jobs.Where(x=>x.Value.IsCompletedSuccessfully && x.Key.Busy))
                    Complete(j.Key,j.Value.Result);
                if(active.Length==0)continue;
                if(jobs.Values.Any(j=>j.IsCompletedSuccessfully && j.Result.Result==RunResult.Lost))
                    throw new IOException("同机另一端已失联，已请求停止");
                var live=await MuMu.GameDisplaysAsync(Manager,index,CancellationToken.None);
                var current=active.Where(r=>!jobs[r].IsCompleted && !r.Aborted).ToArray();
                if(current.Length>0 && (!Guard.Isolated(current,live) || _desk.OriginalConflict() ||
                   current.Any(r=>Guard.Pid(r.Dir)!=r.Pid || !Guard.CheckLog(r.Dir,r.Pid,r.Package,r.Display,ref r.LogPosition,false))))
                    throw new IOException("画面或连接发生变化，已请求暂停，请核对");
            }
        }
        catch(Exception e)
        {
            problem=e switch{OperationCanceledException=>"已取消",TimeoutException=>"连接超时，请检查 MAA 窗口",_=>e.Message};
            foreach(var j in jobs.Where(j=>!j.Value.IsCompleted))j.Key.Link.Stop();
            if(jobs.Count>0) await Task.WhenAll(jobs.Values);
        }
        finally
        {
            foreach(var r in rows)
            {
                if(!r.Busy)continue;
                if(jobs.TryGetValue(r,out var job) && job.IsCompletedSuccessfully)
                {
                    var result=job.Result;
                    if(problem!="" && result.Result==RunResult.Stopped)result=new(RunResult.Error,problem);
                    Complete(r,result);
                }
                else{r.Set(r.Aborted || problem=="已取消"?"已停止":"需检查",problem,2);r.Busy=false;r.Changed();}
            }
            _refresh();
        }
    }
    private void Complete(Row row,Outcome outcome)
    {
        if(row.Observed is { Live:false } trace && trace.Start>=row.RequestedAt)
        {
            if(trace.Status=="有失败")outcome=new(RunResult.Error,trace.Steps);
            else if(trace.Status=="已停止")outcome=new(RunResult.Stopped,"MAA 已停止");
            else if(trace.Status=="已完成" && outcome.Result is RunResult.Unknown or RunResult.Clean)
                outcome=new(RunResult.Clean,trace.Count+" · "+trace.Elapsed);
        }
        row.S.Pending=outcome.Result==RunResult.Lost;
        var title=outcome.Result switch{RunResult.Clean=>"已完成",RunResult.Stopped=>"已停止",RunResult.Error=>"需检查",_=>"待确认"};
        row.S.Last=$"{DateTime.Now:MM-dd HH:mm} · {title}";
        row.Busy=false;
        row.Set(title,outcome.Detail,outcome.Result==RunResult.Clean?1:outcome.Result==RunResult.Stopped?0:2);
        _desk.Save(); _refresh();
    }
}
