using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MoreMAA;

internal interface IStaggerHost
{
    // A negative PID means we cannot verify the owner or an update is in progress.
    int ProcessId(Row row);
    bool Connected(Row row);
    bool RequestExit(Row row,int pid);
    void Reopen(Row row);
}

internal sealed class StaggerHost : IStaggerHost
{
    public int ProcessId(Row row)
    {
        if(Packages.Updating(row.Dir))return -1;
        int id=Guard.Pid(row.Dir);
        return id==0 && Packages.IsRunning(row.Dir)?-1:id;
    }

    public bool Connected(Row row)=>row.Link.Online;

    public void Reopen(Row row)
    {
        if(!Packages.IsManaged(row.Dir) || Packages.IsRunning(row.Dir))
            throw new IOException("副本正在更新或已被打开。");
        row.Link.ResetPoll();
        Desk.Open(row,false);
    }

    private delegate bool EnumWindow(IntPtr hwnd,IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindow callback,IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd,uint what);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,StringBuilder str,int length);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd,StringBuilder str,int length);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool PostMessage(IntPtr hwnd,uint message,IntPtr w,IntPtr l);

    // A tray WPF main window can have a hidden owner. In that case
    // require the managed title prefix, never address a dialog or utility.
    public bool RequestExit(Row row,int pid)
    {
        if(pid<=0||row.Active||row.S.Pending||row.Link.Active||!Connected(row)||
           !Packages.IsManaged(row.Dir)||ProcessId(row)!=pid)return false;
        try
        {
            using var process=Process.GetProcessById(pid);
            if(!string.Equals(process.MainModule?.FileName,Path.Combine(row.Dir,"MAA.exe"),StringComparison.OrdinalIgnoreCase))return false;
            var candidates=new List<IntPtr>();
            EnumWindows((hwnd,_)=>{
                GetWindowThreadProcessId(hwnd,out var owner);
                if(owner!=pid || !IsWindowEnabled(hwnd))return true;
                var name=new StringBuilder(256);
                GetClassName(hwnd,name,name.Capacity);
                if(!name.ToString().StartsWith("HwndWrapper[",StringComparison.Ordinal))return true;
                var title=new StringBuilder(512);
                GetWindowText(hwnd,title,title.Capacity);
                var text=title.ToString();
                var parent=GetWindow(hwnd,4);
                if(parent!=IntPtr.Zero)
                {
                    GetWindowThreadProcessId(parent,out uint parentPid);
                    if(parentPid!=pid || !text.Contains("MoreMAA · MuMu "+row.S.Index+" · ",StringComparison.Ordinal))return true;
                }
                if(text.Contains("MAA",StringComparison.OrdinalIgnoreCase)) candidates.Add(hwnd);
                return true;
            },IntPtr.Zero);
            if(candidates.Count!=1 || process.HasExited || row.Active || !IsWindowEnabled(candidates[0]))return false;
            GetWindowThreadProcessId(candidates[0],out var check);
            // WM_CLOSE lets MAA save, cancel or display its own confirmation.
            return check==pid && PostMessage(candidates[0],0x10,IntPtr.Zero,IntPtr.Zero);
        }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }
}
