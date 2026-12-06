using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

public partial class Kryo
{
    static readonly string EndpointId="02"+Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
    CancellationTokenSource pairing;
    void EndPairing()
    {
        if(pairing!=null) Ddp.Log("Pair canceled by user or window close.");
        pairing?.Cancel();
        pairing=null;
        PairPanel.Visibility=Visibility.Collapsed;
        BrowserPanel.Visibility=Visibility.Visible;
    }
    void PairBack(object sender,RoutedEventArgs e)
    {
        EndPairing();
        ScanNow();
    }
    async void StartPairing(object sender,RoutedEventArgs e)
    {
        if(pairing!=null || Consoles.SelectedItem is not Ps5 {State:"Online"} device || selected!=device.IP) return;
        preferred=device.IP;
        poll.Stop();
        scan?.Cancel();
        scan=null;
        BrowserPanel.Visibility=Visibility.Collapsed;
        PairPanel.Visibility=Visibility.Visible;
        PairName.Text=device.Name+"   ·   "+device.IP;
        PairName.ToolTip=PairName.Text;
        using var session=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        pairing=session;
        string last="Console discovered via DDP";
        void Update(string title,string detail)
        {
            if(pairing!=session) return;
            if(title!="Pairing failed" && title!="Waiting for PS5")
                last=title switch {
                    "Connection request received"=>"TCP connection established",
                    "Handshake in progress"=>"Handshake challenge sent",
                    _=>title
                };
            PairState.Text=title;
            PairLast.Text="Last confirmed · "+last+"   |   Pairing unverified";
            PairDetail.Text=detail;
            Ddp.Log($"Pair {title}. Last confirmed: {last}.");
        }
        try { await Listen(device,Update,session.Token); }
        catch(Exception ex) {
            Ddp.Log("Pair stopped: "+(ex is SocketException s ? s.SocketErrorCode.ToString() :
                ex.InnerException is SocketException inner ? inner.SocketErrorCode.ToString() : ex.GetType().Name));
            Update("Pairing failed",ex.Message);
        }
        finally { if(pairing==session) pairing=null; }
    }
    static async Task Listen(Ps5 console,Action<string,string> stage,CancellationToken cancel)
    {
        IPAddress peer=IPAddress.Parse(console.IP);
        bool v6=peer.AddressFamily==AddressFamily.InterNetworkV6;
        const string tag="Pair";
        void Log(string line)=>Ddp.Log(tag+" "+line);
        bool contact=false, answered=false, connected=false;
        string operation="selecting local route";
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var ct=limit.Token;
        using var udp=new UdpClient(peer.AddressFamily);
        using var route=new Socket(peer.AddressFamily,SocketType.Dgram,ProtocolType.Udp);
        Log($"Begin family={peer.AddressFamily}; OS IPv4={Socket.OSSupportsIPv4} IPv6={Socket.OSSupportsIPv6}. Only selected address is accepted.");
        try {
            route.Connect(peer,1006);
            var local=((IPEndPoint)route.LocalEndPoint).Address;
            Log("Local route selected for UDP 1006.");
            route.Close();
            operation="binding UDP 1006";
            udp.ExclusiveAddressUse=true;
            udp.Client.Bind(new IPEndPoint(v6 ? IPAddress.IPv6Any : IPAddress.Any,1006));

            Log("UDP 1006 bound");
            operation="binding TCP 1004";
            using var tcp=new TcpListener(local,1004);
            tcp.ExclusiveAddressUse=true;
            tcp.Start(4);
            Log("TCP 1004 listening; TCP 1005 is a transfer port, not used for pairing.");
            stage("Waiting for PS5","Data Transfer listener ready · UDP 1006 and TCP 1004. Authentication unavailable.");
            operation="waiting for a pairing request";
            async Task Advertise()
            {
                while(true) {
                    var packet=await udp.ReceiveAsync(ct);
                    var from=packet.RemoteEndPoint;
                    string rx=$"UDP RX {packet.Buffer.Length} bytes";
                    if(!from.Address.Equals(peer)) { Log(rx+" ignored: different peer"); continue; }
                    contact=true;
                    if(packet.Buffer.Length>4096) { Log(rx+" ignored: oversized"); continue; }
                    string command=Encoding.ASCII.GetString(packet.Buffer).Split(' ','\r','\n')[0];
                    string label=command is "SRCH" or "LAUNCH4" ? command : "unknown";
                    Log(rx+" command="+label);
                    string common=$"HTTP/1.1 200 Ok\nhost-id:{EndpointId}\nhost-request-port:1004\ndevice-discovery-protocol-version:00030010\n";
                    string response;
                    if(command=="SRCH") {
                        if(console.Version.Length!=8 || !console.Version.All(Uri.IsHexDigit))
                            throw new InvalidDataException("Missing console firmware version.");
                        response=common+$"host-type:PS5\nhost-name:KRYO Launcher (PC)\nsystem-version:{console.Version}\n";
                    } else if(command=="LAUNCH4" && !v6) {
                        response=common+"host-network:0\nhost-address:"+Convert.ToHexString(local.MapToIPv6().GetAddressBytes()).ToLowerInvariant()+"\n";
                    } else {
                        Log("Unsupported pairing command "+label+"; no reply sent.");
                        if(!connected && !answered) stage("Pairing traffic received","Unsupported command "+label+". Waiting for a supported request.");
                        continue;
                    }
                    int n;
                    try { n=await udp.SendAsync(Encoding.ASCII.GetBytes(response),from,ct); }
                    catch(SocketException ex) { Log($"UDP TX failed: {ex.SocketErrorCode} ({ex.ErrorCode})"); throw; }
                    Log($"UDP TX {n} bytes in reply to {label}");
                    answered=true;
                    if(!connected) stage("Discovery reply sent",$"{label} received from the selected address. Waiting for TCP 1004.");
                }
            }
            async Task Accept()
            {
                while(true) {
                    using var client=await tcp.AcceptTcpClientAsync(ct);
                    var remote=(IPEndPoint)client.Client.RemoteEndPoint;
                    Log("TCP 1004 accepted");
                    if(!remote.Address.Equals(peer)) { Log("TCP close: different peer"); continue; }
                    connected=true;
                    stage("Connection request received","TCP established · Identity not verified");
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(12));
                    var stream=client.GetStream();
                    async Task Read(byte[] buffer,string part)
                    {
                        int offset=0;
                        while(offset<buffer.Length) {
                            operation=$"reading {part} ({offset}/{buffer.Length} bytes)";
                            int n=await stream.ReadAsync(buffer.AsMemory(offset),deadline.Token);
                            Log($"TCP RX {n} bytes ({part})");
                            if(n==0) throw new EndOfStreamException("Console closed TCP while "+operation+".");
                            offset+=n;
                        }
                    }
                    try {
                        byte[] hello=new byte[64];
                        RandomNumberGenerator.Fill(hello.AsSpan(0,16));
                        operation="sending initial challenge";
                        await stream.WriteAsync(hello,deadline.Token);
                        Log($"TCP TX 64 bytes (challenge)");
                        stage("Handshake in progress","Challenge sent. Waiting for the console response.");
                        await Read(hello,"console hello");
                        stage("Console hello received","64 bytes received. Waiting for the encrypted record header.");
                        byte[] header=new byte[24];
                        await Read(header,"record header");
                        ulong version=BinaryPrimitives.ReadUInt64LittleEndian(header);
                        ulong sequence=BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8));
                        ulong size=BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(16));
                        Log("Handshake header received");
                        if(version!=8 || sequence!=0 || size is 0 or >4096 || size%16!=0)
                            throw new InvalidDataException($"Unsupported handshake header: version {version}, sequence {sequence}, length {size}.");
                        stage("Handshake header received","Reading the encrypted handshake record and authentication tag.");
                        // Only consume the first framed record. Never trust or persist its contents.
                        const int tagBytes=16;
                        var encrypted=new byte[(int)size+tagBytes];
                        try { await Read(encrypted,"encrypted handshake and tag"); }
                        finally { CryptographicOperations.ZeroMemory(encrypted); }
                        Log($"Complete first record: {size} encrypted bytes + {tagBytes} tag bytes. Authentication not attempted. No transfer commands read.");
                        stage("Handshake record received","Encrypted record complete. Authentication tag unverified.");
                        throw new NotSupportedException("KRYO has no authorized PPR key provider to verify the handshake. No transfer started.");
                    } catch(OperationCanceledException) when(!ct.IsCancellationRequested) {
                        throw new TimeoutException("12-second handshake timeout while "+operation+".");
                    } finally { Log("TCP closing"); }
                }
            }
            var announce=Advertise();
            var accept=Accept();
            try { await await Task.WhenAny(announce,accept); }
            finally {
                limit.Cancel();
                await Task.WhenAll(announce,accept).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        } catch(OperationCanceledException) when(cancel.IsCancellationRequested) {
            string why=connected ? "TCP opened but the handshake did not finish." :
                answered ? "Discovery reply sent, but no TCP connection arrived on port 1004." :
                contact ? "Only unsupported UDP traffic reached port 1006. No TCP connection." :
                "No UDP 1006 or TCP 1004 request reached KRYO from this IP. Firewall or network filtering is possible.";
            throw new TimeoutException("120-second timeout. "+why);
        } catch(Exception ex) when(ex is SocketException || ex.InnerException is SocketException) {
            var socket=(ex as SocketException) ?? (SocketException)ex.InnerException;
            throw new IOException($"{operation}: {socket.SocketErrorCode} ({socket.ErrorCode}) · {socket.Message}",ex);
        } finally {
            udp.Close();
            Log($"End. Selected IP UDP received={contact}, reply sent={answered}, TCP accepted={connected}. No verified pairing. Listeners closed.");
        }
    }
}



