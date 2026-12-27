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
    private static readonly ConcurrentDictionary<string, KeyBinding> Visible = new();
    private static readonly DiskFolder Navigation = new();
    private static readonly ConcurrentDictionary<string, string> Last = new();
    private static readonly ConcurrentDictionary<string, char> RenderedDisk = new();
    private static readonly SemaphoreSlim SendGate = new(1);
    private static readonly SemaphoreSlim UpdateGate = new(1);
    private static readonly SystemMetrics SystemRead = new();
    private static readonly NetworkMetrics NetworkRead = new();
    private const string SystemPrefix = "com.rkfsociety.deckpulse.system.";
    private const string NetworkPrefix = "com.rkfsociety.deckpulse.network.";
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
    static bool IsSystem(string? action) => action is SystemPrefix+"cpu" or SystemPrefix+"ram" or SystemPrefix+"gpu";
    static bool IsNetwork(string? action) => action is NetworkPrefix+"download" or NetworkPrefix+"upload";
    static MetricCard ToCard(DiskSnapshot d) => new($"{d.Letter}:",d.Available?d.Used:null,FreeText(d));
    static byte[] Render(DiskSnapshot d) => Render(ToCard(d));
    static byte[] Render(MetricCard d)
    {
        using var bmp = new Bitmap(144,144,PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode=SmoothingMode.AntiAlias; g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(d.Style == CardStyle.Blank ? Color.Black : Color.FromArgb(12,18,28));
        if (d.Style == CardStyle.Blank) return Png(bmp);
        if (d.Style == CardStyle.Back) {
            using var arrow = new Pen(Color.FromArgb(51,216,162), 8) { StartCap=LineCap.Round, EndCap=LineCap.Round, LineJoin=LineJoin.Round };
            g.DrawLines(arrow, new Point[]{new(77,37),new(42,65),new(77,93)});
            g.DrawLine(arrow,42,65,112,65);
            using var caption=new Font("Segoe UI",18,FontStyle.Bold,GraphicsUnit.Pixel);
            using var white=new SolidBrush(Color.FromArgb(240,246,255));
            using var align=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center};
            g.DrawString("НАЗАД",caption,white,new RectangleF(0,104,144,30),align);
            return Png(bmp);
        }
        var accent = d.IsRate && d.RateValue is not null ? (d.Label.EndsWith("↓",StringComparison.Ordinal) ? Color.FromArgb(74,203,255) : Color.FromArgb(186,134,255)) : d.Percent is null ? Color.FromArgb(150,160,174) : d.Percent>=90 ? Color.FromArgb(255,87,105) : d.Percent>=80 ? Color.FromArgb(255,188,77) : Color.FromArgb(51,216,162);
        using var brush = new SolidBrush(accent); using var text = new SolidBrush(Color.FromArgb(240,246,255)); using var muted = new SolidBrush(Color.FromArgb(162,177,197));
        using var label = new Font("Segoe UI",22,FontStyle.Bold,GraphicsUnit.Pixel); using var big = new Font("Segoe UI",d.RateValue is { Length: >4 } ? 32 : 42,FontStyle.Bold,GraphicsUnit.Pixel); using var small = new Font("Segoe UI",15,FontStyle.Bold,GraphicsUnit.Pixel);
        using var center = new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center};
        g.FillRectangle(brush,0,0,144,4);
        if(d.Style==CardStyle.Folder) {
            using var folderPen=new Pen(accent,2.4f){LineJoin=LineJoin.Round};
            g.DrawLines(folderPen,new PointF[]{new(9,17),new(9,30),new(29,30),new(29,19),new(18,19),new(16,15),new(9,15),new(9,17)});
            g.DrawString(d.Label,label,text,new RectangleF(30,7,105,28),center);
            // Тревога отдельного тома не искажает суммарный процент.
            if(d.AlertLevel>0){
                using var alert=new SolidBrush(d.AlertLevel==2?Color.FromArgb(255,87,105):Color.FromArgb(255,188,77));
                g.FillEllipse(alert,129,12,10,10);
            }
        } else g.DrawString(d.Label,label,text,new RectangleF(0,7,144,28),center);
        g.DrawString(d.RateValue ?? (d.Percent is int percent?$"{percent}%":"—"),big,brush,new RectangleF(0,33,144,58),center);
        using var rail = new SolidBrush(Color.FromArgb(37,49,65)); g.FillRectangle(rail,12,99,120,d.IsRate?2:8);
        if(d.Percent is int used)g.FillRectangle(brush,12,99,120*used/100f,8);
        g.DrawString(d.Detail,small,muted,new RectangleF(1,111,142,24),center);
        return Png(bmp);
    }
    static byte[] Png(Bitmap bmp) { using var output=new MemoryStream(); bmp.Save(output,ImageFormat.Png);return output.ToArray(); }
    static async Task Send(WebSocket ws,object value,CancellationToken ct)
    {
        var raw=JsonSerializer.SerializeToUtf8Bytes(value);await SendGate.WaitAsync(ct);
        try {if(ws.State==WebSocketState.Open) await ws.SendAsync(raw,WebSocketMessageType.Text,true,ct);} finally{SendGate.Release();}
    }
    // Только реальные, видимые кнопки. Один замер на том за цикл.
    static async Task UpdateKeys(WebSocket ws,CancellationToken ct,Func<char,DiskSnapshot>? readDisk=null,Func<char[]>? fixedLetters=null)
    {
        readDisk ??= DiskSnapshot.Read;
        fixedLetters ??= DiskOverview.FixedLetters;
        await UpdateGate.WaitAsync(ct);
        try {
            var active=Visible.ToArray();var snapshots=new Dictionary<string,MetricCard>(StringComparer.Ordinal);
            var disks=new Dictionary<char, DiskSnapshot>();
            DiskSnapshot ReadDisk(char letter) {
                if(!disks.TryGetValue(letter,out var value))disks[letter]=value=readDisk(letter);
                return value;
            }
            foreach(var action in active.Select(p=>p.Value.Action).Distinct()){
                if(GetLetter(action) is char letter)snapshots[action]=ToCard(ReadDisk(letter));
                else if(IsSystem(action))snapshots[action]=SystemRead.Read(action[SystemPrefix.Length..]);
                else if(IsNetwork(action))snapshots[action]=NetworkRead.Read(action[NetworkPrefix.Length..]);
            }
            DiskSnapshot[] all=active.Any(p=>DiskOverview.IsAction(p.Value.Action))?fixedLetters().Select(ReadDisk).ToArray():Array.Empty<DiskSnapshot>();
            var lowest=DiskOverview.LowestFree(all);
            foreach(var pair in active){
                if(!Visible.TryGetValue(pair.Key,out var binding)||binding!=pair.Value)continue;
                MetricCard d;char? renderedLetter=null;
                if(DiskFolder.IsAction(binding.Action)) {
                    var route=Navigation.Resolve(binding.Device,binding.Action);
                    d=route.Kind switch {
                        FolderRouteKind.Summary => DiskFolder.Summary(DiskFolder.Letters.Select(ReadDisk)),
                        FolderRouteKind.Back => new("",null,"",Style:CardStyle.Back),
                        FolderRouteKind.Disk => ToCard(ReadDisk(route.Letter)),
                        _ => new("",null,"",Style:CardStyle.Blank)
                    };
                } else if(DiskOverview.IsAction(binding.Action)) {
                    var rank=DiskOverview.Rank(binding.Action);
                    if(rank<0)d=DiskFolder.Summary(all,all.Length);
                    else if(rank<lowest.Length) { renderedLetter=lowest[rank].Letter;d=ToCard(lowest[rank]); }
                    else d=new("ДИСК",null,"НЕТ ДИСКА");
                } else if(!snapshots.TryGetValue(binding.Action,out d!))continue;
                string signature=$"{d.Style}/{d.AlertLevel}/{d.Label}/{d.Percent}/{d.Detail}/{d.RateValue}/{renderedLetter}";
                if(Last.TryGetValue(pair.Key,out var old)&&old==signature)continue;
                var image="data:image/png;base64,"+Convert.ToBase64String(Render(d));
                await Send(ws,new{ @event="setImage",context=pair.Key,payload=new{image,target=0}},ct);
                if(!Visible.TryGetValue(pair.Key,out var afterSend)||afterSend!=binding)continue;
                Last[pair.Key]=signature;
                if(renderedLetter is char displayed)RenderedDisk[pair.Key]=displayed;else RenderedDisk.TryRemove(pair.Key,out _);
            }
        }finally{UpdateGate.Release();}
    }
    static async Task Tick(WebSocket ws,CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(4));
        while(await timer.WaitForNextTickAsync(ct))await UpdateKeys(ws,ct);
    }
    static async Task Receive(WebSocket ws,CancellationToken ct, Action<char>? openDisk=null,Func<char,DiskSnapshot>? readDisk=null,Func<char[]>? fixedLetters=null)
    {
        openDisk ??= OpenDisk;
        var buffer=new byte[16384];
        while(ws.State==WebSocketState.Open){
            using var msg=new MemoryStream();WebSocketReceiveResult result;
            do {result=await ws.ReceiveAsync(new ArraySegment<byte>(buffer),ct);if(result.MessageType==WebSocketMessageType.Close)return;msg.Write(buffer,0,result.Count);if(msg.Length>1024*1024)throw new InvalidDataException("Oversize event");}while(!result.EndOfMessage);
            using var doc=JsonDocument.Parse(msg.ToArray());var root=doc.RootElement;
            if(!root.TryGetProperty("event",out var ev))continue;
            var device=root.TryGetProperty("device",out var dev)&&dev.ValueKind==JsonValueKind.String?dev.GetString()??"":"";
            if(ev.GetString()=="deviceDidDisconnect" && device.Length>0) {
                foreach(var item in Visible.Where(p=>p.Value.Device==device).ToArray()){
                    Visible.TryRemove(item.Key,out _);Last.TryRemove(item.Key,out _);RenderedDisk.TryRemove(item.Key,out _);
                }
                Navigation.Reset(device);continue;
            }
            if(!root.TryGetProperty("context",out var cx))continue;
            var context=cx.GetString();if(string.IsNullOrEmpty(context)||context.Length>512)continue;
            if(ev.GetString()=="willDisappear"){
                if(Visible.TryRemove(context,out var removed)&&DiskFolder.IsAction(removed.Action)&&
                   !Visible.Values.Any(x=>x.Device==removed.Device&&DiskFolder.IsAction(x.Action)))Navigation.Reset(removed.Device);
                Last.TryRemove(context,out _);RenderedDisk.TryRemove(context,out _);continue;
            }
            if(ev.GetString() is not ("willAppear" or "keyDown" or "didReceiveSettings"))continue;
            if(!root.TryGetProperty("action",out var a)||a.GetString() is not string action||(!IsSystem(action)&&!IsNetwork(action)&&GetLetter(action) is null&&!DiskFolder.IsAction(action)&&!DiskOverview.IsAction(action)))continue;
            if(DiskFolder.IsAction(action)&&(string.IsNullOrWhiteSpace(device)||device.Length>512))continue;
            if(ev.GetString()=="keyDown") {
                if(!Visible.TryGetValue(context,out var current)||current.Action!=action||current.Device!=device)continue;
                if(GetLetter(action) is char letter)openDisk(letter);
                else if(DiskOverview.Rank(action)>=0){
                    // Открываем именно изображённый том, не пересчитываем рейтинг в момент клика.
                    await UpdateGate.WaitAsync(ct);
                    try {
                        if(Visible.TryGetValue(context,out var stillVisible)&&stillVisible==current&&RenderedDisk.TryGetValue(context,out var displayed))openDisk(displayed);
                    } finally {UpdateGate.Release();}
                }
                else if(DiskFolder.IsAction(action)){
                    var route=Navigation.Resolve(device,action);
                    if(route.Kind is FolderRouteKind.Summary or FolderRouteKind.Back){
                        Navigation.Toggle(device);Log($"folder {(route.Kind==FolderRouteKind.Summary?"opened":"closed")}");
                        await UpdateKeys(ws,ct,readDisk,fixedLetters);
                    } else if(route.Kind==FolderRouteKind.Disk)openDisk(route.Letter);
                }
                continue;
            }
            // Обычные кнопки не переключаются вместе с папкой, а состояние папки разделено по устройствам.
            if(ev.GetString()=="willAppear")Log(DiskOverview.IsAction(action)?$"visible overview {action[DiskOverview.Prefix.Length..]}":DiskFolder.IsAction(action)?$"visible folder action {action[DiskFolder.Prefix.Length..]}":GetLetter(action) is char disk?$"visible disk {disk}":$"visible {action[(IsNetwork(action)?NetworkPrefix.Length:SystemPrefix.Length)..]}");
            Visible[context]=new(action,device);Last.TryRemove(context,out _);RenderedDisk.TryRemove(context,out _);await UpdateKeys(ws,ct,readDisk,fixedLetters);
        }
    }
    // Проверяем маршрутизацию, изоляцию устройств и реальные сообщения setImage
    // на локальной паре WebSocket, не запуская Проводник и не трогая физический контроллер.
    static async Task<bool> FolderSelfTest(string output)
    {
        var nav=new DiskFolder();
        var summary=DiskFolder.Summary(new[]{new DiskSnapshot('C',100,20,true),new DiskSnapshot('E',900,720,true),new DiskSnapshot('F',0,0,false)});
        if(summary.Percent!=26 || summary.AlertLevel!=1 || !summary.Detail.StartsWith("2/5",StringComparison.Ordinal) ||
           DiskFolder.Summary(Array.Empty<DiskSnapshot>()).Percent is not null ||
           nav.Resolve("a",DiskFolder.ToggleAction).Kind!=FolderRouteKind.Summary ||
           nav.Resolve("a",DiskFolder.Prefix+"slot.c").Kind!=FolderRouteKind.Blank)return false;
        nav.Toggle("a");
        if(nav.Resolve("a",DiskFolder.Prefix+"slot.c")!=new FolderRoute(FolderRouteKind.Disk,'C')||
           nav.Resolve("a",DiskFolder.ToggleAction).Kind!=FolderRouteKind.Back||
           nav.Resolve("b",DiskFolder.ToggleAction).Kind!=FolderRouteKind.Summary||
           nav.Resolve("a",DiskFolder.Prefix+"slot.x").Kind!=FolderRouteKind.Blank)return false;
        nav.Reset("a");
        if(nav.Resolve("a",DiskFolder.ToggleAction).Kind!=FolderRouteKind.Summary)return false;
        File.WriteAllBytes(Path.Combine(output,"folder.png"),Render(DiskFolder.Summary(DiskFolder.Letters.Select(DiskSnapshot.Read))));
        File.WriteAllBytes(Path.Combine(output,"folder-default.png"),Render(new MetricCard("ДИСКИ",null,"ОТКРЫТЬ",Style:CardStyle.Folder)));
        File.WriteAllBytes(Path.Combine(output,"back.png"),Render(new MetricCard("",null,"",Style:CardStyle.Back)));
        File.WriteAllBytes(Path.Combine(output,"blank.png"),Render(new MetricCard("",null,"",Style:CardStyle.Blank)));
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct=cts.Token;
        using var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        listener.Start();
        using var client=new System.Net.Sockets.TcpClient();
        var connect=client.ConnectAsync(System.Net.IPAddress.Loopback,((System.Net.IPEndPoint)listener.LocalEndpoint).Port,ct);
        using var server=await listener.AcceptTcpClientAsync(ct);
        await connect;
        using var plugin=WebSocket.CreateFromStream(client.GetStream(),false,null,Timeout.InfiniteTimeSpan);
        using var host=WebSocket.CreateFromStream(server.GetStream(),true,null,Timeout.InfiniteTimeSpan);
        var opened=new ConcurrentQueue<char>();
        var fixture=new ConcurrentDictionary<char,long>();
        fixture['C']=30L<<30;fixture['E']=40L<<30;
        var receive=Receive(plugin,ct,opened.Enqueue,c=>new DiskSnapshot(c,100L<<30,fixture.GetValueOrDefault(c,50L<<30),true),()=>new[]{'C','E'});
        async Task Emit(string evt,string action,string context,string device="a") {
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new{@event=evt,action,context,device});
            await host.SendAsync(new ArraySegment<byte>(bytes),WebSocketMessageType.Text,true,ct);
        }
        async Task<(string Context,string Image)> ReadImage() {
            using var data=new MemoryStream();var buffer=new byte[16384];WebSocketReceiveResult result;
            do {result=await host.ReceiveAsync(new ArraySegment<byte>(buffer),ct);data.Write(buffer,0,result.Count);}while(!result.EndOfMessage);
            using var doc=JsonDocument.Parse(data.ToArray());var root=doc.RootElement;
            if(root.GetProperty("event").GetString()!="setImage")throw new InvalidDataException("Expected setImage");
            return(root.GetProperty("context").GetString()!,root.GetProperty("payload").GetProperty("image").GetString()!);
        }
        try {
            var slot=DiskFolder.Prefix+"slot.c";
            await Emit("willAppear",DiskFolder.ToggleAction,"toggle");var home=await ReadImage();
            await Emit("willAppear",slot,"drive");var hidden=await ReadImage();
            await Emit("willAppear",DiskFolder.ToggleAction,"other","b");var other=await ReadImage();
            await Emit("keyDown",slot,"drive"); // Пустая клавиша на главной ничего не открывает.
            await Emit("keyDown",DiskFolder.ToggleAction,"toggle");
            var expanded=new[]{await ReadImage(),await ReadImage()}.ToDictionary(x=>x.Context,x=>x.Image);
            if(!expanded.TryGetValue("toggle",out var back)||!expanded.TryGetValue("drive",out var disk)||
                back==home.Image||disk==hidden.Image||!opened.IsEmpty||other.Context!="other")return false;
            await Emit("keyDown",slot,"drive");
            await Emit("keyDown",DiskFolder.ToggleAction,"toggle");
            var collapsed=new[]{await ReadImage(),await ReadImage()}.ToDictionary(x=>x.Context,x=>x.Image);
            if(!collapsed.TryGetValue("drive",out var blank)||blank!=hidden.Image||!collapsed.ContainsKey("toggle")||
                !opened.TryDequeue(out var letter)||letter!='C'||!opened.IsEmpty)return false;

            // Сначала отображается C:, затем реальные данные изменяются, но клик должен открыть C: до обновления.
            await Emit("willDisappear",DiskFolder.ToggleAction,"toggle");
            await Emit("willDisappear",slot,"drive");
            await Emit("willDisappear",DiskFolder.ToggleAction,"other","b");
            await Emit("willAppear",DiskOverview.FirstAction,"rank");
            var first=await ReadImage();
            if(first.Context!="rank")return false;
            fixture['E']=10L<<30;
            await Emit("keyDown",DiskOverview.FirstAction,"rank");
            await Emit("didReceiveSettings",DiskOverview.FirstAction,"rank");
            var next=await ReadImage();
            if(next.Context!="rank"||next.Image==first.Image||!opened.TryDequeue(out letter)||letter!='C')return false;
            await Emit("keyDown",DiskOverview.FirstAction,"rank");
            await Emit("willAppear",DiskOverview.SecondAction,"second");
            var second=await ReadImage();
            return second.Context=="second"&&opened.TryDequeue(out letter)&&letter=='E'&&opened.IsEmpty;
        } finally {
            cts.Cancel();try {await receive;}catch(OperationCanceledException){}catch(WebSocketException){}
            Visible.Clear();Last.Clear();RenderedDisk.Clear();Navigation.Reset("a");Navigation.Reset("b");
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
            if(SystemMetrics.CpuDelta(10,100,30,200)!=80||SystemMetrics.CpuDelta(10,100,30,100)!=null||SystemMetrics.CpuDelta(10,100,150,200)!=null)return 4;
            if(SystemMetrics.AggregateGpu(new[]{("pid_1_luid_0_phys_0_eng_0_engtype_3D",40d),("pid_2_luid_0_phys_0_eng_0_engtype_3D",20d),("pid_1_luid_0_phys_0_eng_1_engtype_Copy",50d)})!=60 || SystemMetrics.AggregateGpu(new[]{("unknown",50d)})!=null)return 5;
            using(var metrics=new SystemMetrics()){
                _=metrics.Read("cpu");_=metrics.Read("gpu");await Task.Delay(1100);
                var readings=new[]{metrics.Read("cpu"),metrics.Read("ram"),metrics.Read("gpu")};
                if(readings[0].Percent is null||readings[1].Percent is null)return 6;
                foreach(var reading in readings)File.WriteAllBytes(Path.Combine(args[1],reading.Label+".png"),Render(reading));
                File.WriteAllText(Path.Combine(args[1],"system-metrics.json"),JsonSerializer.Serialize(readings));
            }
            var net=NetworkMetrics.Delta(100,50,1100,550,2);
            if(net is null||net.Value.Down!=4000||net.Value.Up!=2000||NetworkMetrics.Delta(100,50,99,550,2)!=null||NetworkMetrics.Delta(100,50,1100,550,0)!=null||NetworkMetrics.FormatRate(2500000)!=("2.5","Mbps"))return 7;
            var network=new NetworkMetrics();_=network.Read("download");await Task.Delay(1100);
            var networkCards=new[]{network.Read("download"),network.Read("upload")};
            File.WriteAllBytes(Path.Combine(args[1],"download.png"),Render(networkCards[0]));File.WriteAllBytes(Path.Combine(args[1],"upload.png"),Render(networkCards[1]));
            File.WriteAllText(Path.Combine(args[1],"network-metrics.json"),JsonSerializer.Serialize(networkCards));
            foreach(var d in DriveInfo.GetDrives().Where(d=>d.DriveType==DriveType.Fixed).Select(d=>DiskSnapshot.Read(d.Name[0]))){File.WriteAllBytes(Path.Combine(args[1],$"{d.Letter}.png"),Render(d));Console.WriteLine($"{d.Letter}: {d.Used}% used, {FreeText(d)}; available={d.Available}");}
            File.WriteAllBytes(Path.Combine(args[1],"offline.png"),Render(new DiskSnapshot('X',0,0,false)));
            if(!await FolderSelfTest(args[1]))return 8;
            var ranks=DiskOverview.LowestFree(new[]{new DiskSnapshot('C',100,20,true),new DiskSnapshot('E',900,10,true),new DiskSnapshot('F',100,10,true),new DiskSnapshot('G',0,0,false)});
            if(ranks.Length!=2||ranks[0].Letter!='E'||ranks[1].Letter!='F'||
                DiskOverview.LowestFree(Array.Empty<DiskSnapshot>()).Length!=0)return 9;
            var allDisks=DiskOverview.FixedLetters().Select(DiskSnapshot.Read).ToArray();
            File.WriteAllBytes(Path.Combine(args[1],"all-disks.png"),Render(DiskFolder.Summary(allDisks,allDisks.Length)));
            foreach(var (disk,index) in DiskOverview.LowestFree(allDisks).Select((disk,index)=>(disk,index)))
                File.WriteAllBytes(Path.Combine(args[1],$"lowfree-{index+1}.png"),Render(disk));
            File.WriteAllBytes(Path.Combine(args[1],"rank-default.png"),Render(new MetricCard("ДИСК",null,"ОЖИДАНИЕ")));
            File.WriteAllBytes(Path.Combine(args[1],"all-disks-default.png"),Render(new MetricCard("ДИСКИ",null,"ОЖИДАНИЕ",Style:CardStyle.Folder)));
            return 0;
        }
        if(!int.TryParse(Arg(args,"-port"),out var port)||port is <1 or >65535||Arg(args,"-pluginUUID") is not string uuid||Arg(args,"-registerEvent") is not string registration)return 1;
        using var ws=new ClientWebSocket();using var cts=new CancellationTokenSource();
        try {
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"),cts.Token);
            await Send(ws,new{@event=registration,uuid},cts.Token);Log("registered");
            var receive=Receive(ws,cts.Token);var tick=Tick(ws,cts.Token);await Task.WhenAny(receive,tick);cts.Cancel();
            try{await Task.WhenAll(receive,tick);}catch(OperationCanceledException){}return 0;
        }catch(Exception e){Log($"failed: {e.GetType().Name}");return 2;}finally{SystemRead.Dispose();}
    }
}
