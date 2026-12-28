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
    // Остаток округляется вниз: даже доля меньше единицы не обещает лишний процент.
    // Цвет и длина дуги рассчитываются из исходного значения без округления.
    static string CodexText(decimal? remaining) => remaining.HasValue
        ? decimal.Floor(remaining.Value).ToString(CultureInfo.InvariantCulture) : "—";
    static Color CodexColor(decimal? remaining, bool weekly) => remaining is null ? Color.FromArgb(150,160,174)
        : remaining <= 5 ? Color.FromArgb(255,87,105)
        : remaining < 10 ? Color.FromArgb(255,137,55)
        : remaining < 20 ? Color.FromArgb(255,211,74)
        : weekly ? Color.FromArgb(76,226,169) : Color.FromArgb(74,203,255);
    static byte[] RenderCodexLimit(decimal? remaining, bool weekly)
    {
        using var bmp = new Bitmap(144,144,PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.FromArgb(12,18,28));
        var accent = CodexColor(remaining, weekly);
        var bounds = new RectangleF(16,16,112,112);
        using var track = new Pen(remaining is null ? accent : Color.FromArgb(37,49,65), 10);
        g.DrawEllipse(track,bounds);
        // Плоские концы не добавляют визуальный остаток при малых значениях.
        if (remaining is > 0) {
            using var arc = new Pen(accent, 10) { StartCap=LineCap.Flat, EndCap=LineCap.Flat };
            if (remaining == 100) g.DrawEllipse(arc,bounds);
            else g.DrawArc(arc,bounds,-90, (float)(remaining.Value * 3.6m));
        }
        using var digits = new Font("Segoe UI", remaining == 100 ? 48 : 54, FontStyle.Bold, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(accent);
        using var center = new StringFormat { Alignment=StringAlignment.Center, LineAlignment=StringAlignment.Center };
        g.DrawString(CodexText(remaining),digits,brush,new RectangleF(16,16,112,112),center);
        return Png(bmp);
    }
    static byte[] Png(Bitmap bmp) { using var output=new MemoryStream(); bmp.Save(output,ImageFormat.Png);return output.ToArray(); }
    static async Task Send(WebSocket ws,object value,CancellationToken ct)
    {
        var raw=JsonSerializer.SerializeToUtf8Bytes(value);await SendGate.WaitAsync(ct);
        try {if(ws.State==WebSocketState.Open) await ws.SendAsync(raw,WebSocketMessageType.Text,true,ct);} finally{SendGate.Release();}
    }
    // Только реальные, видимые кнопки. Один замер на том за цикл.
    static async Task UpdateKeys(WebSocket ws,CancellationToken ct,Func<char,DiskSnapshot>? readDisk=null,Func<char[]>? fixedLetters=null,Func<CodexLimitSnapshot>? readCodex=null)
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
            var codex = active.Any(p => CodexLimitSnapshot.IsAction(p.Value.Action))
                ? (readCodex ?? CodexLimitSnapshot.Read)() : CodexLimitSnapshot.Unavailable;
            foreach(var pair in active){
                if(!Visible.TryGetValue(pair.Key,out var binding)||binding!=pair.Value)continue;
                if (CodexLimitSnapshot.IsAction(binding.Action)) {
                    var remaining = codex.ForAction(binding.Action);
                    string codexSignature = $"codex/{binding.Action}/{remaining?.ToString(CultureInfo.InvariantCulture) ?? "-"}";
                    if (Last.TryGetValue(pair.Key,out var previous) && previous==codexSignature) continue;
                    bool weekly = binding.Action == CodexLimitSnapshot.WeeklyAction;
                    var codexImage = "data:image/png;base64," + Convert.ToBase64String(RenderCodexLimit(remaining,weekly));
                    await Send(ws,new{ @event="setImage",context=pair.Key,payload=new{image=codexImage,target=0}},ct);
                    if (!Visible.TryGetValue(pair.Key,out var afterCodexSend) || afterCodexSend!=binding) continue;
                    Last[pair.Key]=codexSignature;
                    RenderedDisk.TryRemove(pair.Key,out _);
                    continue;
                }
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
    static async Task Receive(WebSocket ws,CancellationToken ct, Action<char>? openDisk=null,Func<char,DiskSnapshot>? readDisk=null,Func<char[]>? fixedLetters=null,Func<CodexLimitSnapshot>? readCodex=null)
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
            if(!root.TryGetProperty("action",out var a)||a.GetString() is not string action||(!IsSystem(action)&&!IsNetwork(action)&&GetLetter(action) is null&&!DiskFolder.IsAction(action)&&!DiskOverview.IsAction(action)&&!CodexLimitSnapshot.IsAction(action)))continue;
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
                        await UpdateKeys(ws,ct,readDisk,fixedLetters,readCodex);
                    } else if(route.Kind==FolderRouteKind.Disk)openDisk(route.Letter);
                }
                continue;
            }
            // Обычные кнопки не переключаются вместе с папкой, а состояние папки разделено по устройствам.
            if(ev.GetString()=="willAppear")Log(DiskOverview.IsAction(action)?$"visible overview {action[DiskOverview.Prefix.Length..]}":DiskFolder.IsAction(action)?$"visible folder action {action[DiskFolder.Prefix.Length..]}":GetLetter(action) is char disk?$"visible disk {disk}":CodexLimitSnapshot.IsAction(action)?$"visible codex {action[CodexLimitSnapshot.Prefix.Length..]}":$"visible {action[(IsNetwork(action)?NetworkPrefix.Length:SystemPrefix.Length)..]}");
            Visible[context]=new(action,device);Last.TryRemove(context,out _);RenderedDisk.TryRemove(context,out _);await UpdateKeys(ws,ct,readDisk,fixedLetters,readCodex);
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
        var codexFixture = new CodexLimitSnapshot(75.5m, 42m);
        int codexReads = 0;
        var receive=Receive(plugin,ct,opened.Enqueue,c=>new DiskSnapshot(c,100L<<30,fixture.GetValueOrDefault(c,50L<<30),true),()=>new[]{'C','E'},()=>{
            Interlocked.Increment(ref codexReads);
            return Volatile.Read(ref codexFixture);
        });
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
            if (second.Context!="second"||!opened.TryDequeue(out letter)||letter!='E'||!opened.IsEmpty||Volatile.Read(ref codexReads)!=0) return false;

            // Оба действия используют один снимок за цикл и не управляют компьютером при нажатии.
            await Emit("willAppear",CodexLimitSnapshot.FiveHourAction,"codex5");
            var five = await ReadImage();
            if (five.Context!="codex5" || five.Image!="data:image/png;base64,"+Convert.ToBase64String(RenderCodexLimit(75.5m,false)) || Volatile.Read(ref codexReads)!=1) return false;
            await Emit("willAppear",CodexLimitSnapshot.WeeklyAction,"codexWeek");
            var week = await ReadImage();
            if (week.Context!="codexWeek" || week.Image!="data:image/png;base64,"+Convert.ToBase64String(RenderCodexLimit(42m,true)) || Volatile.Read(ref codexReads)!=2) return false;
            Volatile.Write(ref codexFixture,new CodexLimitSnapshot(0m,null));
            await Emit("didReceiveSettings",CodexLimitSnapshot.WeeklyAction,"codexWeek");
            var limitUpdate = new[]{await ReadImage(),await ReadImage()}.ToDictionary(x=>x.Context,x=>x.Image);
            if (Volatile.Read(ref codexReads)!=3 ||
                !limitUpdate.TryGetValue("codex5",out var exhausted) || exhausted!="data:image/png;base64,"+Convert.ToBase64String(RenderCodexLimit(0m,false)) ||
                !limitUpdate.TryGetValue("codexWeek",out var missing) || missing!="data:image/png;base64,"+Convert.ToBase64String(RenderCodexLimit(null,true))) return false;
            await Emit("keyDown",CodexLimitSnapshot.FiveHourAction,"codex5");
            await Emit("keyDown",CodexLimitSnapshot.WeeklyAction,"codexWeek");
            await Emit("willDisappear",CodexLimitSnapshot.FiveHourAction,"codex5");
            await Emit("willDisappear",CodexLimitSnapshot.WeeklyAction,"codexWeek");
            await Emit("didReceiveSettings",DiskOverview.FirstAction,"rank");
            var rankAfter = await ReadImage();
            return rankAfter.Context=="rank" && opened.IsEmpty && Volatile.Read(ref codexReads)==3;
        } finally {
            cts.Cancel();try {await receive;}catch(OperationCanceledException){}catch(WebSocketException){}
            Visible.Clear();Last.Clear();RenderedDisk.Clear();Navigation.Reset("a");Navigation.Reset("b");
        }
    }
    // Проверяем контракт LIMORA на полностью вымышленных снимках, не читая данные пользователя.
    static bool CodexLimitSelfTest(string output)
    {
        var now = new DateTimeOffset(2026,12,28,12,0,0,TimeSpan.Zero);
        byte[] Fixture(object windows, DateTimeOffset timestamp, int schema=1, string state="ready", string? timeText=null)
            => JsonSerializer.SerializeToUtf8Bytes(new { schema, observed_at_utc=timeText ?? timestamp.ToString("O",CultureInfo.InvariantCulture), state, windows });
        var complete = new { five_hour=new {remaining_percent=0m}, weekly=new {remaining_percent=100m} };
        var good = Fixture(complete,now);
        if (CodexLimitSnapshot.Parse(good,now)!=new CodexLimitSnapshot(0m,100m) ||
            CodexLimitSnapshot.Parse(Fixture(new {five_hour=new {remaining_percent=0.25m}},now),now)!=new CodexLimitSnapshot(0.25m,null) ||
            CodexLimitSnapshot.Parse(Fixture(new {weekly=new {remaining_percent=19.99m}},now),now)!=new CodexLimitSnapshot(null,19.99m) ||
            CodexLimitSnapshot.Parse(Fixture(new {five_hour=new {remaining_percent=-1},weekly=new {remaining_percent=44}},now),now)!=new CodexLimitSnapshot(null,44m) ||
            CodexLimitSnapshot.Parse(Fixture(new {five_hour=new {remaining_percent="99"},weekly=new {remaining_percent=101}},now),now)!=CodexLimitSnapshot.Unavailable ||
            CodexLimitSnapshot.Parse(Fixture(complete,now.AddSeconds(30)),now)!=new CodexLimitSnapshot(0m,100m) ||
            CodexLimitSnapshot.Parse(Fixture(complete,now.AddMinutes(-6)),now)!=new CodexLimitSnapshot(0m,100m) ||
            CodexLimitSnapshot.Parse(Fixture(complete,now,timeText:"2026-12-28T12:00:00Z"),now)!=new CodexLimitSnapshot(0m,100m))
            return false;
        foreach (var invalid in new[] {
            Fixture(complete,now.AddSeconds(31)), Fixture(complete,now.AddMinutes(-6).AddSeconds(-1)),
            Fixture(complete,now,0), Fixture(complete,now,2), Fixture(complete,now,state:"unavailable"),
            Fixture(complete,now,state:"unknown"), Fixture(complete,now,timeText:"2026-12-28T12:00:00"),
            Fixture(complete,now,timeText:"2026-12-28T12:00:00+02:00"), Encoding.UTF8.GetBytes("{"),
            Encoding.UTF8.GetBytes("null"), Encoding.UTF8.GetBytes("{}"), new byte[CodexLimitSnapshot.MaxBytes+1],
            Encoding.UTF8.GetBytes("{\"schema\":1,\"schema\":2,\"state\":\"ready\"}")
        }) if (CodexLimitSnapshot.Parse(invalid,now)!=CodexLimitSnapshot.Unavailable) return false;
        var fixturePath = Path.Combine(output,$"codex-limit-test-{Guid.NewGuid():N}.json");
        try {
            if (CodexLimitSnapshot.ReadFile(fixturePath,now)!=CodexLimitSnapshot.Unavailable) return false;
            File.WriteAllBytes(fixturePath,good);
            if (CodexLimitSnapshot.ReadFile(fixturePath,now)!=new CodexLimitSnapshot(0m,100m)) return false;
            File.WriteAllBytes(fixturePath,Encoding.UTF8.GetBytes("{"));
            if (CodexLimitSnapshot.ReadFile(fixturePath,now)!=CodexLimitSnapshot.Unavailable) return false;
            File.WriteAllBytes(fixturePath,new byte[CodexLimitSnapshot.MaxBytes+1]);
            if (CodexLimitSnapshot.ReadFile(fixturePath,now)!=CodexLimitSnapshot.Unavailable) return false;
        } finally { File.Delete(fixturePath); }
        var cases = new (string Name, decimal? Remaining, bool Weekly, Color Accent, string Text)[] {
            ("codex-limit-default",null,false,Color.FromArgb(150,160,174),"—"),
            ("codex-five-hour-100",100m,false,Color.FromArgb(74,203,255),"100"),
            ("codex-weekly-100",100m,true,Color.FromArgb(76,226,169),"100"),
            ("codex-five-hour-25",25.5m,false,Color.FromArgb(74,203,255),"25"),
            ("codex-weekly-20",20m,true,Color.FromArgb(76,226,169),"20"),
            ("codex-five-hour-yellow",19.99m,false,Color.FromArgb(255,211,74),"19"),
            ("codex-weekly-10",10m,true,Color.FromArgb(255,211,74),"10"),
            ("codex-weekly-orange",9.99m,true,Color.FromArgb(255,137,55),"9"),
            ("codex-five-hour-5-1",5.1m,false,Color.FromArgb(255,137,55),"5"),
            ("codex-five-hour-red",5m,false,Color.FromArgb(255,87,105),"5"),
            ("codex-weekly-tiny",0.25m,true,Color.FromArgb(255,87,105),"0"),
            ("codex-five-hour-zero",0m,false,Color.FromArgb(255,87,105),"0")
        };
        foreach (var item in cases) {
            if (CodexColor(item.Remaining,item.Weekly)!=item.Accent || CodexText(item.Remaining)!=item.Text) return false;
            byte[] png = RenderCodexLimit(item.Remaining,item.Weekly);
            File.WriteAllBytes(Path.Combine(output,item.Name+".png"),png);
            using var stream = new MemoryStream(png);
            using var image = new Bitmap(stream);
            if (image.Width!=144 || image.Height!=144) return false;
            // Внутри окружности действительно есть цифры нужного цвета, а не только выбранный параметр.
            bool digit = false;
            for (int y=42;y<102 && !digit;y++) for (int x=42;x<102;x++)
                if (image.GetPixel(x,y).ToArgb()==item.Accent.ToArgb()) { digit=true; break; }
            if (!digit) return false;
            if (item.Remaining==100 && image.GetPixel(128,72).ToArgb()!=item.Accent.ToArgb()) return false;
            if (item.Remaining==0 && image.GetPixel(128,72).ToArgb()!=Color.FromArgb(37,49,65).ToArgb()) return false;
            if (item.Remaining==25.5m && (image.GetPixel(111,32).ToArgb()!=item.Accent.ToArgb() ||
                image.GetPixel(32,111).ToArgb()!=Color.FromArgb(37,49,65).ToArgb())) return false;
        }
        return true;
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
            if(!CodexLimitSelfTest(args[1]))return 10;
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
