using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MoreMAA;

internal sealed class Settings
{
    public string Source {get;set;}="";
    public string Manager {get;set;}="";
    public int Port {get;set;}
    public int Parallel {get;set;}=2;
    public bool Timer {get;set;}
    public string At {get;set;}="06:30";
    public string LastDate {get;set;}="";
    public bool SkipCompleted {get;set;}
    public List<Slot> Slots {get;set;}=new();
}
internal sealed class Slot
{
    public string Key {get;set;}=Guid.NewGuid().ToString("N");
    public string Secret {get;set;}=Guid.NewGuid().ToString("N");
    public string User {get;set;}=Guid.NewGuid().ToString("N");
    public string Client {get;set;}="Official";
    public int Index {get;set;}
    public long Created {get;set;}
    public bool Enabled {get;set;}=true;
    public string Label {get;set;}="";
    public string Last {get;set;}="";
    public bool Pending {get;set;}
}
internal sealed class Row: INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public readonly Slot S;
    public readonly Channel Link=new();
    public Device Device;
    public string Dir { get; }
    public string Address=>Device.Address;
    public bool Official=>S.Client=="Official";
    public string Package=>Official?"com.hypergryph.arknights":"com.hypergryph.arknights.bilibili";
    public string Badge=>Official?"官":"B";
    public string Accent=>Official?"#177FCA":"#C64B84";
    public string Tint=>Official?"#E3F2FF":"#FBE8F1";
    public string Label=>S.Label.Length>0?S.Label:Official?"明日方舟 · 官服":"明日方舟 · B 服";
    public string Machine=>$"MuMu {Device.Index}    ·    {(Device.Running?"已启动":"待启动")}    ·    {(Official?"官服":"B 服")}";
    public bool Enabled{get=>S.Enabled;set{S.Enabled=value;Changed();}}
    public string Summary {get;set;}="继承原版设置";
    public string Version {get;set;}="";
    public string Status {get;private set;}="待命";
    public string Detail {get;private set;}="";
    public string Color {get;private set;}="#58697F";
    public bool Busy{get;set;}
    public readonly TraceReader Reader=new();
    public Session? Observed;
    public DateTime StopSent;
    public DateTime RequestedAt;
    public bool Active=>Busy || Observed?.Live==true;
    public bool Manual=>Observed?.Live==true && !Busy;
    public bool Idle=>!Active;
    public string ActionLabel=>Active?"停止":"开始";
    public string ProgressInfo=>Observed is {Live:true} s ? $"{s.Source} · {s.Count} · {s.Elapsed}" : Detail;
    public string ProgressTitle=>Observed is {Live:true} s && !Aborted && StopSent==default ? s.Stage : Status;
    public string Timeline=>Observed is { } s ? s.Steps : Summary;
    public double Fraction=>Observed is {Total:>0} s && (!Busy || s.Live)?100.0*s.Done/s.Total:0;
    public string ActionText=>Active?"查看 MAA":"调整任务";
    public string ChangeNote {get;set;}="";
    public string HintLine=>ChangeNote.Length!=0?ChangeNote:Summary;
    public string SlotName=>$"MuMu {S.Index} · {(Official?"官服":"B 服")}";
    public void StopLocal()
    {
        if(!Manual || StopSent!=default)return;
        if(Guard.Pid(Dir)!=Observed!.Pid || !Link.StopLocalRun())
        {Set("未连接","请在对应 MAA 中停止",2);return;}
        StopSent=DateTime.UtcNow;Set("等待停止","等待任务停止",2);
    }
    public bool Aborted;
    public CancellationTokenSource? Cancel;
    public int Display=-1;
    public int Pid;
    public long LogPosition;
    public string History=>S.Last.Length==0?"尚未运行":S.Last;
    public Row(Slot s,Device d,string root)
    {
        S=s;Device=d;
        Dir=Path.Combine(root,"instances",$"MuMu-{d.Index}-{S.Client}-{s.Key[..8]}");
        if(s.Pending) Set("待确认","上次运行中断，请检查原版窗口",2);
        else Set("就绪",History);
    }
    public void Reload(string source)
    {
        var folder=Packages.IsManaged(Dir)?Dir:source;
        try { Summary=MaaConfig.Inspect(folder); Version="MAA "+Packages.VersionOf(folder); }
        catch { Summary="等待初始化"; Version=""; }
        Changed();
    }
    public void Changed()=>PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(null));
    public void Set(string status,string detail="",int level=0)
    {
        Status=status; Detail=detail;Color=level switch {1=>"#037F68",2=>"#B25411",3=>"#2074C5",_=>"#556981"}; Changed();
    }
    public void RequestStop(){Aborted=true;Cancel?.Cancel();Link.Stop();Set("正在停止","等待确认",2);}
}

