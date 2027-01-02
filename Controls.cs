using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using Forms=System.Windows.Forms;

namespace MoreMAA;
public partial class MainWindow
{
    bool _observing,_starting,_historyOpen,_installing;
    ToolsWindow? _dialog;
    Forms.NotifyIcon? _icon;
    Forms.ContextMenuStrip? _menu;
    System.Drawing.Icon? _graphic;
    private readonly HashSet<string> _syncProblem=new();

    void InitTray()
    {
        try
        {
            _graphic=System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            _menu=new Forms.ContextMenuStrip();
            _menu.Opening+=(_,_)=>BuildMenu();
            _icon=new Forms.NotifyIcon{Icon=_graphic,Text="MoreMAA · MAA 多开管理器",ContextMenuStrip=_menu,Visible=true};
            _icon.DoubleClick+=(_,_)=>Dispatcher.BeginInvoke(Restore);
            BuildMenu();
        }
        catch(Exception e){Say("托盘不可用。"+e.Message);DisposeTray();}
    }
    private void UpdateTray()
    {
        if(_icon==null)return;
        int n=_desk.Rows.Count(x=>x.Active);
        var text=n==0?"MoreMAA · 双击打开":$"MoreMAA · {n} 个客户端运行中";
        if(_icon.Text!=text)_icon.Text=text;
    }
    private void BuildMenu()
    {
        if(_menu==null)return;
        var m=_menu.Items;
        while(m.Count>0){var old=m[0];m.RemoveAt(0);old.Dispose();}
        void Entry(string title,Action action,bool enabled=true)
        {
            var item=new Forms.ToolStripMenuItem(title){Enabled=enabled};
            item.Click+=(_,_)=>Dispatcher.BeginInvoke(action);
            m.Add(item);
        }
        Entry("打开 MoreMAA",Restore);
        Entry("全部开始",async ()=>await Begin(),StartButton.IsEnabled && _dialog==null);
        Entry("全部停止",StopAll,HasTasks);
        m.Add(new Forms.ToolStripSeparator());
        foreach(var r in _desk.Rows)
        {
            Entry("查看 "+r.SlotName+"　"+r.ProgressTitle,async ()=>await ShowMaa(r),!_locked && _dialog==null);
            if(r.Active)Entry("停止 "+r.SlotName,()=>{if(r.Manual)StopManual(r);else if(r.Busy)r.RequestStop();});
        }
        m.Add(new Forms.ToolStripSeparator());
        Entry("运行记录",()=>{Restore();History_Click(this,new RoutedEventArgs());},_dialog==null);
        Entry("更新全部 MAA",()=>{Restore();Update_Click(this,new RoutedEventArgs());},UpdateButton.IsEnabled && _dialog==null);
        Entry("退出空闲 MAA 副本",async ()=>await CloseIdle(),!HasTasks && !_locked && _dialog==null && !_stagger.Pending);
        Entry("退出 MoreMAA",Close,!HasTasks && !_locked && _dialog==null);
    }
    async Task CloseIdle()
    {
        if(HasTasks||_locked||_dialog!=null||_stagger.Pending)return;
        Restore();
        if(MessageBox.Show(this,"请确认已保存设置。仅请求正常退出 MoreMAA 管理的空闲 MAA，保留游戏和模拟器。","退出空闲副本",MessageBoxButton.OKCancel,MessageBoxImage.Question,MessageBoxResult.Cancel)!=MessageBoxResult.OK)return;
        await Exclusive(async ()=>{
            await _desk.Observe(true);
            if(HasTasks){Say("已经有任务开始，未关闭任何副本。");return;}
            int left=0;
            foreach(var r in _desk.Rows)
            {
                if(!Packages.IsManaged(r.Dir)||r.Active||r.S.Pending)continue;
                var id=Guard.Pid(r.Dir);
                if(id==0)continue;
                try
                {
                    using var p=Process.GetProcessById(id);
                    if(!string.Equals(p.MainModule?.FileName,Path.Combine(r.Dir,"MAA.exe"),StringComparison.OrdinalIgnoreCase))continue;
                    if(!p.CloseMainWindow())left++;
                }
                catch(ArgumentException){}
            }
            Say(left==0?"已请求正常退出空闲副本。":"有副本隐藏在托盘中，请从对应的 MAA 托盘菜单退出。");
        });
    }
    private string _lastHealth="";
    void ReportHealth()
    {
        var report=System.Text.Json.JsonSerializer.Serialize(new{
            version="1.2.1",tray=_icon!=null,clients=_desk.Rows.Count,connected=_desk.Rows.Count(x=>x.Link.Online),
            active=_desk.Rows.Count(x=>x.Active),manual=_desk.Rows.Count(x=>x.Manual),staggerPending=_stagger.Pending
        });
        if(_lastHealth==report)return;
        try
        {
            string file=Path.Combine(_desk.Root,"health.json");
            File.WriteAllText(file+".tmp",report);
            File.Move(file+".tmp",file,true);
            _lastHealth=report;
        }
        catch(IOException){}
        catch(UnauthorizedAccessException){}
    }
    void DisposeTray()
    {
        if(_icon!=null){_icon.Visible=false;_icon.Dispose();_icon=null;}
        _menu?.Dispose();_graphic?.Dispose();
    }
    void Restore()
    {
        ShowInTaskbar=true;
        ShowActivated=true;
        if(!IsVisible)Show();
        if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
        if(_dialog!=null)_dialog.Activate();else Activate();
    }
    void Tray_Click(object sender,RoutedEventArgs e)=>HideToTray();
    void HideToTray()
    {
        if(_icon==null){ShowInTaskbar=true;WindowState=WindowState.Minimized;return;}
        Hide();ShowInTaskbar=false;
    }
    void StopManual(Row r)
    {
        r.StopLocal();
        Say(r.StopSent==default?"未能连接该 MAA，请在对应窗口停止。":"已请求停止 "+r.SlotName+"，正在等 MAA 确认。");
    }
    void StopAll()
    {
        if(_update!=null){_update.Cancel();return;}
        if(_runner.Running)_runner.Stop();
        var manual=_desk.Rows.Where(r=>r.Manual).ToArray();
        foreach(var r in manual)r.StopLocal();
        if(manual.Length!=0)
        {
            int failed=manual.Count(r=>r.StopSent==default);
            Say(failed==0?"已请求停止所有任务，正在等待 MAA 确认。":$"{failed} 个客户端尚未连上，请在对应的 MAA 窗口停止。");
        }
    }

