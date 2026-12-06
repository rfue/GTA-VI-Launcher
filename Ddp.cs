using System.IO;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed record Ps5(string IP,string Name,string Version,string State)
{
    public override string ToString() => Name+"    "+IP;
}

internal static class Ddp
{
    const int Port=9302;
    const string Version="00030010";
    static readonly byte[] Search=Encoding.ASCII.GetBytes("SRCH * HTTP/1.1\ndevice-discovery-protocol-version:"+Version+"\n");
    static readonly UTF8Encoding Utf8=new(false,true);

    internal static Ps5 Parse(UdpReceiveResult reply)
    {
        if(reply.RemoteEndPoint.Port!=Port || reply.Buffer.Length>8192) return null;
        string[] lines;
        try { lines=Utf8.GetString(reply.Buffer).TrimEnd('\0').Split('\n'); }
        catch(DecoderFallbackException) { return null; }
        var status=lines[0].Trim().Split(' ',StringSplitOptions.RemoveEmptyEntries);
        if(status.Length<2 || status[0]!="HTTP/1.1") return null;
        // The PS5 sends "200 Ok". The reason phrase is not a protocol identifier.
        string state=status[1] switch { "200"=>"Online", "620"=>"Rest mode", _=>null };
        if(state==null) return null;
        var headers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var raw in lines.Skip(1)) {
            var line=raw.TrimEnd('\r');
            if(line.Length==0) break;
            int i=line.IndexOf(':');
            if(i<1 || line.Any(char.IsControl) || !headers.TryAdd(line[..i].Trim(),line[(i+1)..].Trim())) return null;
        }
        string Field(string key)=>headers.TryGetValue(key,out var v) && v.Length>0 ? v : "Unavailable";
        if(Field("host-type")!="PS5" || Field("device-discovery-protocol-version")!=Version) return null;
        return new(reply.RemoteEndPoint.Address.ToString(),Field("host-name"),Field("system-version"),state);
    }

    // Limit probes and replies to unicast peers on the same local network.
    internal static bool LocalRange(IPAddress address)
    {
        var b=address.GetAddressBytes();
        if(b.Length==16) return (b[0]&0xfe)==0xfc || (address.IsIPv6LinkLocal && address.ScopeId!=0);
        return b[0]==10 || (b[0]==172 && b[1]>=16 && b[1]<=31) ||
            (b[0]==192 && b[1]==168) || (b[0]==169 && b[1]==254);
    }
    static bool OnLink(UnicastIPAddressInformation nic,IPAddress peer)
    {
        if(!LocalRange(peer) || peer.AddressFamily!=nic.Address.AddressFamily ||
           peer.Equals(nic.Address) || nic.PrefixLength==0) return false;
        if(peer.IsIPv6LinkLocal && peer.ScopeId!=nic.Address.ScopeId) return false;
        var source=nic.Address.GetAddressBytes();
        var dest=peer.GetAddressBytes();
        for(int i=0,bits=nic.PrefixLength;bits>0;i++,bits-=8) {
            int mask=0xff << Math.Max(0,8-bits);
            if((source[i] & mask)!=(dest[i] & mask)) return false;
        }
        return true;
    }

    internal static readonly string LogPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"KryoLauncher","network-events.log");
    static readonly object gate=new();
    internal static void Log(string line)
    {
        lock(gate) try {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
            if(File.Exists(LogPath) && new FileInfo(LogPath).Length>524288)
                File.Move(LogPath,LogPath+".old",true);
            File.AppendAllText(LogPath,$"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {line}{Environment.NewLine}");
        } catch(IOException) {} catch(UnauthorizedAccessException) {}
    }

    static async Task Probe(UnicastIPAddressInformation nic,IPAddress destination,IPAddress target,
        Action<Ps5> report,CancellationToken token)
    {
        var local=nic.Address;
        string tag=local.AddressFamily==AddressFamily.InterNetwork ? "IPv4" : "IPv6";
        try {
            using var udp=new UdpClient(new IPEndPoint(local,0));
            if(target==null) udp.EnableBroadcast=true;

            Log($"{tag} bound; listening on sending socket");
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var ct=deadline.Token;
            async Task Send()
            {
                for(int attempt=1;attempt<=3;attempt++) {
                    if(attempt>1) await Task.Delay(1600,ct);
                    var endpoint=new IPEndPoint(attempt==2 && target==null ? IPAddress.Broadcast : destination,Port);
                    try {
                        await udp.SendAsync(Search,endpoint,ct);
                        Log($"{tag} TX {attempt}/3 UDP 9302 SRCH * HTTP/1.1 device-discovery-protocol-version:{Version}");
                    } catch(SocketException e) { Log($"{tag} TX {e.SocketErrorCode}"); }
                }
            }
            var sender=Send();
            int count=0;
            try {
                while(!ct.IsCancellationRequested) {
                    UdpReceiveResult reply;
                    try { reply=await udp.ReceiveAsync(ct); }
                    catch(SocketException ex) when(ex.SocketErrorCode==SocketError.ConnectionReset) {
                        Log($"{tag} RX {ex.SocketErrorCode}"); continue;
                    }
                    var from=reply.RemoteEndPoint;
                    string prefix=$"{tag} RX ({reply.Buffer.Length} bytes)";
                    if(!OnLink(nic,from.Address) || (target!=null && !target.Equals(from.Address))) { Log(prefix+" ignored: wrong address"); continue; }
                    var device=Parse(reply);
                    if(device==null) {
                        Log(prefix+" ignored: invalid DDP response");
                        continue;
                    }
                    Log($"{prefix} PS5 {device.State}");
                    count++;
                    report(device);
                    if(target!=null) break;
                }
            } catch(OperationCanceledException) when(ct.IsCancellationRequested) {}
            finally {
                deadline.Cancel();
                try { await sender; } catch(OperationCanceledException) {}
                if(!token.IsCancellationRequested && count==0) Log($"{tag} no valid reply within 5 s");
            }
        } catch(SocketException e) { Log($"{tag} socket error {e.SocketErrorCode}"); }
    }

    internal static async Task<string> Scan(IPAddress target,Action<Ps5> report,CancellationToken token)
    {
        Log(target==null ? "Local discovery UDP 9302" : "Manual discovery UDP 9302");
        var jobs=new List<Task>();
        foreach(var adapter in NetworkInterface.GetAllNetworkInterfaces()) {
            if(adapter.OperationalStatus!=OperationalStatus.Up ||
               adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            try {
                foreach(var a in adapter.GetIPProperties().UnicastAddresses) {
                    if(!LocalRange(a.Address) || a.PrefixLength==0) continue;
                    if(target!=null) {
                        if(OnLink(a,target)) jobs.Add(Probe(a,target,target,report,token));
                    } else if(a.Address.AddressFamily==AddressFamily.InterNetwork) {
                        var ip=a.Address.GetAddressBytes();
                        var mask=a.IPv4Mask.GetAddressBytes();
                        var broadcast=new IPAddress(ip.Select((b,i)=>(byte)(b | ~mask[i])).ToArray());
                        jobs.Add(Probe(a,a.PrefixLength<31 && LocalRange(broadcast) ? broadcast : IPAddress.Broadcast,null,report,token));
                    }
                }
            } catch(NetworkInformationException e) { Log($"Adapter error {e.ErrorCode}"); }
        }
        await Task.WhenAll(jobs);
        token.ThrowIfCancellationRequested();
        if(jobs.Count==0) return target==null ? "No active local IPv4 network." : "Enter an address on a directly connected local network.";
        return "No PS5 response. Check firewall and diagnostic log.";
    }
}
