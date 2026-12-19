#if DEBUG
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Coast;

static class LogoLab
{
    static string N(double n)=>n.ToString("0.####",CultureInfo.InvariantCulture);

    static string Svg(Logo.Design d,bool background){
        var b=new StringBuilder();
        var p=d.Origin;
        var size=d.Size;
        string view=background?$"0 0 {N(size.Width)} {N(size.Height)}":$"{N(p.X-4)} {N(p.Y-29)} {N(d.Width+8)} 258";
        b.AppendLine($"<svg xmlns='http://www.w3.org/2000/svg' viewBox='{view}'>");
        b.AppendLine("<title>"+(d==Logo.Full?"Ultimate 6":"U6")+"</title><defs>");
        if(background){
            var end=Logo.GradientEnd(size);
            b.AppendLine($"<linearGradient id='sky' gradientUnits='userSpaceOnUse' x2='{N(end.X)}' y2='{N(end.Y)}'>");
            for(int i=0;i<Logo.Sky.Length;i++)b.AppendLine($"<stop offset='{N((double)i/(Logo.Sky.Length-1))}' stop-color='{Logo.Sky[i]}'/>");
            b.AppendLine("</linearGradient>");
        }
        b.AppendLine("<linearGradient id='blush' x2='0' y2='1'><stop stop-color='#FFE7F5'/><stop offset='1' stop-color='#FF6FAE'/></linearGradient>");
        b.AppendLine($"<mask id='palm'><rect width='170' height='200' fill='white'/><path d='{Logo.Palm}'/></mask></defs>");
        if(background)b.AppendLine($"<rect width='{N(size.Width)}' height='{N(size.Height)}' fill='url(#sky)'/>");
        foreach(var (path,x) in d.Glyphs)
            b.AppendLine($"<path transform='translate({N(p.X+x)} {N(p.Y)})' fill='white' fill-rule='evenodd' d='{path}'/>");
        b.AppendLine($"<path transform='translate({N(p.X+d.SixLeft)} {N(p.Y-25)}) scale(1.25)' fill='url(#blush)' fill-rule='evenodd' mask='url(#palm)' d='{Logo.Six}'/></svg>");
        return b.ToString().ReplaceLineEndings("\n");
    }

    public static int Run(string output){
        Directory.CreateDirectory(output);
        foreach(var (d,name) in new[]{(Logo.Full,"ultimate6-wordmark"),(Logo.Initials,"u6-monogram")}){
            File.WriteAllText(Path.Combine(output,name+".svg"),Svg(d,true));
            File.WriteAllText(Path.Combine(output,name+"-transparent.svg"),Svg(d,false));
            var v=new DrawingVisual();
            using(var dc=v.RenderOpen())dc.DrawDrawing(Logo.Artwork(d));
            var bmp=new RenderTargetBitmap((int)d.Size.Width,(int)d.Size.Height,96,96,PixelFormats.Pbgra32);
            bmp.Render(v);
            var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs=File.Create(Path.Combine(output,name+".png"));enc.Save(fs);
        }
        return 0;
    }
}
#endif
