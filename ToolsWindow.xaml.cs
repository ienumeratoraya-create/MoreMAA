using System.Windows;
using System.Windows.Controls;

namespace MoreMAA;
internal enum PageKind { Install, Sync, History }
public partial class ToolsWindow : Window
{
    private readonly Desk _desk;
    internal Row Origin=>(Row)From.SelectedItem;
    internal Row Target=>(Row)To.SelectedItem;
    internal Parts Options=>Fields.Children.OfType<CheckBox>().Where(c=>c.IsChecked==true)
        .Aggregate((Parts)0,(p,c)=>p|Enum.Parse<Parts>((string)c.Tag));
    internal bool Alternate {get;private set;}
    internal ToolsWindow(MainWindow owner,Desk desk,PageKind kind,bool preview=false)
    {
        InitializeComponent();
        if(!preview)Owner=owner;
        _desk=desk;
        Resources=owner.Resources;
        Accept.Click+=(_,_)=>DialogResult=true;
        Extra.Click+=(_,_)=>{Alternate=true; DialogResult=true;};
        if(kind==PageKind.Install)
        {
            bool has=Packages.IsSource(desk.Options.Source);
            Heading.Text=has?"已经找到 MAA":"未检测到 MAA";
            Intro.Text=has?"可以打开原版窗口完成首次设置，也可以改用另一份 MAA。":"MoreMAA 需要调用原版 MAA 执行游戏任务。你可以下载官方版，或选择现有程序。";
            InstallPane.Visibility=Visibility.Visible;
            InstallText.Text=has?$"已识别版本 {Packages.VersionOf(desk.Options.Source)}。设置好日常后请从托盘退出原版，再在 MoreMAA 中刷新。":
                "确认后从 MAA 官方发布仓库下载完整包，安装到独立目录。首次打开后请自行选择日常任务并退出原版。";
            Folder.Text=has?desk.Options.Source:Path.Combine(desk.Root,"MAA");
            Extra.Content="选择已有 MAA.exe";Extra.Visibility=Visibility.Visible;
            Accept.Content=has?"打开原版 MAA":"下载并安装";Cancel.Content="稍后";
        }
        else if(kind==PageKind.Sync)
        {
            Heading.Text="同步任务设置";Intro.Text="先在来源 MAA 里保存所需设置，再选择要同步的客户端和任务。";
            SyncPane.Visibility=Visibility.Visible;
            Accept.Content="同步所选设置";
            var rows=desk.Rows.ToArray(); From.ItemsSource=rows;To.ItemsSource=rows;
            From.SelectedIndex=0;To.SelectedIndex=1;
            From.SelectionChanged+=(_,_)=>{
                if(From.SelectedIndex==To.SelectedIndex)To.SelectedIndex=Array.FindIndex(rows,x=>x!=Origin);
                UpdateNote();
            };
            To.SelectionChanged+=(_,_)=>UpdateNote();
            UpdateNote();
        }
        else
        {
            Width=800;
            Heading.Text="运行记录"; Intro.Text="按本机时间显示最近 500 次运行。✓ 完成　× 出错　– 中断。记录来自 MAA 任务日志。";
            Accept.Content="返回"; Cancel.Visibility=Visibility.Collapsed;
            HistoryPane.Visibility=Visibility.Visible;
            Filter.ItemsSource=new[]{"全部客户端"}.Concat(desk.Rows.Select(x=>x.SlotName)).ToArray();
            Filter.SelectedIndex=0;
            Filter.SelectionChanged+=(_,_)=>RefreshRuns(); Today.Click+=(_,_)=>RefreshRuns();
            RefreshRuns();
        }
        Title="MoreMAA · "+Heading.Text;
    }
    internal void RefreshRuns()
    {
        string key=Filter.SelectedIndex<=0?"":_desk.Rows[Filter.SelectedIndex-1].S.Key;
        var items=_desk.Book.Recent.Where(x=>(key==""||x.Slot==key) && (Today.IsChecked!=true || x.End.Date==DateTime.Today))
            .Select(x=>new{Item=x,Label=_desk.Rows.FirstOrDefault(y=>y.S.Key==x.Slot)?.SlotName??"历史客户端",
                Line=$"{x.Start:MM-dd HH:mm} – {x.End:HH:mm}    ·    {x.Elapsed}    ·    {x.Count}    ·    {x.Source}"}).ToArray();
        Totals.Text=$"{items.Length} 次运行     {items.Count(x=>x.Item.Status=="已完成")} 次完成     {items.Count(x=>x.Item.Status=="有失败")} 次有失败";
        Records.ItemsSource=items;Empty.Visibility=items.Length==0?Visibility.Visible:Visibility.Collapsed;
    }
    void UpdateNote()
    {
        if(From.SelectedIndex<0 || To.SelectedIndex<0)return;
        var exists=TaskSync.Pending(Target);
        Extra.Visibility=exists?Visibility.Visible:Visibility.Collapsed;
        Extra.Content="取消待同步";
        Accept.IsEnabled=!exists && Target!=Origin;
        SyncNote.Text=exists?"此客户端已有待同步设置，退出目标 MAA 后自动应用。":
            Target==Origin?"请选择不同的来源和目标。":Packages.IsRunning(Target.Dir)?
            "目标 MAA 仍在运行。点击同步会保存快照，退出目标 MAA 后再应用。":
            "同步将更新目标的当前配置。关闭的客户端无需启动。";
    }
    void All_Click(object sender,RoutedEventArgs e)
    {
        var list=Fields.Children.OfType<CheckBox>().ToArray();
        var flag=list.Any(x=>x.IsChecked!=true);
        foreach(var c in list)c.IsChecked=flag;
    }
}
