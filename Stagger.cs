using System.Text.Json;

namespace MoreMAA;

// One outstanding request, identified by the two permanent slot IDs, not list
// order, a path supplied by a user, or ADB ports that can change on reboot.
internal sealed class Stagger
{
    private sealed record Undo(byte[] Before,string AfterHash);
    private enum Phase { Waiting, Closing, Writing, Reopening }
    private sealed record Request(string[] Slots,string[] Profiles,bool Restore)
    {
        public Phase Phase {get;init;}
        public int ReopenMask {get;init;}
        public int[] CloseIds {get;init;}=Array.Empty<int>();
        public int Attempted {get;init;}
        public int OpenSent {get;init;}
        public Undo[]? Undo {get;init;}
        public string Result {get;init;}="";
    }
    private sealed record Storage(Request? Pending,Dictionary<string,OrderMap[]> Originals);
    private Storage _state=new(null,new());
    private Request? Job=>_state.Pending;
    private readonly string _file;
    private readonly IStaggerHost _host;
    private DateTime _waitSince;
    private DateTime _idleSince;
    private string? _loadError;

    public bool Pending=>Job!=null || _loadError!=null;
    public bool CanCancel=>Job?.Phase is Phase.Waiting or Phase.Closing;
    public bool Writing=>Job?.Phase==Phase.Writing;
    public bool Reopening=>Job?.Phase==Phase.Reopening;
    public string Status {get;private set;}="";
    public bool Includes(Row r)=>Job?.Slots.Contains(r.S.Key)==true;
    public bool HasBackup(Row[] pair)=>pair.Length==2 && _state.Originals.ContainsKey(Key(pair));
    // Fault injection is used only by the isolated file transaction tests.
#if DEBUG
    internal Action<int>? BeforeReplace { get;set; }
#endif
    public Stagger(string root,IStaggerHost? host=null)
    {
        _file=Path.Combine(root,"stagger","state.json");
        _host=host??new StaggerHost();
        if(!File.Exists(_file))return;
        try
        {
            CheckLocation();
            _state=JsonSerializer.Deserialize<Storage>(File.ReadAllBytes(_file))??throw new JsonException();
            if(_state.Originals==null || Job!=null && (Job.Slots?.Length!=2||Job.Profiles?.Length!=2||
                Job.Slots.Distinct().Count()!=2||!Enum.IsDefined(Job.Phase)))throw new JsonException();
            if(Pending)Status="正在核对上次的错峰请求…";
        }
        catch(Exception ex) when(ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _state=new(null,new());
            Status=_loadError="错峰记录无法安全读取，已保留现场。请检查 work\\stagger\\state.json。";
        }
    }
    private void CheckLocation()
    {
        string dir=Path.GetDirectoryName(_file)!;
        Directory.CreateDirectory(dir);
        if(File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint) ||
           (File.Exists(_file) && File.GetAttributes(_file).HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("请勿将错峰记录放在链接目录中。");
    }
    private static void Atomic(string file,byte[] bytes,Action? beforeReplace=null)
    {
        string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {stream.Write(bytes);stream.Flush(true);}
            beforeReplace?.Invoke();
            File.Move(temp,file,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    private void Save(Request? job,Dictionary<string,OrderMap[]>? originals=null)
    {
        CheckLocation();
        var state=new Storage(job,originals??_state.Originals);
        Atomic(_file,JsonSerializer.SerializeToUtf8Bytes(state));
        _state=state;
    }
    public static Row[][] Pairs(IEnumerable<Row> rows)=>rows.GroupBy(r=>(r.S.Index,r.S.Created))
        .Where(g=>g.Count()==2 && g.Count(r=>r.Official)==1)
        .Select(g=>g.OrderByDescending(r=>r.Official).ToArray()).OrderBy(g=>g[0].S.Index).ToArray();
    private static string Key(Row[] rows)=>string.Join("-",rows.Select(r=>r.S.Key));
    private Row[]? Resolve(IEnumerable<Row> all)=>Pairs(all).SingleOrDefault(pair=>pair.Select(r=>r.S.Key).SequenceEqual(Job!.Slots));
    private OrderEdit[] Plan(Row[] rows,bool restore)
    {
        _state.Originals.TryGetValue(Key(rows),out var original);
        return rows.Select((row,i)=>DailyOrder.Prepare(row,original?[i],restore)).ToArray();
    }
    public void RequestChange(Row[] targets,bool restore)
    {
        if(Pending)throw new IOException("上次的错峰请求尚未处理完。");
        var pair=Pairs(targets).SingleOrDefault();
        if(pair==null || targets.Length!=2)throw new IOException("请选择同一台 MuMu 中的官服和 B 服。");
        if(pair.Any(TaskSync.Pending))throw new IOException("请先完成或取消这两份 MAA 的待同步设置。");
        var edits=Plan(pair,restore);
        if(!edits.Any(e=>e.Changed))
        {
            if(restore)ForgetOriginal(pair);
            Status=restore?"已经是原顺序。":"当前顺序已符合错峰规则，无需重启 MAA。";
            return;
        }
        _idleSince=default;_waitSince=default;
        var req=new Request(pair.Select(r=>r.S.Key).ToArray(),edits.Select(e=>e.Original.Profile).ToArray(),restore);
        Save(req);
        Status=pair.Any(r=>r.Active)?"等待任务结束，当前顺序保持不变。":"已保存请求，正在检查两服状态…";
    }
    private void ForgetOriginal(Row[] pair)
    {
        var original=new Dictionary<string,OrderMap[]>(_state.Originals);
        original.Remove(Key(pair));Save(null,original);
    }
    private bool Busy(Row row)=>row.Active || row.Link.Active || row.S.Pending && _host.ProcessId(row)!=0;
    private void AssertOffline(Row[] pair)
    {
        if(pair.Any(r=>Busy(r)||_host.ProcessId(r)!=0||TaskSync.Pending(r)))
            throw new IOException("副本正在运行、更新或同步，暂不写入。");
    }
    private static void Verify(Row row,byte[] expected)
    {
        if(!File.ReadAllBytes(DailyOrder.FileFor(row)).SequenceEqual(expected))
            throw new IOException(row.SlotName+" 的配置刚刚改变。");
    }
    private void Commit(Row[] pair)
    {
        var job=Job!;
        AssertOffline(pair);
        var edits=Plan(pair,job.Restore);
        if(!edits.Select(e=>e.Original.Profile).SequenceEqual(job.Profiles))
            throw new IOException("等待期间切换了 MAA 配置方案，未写入。");
        // Persist both preimages before replacing either file. A crash before
        // the final state commit is recovered by the same guarded rollback.
        var undo=edits.Select(e=>new Undo(e.Before,DailyOrder.Hash(e.After))).ToArray();
        Save(job with {Phase=Phase.Writing,Undo=undo});
        for(int i=0;i<pair.Length;i++)
        {
            var row=pair[i];var change=edits[i];
            if(!change.Changed)continue;
            Atomic(DailyOrder.FileFor(row),change.After,()=>{
#if DEBUG
                BeforeReplace?.Invoke(i);
#endif
                AssertOffline(pair);Verify(row,change.Before);
            });
        }
        AssertOffline(pair);
        for(int i=0;i<pair.Length;i++)Verify(pair[i],edits[i].After);
        var updated=new Dictionary<string,OrderMap[]>(_state.Originals);
        if(job.Restore)updated.Remove(Key(pair));
        else updated[Key(pair)]=edits.Select(e=>e.Original).ToArray();
        Save(job with {Phase=Phase.Reopening,Result=job.Restore?"已恢复两服原顺序。":"两服已错峰，顺序已保存。"},updated);
    }

    private void Rollback(Row[] pair,string reason)
    {
        var job=Job!;
        if(job.Phase==Phase.Writing)
        {
            var undo=job.Undo;
            if(undo?.Length!=2)throw new IOException("恢复数据不完整，请检查备份。");
            var blocked=new List<string>();
            for(int i=pair.Length-1;i>=0;i--)
            {
                Row row=pair[i];var item=undo[i];
                var path=DailyOrder.FileFor(row);
                var current=File.ReadAllBytes(path);
                if(current.SequenceEqual(item.Before))continue;
                if(Busy(row)||_host.ProcessId(row)!=0 || DailyOrder.Hash(current)!=item.AfterHash)
                {blocked.Add(row.SlotName);continue;}
                Atomic(path,item.Before,()=>{
                    if(Busy(row)||_host.ProcessId(row)!=0)throw new IOException("副本已打开，等待安全恢复。");
                    Verify(row,current);
                });
                Verify(row,item.Before);
            }
            if(blocked.Count>0)throw new IOException("等待安全恢复："+string.Join("、",blocked)+" 仍在运行或已被另行修改，未覆盖。");
        }
        Save(job with{Phase=Phase.Reopening,Undo=null,Result=reason});
    }

    public void Cancel(IReadOnlyList<Row> all)
    {
        if(!CanCancel)return;
        if(Job!.Phase==Phase.Waiting || Job.ReopenMask==0)
        {
            Save(null);Status="已取消，原顺序保留。";return;
        }
        Save(Job with{Phase=Phase.Reopening,Result="已取消，原顺序保留。"});
        Advance(all,DateTime.UtcNow);
    }

    // Called after refreshing activity. No polling loop or UI lock while waiting.
    public void Advance(IReadOnlyList<Row> all,DateTime now)
    {
        if(Job==null)return;
        var rows=Resolve(all);
        if(rows==null){Status="目标双服绑定已变化，请先恢复原绑定并刷新识别。";return;}
        try
        {
            if(Job.Phase==Phase.Writing)
            {
                try{Rollback(rows,"上次保存被中断，已恢复写入前的顺序。");}
                catch(Exception error){Status="等待恢复。"+error.Message;return;}
            }
            if(Job.Phase==Phase.Reopening){Restart(rows,now);return;}
            if(rows.Any(r=>!Packages.IsManaged(r.Dir)))throw new IOException("目标副本缺失，已停止。");
            if(rows.Any(Busy))
            {
                _idleSince=default;
                Status="等待任务结束或停止确认，暂不退出任何副本。";return;
            }
            var pids=rows.Select(_host.ProcessId).ToArray();
            if(pids.Any(pid=>pid<0)){_idleSince=default;Status="等待 MAA 更新结束或进程确认。";return;}
            if(rows.Any(TaskSync.Pending)){Status="等待设置同步完成。";return;}
            if(pids.Any(id=>id>0))
            {
                if(_idleSince==default)_idleSince=now;
                if((now-_idleSince).TotalSeconds<2){Status="正在确认两服均已空闲…";return;}
                if(Job.Phase==Phase.Waiting)
                {
                    var prep=Plan(rows,Job.Restore);
                    if(!prep.Select(e=>e.Original.Profile).SequenceEqual(Job.Profiles))
                        throw new IOException("配置方案已切换，请重新选择。");
                    int mask=(pids[0]>0?1:0)|(pids[1]>0?2:0);
                    Save(Job with{Phase=Phase.Closing,ReopenMask=mask,CloseIds=pids});
                    _waitSince=now;
                }
                var pending=new List<string>();
                for(int i=0;i<rows.Length;i++)
                {
                    if(pids[i]==0)continue;
                    var r=rows[i];pending.Add(r.Official?"官服":"B 服");
                    // A newly opened client must not receive an old close request.
                    if((Job.ReopenMask&(1<<i))==0 || !_host.Connected(r) || (Job.Attempted&(1<<i))!=0 ||
                        Job.CloseIds.Length!=2 || pids[i]!=Job.CloseIds[i])continue;
                    if(rows.Any(Busy)||_host.ProcessId(r)!=pids[i])continue;
                    Save(Job with{Attempted=Job.Attempted|(1<<i)});
                    _host.RequestExit(r,pids[i]);
                }
                Status=$"等待 {string.Join("、",pending)} MAA 退出。"+(now-_waitSince>TimeSpan.FromSeconds(5)?
                    "若仍在托盘，请从托盘退出，随后自动继续。":"两服都退出后自动继续。");
                return;
            }
            _waitSince=now;
            Commit(rows);
        }
        catch(Exception e)
        {
            try
            {
                if(Job!=null && Job.Phase!=Phase.Reopening)Rollback(rows,"未完成，已保留原顺序。"+e.Message);
                else {Status=e.Message;return;}
            }
            catch(Exception recovery){Status="等待恢复。"+recovery.Message;return;}
        }
        if(Job!=null)Restart(rows,now);
    }

    private void Restart(Row[] rows,DateTime now)
    {
        var job=Job!;
        if(_waitSince==default)_waitSince=now;
        var waiting=new List<string>();
        for(int i=0;i<rows.Length;i++)
        {
            int bit=1<<i;
            Row row=rows[i];
            row.Reload(row.Dir);
            if((job.ReopenMask&bit)==0)continue;
            int pid=_host.ProcessId(row);
            if((Job!.OpenSent&bit)==0 && pid>=0)
            {
                // Record the attempt before launch so a manager restart does not
                // duplicate an invocation or wake a manually reopened client.
                Save(Job with{OpenSent=Job.OpenSent|bit});
                if(pid==0)
                {
                    try{_host.Reopen(row);}
                    catch(Exception ex){Status=job.Result+" 打开 "+row.SlotName+" 失败。"+ex.Message;}
                }
            }
            if(_host.ProcessId(row)<=0 || !_host.Connected(row))
                waiting.Add(row.Official?"官服":"B 服");
        }
        if(waiting.Count==0)
        {
            Save(null);
            Status=job.Result+(job.ReopenMask==0?"":" 原先打开的 MAA 已重新连接。");
        }
        else if(now-_waitSince>TimeSpan.FromSeconds(90))
        {
            Save(null);
            Status=job.Result+" 未确认重连："+string.Join("、",waiting)+"。请从「调整任务」查看。";
        }
        else Status=job.Result+" 等待 "+string.Join("、",waiting)+" 重新连接…";
    }
}
