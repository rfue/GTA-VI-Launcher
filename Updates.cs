using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

internal static class Releases
{
    const string Repo="rfue/GTA-VI-Launcher";
    const string PublicKey="MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEbB4iPJtD13BfZaABVc8924bA8A+uAEqhtccZM7RhC1tvI8p63Q3LnH/CwqSvI7wkder8mPLeq4T2N5eVWV8fUg==";
    internal static readonly Version Installed=Version.Parse(typeof(Kryo).Assembly.GetName().Version.ToString(3));
    internal static HttpClient Client()
    {
        var http=new HttpClient(new HttpClientHandler {UseCookies=false,AllowAutoRedirect=false,UseDefaultCredentials=false});
        http.DefaultRequestHeaders.UserAgent.ParseAdd("KryoLauncher");
        return http;
    }

    static async Task<HttpResponseMessage> Get(HttpClient http,string url,CancellationToken ct)
    {
        var uri=new Uri(url);
        for(int i=0;i<4;i++) {
            var reply=await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,ct);
            if(reply.IsSuccessStatusCode) return reply;
            using(reply) {
                if((int)reply.StatusCode/100!=3 || reply.Headers.Location==null) reply.EnsureSuccessStatusCode();
                uri=new Uri(uri,reply.Headers.Location);
                if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.UserInfo!="" ||
                   uri.Host is not ("github.com" or "api.github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("Unexpected release host.");
            }
        }
        throw new InvalidDataException("Too many redirects.");
    }
    static async Task<JsonElement> Json(HttpClient http,string url,CancellationToken ct)
    {
        using var response=await Get(http,url,ct);
        await response.Content.LoadIntoBufferAsync(1024*1024,ct);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(ct));
    }

    internal static async Task<byte[]> Download(HttpClient http,string stage,Action<double> progress,CancellationToken ct)
    {
        using var check=CancellationTokenSource.CreateLinkedTokenSource(ct);
        check.CancelAfter(TimeSpan.FromSeconds(12));
        var release=await Json(http,$"https://api.github.com/repos/{Repo}/releases/latest",check.Token);
        if(release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        string tag=release.GetProperty("tag_name").GetString();
        string number=tag.StartsWith('v') ? tag[1..] : tag;
        if(!Version.TryParse(number,out var next) || next.Build<0 || next.Revision>=0 || number!=next.ToString())
            throw new InvalidDataException("Expected a stable version tag.");
        if(next<=Installed) return null;
        string Asset(string name) {
            var asset=release.GetProperty("assets").EnumerateArray().Single(a=>a.GetProperty("name").GetString()==name);
            if(asset.GetProperty("state").GetString()!="uploaded") throw new InvalidDataException();
            return $"https://github.com/{Repo}/releases/download/{tag}/{name}";
        }
        var manifest=await Json(http,Asset("KryoLauncher.update.json"),check.Token);
        var hash=manifest.GetProperty("sha256").GetString();
        if(manifest.GetProperty("version").GetString()!=number || hash.Length!=64 || !hash.All(Uri.IsHexDigit))
            throw new CryptographicException();
        using var signer=ECDsa.Create();
        signer.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey),out _);
        byte[] signed=Encoding.UTF8.GetBytes($"{Repo}\nKryoLauncher.exe\n{number}\n{hash}");
        if(!signer.VerifyData(signed,Convert.FromBase64String(manifest.GetProperty("signature").GetString()),HashAlgorithmName.SHA256))
            throw new CryptographicException();

        progress(0);
        using var response=await Get(http,Asset("KryoLauncher.exe"),ct);
        long length=response.Content.Headers.ContentLength ?? 0;
        if(length<=0 || length>256L*1024*1024) throw new InvalidDataException("Invalid release size.");
        using var source=await response.Content.ReadAsStreamAsync(ct);
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using(var dest=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true)) {
            var bytes=new byte[65536];
            long total=0;
            int n,shown=0;
            while((n=await source.ReadAsync(bytes,ct))>0) {
                total+=n;
                if(total>length) throw new InvalidDataException();
                digest.AppendData(bytes,0,n);
                await dest.WriteAsync(bytes.AsMemory(0,n),ct);
                int pct=(int)(100*total/length);
                if(pct!=shown) { shown=pct; progress(pct); }
            }
            if(total!=length || !CryptographicOperations.FixedTimeEquals(digest.GetHashAndReset(),Convert.FromHexString(hash)))
                throw new CryptographicException();
            dest.Flush(true);
        }
        var info=FileVersionInfo.GetVersionInfo(stage);
        if(new Version(info.FileMajorPart,info.FileMinorPart,info.FileBuildPart)!=next) throw new CryptographicException();
        return Convert.FromHexString(hash);
    }

    internal static async Task Restart(ProcessStartInfo start,string stage,byte[] expected)
    {
        string exe=start.FileName, backup=exe+".previous";
        string key="KryoReady-"+Guid.NewGuid().ToString("N");
        using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,key);
        start.ArgumentList.Add(key);
        if(expected!=null) File.Replace(stage,exe,backup);
        Process child=null;
        try {
            // Verify the installed bytes again and hold the file against replacement until launch.
            using(var locked=expected==null ? null : File.Open(exe,FileMode.Open,FileAccess.Read,FileShare.Read)) {
                if(locked!=null && !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(locked),expected))
                    throw new CryptographicException();
                child=Process.Start(start) ?? throw new IOException();
            }
            if(!await Task.Run(()=> {
                for(int i=0;i<200 && !child.HasExited;i++) if(ready.WaitOne(100)) return true;
                return false;
            })) throw new IOException("Startup failed.");
        } catch {
            try { if(child!=null && !child.HasExited) child.Kill(); }
            finally { if(expected!=null) File.Replace(backup,exe,null); }
            throw;
        } finally { child?.Dispose(); }
    }
}

