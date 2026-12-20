using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Coast;

// What the launcher reads about this PC, without WMI and without sending anything anywhere by itself:
// the graphics adapters Windows uses (DXGI), the processor, memory and Windows build. The bug report
// shows these to the player before anything is sent; the NVIDIA shader heap takes its size from them.
internal static class Hardware
{
    internal sealed record Adapter(string Name,uint Vendor,long Memory,string? Driver)
    {
        internal bool Nvidia=>Vendor==0x10DE;
        internal string MemoryText=>Memory>0?$"{Math.Round(Memory/(double)(1L<<30)):0} GB":"";
    }

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct AdapterDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Description;
        public uint VendorId,DeviceId,SubSysId,Revision;
        public nuint DedicatedVideoMemory,DedicatedSystemMemory,SharedSystemMemory;
        public uint LuidLow; public int LuidHigh;
        public uint Flags;
    }

    // Vtable order of IDXGIObject, IDXGIFactory and IDXGIFactory1; the unused slots are never called.
    [ComImport,Guid("770aae78-f26f-4dba-a829-253c83d1b387"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFactory
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index,[MarshalAs(UnmanagedType.Interface)] out IAdapter adapter);
    }
    // IDXGIObject, IDXGIAdapter and IDXGIAdapter1.
    [ComImport,Guid("29038f61-3839-4626-91fd-086879011a05"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAdapter
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumOutputs(); void GetDesc();
        [PreserveSig] int CheckInterfaceSupport(in Guid device,out long version);
        [PreserveSig] int GetDesc1(out AdapterDesc desc);
    }
    [DllImport("dxgi.dll")]
    static extern int CreateDXGIFactory1(in Guid riid,[MarshalAs(UnmanagedType.Interface)] out IFactory factory);
    static readonly Guid FactoryId=new("770aae78-f26f-4dba-a829-253c83d1b387"), DeviceId=new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    const uint SoftwareAdapter=2;

    static Adapter[]? adapters;
    internal static Adapter[] Adapters=>adapters??=ReadAdapters();
    internal static void Forget()=>adapters=null;

    static Adapter[] ReadAdapters() {
        var list=new List<Adapter>();
        try {
            if(CreateDXGIFactory1(FactoryId,out var factory)<0)return [];
            try {
                for(uint i=0;i<16 && factory.EnumAdapters1(i,out var adapter)>=0;i++) {
                    try {
                        if(adapter.GetDesc1(out var desc)<0 || (desc.Flags&SoftwareAdapter)!=0)continue;
                        string? driver=adapter.CheckInterfaceSupport(DeviceId,out long umd)>=0?DriverText(desc.VendorId,umd):null;
                        if(list.Any(a=>a.Name==desc.Description.Trim() && a.Memory==(long)desc.DedicatedVideoMemory))continue;
                        list.Add(new(desc.Description.Trim(),desc.VendorId,(long)desc.DedicatedVideoMemory,driver));
                    } finally { Marshal.ReleaseComObject(adapter); }
                }
            } finally { Marshal.ReleaseComObject(factory); }
        } catch(Exception e) when(e is DllNotFoundException or EntryPointNotFoundException or COMException or InvalidCastException) { }
        return list.ToArray();
    }

    // The user-mode driver version a.b.c.d; NVIDIA's own number is the last five digits (32.0.15.9144 = 591.44).
    internal static string DriverText(uint vendor,long umd) {
        int a=(int)(umd>>48&0xFFFF), b=(int)(umd>>32&0xFFFF), c=(int)(umd>>16&0xFFFF), d=(int)(umd&0xFFFF);
        string raw=$"{a}.{b}.{c}.{d}";
        if(vendor!=0x10DE)return raw;
        int nv=c%10*10000+d;
        return $"{nv/100}.{nv%100:00} ({raw})";
    }

    // The largest NVIDIA adapter, as the engine's own launcher picks the shader heap: 0 without one.
    internal static long NvidiaMemory=>Adapters.Where(a=>a.Nvidia).Select(a=>a.Memory).DefaultIfEmpty(RegistryNvidiaMemory()).Max();
    internal static bool HasNvidia=>Adapters.Any(a=>a.Nvidia) || RegistryNvidiaMemory()>0;

    // The adapters' qwMemorySize in their driver keys, as LMB's setup.ps1 reads it (for a PC where DXGI fails).
    static long RegistryNvidiaMemory() {
        long most=0;
        try {
            using var cls=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if(cls==null)return 0;
            foreach(var name in cls.GetSubKeyNames().Where(n=>n.Length==4 && n.All(char.IsAsciiDigit))) {
                try {
                    using var key=cls.OpenSubKey(name);
                    if(key?.GetValue("DriverDesc") is not string desc || !desc.Contains("NVIDIA",StringComparison.OrdinalIgnoreCase))continue;
                    long size=key.GetValue("HardwareInformation.qwMemorySize") switch {
                        long q=>q, byte[] {Length:8} b=>BitConverter.ToInt64(b), int dword=>(uint)dword, byte[] {Length:4} b4=>BitConverter.ToUInt32(b4), _=>0
                    };
                    most=Math.Max(most,size);
                } catch(Exception e) when(e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { }
            }
        } catch(Exception e) when(e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { }
        return most;
    }

    internal static string Processor {
        get {
            try {
                using var key=Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                if(key?.GetValue("ProcessorNameString") is string name && name.Trim().Length>0)
                    return System.Text.RegularExpressions.Regex.Replace(name.Trim(),@"\s{2,}"," ")+$" · {Environment.ProcessorCount} "+Loc.Translate("Threads");
            } catch(Exception e) when(e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { }
            return Environment.ProcessorCount+" "+Loc.Translate("Threads");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus { public uint Length,Load; public ulong Total,Free,TotalPage,FreePage,TotalVirtual,FreeVirtual,FreeExtended; }
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    internal static string Memory {
        get {
            var m=new MemoryStatus{Length=(uint)Marshal.SizeOf<MemoryStatus>()};
            return GlobalMemoryStatusEx(ref m)?$"{Math.Round(m.Total/(double)(1L<<30)):0} GB":"";
        }
    }

    internal static string Windows {
        get {
            try {
                using var key=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                int.TryParse(key?.GetValue("CurrentBuild") as string,out int build);
                string edition=(key?.GetValue("EditionID") as string) switch {"Professional"=>"Pro","Core"=>"Home","Enterprise"=>"Enterprise","Education"=>"Education",string other=>other,_=>""};
                string release=key?.GetValue("DisplayVersion") as string ?? "";
                string ubr=key?.GetValue("UBR") is int u?"."+u:"";
                if(build>0)return $"Windows {(build>=22000?11:10)} {edition} {release} (Build {build}{ubr})".Replace("  "," ");
            } catch(Exception e) when(e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { }
            return RuntimeInformation.OSDescription;
        }
    }
}
