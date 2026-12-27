using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

enum CardStyle { Metric, Folder, Back, Blank }
record MetricCard(string Label, int? Percent, string Detail, string? RateValue = null, bool IsRate = false, CardStyle Style = CardStyle.Metric, int AlertLevel = 0);

// Системные счётчики Windows: один замер на интервал, без отдельных процессов и внешних библиотек.
sealed class SystemMetrics : IDisposable
{
    private (ulong Idle, ulong Total)? cpuBaseline;
    private long cpuAt;
    private int? cpuUsage;
    private IntPtr gpuQuery, gpuCounter;
    private long gpuAttemptAt, gpuAt;
    private int? gpuUsage;
    private const uint MoreData = 0x800007D2, DoubleFormat = 0x200, NoCap100 = 0x8000;

    public MetricCard Read(string kind) => kind switch {
        "cpu" => new("CPU", ReadCpu(), "TOTAL LOAD"),
        "ram" => ReadMemory(),
        "gpu" => new("GPU", ReadGpu(), "ENGINE MAX"),
        _ => new("?", null, "UNAVAILABLE")
    };

    static ulong Value(FILETIME t) => ((ulong)(uint)t.dwHighDateTime << 32) | (uint)t.dwLowDateTime;
    internal static int? CpuDelta(ulong previousIdle, ulong previousTotal, ulong idle, ulong total)
    {
        if(total <= previousTotal || idle < previousIdle) return null;
        ulong elapsed=total-previousTotal, idleElapsed=idle-previousIdle;
        if(idleElapsed>elapsed)return null;
        return (int)Math.Clamp(Math.Round((1.0-(double)idleElapsed/elapsed)*100),0,100);
    }
    private int? ReadCpu()
    {
        long now=Stopwatch.GetTimestamp();
        if(cpuBaseline.HasValue && Stopwatch.GetElapsedTime(cpuAt,now)<TimeSpan.FromMilliseconds(500))return cpuUsage;
        if(!GetSystemTimes(out var idle,out var kernel,out var user)){cpuBaseline=null;cpuUsage=null;return null;}
        var pair=(Idle:Value(idle),Total:Value(kernel)+Value(user));
        cpuUsage=cpuBaseline is { } old?CpuDelta(old.Idle,old.Total,pair.Idle,pair.Total):null;
        cpuBaseline=pair;cpuAt=now;return cpuUsage;
    }
    private static MetricCard ReadMemory()
    {
        var data=new MemoryStatus { Length=(uint)Marshal.SizeOf<MemoryStatus>() };
        if(!GlobalMemoryStatusEx(ref data)||data.TotalPhys==0||data.AvailPhys>data.TotalPhys)return new("RAM",null,"UNAVAILABLE");
        var used=data.TotalPhys-data.AvailPhys;
        return new("RAM",(int)Math.Clamp(Math.Round(100.0*used/data.TotalPhys),0,100),$"{used/1073741824d:0.#} GB USED");
    }
    // Каждый процесс публикует отдельную нагрузку одного движка. Складываем по LUID/движку,
    // затем показываем наиболее занятый движок среди всех адаптеров, а не сумму процентов разных GPU.
    internal static int? AggregateGpu(IEnumerable<(string Name,double Value)> values)
    {
        var groups=new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
        foreach(var (name,value) in values){
            if(!double.IsFinite(value)||value<0||!name.StartsWith("pid_",StringComparison.OrdinalIgnoreCase))continue;
            int start=name.IndexOf("_luid_",StringComparison.OrdinalIgnoreCase);
            if(start<4)continue;string engine=name[start..];int suffix=engine.IndexOf('#');if(suffix>=0)engine=engine[..suffix];
            if(!engine.Contains("_eng_",StringComparison.OrdinalIgnoreCase))continue;
            groups.TryGetValue(engine,out double previous);groups[engine]=previous+value;
        }
        return groups.Count==0?null:(int)Math.Clamp(Math.Round(groups.Values.Max()),0,100);
    }
    private int? ReadGpu()
    {
        long now=Stopwatch.GetTimestamp();
        if(gpuQuery==IntPtr.Zero){
            if(gpuAttemptAt!=0&&Stopwatch.GetElapsedTime(gpuAttemptAt,now)<TimeSpan.FromSeconds(30))return null;
            gpuAttemptAt=now;
            if(PdhOpenQuery(null,UIntPtr.Zero,out gpuQuery)!=0){gpuQuery=IntPtr.Zero;return null;}
            if(PdhAddEnglishCounter(gpuQuery,@"\GPU Engine(*)\Utilization Percentage",UIntPtr.Zero,out gpuCounter)!=0){CloseGpu();return null;}
        }
        if(gpuAt!=0&&Stopwatch.GetElapsedTime(gpuAt,now)<TimeSpan.FromMilliseconds(500))return gpuUsage;
        bool first=gpuAt==0;gpuAt=now;
        if(PdhCollectQueryData(gpuQuery)!=0){gpuUsage=null;return null;}
        if(first)return null;
        uint bytes=0,count=0;uint status=PdhGetFormattedCounterArray(gpuCounter,DoubleFormat|NoCap100,ref bytes,out count,IntPtr.Zero);
        if(status!=MoreData||bytes==0||bytes>16*1024*1024){gpuUsage=null;return null;}
        IntPtr buffer=Marshal.AllocHGlobal((int)bytes);
        try {
            uint capacity=bytes;status=PdhGetFormattedCounterArray(gpuCounter,DoubleFormat|NoCap100,ref capacity,out count,buffer);
            int stride=Marshal.SizeOf<PdhItem>();
            if(status!=0||count>(uint)(bytes/stride)){gpuUsage=null;return null;}
            var values=new List<(string,double)>((int)count);
            for(int i=0;i<count;i++){
                var item=Marshal.PtrToStructure<PdhItem>(IntPtr.Add(buffer,i*stride));
                if(item.Value.Status is not (0 or 1)||item.Name==IntPtr.Zero)continue;
                string? name=Marshal.PtrToStringUni(item.Name);if(name is not null)values.Add((name,item.Value.Value));
            }
            gpuUsage=AggregateGpu(values);return gpuUsage;
        }finally{Marshal.FreeHGlobal(buffer);}
    }
    private void CloseGpu(){if(gpuQuery!=IntPtr.Zero)PdhCloseQuery(gpuQuery);gpuQuery=IntPtr.Zero;gpuCounter=IntPtr.Zero;gpuAt=0;gpuUsage=null;}
    public void Dispose()=>CloseGpu();
    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus {public uint Length,MemoryLoad;public ulong TotalPhys,AvailPhys,TotalPageFile,AvailPageFile,TotalVirtual,AvailVirtual,AvailExtendedVirtual;}
    [StructLayout(LayoutKind.Sequential)] private struct PdhValue {public uint Status;public double Value;}
    [StructLayout(LayoutKind.Sequential)] private struct PdhItem {public IntPtr Name;public PdhValue Value;}
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetSystemTimes(out FILETIME idle,out FILETIME kernel,out FILETIME user);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus data);
    [DllImport("pdh.dll",EntryPoint="PdhOpenQueryW",CharSet=CharSet.Unicode)] private static extern uint PdhOpenQuery(string? dataSource,UIntPtr userData,out IntPtr query);
    [DllImport("pdh.dll",EntryPoint="PdhAddEnglishCounterW",CharSet=CharSet.Unicode)] private static extern uint PdhAddEnglishCounter(IntPtr query,string path,UIntPtr userData,out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll",EntryPoint="PdhGetFormattedCounterArrayW")] private static extern uint PdhGetFormattedCounterArray(IntPtr counter,uint format,ref uint bytes,out uint count,IntPtr buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
}