public partial class Kryo
{
    bool reloading;
    async void Reload()
    {
        if(reloading) return;
        if(active!=null) {
            MessageBox.Show(this,"Finish or cancel the current copy before reloading.",Title);
            return;
        }
        reloading=true;
        string page=Discovery.IsVisible ? "discovery" : Prefs.IsVisible ? "settings" : "home";
        var start=new ProcessStartInfo(Environment.ProcessPath){UseShellExecute=false};
        start.ArgumentList.Add("--reload");
        start.ArgumentList.Add(page);
        start.ArgumentList.Add(RestoreBounds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add(WindowState.ToString());
        string stage=Path.Combine(AppContext.BaseDirectory,".kryo-"+Guid.NewGuid().ToString("N")+".exe");
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
        active=timeout;
        Notice("Checking for updates…",true);
        Bar.IsIndeterminate=true;
        byte[] expected=null;
        try {
            try {
                using var http=Releases.Client();
                expected=await Releases.Download(http,stage,pct=>{
                    Bar.IsIndeterminate=false;
                    Bar.Value=pct;
                    Info.Text=$"Downloading update · {pct:0}%";
                },timeout.Token);
            } catch(OperationCanceledException) when(timeout.IsCancellationRequested) { throw; }
              catch(Exception ex) {
                Info.Text=ex is CryptographicException ? "Update signature or file invalid. Restarting current version…" :
                    "Update unavailable. Restarting current version…";
                await Task.Delay(1500,timeout.Token);
            }
            timeout.Token.ThrowIfCancellationRequested();
            Return.Visibility=Visibility.Hidden;
            Info.Text=expected!=null ? "Installing verified update…" : "Restarting KRYO…";
            Bar.IsIndeterminate=true;
            await Releases.Restart(start,stage,expected);
            active=null;
            Close();
        } catch(OperationCanceledException) {
            if(page=="discovery") OpenDiscovery(); else ShowOnly(page=="settings" ? Prefs : Home);
        } catch(Exception) {
            active=null;
            Notice("Restart failed. Check folder permissions and try again.");
        } finally {
            active=null;
            reloading=false;
            Bar.IsIndeterminate=false;
            Return.Visibility=Visibility.Visible;
            try { File.Delete(stage); } catch(IOException) {} catch(UnauthorizedAccessException) {}
        }
    }
}