internal sealed class Desk : IDisposable
{
    public readonly string Root;
    public readonly Settings Options;
    public readonly RunBook Book;
    public readonly List<Row> Rows=new();
    readonly ConcurrentDictionary<string,Row> _map=new();
    readonly Loopback _server;
    string FileName=>Path.Combine(Root,"desk.json");
    string Endpoint(Row r)=>$"http://127.0.0.1:{_server.Port}/maa/{r.S.Secret}";
    public string Adb=>MuMu.Adb(Options.Manager);
    public Desk(string root)
    {
        Root=root;
        Directory.CreateDirectory(root);
        Book=new(root);
        Options=File.Exists(FileName)?JsonSerializer.Deserialize<Settings>(File.ReadAllText(FileName))??throw new IOException("请恢复 desk.json 备份"):new();
        if(Options.Slots.Any(s=>s.Index<0 || s.Client is not ("Bilibili" or "Official") ||
            new[]{s.Secret,s.Key,s.User}.Any(id=>!Guid.TryParseExact(id,"N",out _))) ||
            Options.Slots.Select(s=>s.Secret).Distinct().Count()!=Options.Slots.Count) throw new IOException("本地绑定无效，请检查 desk.json 备份");
        try{ _server=new(Options.Port,Route); }
        catch(System.Net.Sockets.SocketException) { _server=new(0,Route); }
        Options.Port=_server.Port;
    }

