using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

namespace MoreMAA;

internal static class Program
{
    static readonly string Home=Path.Combine(AppContext.BaseDirectory,"work");
    [STAThread]
    static int Main(string[] args)
    {
        bool check=args.Length==1 && args[0] is "--test" or "--prepare" or "--test-update";
#if DEBUG
        check|=args.SequenceEqual(new[]{"--preview"}) || args.SequenceEqual(new[]{"--test-order"});
#endif
        bool auto=args.Contains("--run");
        string prefix=@"Local\MoreMAA_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Home.ToUpperInvariant())))[..16];
        using var mutex=new Mutex(true,prefix,out var owner);
        if(!owner)
        {
            if(!check && EventWaitHandle.TryOpenExisting(prefix+(auto?"Run":"Show"),out var ev))
                using(ev)ev.Set();
            return check?2:0;
        }
        try
        {
            var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            using var desk=new Desk(Home);
            if(check)
            {
                app.Startup+=async (_,_)=>{
                    try{ await Diagnostics(desk,args[0]);app.Shutdown(0); }
                    catch(Exception ex){Log(ex.ToString());app.Shutdown(1);}
                };
                return app.Run();
            }
            using var show=new EventWaitHandle(false,EventResetMode.AutoReset,prefix+"Show");
            using var run=new EventWaitHandle(false,EventResetMode.AutoReset,prefix+"Run");
            bool background=args.Contains("--tray");
            var main=new MainWindow(desk,auto,toTray:background);
            var wake=ThreadPool.RegisterWaitForSingleObject(show,(_,_)=>main.Dispatcher.BeginInvoke(()=>main.Recall(false)),null,-1,false);
            var launch=ThreadPool.RegisterWaitForSingleObject(run,(_,_)=>main.Dispatcher.BeginInvoke(()=>main.Recall(true)),null,-1,false);
            app.ShutdownMode=ShutdownMode.OnMainWindowClose;
            app.MainWindow=main;
            if(background)app.Startup+=async (_,_)=>await main.InitializeAsync(auto,true);
            var result=background?app.Run():app.Run(main);
            wake.Unregister(null);launch.Unregister(null);
            return result;
        }
        catch(Exception e)
        {
            if(check)Log(e.ToString());
            else MessageBox.Show(e.Message,"MoreMAA · 启动未完成", MessageBoxButton.OK,MessageBoxImage.Warning);
            return 1;
        }
    }
    static void Log(string line)
    {
        Directory.CreateDirectory(Home);
        File.AppendAllText(Path.Combine(Home,"checks.log"),line+Environment.NewLine);
    }
    internal static void Preview(Window view,string file)
    {
        var size=new Size(view.Width,double.IsNaN(view.Height)?750:view.Height);
        var root=(System.Windows.Controls.Panel)view.Content;
        view.Content=null;
        root.Background=view.Background; root.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty,view.FontFamily);
        root.SetValue(System.Windows.Documents.TextElement.ForegroundProperty,view.Foreground);
        root.SetValue(System.Windows.Documents.TextElement.FontSizeProperty,view.FontSize);
        root.Resources=view.Resources;
        root.Measure(size);
        if(double.IsNaN(view.Height))size.Height=Math.Ceiling(root.DesiredSize.Height);
        root.Arrange(new Rect(size));root.UpdateLayout();
        var image=new RenderTargetBitmap((int)size.Width,(int)size.Height,96,96,PixelFormats.Pbgra32);
        image.Render(root);
        var enc=new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(image));
        using var stream=File.Create(Path.Combine(Home,file));
        enc.Save(stream);
    }
    static async Task Diagnostics(Desk desk,string mode)
    {
        Log($"{DateTime.Now:s}  {mode}   runtime {Environment.Version}");
        await ProtocolTests.RunAsync();Log("loopback + independent tasks passed");
#if DEBUG
        if(mode=="--preview"){PreviewExample(desk);return;}
        if(mode=="--test-order"){StaggerTests.Run(Log);return;}
#endif
        await desk.Discover();
        var s=desk.Options;
        Log($"source {Packages.VersionOf(s.Source)}, port {s.Port}, {desk.Rows.Count} bindings");
        if(desk.Rows.Count==0 && mode!="--test")throw new IOException("没有可验证的绑定");
        if(desk.Rows.Count==0)Log("No active Android device or known slots; no client guessed.");
        foreach(var group in desk.Rows.GroupBy(x=>x.S.Index))
        {
            var map=await MuMu.GameDisplaysAsync(s.Manager,group.Key,CancellationToken.None);
            bool keep=await MuMu.KeepAliveAsync(s.Manager,group.Key,CancellationToken.None);
            foreach(var r in group)
            {
                r.Display=map.GetValueOrDefault(r.Package,-1);
                Log($"MuMu {group.Key}, {r.S.Client}, screen {r.Display}, keepalive {keep}");
                if(r.Display>=0)
                {
                    long mark=0;
                    int pid=Guard.Pid(s.Source);
                    bool current=pid>0 && Guard.CheckLog(s.Source,pid,r.Package,r.Display,ref mark,true);
                    Log($"active original latest connection matches {r.S.Client}: {current}");
                }
                if(mode is "--prepare" or "--test-update")
                {
                    if(r.S.Pending || Packages.IsRunning(r.Dir))throw new IOException("正在运行或状态不明");
                    await desk.Prepare(r,false,CancellationToken.None);
                    desk.Check(r);
                    if(MaaConfig.Client(r.Dir)!=r.S.Client)throw new InvalidDataException();
                    Log($"prepared {r.Version}, {r.S.Client}: {r.Summary}");
                }
            }
            Log("isolated: "+Guard.Isolated(group,map));
            if(group.Count()>1 && group.All(r=>r.Display>=0))
            {
                var clash=group.ToDictionary(x=>x.Package,_=>1);
                if(Guard.Isolated(group,clash))throw new Exception("display conflict");
            }
        }
        if(mode=="--test-update")
        {
            var msg=await OfficialUpdate.SyncAsync(s.Source,desk.Rows.Select(r=>r.Dir).ToArray(),Path.Combine(Home,"updates"),new Progress<string>(x=>{if(!x.Contains("%"))Log(x);}),CancellationToken.None);
            Log(msg);
            foreach(var r in desk.Rows){desk.Check(r);r.Reload(s.Source);Log(r.Version);}
        }
        await desk.Observe(true);
        var view=new MainWindow(desk,preview:true);
        Preview(view,"window.png");
        Log("WPF layout rendered; no UI shown");
    }
