using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

public partial class Kryo
{
    readonly DispatcherTimer poll=new(){Interval=TimeSpan.FromSeconds(5)};
    CancellationTokenSource scan;
    IPAddress manual;
    string selected;
    string preferred;
    bool updating;

    void OpenDiscovery()
    {
        ShowOnly(Discovery);
        poll.Tick+=RefreshNow;

        RenderDevice();
        ScanNow();
    }
    void StopDiscovery()
    {
        poll.Stop();
        EndPairing();
        manual=null;
        Address.Clear();
        PairName.Text="";
        PairName.ToolTip=null;
        PairDetail.Text="";
        poll.Tick-=RefreshNow;
        scan?.Cancel();
        scan=null;
        selected=null;
        preferred=null;
        Consoles.ItemsSource=null;
        Scanning.IsIndeterminate=false;
    }
    void AddressKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter) { e.Handled=true; SearchNow(sender,e); }
    }
    static bool ValidAddress(string input,out IPAddress ip)
    {
        if(!IPAddress.TryParse(input,out ip) || IPAddress.IsLoopback(ip) || !Ddp.LocalRange(ip)) return false;
        if(ip.AddressFamily==AddressFamily.InterNetwork)
            return ip.ToString()==input && ip.GetAddressBytes()[0] is >0 and <224;
        return !ip.IsIPv6Multicast && !ip.IsIPv4MappedToIPv6 && !ip.Equals(IPAddress.IPv6Any)
            && (!ip.IsIPv6LinkLocal || ip.ScopeId!=0);
    }
    void SearchNow(object sender,RoutedEventArgs e)
    {
        string input=Address.Text.Trim();
        if(input.Length==0) manual=null;
        else if(ValidAddress(input,out var ip)) manual=ip;
        else { Feedback.Text="Enter a local IPv4 or IPv6 address, or leave blank for automatic search."; return; }
        ScanNow(true);
    }
    void RefreshNow(object sender,EventArgs e)
    {
        if(sender==poll) ScanNow(); else SearchNow(sender,null);
    }
    void PickDevice(object sender,SelectionChangedEventArgs e)
    {
        if(updating) return;
        selected=null;
        preferred=(Consoles.SelectedItem as Ps5)?.IP;
        RenderDevice();
    }
    void RenderDevice()
    {
        var device=Consoles.SelectedItem as Ps5;
        Details.Text="Local IP   "+(device?.IP ?? "Unavailable");
        Power.Text=device?.State ?? "Unavailable";
        Metadata.Text="System software   "+(device?.Version ?? "Unavailable");
        Metadata.ToolTip=Metadata.Text;
        Connect.IsEnabled=device?.State=="Online";
        if(!Connect.IsEnabled || selected!=device?.IP) selected=null;
        PairButton.Visibility=selected==null ? Visibility.Collapsed : Visibility.Visible;
        Connect.Visibility=selected==null ? Visibility.Visible : Visibility.Collapsed;
        Auth.Text=selected==null ? "Discovery only · Not authenticated" : "Device selected · Not authenticated";
    }
    void SelectConsole(object sender,RoutedEventArgs e)
    {
        if(Consoles.SelectedItem is Ps5 {State:"Online"} device) {
            preferred=selected=device.IP;
            RenderDevice();
        }
    }
    void OpenLog(object sender,RoutedEventArgs e)
    {
        try {
            Ddp.Log("Diagnostic log opened");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Ddp.LogPath){UseShellExecute=true});
        } catch(Exception) { Feedback.Text="Cannot open the local diagnostic log."; }
    }

    async void ScanNow(bool explicitSearch=false)
    {
        poll.Stop();
        scan?.Cancel();
        using var current=new CancellationTokenSource();
        scan=current;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        var target=manual;
        if(explicitSearch) { preferred=target?.ToString(); selected=null; }
        var keep=selected;
        updating=true;
        Consoles.ItemsSource=null;
        updating=false;
        RenderDevice();
        Scanning.Visibility=Visibility.Visible;
        Scanning.IsIndeterminate=true;
        Feedback.Text="Searching "+(target?.ToString() ?? "local networks")+"…";
        var results=new System.Collections.ObjectModel.ObservableCollection<Ps5>();
        Consoles.ItemsSource=results;
        void Receive(Ps5 device)
        {
            if(scan!=current) return;
            var old=results.FirstOrDefault(d=>d.IP==device.IP);
            if(old==device) return;
            updating=true;
            var previous=(Consoles.SelectedItem as Ps5)?.IP;
            if(old!=null) results[results.IndexOf(old)]=device;
            else results.Add(device);
            Consoles.SelectedItem=results.FirstOrDefault(d=>d.IP==preferred)
                ?? results.FirstOrDefault(d=>d.IP==previous) ?? results[0];
            updating=false;
            selected=selected ?? keep;
            RenderDevice();
            Scanning.IsIndeterminate=false;
            Scanning.Visibility=Visibility.Hidden;
            Feedback.Text="Checking every 5 seconds · Connect selects the console only.";
            Feedback.ToolTip=Feedback.Text;
        }
        string message;
        try {
            message=await Task.Run(()=>Ddp.Scan(target,d=>Dispatcher.Invoke(()=>Receive(d)),current.Token),current.Token);
        } catch(OperationCanceledException) { return; }
          catch(Exception ex) { Ddp.Log("Discovery error: "+ex.GetType().Name); message="Discovery failed. Check the diagnostic log."; }
        if(scan!=current) return;
        scan=null;
        Scanning.IsIndeterminate=false;
        Scanning.Visibility=Visibility.Hidden;
        if(results.Count==0) {
            Feedback.Text=message;
            Feedback.ToolTip=message;
        }
        poll.Interval=TimeSpan.FromMilliseconds(Math.Max(100,5000-clock.Elapsed.TotalMilliseconds));
        poll.Start();
    }
}


