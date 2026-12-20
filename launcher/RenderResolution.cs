using System.Globalization;
using System.Runtime.InteropServices;
using static Coast.Loc;

namespace Coast;

sealed partial class Configuration
{
    // Match the launcher's primary-monitor default. The engine can only take
    // sizes on its mode list, otherwise it retains its console default.
    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int index);

    internal (int Width,int Height) OutputSize {
        get {
            string value=this["resolution"];
            if(value=="default" && this["lmb_profile"]=="Default") {
                string screen=$"{GetSystemMetrics(0)}x{GetSystemMetrics(1)}";
                if(Catalog.Keys["resolution"].Values.Contains(screen))value=screen;
            }
            if(value=="default")return this["console"]=="series-s"?(1920,1080):(3840,2160);
            var pair=value.Split('x');
            return (int.Parse(pair[0],CultureInfo.InvariantCulture),int.Parse(pair[1],CultureInfo.InvariantCulture));
        }
    }

    internal string ScaleMode=>this["upscaler"]=="dlss-rr" && this["rr_mode"]!="default"?
        this["rr_mode"]:this["upscaler_mode"];

    double AutomaticScale {
        get {
            var (width,height)=OutputSize;
            if(this["upscaler"]=="off")return (width,height) is (3440,1440) or (5120,1440) or (5120,2160)?1:2.0/3;
            double mode=ScaleMode switch {
                "native"=>1, "ultra quality"=>.77, "quality"=>2.0/3, "balanced"=>.58,
                "ultra performance"=>1.0/3, _=>.5
            };
            return Math.Min(mode,4096.0/width);
        }
    }

    // Nominal heights preserve both dimensions through the upscaler grid.
    // 1440p Balanced is 835.2 before alignment, giving 1488 x 832.
    static int Pixels(string value)=>int.Parse(value.AsSpan(0,value.Length-1),CultureInfo.InvariantCulture);
    internal bool Pinned=>this["internal_resolution"]!="default";
    internal (int Width,int Height) RenderSize(string? choice=null) {
        var (w,h)=OutputSize;
        choice??=this["internal_resolution"];
        double cap=4096.0/Math.Max(w,h);
        double scale=(float)(choice=="default"?AutomaticScale:Math.Min(cap,Math.Min(h,Pixels(choice))/(double)h));
        if(this["upscaler"]=="off")
            return ((int)Math.Round(w*scale),(int)Math.Round(h*scale));
        scale=Math.Min(cap,scale);
        int Side(int n)=>Math.Clamp((int)Math.Floor(n*scale/16+.5),1,n/16)*16;
        return (Side(w),Side(h));
    }

    internal string InternalLabel(string choice) {
        var (w,h)=RenderSize(choice);
        string dims=$"{w} × {h}";
        if(choice=="default")return T("Auto","Auto")+" · "+dims;
        return Pixels(choice)>h+8?$"{choice} → {dims}":dims;
    }

    string[] InternalChoices() {
        var (w,h)=OutputSize;
        int maximum=Math.Min(h,(int)(4096.0/Math.Max(w,h)*h));
        var active=this["internal_resolution"];
        var result=new List<string>{"default"};
        var seen=new HashSet<(int,int)>();
        if(Pinned)seen.Add(RenderSize());
        foreach(var value in Catalog.Keys["internal_resolution"].Values.Skip(1)) {
            int n=Pixels(value);
            if(value==active || (n<=maximum && n is 480 or 540 or 624 or 720 or 832 or 900 or 936 or 960 or 1080 or 1152 or 1248 or 1440 or 1620 or 1800 or 2160 && seen.Add(RenderSize(value))))
                result.Add(value);
        }
        return result.ToArray();
    }

    void LinkResolution(string key,string value) {
        if(key=="resolution" && !Pinned) {
            var target=(int)Math.Round(OutputSize.Height*AutomaticScale,MidpointRounding.AwayFromZero);
            // Native on a half row cannot round up beyond the old output.
            // Keep the old grid row without sacrificing a column on resize.
            if(this["upscaler"]!="off" && AutomaticScale==1 && target%16==8)target--;
            var anchor=target.ToString(CultureInfo.InvariantCulture)+"p";
            if(!Catalog.Keys["internal_resolution"].Values.Contains(anchor))
                throw new InvalidOperationException("Unsupported internal resolution "+anchor);
            draft["internal_resolution"]=anchor;
        } else if(key is "upscaler_mode" or "rr_mode" or "scaling_mode") {
            draft["internal_resolution"]="default";
        } else if(key=="internal_resolution" && value!="default" && this["scaling_mode"] is not ("default" or "1/1")) {
            draft["scaling_mode"]="1/1";
        }
    }
}
