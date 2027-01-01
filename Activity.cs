using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MoreMAA;

internal sealed record Session(string Slot, int Pid,DateTime Start, DateTime End, string Status, string Stage, string Steps,int Done,int Total,string Source)
{
    public string Id=>$"{Slot}-{Pid}-{Start.Ticks}";
    public bool Live=>End==default;
    public string Elapsed
    {
        get
        {
            var t=(Live?DateTime.Now:End)-Start;
            return t.TotalSeconds<0?"—":t.TotalHours>=1?t.ToString(@"h\:mm\:ss"):t.ToString(@"mm\:ss");
        }
    }
    public string Count=> Total>0 ? $"{Done}/{Total} 项" : $"已完成 {Done} 项";
    public string Color=>Status switch{"已完成"=>"#00795B","有失败" or "待确认"=>"#B94A1F","已停止"=>"#657A92",_=>"#126DB0"};
}

// A trace only reads complete new lines. A queued task is not proof that MAA ran it.
internal sealed class TraceReader
{
    private long _offset;
    private byte[] _tail=Array.Empty<byte>();
    private string _slot="";
    private DateTime _start,_at;
    private int _pid,_planPid;
    private bool _new;
    private string _stage="",_origin="";
    private bool _incomplete,_firstRead=true;
    private readonly HashSet<int> _plan=new();
    private readonly Dictionary<int,string> _tasks=new();
    private readonly HashSet<int> _done=new(),_bad=new();
    private static readonly Regex Prefix=new(@"^\[(?<time>[\d\- :.]{23})\]\[\w+\]\[Px(?<pid>\d+)\]",RegexOptions.Compiled);
    private static readonly Regex Chain=new(@"Assistant::append_callback \| (TaskChainStart|TaskChainCompleted|TaskChainStopped|TaskChainError|AllTasksCompleted) (\{.*\})",RegexOptions.Compiled);
    private static readonly Dictionary<string,string> Names=new()
    {
        ["StartUp"]="开始唤醒",["Fight"]="理智作战",["Infrast"]="基建换班",["Recruit"]="自动公招",["Mall"]="信用收支",
        ["OperBox"]="干员识别",["Depot"]="仓库识别",["Award"]="领取奖励",["Roguelike"]="集成战略",["CloseDown"]="关闭游戏",
        ["Reclamation"]="生息演算",["Copilot"]="自动战斗",["SwitchTheme"]="切换主题",["Custom"]="自定义任务",["DepotMaintain"]="库存维护"
    };
    private readonly List<Session> _events=new();
    public Session? Current {get;private set;}
    private void Reset()
    {
        _plan.Clear();_tasks.Clear();_done.Clear();_bad.Clear();
        _start=default;_stage="";_pid=0;_new=false;_incomplete=false;
    }
    private Session Make(DateTime end,string status)
    {
        string steps=string.Join("  ·  ",_tasks.Select(k=>
            (_done.Contains(k.Key)?"✓ ":_bad.Contains(k.Key)?"× ":end==default?"› ":"– ")+k.Value));
        return new(_slot,_pid,_start,end,status,_stage,steps,_done.Count,Math.Max(_plan.Count,_tasks.Count),_origin);
    }
    private void Finish(DateTime end,string status)
    {
        if(_start==default)return;
        Current=Make(end,status);
        _events.Add(Current);
        Reset();
    }
    internal void Parse(string line,bool ours)
    {
        if(!line.Contains("::append_callback | TaskChain") && !line.Contains("::append_callback | AllTasksCompleted") &&
            !line.Contains("::append_task | task_id: ") && !line.Contains("::Assistant::start | enter"))return;
        var header=Prefix.Match(line);
        if(!header.Success || !int.TryParse(header.Groups["pid"].Value,out var pid) ||
           !DateTime.TryParseExact(header.Groups["time"].Value,"yyyy-MM-dd HH:mm:ss.fff",CultureInfo.InvariantCulture,DateTimeStyles.None,out var now))return;
        if(_start!=default && _pid!=pid)Finish(_at,"待确认");
        if(_planPid!=pid){_plan.Clear();_planPid=pid;}
        _at=now;
        if(line.Contains("::append_task | task_id: "))
        {
            if(int.TryParse(line[(line.LastIndexOf(':')+1)..].Trim(),out var id))_plan.Add(id);
            return;
        }
        if(line.Contains("::Assistant::start | enter"))
        {
            if(_start!=default)Finish(now,"待确认");
            _new=true;return;
        }
        var m=Chain.Match(line);
        if(!m.Success)return;
        try
        {
            using var json=JsonDocument.Parse(m.Groups[2].Value);
            var j=json.RootElement;
            var action=m.Groups[1].Value;
            if(action=="AllTasksCompleted")
            {
                if(_start==default)return;
                bool all=_tasks.Count>0 && _tasks.Count==_done.Count && !_incomplete &&
                    (_plan.Count==0||_plan.SetEquals(_done));
                if(j.TryGetProperty("finished_tasks",out var ft) && ft.ValueKind==JsonValueKind.Array)
                    all &= ft.EnumerateArray().All(x=>x.TryGetInt32(out var i)&&_done.Contains(i));
                Finish(now,_bad.Count>0?"有失败":all?"已完成":"待确认");
                return;
            }
            if(!j.TryGetProperty("taskid",out var idNode)|| !idNode.TryGetInt32(out var taskId)||
               !j.TryGetProperty("taskchain",out var kind))return;
            if(_start==default)
            {
                if(action!="TaskChainStart")return;
                _pid=pid; _start=now;_incomplete=!_new && _plan.Count==0;_origin=ours?"MoreMAA":_firstRead?"日志导入":"MAA";
            }
            _stage=Names.GetValueOrDefault(kind.GetString()??"","其他任务");
            _tasks[taskId]=_stage;
            if(action=="TaskChainCompleted")_done.Add(taskId);
            if(action=="TaskChainError")_bad.Add(taskId);
            if(action=="TaskChainStopped"){Finish(now,"已停止");return;}
            Current=Make(default,"运行中");
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException){_incomplete=true;}
    }
    internal (Session? Now,Session[] Ended) Read(string dir,string slot,int pid,bool ours)
    {
        _slot=slot;_events.Clear();
        string path=Path.Combine(dir,"debug","asst.log");
        if(File.Exists(path))
        {
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,65536,FileOptions.SequentialScan);
            if(_offset>input.Length)_offset=0;
            if(_offset>0 && _tail.Length!=0)
            {
                input.Position=_offset-_tail.Length;
                var stamp=new byte[_tail.Length];
                if(input.Read(stamp)!=stamp.Length || !stamp.SequenceEqual(_tail))_offset=0;
            }
            if(input.Length>_offset)
            {
                if(input.Length-_offset>68L*1024*1024)_offset=input.Length-68L*1024*1024;
                input.Position=_offset;
                var buf=new byte[65536];
                int n,rest=0;
                using var line=new MemoryStream();
                while((n=input.Read(buf,0,buf.Length))>0)
                {
                    int start=0;
                    for(int i=0;i<n;i++)
                    {
                        if(buf[i]!=10)continue;
                        if(line.Length<131072)
                        {
                            line.Write(buf,start,i-start);
                            var bytes=line.GetBuffer().AsSpan(0,(int)line.Length);
                            if(bytes.IndexOf("Assistant::"u8)>=0)Parse(Encoding.UTF8.GetString(bytes),ours);
                        }
                        line.SetLength(0);
                        _offset+=rest+i-start+1;rest=0;
                        start=i+1;
                    }
                    rest+=n-start;
                    if(line.Length<131072)line.Write(buf,start,n-start);
                }
                _tail=new byte[Math.Min(32,_offset)];
                input.Position=_offset-_tail.Length;
                input.ReadExactly(_tail);
            }
        }
        if(_start!=default && pid>=0 && pid!=_pid) Finish(_at,"待确认");
        _firstRead=false;
        return (Current,_events.ToArray());
    }
}

