using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MoreMAA;
public partial class MainWindow: Window
{
    readonly Desk _desk;
    readonly Runner _runner;
    readonly DispatcherTimer _timer=new(){Interval=TimeSpan.FromSeconds(1)};
    bool _locked, _ready;
    CancellationTokenSource? _update;
    bool HasTasks=>_runner.Running || _desk.Rows.Any(r=>r.Active);
    internal MainWindow(Desk desk,bool run=false,bool preview=false,bool toTray=false)
    {
        InitializeComponent();
        _desk=desk; _runner=new(desk,Say,Paint);_stagger=new Stagger(desk.Root);
        Limit.ItemsSource=Enumerable.Range(1,8);
        if(preview){_ready=true;Bind();UseBrand(desk.Options.Source);return;}
        Closing+=(_,e)=>{
            if(_locked || HasTasks)
            {
                e.Cancel=true;
                if(HasTasks){ HideToTray(); Say("任务进行中。先点全部停止即可退出。"); }
                else Say("正在处理，请稍后退出。");
            }
        };
        if(!toTray)Loaded+=async (_,_)=>await InitializeAsync(run,false);
        Closed+=(_,_)=>{_timer.Stop();DisposeTray();};
    }
    bool _initialized;
    internal async Task InitializeAsync(bool run,bool background)
    {
        if(_initialized)return;
        _initialized=true;
        InitTray();
        await Exclusive(async ()=>{_desk.LocateSource();UseBrand(_desk.Options.Source);await Refresh();});
        _timer.Tick+=Timer;
        _timer.Start();
        if(!background && _desk.NeedsInstall){await OfferInstaller();return;}
        if(run && !_stagger.Pending)await Begin(null,true);
    }
    void Say(string text){Message.Text=text;Message.ToolTip=text;}
    void Paint()
    {
        var rows=_desk.Rows;
        var cfg=_desk.Options;
        var n=rows.Count(x=>x.Enabled);
        int count=rows.Count(r=>r.Active);
        Summary.Text=$"{n} 个已选   /   {rows.Count} 个客户端"+(count>0?$"    ·    {count} 个进行中":"");
        var versions=rows.Select(x=>x.Version).Where(x=>x!="").Distinct().ToArray();
        SourceInfo.Text=(versions.Length==0?"MAA "+Packages.VersionOf(cfg.Source):string.Join("  /  ",versions))+"     ·     MuMu  "+rows.Select(x=>x.S.Index).Distinct().Count()+" 台";
        Foot.Text=$"仅本机通信     ·     并发上限 {cfg.Parallel}     ·     "+(cfg.Timer?"每天 "+cfg.At+" 自动开始":"定时未开启");
        bool idle=!_locked && !HasTasks;
        StartButton.IsEnabled=idle && n>0 && _ready && !_stagger.Pending;
        StopButton.IsEnabled=HasTasks || _update!=null;
        StopButton.Content=_update!=null?(_installing?"取消安装":"取消更新"):"全部停止";
        OptionsButton.IsEnabled=idle && !_stagger.Pending;
        RefreshButton.IsEnabled=idle;
        AddButton.IsEnabled=idle && !_stagger.Pending && File.Exists(cfg.Manager);
        UpdateButton.IsEnabled=idle && !_stagger.Pending && rows.Count>0;
        SyncButton.IsEnabled=idle && !_stagger.Pending && rows.Count>1;
        Cards.IsEnabled=!_locked;
        Hint.Visibility=rows.Count>0?Visibility.Visible:Visibility.Collapsed;
        bool dual=rows.Select(r=>r.S.Index).Distinct().Count()==1 || rows.GroupBy(r=>r.S.Index).Any(g=>g.Count()>1);
        Tip.Text=dual?
            "同一模拟器跑双服时，请开启后台保活，将两个标签页留在同一窗口。分屏可能抢走输入焦点。":
            "先在 MuMu 登录游戏，再点全部开始。点击「调整任务」可使用原版 MAA 修改日常。";
        var latest=_desk.Book.Recent.FirstOrDefault();
        LatestBar.Visibility=rows.Count==0?Visibility.Collapsed:Visibility.Visible;
        LatestText.Text=latest==null?"还没有记录。直接在 MAA 中开始的任务也会显示在这里。":
            $"{rows.FirstOrDefault(x=>x.S.Key==latest.Slot)?.SlotName??"历史客户端"}    {latest.End:MM-dd HH:mm}    ·    {latest.Status}    ·    {latest.Count}    ·    用时 {latest.Elapsed}";
        PaintOrder();UpdateTray();
    }
    void Bind()
    {
        Cards.ItemsSource=null;Cards.ItemsSource=_desk.Rows;BindPairs();
        Empty.Visibility=_desk.Rows.Count==0?Visibility.Visible:Visibility.Collapsed;
        Empty.Text="暂未识别到游戏。请启动 MuMu，安装并登录明日方舟，再点「刷新识别」。";
        Paint();
        if(_desk.Rows.Count==0){Say("请先启动已有模拟器，再点「刷新识别」。");return;}
        Say(HasTasks?"已接入正在运行的 MAA，可以在这里停止任务。":_desk.OriginalConflict()?"原版 MAA 正在运行。开始前请先退出它，两个游戏可以保持打开。":
            "点击「全部开始」运行已勾选的日常。任务设置可分别调整。");
    }
    async Task Refresh()
    {
        Say("正在识别 MuMu 和游戏客户端…");
        _ready=false;
        await _desk.Discover();await _desk.Observe(true);_ready=true;Bind();
        UseBrand(Packages.IsSource(_desk.Options.Source)?_desk.Options.Source:_desk.Rows.FirstOrDefault(r=>Packages.IsManaged(r.Dir))?.Dir??"");
        ApplyWaiting();
        if(string.IsNullOrWhiteSpace(_desk.Options.Source) && _desk.Rows.Any(r=>!Packages.IsManaged(r.Dir)))
            Say("请打开「设置 → MAA 安装与检测」，选择已有版本或安装官方版。");
        if(Packages.IsSource(_desk.Options.Source) && !Packages.Configured(_desk.Options.Source))
            Say("请在「设置 → MAA 安装与检测」打开一次原版，设置日常后退出并刷新。");
    }
    async Task Exclusive(Func<Task> work)
    {
        if(_locked||HasTasks)return;
        _locked=true;Paint();
        try{await work();}
        catch(OperationCanceledException){Say("已取消。");}
        catch(Exception e){Say(e.Message);}
        finally{_locked=false;Paint();}
    }
    async Task Begin(Row? single=null,bool automatic=false)
    {
        if(_locked || !_ready || HasTasks || Overlay.Visibility==Visibility.Visible || _dialog!=null || _starting)return;
        if(_stagger.Pending && (single==null || _stagger.Includes(single)))
        {Say("请等待错峰操作结束，或取消待处理请求。");return;}
        _starting=true;
        try
        {
            await _desk.Observe(true);
            if(HasTasks || _locked || (_stagger.Pending && (single==null || _stagger.Includes(single))))return;
            var targets=single==null?_desk.Rows.Where(r=>r.Enabled).ToArray():new[]{single};
            if(automatic && _desk.Options.SkipCompleted)
            {
                targets=targets.Where(t=>!_desk.Book.FinishedToday(t)).ToArray();
                if(targets.Length==0){Say("今天已完成，未重复执行。");return;}
            }
            if(!automatic && targets.Any(_desk.Book.FinishedToday))
            {
                var names=string.Join("、",targets.Where(_desk.Book.FinishedToday).Select(r=>r.SlotName));
                if(MessageBox.Show(this,names+" 今天已经完整运行过。仍要再跑一次吗？","确认重复运行",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            }
            ApplyWaiting();
            if(targets.Any(TaskSync.Pending))throw new IOException("仍有待同步设置，请先退出目标 MAA 或取消待同步。");
            var pending=targets.Where(r=>r.S.Pending).ToList();
            if(pending.Count!=0)
            {
                if(automatic || pending.Any(r=>Packages.IsRunning(r.Dir)))throw new IOException("上次任务没有确认结束。请检查并退出相关 MAA 副本再开始。");
                if(MessageBox.Show(this,"上次中断的任务可能已经完成。确认重新执行勾选的日常吗？","核对未完成任务",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
                foreach(var r in pending)r.S.Pending=false;
                _desk.Save();
            }
            await _runner.Run(targets);
        }
        catch(Exception e){Say(e.Message);}
        finally{_starting=false;Paint();}
    }
    internal async void Recall(bool run)
    {
        if(!run)Restore();
        if(run)await Begin(null,true);
    }
    async void Timer(object? sender,EventArgs e)
    {
        _desk.Tick();
        ReportHealth();
        if(_observing || _locked || !_ready)return;
        _observing=true;
        try
        {
            var previous=_desk.Rows.Where(x=>x.Manual).ToArray();
            if(await _desk.Observe())
            {
                if(!_runner.Running && _desk.Rows.Any(x=>x.Manual))
                    Say("已同步从 MAA 窗口开始的任务，可单独停止或全部停止。");
                else if(previous.Length!=0 && !_runner.Running)
                    Say("MAA 已结束运行，详情请查看运行记录。");
                Paint();
                if(_historyOpen)_dialog?.RefreshRuns();
            }
            if(!_locked && _dialog==null && Overlay.Visibility!=Visibility.Visible)
            {
                if(!HasTasks && !_starting)ApplyWaiting();
                if(!_starting && !_runner.Running)AdvanceOrder();
            }
        }
        catch(Exception ex){Say("读取任务状态失败，未重复启动。"+ex.Message);return;}
        finally{_observing=false;}
        var cfg=_desk.Options;
        if(!cfg.Timer || _locked || !_ready || _dialog!=null || _stagger.Pending || Overlay.Visibility==Visibility.Visible)return;
        var now=DateTime.Now;
        string date=now.ToString("yyyyMMdd",CultureInfo.InvariantCulture);
        if(now.ToString("HH:mm",CultureInfo.InvariantCulture)!=cfg.At || date==cfg.LastDate)return;
        cfg.LastDate=date;
        try{ _desk.Save(); if(!_runner.Running)await Begin(null,true); }
        catch(Exception ex){Say(ex.Message);}
    }
    async void Start_Click(object sender,RoutedEventArgs e)=>await Begin();
    void Stop_Click(object sender,RoutedEventArgs e)=>StopAll();
    async void One_Click(object sender,RoutedEventArgs e)
    {
        var row=(Row)((Button)sender).DataContext;
        if(row.Manual)StopManual(row);
        else if(row.Busy)row.RequestStop();
        else if(_runner.Running)Say("本轮已开始，结束后可开启另一轮。");
        else await Begin(row);
    }
    async void Refresh_Click(object sender,RoutedEventArgs e)=>await Exclusive(Refresh);
    void Select_Click(object sender,RoutedEventArgs e)
    {
        try{_desk.Save();Paint();}catch(Exception ex){Say(ex.Message);}
    }
    async void Adjust_Click(object sender,RoutedEventArgs e)
    {
        var r=(Row)((Button)sender).DataContext;
        await ShowMaa(r);
    }
    async Task ShowMaa(Row r)
    {
        if(_locked)return;
        if(_stagger.Includes(r) && !r.Active)
        {Say("该副本正在处理任务顺序，请等待完成。");return;}
        if(HasTasks)
        {
            if(Packages.IsRunning(r.Dir) && Guard.Pid(r.Dir)>0)
            {try{Desk.Open(r,true);}catch(Exception e){Say(e.Message);}}
            else Say("请在本轮结束后再调整设置。");
            return;
        }
        await Exclusive(async ()=>{
            Say("正在准备独立的 MAA 窗口…");
            await _desk.Prepare(r,true,CancellationToken.None);
            Desk.Open(r,true);
            Say("请在弹出的原版窗口调整任务，设置自动保存。回到 MoreMAA 统一启动即可。");
        });
    }
    async void Update_Click(object sender,RoutedEventArgs e)=>await Exclusive(async ()=>{
        _update=new(); Paint();
        try
        {
            var dirs=new List<string>();
            foreach(var r in _desk.Rows)
            {
                if(!Packages.IsManaged(r.Dir))
                {
                    Say("正在首次导入 "+r.Label+" 的任务设置…");
                    await _desk.Prepare(r,false,_update.Token);
                }
                dirs.Add(r.Dir);
            }
            var msg=await OfficialUpdate.SyncAsync(_desk.Options.Source,dirs.ToArray(),Path.Combine(_desk.Root,"updates"),
                new Progress<string>(s=>{if(_update!=null)Say(s);}),_update.Token);
            foreach(var r in _desk.Rows)r.Reload(_desk.Options.Source);
            Say(msg);
        }
        finally{_update.Dispose();_update=null;}
    });
    async void Add_Click(object sender,RoutedEventArgs e)
    {
        if(MessageBox.Show(this,"一台 MuMu 已可运行官服和 B 服。只有新增更多账号才需要额外模拟器。\n\n创建一台空白模拟器并打开，随后需要自行安装游戏、登录并刷新识别。确定继续吗？",
            "新增模拟器",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        await Exclusive(async ()=>{
            Say("正在创建空白模拟器，请勿重复操作…");
            int id=await MuMu.CreateAsync(_desk.Options.Manager,CancellationToken.None);
            await MuMu.StartAsync(_desk.Options.Manager,id,CancellationToken.None);
            Say($"已创建 MuMu {id}，安装并登录游戏后请点「刷新识别」。");
        });
    }
    void Options_Click(object sender,RoutedEventArgs e)
    {
        var c=_desk.Options;
        SkipDone.IsChecked=c.SkipCompleted;
        Limit.SelectedItem=c.Parallel; Daily.IsChecked=c.Timer;Hour.Text=c.At;
        SourcePath.Text=c.Source;ManagerPath.Text=c.Manager;Overlay.Visibility=Visibility.Visible;
    }
    void Cancel_Click(object sender,RoutedEventArgs e)=>Overlay.Visibility=Visibility.Collapsed;
    async void Save_Click(object sender,RoutedEventArgs e)
    {
        if(!TimeOnly.TryParseExact(Hour.Text.Trim(),"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time))
        {MessageBox.Show(this,"请输入 24 小时制时间，例如 06:30。");return;}
        var c=_desk.Options;
        c.At=time.ToString("HH:mm",CultureInfo.InvariantCulture); c.Timer=Daily.IsChecked==true;
        c.Parallel=(int)(Limit.SelectedItem??2);c.SkipCompleted=SkipDone.IsChecked==true;
        c.Manager=ManagerPath.Text;c.Source=SourcePath.Text;
        Overlay.Visibility=Visibility.Collapsed;
        await Exclusive(async ()=>{_desk.Save();await Refresh();});
    }
    void Source_Click(object sender,RoutedEventArgs e)=>Pick("MAA.exe",SourcePath,true);
    void MuMu_Click(object sender,RoutedEventArgs e)=>Pick("MuMuManager.exe",ManagerPath,false);
    void Pick(string name,TextBox field,bool folder)
    {
        var d=new OpenFileDialog{Filter=name+"|"+name,Title="选择 "+name,CheckFileExists=true};
        if(d.ShowDialog(this)==true && string.Equals(Path.GetFileName(d.FileName),name,StringComparison.OrdinalIgnoreCase))
            field.Text=folder?Path.GetDirectoryName(d.FileName)!:d.FileName;
    }
}
