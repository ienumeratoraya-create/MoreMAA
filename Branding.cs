using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MoreMAA;

// Render the icon from the user's local MAA installation. The public distribution
// does not include any MAA artwork. No network lookup or executable loading.
internal static class Branding
{
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]
    static extern int SHDefExtractIcon(string file,int index,uint flags,out IntPtr large,IntPtr small,uint size);
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    public static BitmapSource? Load(string folder)
    {
        if(string.IsNullOrEmpty(folder))return null;
        string path=Path.Combine(folder,"MAA.exe");
        if(!File.Exists(path) || SHDefExtractIcon(path,0,0,out var h,IntPtr.Zero,256)!=0 || h==IntPtr.Zero)return null;
        try
        {
            var image=Imaging.CreateBitmapSourceFromHIcon(h,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();return image;
        }
        finally{DestroyIcon(h);}
    }
    public static BitmapSource Pair(BitmapSource source,int size)
    {
        var group=new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(group,BitmapScalingMode.HighQuality);
        using(var dc=group.RenderOpen())
        {
            var large=Math.Round(size*0.736);
            var small=Math.Round(size*0.49);
            dc.DrawImage(source,new Rect(0,0,large,large));
            dc.DrawImage(source,new Rect(size-small,size-small,small,small));
        }
        var bitmap=new RenderTargetBitmap(size,size,96,96,PixelFormats.Pbgra32);
        bitmap.Render(group);bitmap.Freeze();return bitmap;
    }
    public static byte[] IconBytes(BitmapSource source)
    {
        int[] sizes={16,20,24,32,40,48,64,96,128,256};
        var parts=new List<byte[]>();
        using var output=new MemoryStream();
        using var writer=new BinaryWriter(output);
        writer.Write((ushort)0);writer.Write((ushort)1);writer.Write((ushort)sizes.Length);
        int offset=6+sizes.Length*16;
        foreach(int size in sizes)
        {
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Pair(source,size)));
            using var buffer=new MemoryStream();encoder.Save(buffer);
            var bytes=buffer.ToArray();parts.Add(bytes);
            writer.Write((byte)(size%256));writer.Write((byte)(size%256));
            writer.Write((ushort)0);writer.Write((ushort)1);writer.Write((ushort)32);
            writer.Write(bytes.Length);writer.Write(offset);offset+=bytes.Length;
        }
        foreach(var part in parts)writer.Write(part);
        return output.ToArray();
    }
}

public partial class MainWindow
{
    private string _brandSource="";
    private void Shortcut_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            string file=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),"MoreMAA.lnk");
            var type=Type.GetTypeFromProgID("WScript.Shell")??throw new InvalidOperationException("系统快捷方式组件不可用。");
            dynamic shell=Activator.CreateInstance(type)!;
            dynamic shortcut=shell.CreateShortcut(file);
            string exe=Environment.ProcessPath!;
            if(File.Exists(file) && !string.Equals((string)shortcut.TargetPath,exe,StringComparison.OrdinalIgnoreCase))
                throw new IOException("桌面已有同名快捷方式，未覆盖。");
            shortcut.TargetPath=exe;
            shortcut.Arguments="";
            shortcut.WorkingDirectory=AppContext.BaseDirectory;
            shortcut.Description="MoreMAA · MAA 多开管理器";
            var icon=Path.Combine(_desk.Root,"MoreMAA.ico");
            shortcut.IconLocation=(File.Exists(icon)?icon:exe)+",0";
            shortcut.Save();
            MessageBox.Show(this,"已创建 MoreMAA 桌面快捷方式。","MoreMAA");
        }
        catch(Exception ex){MessageBox.Show(this,ex.Message,"MoreMAA");}
    }
    internal void UseBrand(string folder)
    {
        if(folder==_brandSource || string.IsNullOrWhiteSpace(folder))return;
        try
        {
            var source=Branding.Load(folder);
            if(source==null)return;
            var big=Branding.Pair(source,256);
            BrandImage.Source=big;
            Icon=big;
            var ico=Branding.IconBytes(source);
            using var stream=new MemoryStream(ico);
            using var temp=new System.Drawing.Icon(stream,32,32);
            var replacement=(System.Drawing.Icon)temp.Clone();
            if(_icon!=null)_icon.Icon=replacement;
            var old=_graphic;_graphic=replacement;old?.Dispose();
            _brandSource=folder;
            File.WriteAllBytes(Path.Combine(_desk.Root,"MoreMAA.ico"),ico);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or COMException or InvalidOperationException){ }
    }
}
