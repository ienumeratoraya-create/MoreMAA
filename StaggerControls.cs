using System.Windows;
using System.Windows.Controls;

namespace MoreMAA;

public partial class MainWindow
{
    private readonly Stagger _stagger;
    private Row[][] _pairs=Array.Empty<Row[]>();
    private bool _bindingPairs;
    private bool _queuingOrder;
    private Row[]? SelectedPair=>PairMenu.SelectedIndex>=0 && PairMenu.SelectedIndex<_pairs.Length ?
        _pairs[PairMenu.SelectedIndex] : null;

    private void BindPairs()
    {
        var old=SelectedPair?.FirstOrDefault()?.S.Key;
        _pairs=Stagger.Pairs(_desk.Rows);
        _bindingPairs=true;
        try
        {
            PairMenu.ItemsSource=_pairs.Select(x=>$"MuMu {x[0].S.Index}").ToArray();
            int pos=Array.FindIndex(_pairs,x=>_stagger.Pending?_stagger.Includes(x[0]):x[0].S.Key==old);
            PairMenu.SelectedIndex=_pairs.Length==0?-1:Math.Max(pos,0);
        }
        finally{_bindingPairs=false;}
    }

    private void PairChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!_bindingPairs)PaintOrder();
    }

    private void PaintOrder()
    {
        var pair=SelectedPair;
        bool pending=_stagger.Pending;
        StaggerBar.Visibility=pair!=null||pending?Visibility.Visible:Visibility.Collapsed;
        if(pair==null && !pending)return;
        bool multi=_pairs.Length>1;
        PairMenu.Visibility=multi?Visibility.Visible:Visibility.Collapsed;
        PairMenu.IsEnabled=!pending && !_queuingOrder;
        bool backed=pair!=null && _stagger.HasBackup(pair);
        PairLabel.Text=multi?"":pair==null?"等待原绑定":$"MuMu {pair[0].S.Index}   ·   官服 + B 服";
        OrderButton.Visibility=RestoreOrderButton.Visibility=pending?Visibility.Collapsed:Visibility.Visible;
        CancelOrderButton.Visibility=_stagger.CanCancel?Visibility.Visible:Visibility.Collapsed;
        CancelOrderButton.IsEnabled=!_locked && !_queuingOrder;
        OrderButton.IsEnabled=_ready && !_locked && !_queuingOrder && pair!=null && !pending;
        RestoreOrderButton.IsEnabled=OrderButton.IsEnabled && backed;
        OrderButton.Content=backed?"重新错峰":"智能错峰";
        OrderNote.Text=pending?_stagger.Status:backed?
            "已备份原顺序。手动调整会一直保留，点「重新错峰」才会再排一次。":
            "官服先换班，B 服先作战。两服先领奖，再更新数据。空闲后会重启已打开的 MAA。";
    }

    private async void Order_Click(object sender,RoutedEventArgs e)=>await QueueOrder(false);
    private async void RestoreOrder_Click(object sender,RoutedEventArgs e)=>await QueueOrder(true);

    private async Task QueueOrder(bool restore)
    {
        var pair=SelectedPair;
        if(!_ready||pair==null||_locked||_queuingOrder||_stagger.Pending||_dialog!=null)return;
        _queuingOrder=true;
        try
        {
            PaintOrder();
            // Only initialize missing instances. An existing live or idle profile
            // must never be rewritten by the normal first-run configuration path.
            var missing=pair.Where(r=>!Packages.IsManaged(r.Dir)).ToArray();
            if(missing.Length>0)
            {
                if(restore||HasTasks||_starting)throw new IOException("请先在两端「调整任务」中确认配置。");
                _locked=true;Paint();
                try
                {
                    foreach(var r in missing)
                    {
                        Say("正在为 "+r.SlotName+" 准备独立的 MAA 配置…");
                        await _desk.Prepare(r,false,CancellationToken.None);
                    }
                }
                finally{_locked=false;}
            }
            _stagger.RequestChange(pair,restore);
            if(!_starting && !_runner.Running && !_observing)
            {
                await _desk.Observe(true);
                if(!_locked && !_starting)AdvanceOrder();
            }
            Say(_stagger.Status);
        }
        catch(Exception ex){Say("错峰提示："+ex.Message);}
        finally{_queuingOrder=false;Paint();}
    }

    private void CancelOrder_Click(object sender,RoutedEventArgs e)
    {
        if(_locked||_queuingOrder||!_stagger.CanCancel)return;
        try{_stagger.Cancel(_desk.Rows);Say(_stagger.Status);}
        catch(Exception ex){Say(ex.Message);}
        Paint();
    }

    private void AdvanceOrder()
    {
        if(!_stagger.Pending)return;
        string before=_stagger.Status;
        _stagger.Advance(_desk.Rows,DateTime.UtcNow);
        if(before==_stagger.Status && _stagger.Pending)return;
        if(!_stagger.Pending || !HasTasks)Say(_stagger.Status);
        Paint();
    }
}