internal sealed class RunBook
{
    readonly string _path;
    readonly Dictionary<string,Session> _runs=new();
    public IEnumerable<Session> Recent=>_runs.Values.OrderByDescending(x=>x.End);
    public RunBook(string root)
    {
        _path=Path.Combine(root,"history.json");
        if(File.Exists(_path))
        {
            try{foreach(var item in JsonSerializer.Deserialize<Session[]>(File.ReadAllBytes(_path))??Array.Empty<Session>())_runs[item.Id]=item;}
            catch(JsonException){File.Copy(_path,_path+"."+DateTime.Now.Ticks+".bak");}
        }
    }
    public bool Append(IEnumerable<Session> batch)
    {
        bool changed=false;
        foreach(var it in batch)
        {
            if(it.Live || _runs.ContainsKey(it.Id))continue;
            _runs[it.Id]=it;changed=true;
        }
        if(!changed)return false;
        var keep=Recent.Take(500).ToArray();
        File.WriteAllBytes(_path+".tmp",JsonSerializer.SerializeToUtf8Bytes(keep));
        File.Move(_path+".tmp",_path,true);
        return true;
    }
    public bool FinishedToday(Row r) => Recent.Any(s=>s.Slot==r.S.Key && s.Status=="已完成" && s.End.Date==DateTime.Today);
}