    ToolsWindow? Ask(PageKind kind)
    {
        if(_dialog!=null)return null;
        try
        {
            _historyOpen=kind==PageKind.History;
            _dialog=new ToolsWindow(this,_desk,kind);
            return _dialog.ShowDialog()==true?_dialog:null;
        }
        finally{_dialog=null;_historyOpen=false;}
    }
    void History_Click(object sender,RoutedEventArgs e)=>Ask(PageKind.History);

    async void Sync_Click(object sender,RoutedEventArgs e)
    {
        var choice=Ask(PageKind.Sync);
        if(choice==null)return;
        await Exclusive(async ()=>{
            var source=choice.Origin;
            var target=choice.Target;
            if(choice.Alternate){TaskSync.Cancel(target);_syncProblem.Remove(target.S.Key);Say("已经取消待同步设置。");return;}
            if(choice.Options==0)throw new IOException("请先选择同步项目。");
            foreach(var r in new[]{source,target})
            {
                if(!Packages.IsManaged(r.Dir))
                {
                    Say("正在准备 "+r.SlotName+" 的任务配置…");
                    await _desk.Prepare(r,false,CancellationToken.None);
                }
            }
            TaskSync.Queue(source,target,choice.Options);
            _syncProblem.Remove(target.S.Key);
            if(TaskSync.Apply(target))Say("已将 "+source.SlotName+" 的所选设置同步到 "+target.SlotName+"。原配置已备份。");
            else Say("已保存同步请求。请从托盘退出 "+target.SlotName+" 的 MAA，MoreMAA 会自动应用设置。");
        });
    }
    void ApplyWaiting()
    {
        foreach(var row in _desk.Rows.Where(x=>!x.Active && !_syncProblem.Contains(x.S.Key)))
        try
        {
            if(_stagger.Includes(row) || !TaskSync.Pending(row))continue;
            if(TaskSync.Apply(row)){Say(row.SlotName+" 的设置已同步，原配置已备份。");continue;}
            if(row.ChangeNote==""){row.ChangeNote="待同步 · 退出该 MAA 后生效";row.Changed();}
        }
        catch(Exception ex)
        {
            _syncProblem.Add(row.S.Key);row.ChangeNote="同步暂停 · 请检查或取消待同步";row.Changed();Say(ex.Message);
        }
    }

    async void Install_Click(object sender,RoutedEventArgs e)
    {
        Overlay.Visibility=Visibility.Collapsed;
        await OfferInstaller();
    }
    async Task OfferInstaller()
    {
        if(_locked || HasTasks)return;
        var choice=Ask(PageKind.Install);
        if(choice==null)return;
        await Exclusive(async ()=>{
            string dir=_desk.Options.Source;
            if(choice.Alternate)
            {
                var dlg=new OpenFileDialog{Filter="MAA.exe|MAA.exe",Title="选择官方 MAA.exe",CheckFileExists=true};
                if(dlg.ShowDialog(this)!=true)return;
                dir=Path.GetDirectoryName(dlg.FileName)!;
                if(!Packages.IsSource(dir))throw new IOException("请选择独立的 MAA Windows 完整版，不要选择 MoreMAA 副本。");
            }
            else if(!Packages.IsSource(dir))
            {
                using var token=new CancellationTokenSource();
                _update=token;_installing=true;Paint();
                try
                {
                    dir=await OfficialUpdate.InstallAsync(_desk.Root,new Progress<string>(m=>{if(_installing)Say(m);}),token.Token);
                }
                catch(System.Net.Http.HttpRequestException){throw new IOException("官方网络连接失败，请在「设置 → MAA 安装与检测」重试或选择已有版本。");}
                finally{_installing=false;_update=null;}
            }
            _desk.Options.Source=dir;_desk.Save();UseBrand(dir);
            if(!choice.Alternate || !Packages.Configured(dir))
            {
                if(!Packages.IsRunning(dir))
                {
                    var psi=new ProcessStartInfo(Path.Combine(dir,"MAA.exe")){WorkingDirectory=dir,UseShellExecute=false};
                    psi.ArgumentList.Add("--skip-startup-auto-run");
                    using var p=Process.Start(psi);
                }
                Say("请在原版 MAA 确认日常设置并退出，包括托盘中的原版。然后在 MoreMAA 点「刷新识别」。");
            }
            else await Refresh();
        });
    }
}
