using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

// Скорость определяется по накопительным байтовым счётчикам интерфейса маршрута,
// без передачи тестовых пакетов. Трафик локальной сети этого интерфейса также учитывается.
sealed class NetworkMetrics
{
    private record Sample(string Id,long Received,long Sent,long Time);
    private Sample? previous;
    private (double Down,double Up)? rates;
    private long checkedAt;
    internal static (double Down,double Up)? Delta(long oldReceived,long oldSent,long received,long sent,double seconds)
    {
        if(!double.IsFinite(seconds)||seconds<=0||oldReceived<0||oldSent<0||received<oldReceived||sent<oldSent)return null;
        return ((received-oldReceived)*8d/seconds,(sent-oldSent)*8d/seconds);
    }
    internal static (string Value,string Units) FormatRate(double bits)
    {
        if(bits>=1e9)return ((bits/1e9).ToString("0.##",System.Globalization.CultureInfo.InvariantCulture),"Gbps");
        if(bits>=1e6)return ((bits/1e6).ToString("0.#",System.Globalization.CultureInfo.InvariantCulture),"Mbps");
        return ((bits/1e3).ToString("0.#",System.Globalization.CultureInfo.InvariantCulture),"Kbps");
    }
    private static NetworkInterface? ActiveInterface()
    {
        // Эти адреса используются исключительно для локального поиска маршрута в Windows.
        uint destination=BitConverter.ToUInt32(IPAddress.Parse("1.1.1.1").GetAddressBytes());
        var interfaces=NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up&&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback).ToArray();
        if(GetBestInterface(destination,out uint index)==0){
            foreach(var n in interfaces){try{if(n.GetIPProperties().GetIPv4Properties()?.Index==index)return n;}catch(NetworkInformationException){}}
        }
        // IPv6-only: SOCKADDR_IN6, семейство AF_INET6=23, адрес начинается с восьмого байта.
        byte[] sockaddr=new byte[28];sockaddr[0]=23;IPAddress.Parse("2606:4700:4700::1111").GetAddressBytes().CopyTo(sockaddr,8);
        if(GetBestInterfaceEx(sockaddr,out index)==0){
            foreach(var n in interfaces){try{if(n.GetIPProperties().GetIPv6Properties()?.Index==index)return n;}catch(NetworkInformationException){}}
        }
        return null;
    }
    private (double Down,double Up)? ReadRates()
    {
        long now=Stopwatch.GetTimestamp();
        if(checkedAt!=0&&Stopwatch.GetElapsedTime(checkedAt,now)<TimeSpan.FromMilliseconds(500))return rates;
        checkedAt=now;
        try {
            var adapter=ActiveInterface();if(adapter is null){previous=null;rates=null;return null;}
            var stats=adapter.GetIPStatistics();var sample=new Sample(adapter.Id,stats.BytesReceived,stats.BytesSent,Stopwatch.GetTimestamp());
            rates=previous is { } p && p.Id==sample.Id?Delta(p.Received,p.Sent,sample.Received,sample.Sent,Stopwatch.GetElapsedTime(p.Time,sample.Time).TotalSeconds):null;
            previous=sample;return rates;
        }catch(NetworkInformationException){previous=null;rates=null;return null;}
         catch(InvalidOperationException){previous=null;rates=null;return null;}
    }
    public MetricCard Read(string kind)
    {
        string name=kind=="download"?"NET ↓":"NET ↑";
        if(ReadRates() is not { } pair)return new(name,null,"NO SAMPLE",null,true);
        var (value,units)=FormatRate(kind=="download"?pair.Down:pair.Up);
        return new(name,null,units,value,true);
    }
    [DllImport("iphlpapi.dll")] private static extern uint GetBestInterface(uint destination,out uint index);
    [DllImport("iphlpapi.dll")] private static extern uint GetBestInterfaceEx([In] byte[] destination,out uint index);
}