    public void Save()
    {
        string temp=FileName+".tmp";
        File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(Options,new JsonSerializerOptions{WriteIndented=true}));
        if(File.Exists(FileName))File.Copy(FileName,FileName+".bak",true);
        File.Move(temp,FileName,true);
    }
    JsonObject? Route(string key,string op,JsonObject request)
    {
        if(!_map.TryGetValue(key,out var row) || request["user"]?.ToString()!=row.S.User ||
           request["device"]?.ToString()!=row.S.Key) return null;
        return row.Link.Accept(op,request);
    }
    public void Tick()
    {
        foreach(var r in Rows)
        {
            r.Link.Tick(DateTime.UtcNow);
            if(r.Busy && r.Link.Active && !r.Aborted && r.Status!=r.Link.Progress)
                r.Set(r.Link.Progress,"屏幕 "+r.Display,3);
        }
    }
    readonly SemaphoreSlim _observe=new(1);
    public async Task<bool> Observe(bool wait=false)
    {
        if(!await _observe.WaitAsync(wait?Timeout.Infinite:0))return false;
        bool dirty=false;
        try
        {
            foreach(var row in Rows.ToArray())
            {
                var before=row.Observed;
                if(!Packages.IsManaged(row.Dir))continue;
                bool owned=row.Link.Active;
                var result=await Task.Run(()=>{
                    var pid=Guard.Pid(row.Dir);
                    if(pid==0 && Packages.IsRunning(row.Dir))pid=-1;
                    return row.Reader.Read(row.Dir,row.S.Key,pid,owned);
                });
                dirty|=Book.Append(result.Ended);
                var item=result.Now;
                if(item==null)continue;
                if(item.Id!=before?.Id || !item.Live)
                {
                    row.StopSent=default;row.Link.ClearLocalStop();
                }
                row.Observed=item;
                if(item.Live)
                {
                    if(row.Busy && !row.Link.Active && item.Id!=before?.Id)
                    {
                        row.Aborted=true; row.Cancel?.Cancel();
                    }
                    if(row.StopSent!=default && (DateTime.UtcNow-row.StopSent).TotalSeconds>20)
                    {
                        row.StopSent=default;row.Link.ClearLocalStop();
                        row.Set("未确认停止","请检查 MAA",2);
                    }
                    if(!row.Busy && row.StopSent==default && before!=item)
                    {row.Aborted=false;row.Set("MAA 运行中",item.Stage,3);}
                    row.Changed();
                }
                if(item!=before)
                {
                    dirty=true;
                    if(!item.Live)
                    {
                        if(!row.Busy)
                        {
                            row.Aborted=false;
                            row.Set(item.Status,$"{item.End:MM-dd HH:mm} · {item.Count} · {item.Elapsed}",
                                item.Status=="已完成"?1:item.Status=="已停止"?0:2);
                        }
                        if(row.S.Pending && !row.Busy && item.Status!="待确认" &&
                            (before?.Live==true || item.Start>=row.RequestedAt && row.RequestedAt!=default))
                        { row.S.Pending=false;Save(); }
                    }
                }
            }
            return dirty;
        }
        finally{_observe.Release();}
    }
    public void LocateSource()
    {
        if(Packages.IsSource(Options.Source))return;
        var local=Path.Combine(Root,"MAA");
        Options.Source=Packages.IsSource(local)?local:Packages.Locate();
    }
    public bool NeedsInstall=>!Packages.IsSource(Options.Source) &&
        !Options.Slots.Any(s=>Packages.IsManaged(Path.Combine(Root,"instances",$"MuMu-{s.Index}-{s.Client}-{s.Key[..8]}")));
    public async Task Discover()
    {
        if(Rows.Any(r=>r.Active)) throw new IOException("结束本轮任务后再刷新");
        if(!File.Exists(Options.Manager))Options.Manager=MuMu.Locate();
        LocateSource();
        if(!File.Exists(Options.Manager))throw new IOException("请在设置中选择 MuMuManager.exe");
        var devices=await MuMu.DiscoverAsync(Options.Manager);
        var next=new List<Row>();
        foreach(var d in devices)
        {
            foreach(var client in new[]{"Bilibili","Official"})
            {
                var slot=Options.Slots.FirstOrDefault(x=>x.Index==d.Index && x.Created==d.Created && x.Client==client);
                var s=slot??new Slot{Index=d.Index,Created=d.Created,Client=client};
                var row=Rows.FirstOrDefault(x=>x.S==s)??new Row(s,d,Root);
                bool? installed=d.Running?await MuMu.HasGameAsync(Options.Manager,d.Index,row.Package,CancellationToken.None):null;
                if(installed==false) continue;
                if(slot==null)
                {
                    // When Android is offline only restore known bindings. The first
                    // successful detection must never guess a particular server.
                    if(installed!=true)continue;
                    s.Enabled=devices.Count==1;
                    Options.Slots.Add(s);
                }
                row.Device=d; row.Reload(Options.Source); next.Add(row);
            }
        }
        Rows.Clear(); Rows.AddRange(next);
        _map.Clear();
        foreach(var row in next) _map[row.S.Secret]=row;
        Save();
    }
    public async Task Prepare(Row row, bool show, CancellationToken ct)
    {
        if(Packages.IsRunning(row.Dir))
        {
            if(!Packages.IsManaged(row.Dir))throw new IOException("未识别的安装目录");
            return;
        }
        if(!File.Exists(Adb)) throw new IOException("未找到 MuMu 内置 ADB");
        if(string.IsNullOrEmpty(row.Address)) throw new IOException("请先启动 MuMu 再刷新");
        await Packages.PrepareAsync(Options.Source,row.Dir,ct);
        ct.ThrowIfCancellationRequested();
        MaaConfig.Configure(row.Dir,row.S.Index,row.Address,Adb,Options.Manager,Endpoint(row),row.S.User,row.S.Key,row.S.Client,!show);
        row.Reload(Options.Source);
    }
    public void Check(Row r)=>MaaConfig.Check(r.Dir,r.S.Index,r.Address,Adb,Options.Manager,Endpoint(r),r.S.User,r.S.Key,r.S.Client);
    public static void Open(Row r,bool show)
    {
        if(!Packages.IsManaged(r.Dir))throw new IOException("该目录不属于管理器");
        var info=new ProcessStartInfo(Path.Combine(r.Dir,"MAA.exe")){WorkingDirectory=r.Dir,UseShellExecute=false,
            WindowStyle=show?ProcessWindowStyle.Normal:ProcessWindowStyle.Minimized};
        if(!show)info.ArgumentList.Add("--skip-startup-auto-run");
        using var process=Process.Start(info)??throw new IOException("未能启动 MAA");
    }

    async Task<Device> Get(Row r,CancellationToken ct)
    {
        var list=await MuMu.DiscoverAsync(Options.Manager,ct);
        return list.SingleOrDefault(d=>d.Index==r.S.Index && d.Created==r.S.Created)
               ??throw new IOException("设备已变更，请先刷新");
    }
    public async Task ReadyDevice(Row r,CancellationToken ct)
    {
        var d=await Get(r,ct);
        if (!d.Running && !d.Starting) await MuMu.StartAsync(Options.Manager,d.Index,ct);
        var limit=DateTime.UtcNow.AddMinutes(3);
        while(!d.Running || d.Address.Length==0)
        {
            if(DateTime.UtcNow>=limit) throw new IOException("模拟器未就绪，请在 MuMu 查看");
            await Task.Delay(1700,ct);
            d=await Get(r,ct);
        }
        r.Device=d;r.Changed();
        for(int retry=0;retry<4;retry++)
        {
            if(await MuMu.HasGameAsync(Options.Manager,d.Index,r.Package,ct)==true)return;
            if(retry!=3)await Task.Delay(1700,ct);
        }
        throw new IOException("未检测到对应客户端，请先安装并登录");
    }

    public async Task Connect(Row r,CancellationToken ct)
    {
        r.Set("正在准备","检查独立配置",3);
        await Prepare(r,false,ct);
        Check(r);
        if(!Packages.IsRunning(r.Dir))
        {
            r.Link.ResetPoll(); Open(r,false);
        }
        r.Set("等待 MAA","启动或更新中",3);
        var timeout=DateTime.UtcNow.AddMinutes(3);
        while(!r.Link.Online)
        {
            if(DateTime.UtcNow>=timeout) throw new IOException("连接超时，请打开「调整任务」查看");
            await Task.Delay(450,ct);
        }
        await Task.Delay(1900,ct);
        Check(r);
    }
    public bool OriginalConflict()
    {
        return Packages.FindRunning().Count!=0 || Packages.IsRunning(Options.Source);
    }
    public void Dispose()=>_server.Dispose();
}
