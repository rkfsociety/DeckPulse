using System.Collections.Concurrent;
using System.Drawing;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

// Снимок тома: недоступный том не выдаём за пустой или исправный.
record DiskSnapshot(char Letter, long Total, long Free, bool Available)
{
    public int Used => Available && Total > 0 ? (int)Math.Clamp(Math.Round((1.0 - (double)Free / Total) * 100), 0, 100) : 0;
    public static DiskSnapshot Read(char letter)
    {
        try {
            var d = new DriveInfo($"{letter}:\\");
            if (d.DriveType != DriveType.Fixed || !d.IsReady) return new(letter, 0, 0, false);
            var total = d.TotalSize; var free = d.AvailableFreeSpace;
            return new(letter, total, Math.Clamp(free, 0, total), total > 0);
        } catch (IOException) { return new(letter, 0, 0, false); }
          catch (UnauthorizedAccessException) { return new(letter, 0, 0, false); }
    }
}

static class Program
{
    private const string Prefix = "com.rkfsociety.deckpulse.disk.";
    private static readonly ConcurrentDictionary<string, char> Visible = new();
    private static readonly ConcurrentDictionary<string, string> Last = new();
    private static readonly SemaphoreSlim SendGate = new(1);
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "deckpulse.log");
    static void Log(string text) { try { File.AppendAllText(LogPath,$"{DateTimeOffset.Now:O} {text}\n"); } catch { } }
    static string? Arg(string[] args, string name) { int i=Array.IndexOf(args,name);return i>=0 && i+1<args.Length?args[i+1]:null; }
    static char? GetLetter(string? action) => action is not null && action.StartsWith(Prefix,StringComparison.Ordinal) && action.Length==Prefix.Length+1 && char.IsAsciiLetter(action[^1]) ? char.ToUpperInvariant(action[^1]) : null;
    // Открываем только корень доступного локального тома; действие не выполняется при обновлении карточки.
    static bool TryOpenDisk(char letter, Func<char, DiskSnapshot> read, Action<string> open)
    {
        if (!char.IsAsciiLetter(letter)) return false;
        letter = char.ToUpperInvariant(letter);
        var snapshot = read(letter);
        if (!snapshot.Available || snapshot.Letter != letter) return false;
        open($"{letter}:\\");
        return true;
    }
    static void OpenDisk(char letter)
    {
        try {
            var opened = TryOpenDisk(letter, DiskSnapshot.Read, path => {
                var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false };
                info.ArgumentList.Add(path);
                using var process = Process.Start(info);
                if (process is null) throw new InvalidOperationException("Explorer did not start");
            });
            Log(opened ? $"opened disk {letter}" : $"disk {letter} unavailable");
        } catch (Exception e) { Log($"open disk {letter} failed: {e.GetType().Name}"); }
    }
    static string FreeText(DiskSnapshot d) => d.Available ? $"{d.Free/1073741824d:0.#} GB FREE" : "OFFLINE";
    static byte[] Render(DiskSnapshot d)
    {
        using var bmp = new Bitmap(144,144,PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode=SmoothingMode.AntiAlias; g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.FromArgb(12,18,28));
        var accent = !d.Available ? Color.FromArgb(150,160,174) : d.Used>=90 ? Color.FromArgb(255,87,105) : d.Used>=80 ? Color.FromArgb(255,188,77) : Color.FromArgb(51,216,162);
        using var brush = new SolidBrush(accent); using var text = new SolidBrush(Color.FromArgb(240,246,255)); using var muted = new SolidBrush(Color.FromArgb(162,177,197));
        using var label = new Font("Segoe UI",22,FontStyle.Bold,GraphicsUnit.Pixel); using var big = new Font("Segoe UI",42,FontStyle.Bold,GraphicsUnit.Pixel); using var small = new Font("Segoe UI",15,FontStyle.Bold,GraphicsUnit.Pixel);
        using var center = new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center};
        g.FillRectangle(brush,0,0,144,4);
        g.DrawString($"{d.Letter}:",label,text,new RectangleF(0,7,144,28),center);
        g.DrawString(d.Available?$"{d.Used}%":"—",big,brush,new RectangleF(0,33,144,58),center);
        using var rail = new SolidBrush(Color.FromArgb(37,49,65)); g.FillRectangle(rail,12,99,120,8);
        if(d.Available)g.FillRectangle(brush,12,99,120*d.Used/100f,8);
        g.DrawString(FreeText(d),small,muted,new RectangleF(1,111,142,24),center);
        using var output=new MemoryStream(); bmp.Save(output,ImageFormat.Png);return output.ToArray();
    }
    static async Task Send(ClientWebSocket ws,object value,CancellationToken ct)
    {
        var raw=JsonSerializer.SerializeToUtf8Bytes(value);await SendGate.WaitAsync(ct);
        try {if(ws.State==WebSocketState.Open) await ws.SendAsync(raw,WebSocketMessageType.Text,true,ct);} finally{SendGate.Release();}
    }
    // Только реальные, видимые кнопки. Один замер на том за цикл.
    static async Task UpdateKeys(ClientWebSocket ws,CancellationToken ct)
    {
        var active=Visible.ToArray();var snapshots=active.Select(p=>p.Value).Distinct().ToDictionary(c=>c,DiskSnapshot.Read);
        foreach(var pair in active){
            if(!Visible.TryGetValue(pair.Key,out var c)||c!=pair.Value)continue;
            var d=snapshots[c];var signature=$"{d.Available}/{d.Used}/{FreeText(d)}";
            if(Last.TryGetValue(pair.Key,out var old)&&old==signature)continue;
            var image="data:image/png;base64,"+Convert.ToBase64String(Render(d));
            await Send(ws,new{ @event="setImage",context=pair.Key,payload=new{image,target=0}},ct);
            Last[pair.Key]=signature;
        }
    }
    static async Task Tick(ClientWebSocket ws,CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(4));
        while(await timer.WaitForNextTickAsync(ct))await UpdateKeys(ws,ct);
    }
    static async Task Receive(ClientWebSocket ws,CancellationToken ct)
    {
        var buffer=new byte[16384];
        while(ws.State==WebSocketState.Open){
            using var msg=new MemoryStream();WebSocketReceiveResult result;
            do {result=await ws.ReceiveAsync(new ArraySegment<byte>(buffer),ct);if(result.MessageType==WebSocketMessageType.Close)return;msg.Write(buffer,0,result.Count);if(msg.Length>1024*1024)throw new InvalidDataException("Oversize event");}while(!result.EndOfMessage);
            using var doc=JsonDocument.Parse(msg.ToArray());var root=doc.RootElement;
            if(!root.TryGetProperty("event",out var ev)||!root.TryGetProperty("context",out var cx))continue;
            var context=cx.GetString();if(string.IsNullOrEmpty(context)||context.Length>512)continue;
            if(ev.GetString()=="willDisappear"){Visible.TryRemove(context,out _);Last.TryRemove(context,out _);continue;}
            if(ev.GetString() is not ("willAppear" or "keyDown" or "didReceiveSettings"))continue;
            if(!root.TryGetProperty("action",out var a)||GetLetter(a.GetString()) is not char letter)continue;
            if(ev.GetString()=="keyDown") {
                if(Visible.TryGetValue(context,out var current) && current==letter) OpenDisk(letter);
                continue;
            }
            if(ev.GetString()=="willAppear")Log($"visible disk {letter}");
            Visible[context]=letter;Last.TryRemove(context,out _);await UpdateKeys(ws,ct);
        }
    }
    static async Task<int> Main(string[] args)
    {
        CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
        if(args.Length==2&&args[0]=="--self-test"){
            Directory.CreateDirectory(args[1]);
            if(new DiskSnapshot('X',10,1,true).Used!=90||new DiskSnapshot('X',10,10,true).Used!=0||GetLetter(Prefix+"c")!='C'||GetLetter("other")!=null)return 2;
            var opened = new List<string>();
            DiskSnapshot Ready(char c) => new(c, 100, 25, true);
            DiskSnapshot Offline(char c) => new(c, 0, 0, false);
            if(!TryOpenDisk('g', Ready, opened.Add) || opened.Count!=1 || opened[0]!="G:\\" || TryOpenDisk('X', Offline, opened.Add) || TryOpenDisk('/', Ready, opened.Add) || opened.Count!=1) return 3;
            foreach(var d in DriveInfo.GetDrives().Where(d=>d.DriveType==DriveType.Fixed).Select(d=>DiskSnapshot.Read(d.Name[0]))){File.WriteAllBytes(Path.Combine(args[1],$"{d.Letter}.png"),Render(d));Console.WriteLine($"{d.Letter}: {d.Used}% used, {FreeText(d)}; available={d.Available}");}
            File.WriteAllBytes(Path.Combine(args[1],"offline.png"),Render(new('X',0,0,false)));return 0;
        }
        if(!int.TryParse(Arg(args,"-port"),out var port)||port is <1 or >65535||Arg(args,"-pluginUUID") is not string uuid||Arg(args,"-registerEvent") is not string registration)return 1;
        using var ws=new ClientWebSocket();using var cts=new CancellationTokenSource();
        try {
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"),cts.Token);
            await Send(ws,new{@event=registration,uuid},cts.Token);Log("registered");
            var receive=Receive(ws,cts.Token);var tick=Tick(ws,cts.Token);await Task.WhenAny(receive,tick);cts.Cancel();
            try{await Task.WhenAll(receive,tick);}catch(OperationCanceledException){}return 0;
        }catch(Exception e){Log($"failed: {e.GetType().Name}");return 2;}
    }
}
