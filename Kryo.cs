using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

public sealed record Config(string Game="", string Engine="", string Resolution="Native", string FPS="Auto");
public interface IPs5Transfer
{
    Task CopyAsync(string destination, IProgress<double> percent, CancellationToken token);
}

public partial class Kryo : Window
{
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"KryoLauncher");
    static readonly string FileName = Path.Combine(Folder,"settings.json");
    Config cfg = new();
    readonly IPs5Transfer provider;
    CancellationTokenSource active;

    [STAThread]
    public static void Main(string[] args)
    {
        var app=new Application();
        var window=new Kryo();
        if(args is ["--reload",var page,var bounds,var mode,..]) {
            if(bounds.Length>0) try {
                var r=Rect.Parse(bounds);
                if(r.Width>=window.MinWidth && r.Height>=window.MinHeight &&
                   new Rect(SystemParameters.VirtualScreenLeft,SystemParameters.VirtualScreenTop,
                       SystemParameters.VirtualScreenWidth,SystemParameters.VirtualScreenHeight).IntersectsWith(r)) {
                    window.WindowStartupLocation=WindowStartupLocation.Manual;
                    window.Left=r.Left; window.Top=r.Top; window.Width=r.Width; window.Height=r.Height;
                }
            } catch(FormatException) {}
            if(mode=="Maximized") window.WindowState=WindowState.Maximized;
            window.Loaded+=(_,_)=>{
                if(page=="settings") window.Settings(null,null);
                if(page=="discovery") {
                    window.OpenDiscovery();
                }
            };
        }
        if(args is ["--reload",_,_,_,var ready] && ready.StartsWith("KryoReady-")) {
            window.ContentRendered+=(_,_)=>{
                if(EventWaitHandle.TryOpenExisting(ready,out var signal)) { using(signal) signal.Set(); }
            };
        }
        app.Run(window);
    }

    public Kryo(IPs5Transfer transfer = null)
    {
        provider = transfer;
        InitializeComponent();
        VersionLabel.Text="V"+Releases.Installed;
        Closed += (_,_) => StopDiscovery();
        Resolution.ItemsSource = new[]{"Native","1280x720","1600x900","1920x1080","2560x1440","3840x2160"};
        FPS.ItemsSource = new[]{"Auto","30","60","90","120","144","165","240","Unlimited"};
        try { if(File.Exists(FileName)) cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(FileName)) ?? new(); }
        catch(Exception ex) { Notice("Cannot read settings. " + ex.Message); }
        StateChanged += (_,_) => {
            bool full = WindowState == WindowState.Maximized;
            Max.ToolTip = full ? "Restore" : "Maximize";
            Square.Data = Geometry.Parse(full ? "M1,4 H11 V14 H1 Z M4,1 H14 V11" : "M1,1 H14 V14 H1 Z");
        };
        Closing += (_,e) => { if(active != null) { e.Cancel = true; active.Cancel(); } };
    }
    void Minimize(object s,RoutedEventArgs e) => WindowState=WindowState.Minimized;
    void Toggle(object s,RoutedEventArgs e) => WindowState=WindowState==WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void Quit(object s,RoutedEventArgs e) => Close();
    void Drag(object s,MouseButtonEventArgs e)
    {
        if(e.ClickCount==2) Toggle(s,e);
        else if(e.LeftButton==MouseButtonState.Pressed && WindowState==WindowState.Normal) DragMove();
    }
    void KeyPress(object s,KeyEventArgs e)
    {
        if(e.Key==Key.X && Keyboard.Modifiers==ModifierKeys.Control) {
            e.Handled=true;
            if(!e.IsRepeat) Reload();
            return;
        }
        if(e.Key==Key.Escape && !Resolution.IsDropDownOpen && !FPS.IsDropDownOpen) Back(s,e);
    }
    void ShowOnly(FrameworkElement page)
    {
        if(page!=Discovery) StopDiscovery();
        foreach(var p in new[]{Home,Prefs,Status,Discovery}) p.Visibility=p==page ? Visibility.Visible : Visibility.Collapsed;
    }
    void Back(object s,RoutedEventArgs e)
    {
        if(PairPanel.IsVisible) { PairBack(s,e); return; }
        if(active!=null) active.Cancel();
        else ShowOnly(Home);
    }
    void Notice(string message,bool progress=false)
    {
        Info.Text=message;
        Bar.Visibility=progress ? Visibility.Visible : Visibility.Collapsed;
        Bar.Value=0;
        Return.Content=active==null ? "Back" : "Cancel";
        ShowOnly(Status);
    }
    static void SetPath(TextBlock box,string path,string hint)
    {
        box.Tag=box.ToolTip=path ?? "";
        box.Text=string.IsNullOrEmpty(path) ? hint : path;
    }
    void Settings(object s,RoutedEventArgs e)
    {
        SetPath(Game,cfg.Game,"Select a folder");
        SetPath(Engine,cfg.Engine,"Select an executable");
        Resolution.SelectedItem=cfg.Resolution;
        FPS.SelectedItem=cfg.FPS;
        ShowOnly(Prefs);
    }
    string PickFolder() {
        var dlg=new OpenFolderDialog {Title="Choose game directory", InitialDirectory=Directory.Exists(cfg.Game)?cfg.Game:""};
        return dlg.ShowDialog(this)==true ? dlg.FolderName : null;
    }
    void ChooseGame(object s,RoutedEventArgs e)
    {
        if(PickFolder() is string path) SetPath(Game,path,"");
    }
    void ChooseEngine(object s,RoutedEventArgs e)
    {
        var dlg=new OpenFileDialog {Title="Choose compatibility engine executable", Filter="Applications (*.exe)|*.exe"};
        if(dlg.ShowDialog(this)==true) SetPath(Engine,dlg.FileName,"");
    }
    bool Store(Config next)
    {
        try {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FileName+".tmp",JsonSerializer.Serialize(next));
            File.Move(FileName+".tmp",FileName,true);
            cfg=next;
            return true;
        } catch(Exception ex) { Notice("Cannot save settings. "+ex.Message); return false; }
    }
    void Save(object s,RoutedEventArgs e)
    {
        if(Store(new((string)Game.Tag,(string)Engine.Tag,Resolution.SelectedItem as string ?? "Native",FPS.SelectedItem as string ?? "Auto"))) ShowOnly(Home);
    }
    void Launch(object s,RoutedEventArgs e)
    {
        if(!Directory.Exists(cfg.Game) || !File.Exists(cfg.Engine)) { Settings(s,e); return; }
        try {
            if(!string.Equals(Path.GetExtension(cfg.Engine),".exe",StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.GetFullPath(cfg.Engine),Environment.ProcessPath,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Select a different engine executable.");
            var start=new ProcessStartInfo(cfg.Engine) {WorkingDirectory=Path.GetDirectoryName(cfg.Engine),UseShellExecute=false};
            start.ArgumentList.Add(cfg.Game);
            start.Environment["KRYO_GAME_DIRECTORY"]=cfg.Game;
            start.Environment["KRYO_RESOLUTION"]=cfg.Resolution;
            start.Environment["KRYO_FPS"]=cfg.FPS;
            using var process=Process.Start(start);
            if(process==null) Notice("The engine did not start.");
        } catch(Exception ex) { Notice("Cannot start the engine. "+ex.Message); }
    }
    async void RunCopy(string title,Func<IProgress<double>,CancellationToken,Task<string>> copy)
    {
        using var token=new CancellationTokenSource();
        active=token;
        Notice(title,true);
        var progress=new Progress<double>(value=>{
            if(active!=token) return;
            Bar.Value=Math.Clamp(value,0,100);
            Info.Text=title+"   "+(int)Bar.Value+"%";
        });
        try { Info.Text=await copy(progress,token.Token); Bar.Value=100; }
        catch(OperationCanceledException) { Info.Text="Canceled. Completed files were kept."; }
        catch(Exception ex) { Info.Text="Stopped. "+ex.Message; }
        finally { active=null; Return.Content="Back"; }
    }
    void Transfer(object s,RoutedEventArgs e)
    {
        if(provider==null) { OpenDiscovery(); return; }
        if(!Directory.Exists(cfg.Game)) { Settings(s,e); return; }
        RunCopy("PS5 Data Transfer",async (p,t)=>{ await provider.CopyAsync(cfg.Game,p,t); return "Transfer complete."; });
    }
    void Import(object s,RoutedEventArgs e)
    {
        if(!Directory.Exists(cfg.Game) && (PickFolder() is not string path || !Store(cfg with {Game=path}))) return;
        var dlg=new OpenFileDialog {Title="Import files into "+cfg.Game,Multiselect=true,Filter="Game files (*.*)|*.*"};
        if(dlg.ShowDialog(this)!=true) return;
        var files=dlg.FileNames;
        RunCopy("Importing game files",(p,t)=>Task.Run(()=>CopyFiles(files,cfg.Game,p,t),t));
    }
    static string CopyFiles(string[] files,string dest,IProgress<double> progress,CancellationToken token)
    {
        var items=files.Select(f=>new FileInfo(f)).ToArray();
        double total=items.Sum(f=>(double)f.Length+1), done=0;
        int copied=0;
        var buffer=new byte[1024*1024];
        var watch=Stopwatch.StartNew();
        foreach(var file in items) {
            token.ThrowIfCancellationRequested();
            var target=Path.Combine(dest,file.Name);
            if(File.Exists(target)) { done+=file.Length+1; continue; }
            var temp=Path.Combine(dest,Guid.NewGuid()+".partial");
            try {
                using(var input=file.OpenRead())
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                    int n;
                    while((n=input.Read(buffer))!=0) {
                        token.ThrowIfCancellationRequested();
                        output.Write(buffer,0,n);
                        done+=n;
                        if(watch.ElapsedMilliseconds>=80) { progress.Report(100*done/total); watch.Restart(); }
                    }
                }
                File.Move(temp,target);
                copied++;
                done++;
            } finally { if(File.Exists(temp)) File.Delete(temp); }
        }
        return $"Imported {copied} of {files.Length} files."+(copied==files.Length ? "" : " Existing files were skipped.");
    }
}