#if DEBUG
    static void PreviewExample(Desk desk)
    {
        var station=new Device(0,"MuMu","",true);
        var time=DateTime.Today.AddHours(8);
        foreach(string client in new[]{"Bilibili","Official"})
        {
            var slot=new Slot{Client=client};
            var row=new Row(slot,station,desk.Root){Version="MAA 6.24.0",Summary="唤醒 · 作战 · 基建 · 公招 · 信用 · 领奖"};
            row.Set("就绪","等待开始",1);
            desk.Rows.Add(row);
        }
        var recent=new Session(desk.Rows[0].S.Key,0,time,time.AddMinutes(12).AddSeconds(30),"已完成","领取奖励",
            "✓ 开始唤醒   ·   ✓ 理智作战   ·   ✓ 基建换班   ·   ✓ 自动公招   ·   ✓ 信用收支   ·   ✓ 领取奖励",6,6,"MoreMAA");
        desk.Book.Append(new[]{recent});
        var window=new MainWindow(desk,preview:true);
        Preview(window,"example.png");
        var source=Packages.Locate();
        desk.Options.Source=source;
        var live=new MainWindow(desk,preview:true);
        Preview(new ToolsWindow(live,desk,PageKind.History,true),"history.png");
        Preview(new ToolsWindow(live,desk,PageKind.Sync,true),"sync.png");
        Preview(live,"local.png");
        foreach(var row in desk.Rows)
        {
            row.Observed=recent with{Start=DateTime.Now.AddSeconds(row.Official?-347:-321),End=default,Done=row.Official?1:2,Stage=row.Official?"理智作战":"基建换班",Source=row.Official?"MAA":"MoreMAA"};
            row.Set("运行中","",3);
        }
        Preview(new MainWindow(desk,preview:true),"active.png");
    }
#endif
}
