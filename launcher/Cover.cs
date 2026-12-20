using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Coast;

public sealed class Cover : FrameworkElement
{
    static Color C(string value)=>(Color)ColorConverter.ConvertFromString("#"+value);

    // Up to the 1550×890 design size the interface follows the window linearly.
    // Beyond it, it grows more slowly, so higher monitor resolutions gain detail and
    // free space instead of only enlarging every control. Density keeps everything a
    // little more compact: about 3.5 % at 1280×800, 6 % at 1920×1080 and 10 % at
    // 2560×1440 fullscreen compared with 1.4.1.
    const double Density=.965, Growth=.86;
    internal static double Scale(double w,double h) {
        double fit=Math.Min(w/1550,h/890);
        double grown=fit>1?Math.Pow(fit,Growth):fit;
        return Math.Min(Math.Min(w/970,h/630),Math.Clamp(grown*Density,.75,2.4));
    }

    static readonly Brush Sky=new LinearGradientBrush {
        StartPoint=new Point(0,1), EndPoint=new Point(1,0),
        GradientStops={
            new(C("4D285D"),0),new(C("4D285D"),.125),new(C("562D63"),.218),
            new(C("60356D"),.31),new(C("6A3B76"),.386),new(C("76437D"),.5),
            new(C("884C8B"),.586),new(C("995394"),.67),new(C("A85CA1"),.777),
            new(C("B360A7"),.84),new(C("B360A7"),1)
        }
    };
    // A single frozen scene also supplies the sidebar and info cards.
    public static BitmapSource BackgroundImage { get; }=PalmScene.Draw(Sky);

    protected override void OnRender(DrawingContext dc) {
        if(ActualWidth>0 && ActualHeight>0)
            dc.DrawImage(BackgroundImage,new Rect(0,0,ActualWidth,ActualHeight));
    }

#if DEBUG
    internal static DrawingVisual IconArt(int size) {
        var v=new DrawingVisual();
        using var dc=v.RenderOpen();
        var bounds=new Rect(0,0,size,size);
        dc.PushClip(new RectangleGeometry(bounds,size*.19,size*.19));
        Logo.Draw(dc,Logo.SmallBadge,bounds,new Rect(40,40,432,432));
        dc.Pop();
        return v;
    }
#endif
}
