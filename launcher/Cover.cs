using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Coast;

public sealed class Cover : FrameworkElement
{
    // Optional owner-provided image, kept out of the distribution.
    static readonly BitmapSource? SettingsImage=LoadImage();
    static BitmapSource? LoadImage() {
        var path=System.IO.Path.Combine(AppContext.BaseDirectory,"Art","Settings.png");
        if(!System.IO.File.Exists(path))return null;
        try {
            using var stream=System.IO.File.OpenRead(path);
            var image=BitmapFrame.Create(stream,BitmapCreateOptions.IgnoreColorProfile,BitmapCacheOption.OnLoad);
            image.Freeze();
            return image;
        }catch(Exception e) when(e is System.IO.IOException or FormatException or NotSupportedException or UnauthorizedAccessException){
            return null;
        }
    }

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

    // The supplied 2558×1440 frame has an unobstructed palm canopy between
    // the settings rows and the controller prompts. Reuse that area at source
    // resolution and match the exposed sky with samples along its diagonal.
    static readonly Brush Sky=new LinearGradientBrush {
        StartPoint=new Point(0,1), EndPoint=new Point(1,0),
        GradientStops={
            new(C("4D285D"),0),new(C("4D285D"),.125),new(C("562D63"),.218),
            new(C("60356D"),.31),new(C("6A3B76"),.386),new(C("76437D"),.5),
            new(C("884C8B"),.586),new(C("995394"),.67),new(C("A85CA1"),.777),
            new(C("B360A7"),.84),new(C("B360A7"),1)
        }
    };
    static BitmapImage CoverBackground() {
        var image=new Uri("pack://application:,,,/Art/SettingsReference.png");
        try{return new BitmapImage(image);}
        catch(System.IO.IOException){return new BitmapImage(new Uri("pack://application:,,,/Art/Boulevard.png"));}
    }
    public static BitmapImage BackgroundImage { get; }=CoverBackground();
    static readonly ImageBrush Palms=new(BackgroundImage){
        ViewboxUnits=BrushMappingMode.RelativeToBoundingBox,
        Viewbox=new Rect(1295d/2558,650d/1440,1263d/2558,697d/1440),Stretch=Stretch.Fill
    };
    static readonly Brush TopFade=new LinearGradientBrush(Colors.Transparent,Colors.White,new Point(0,0),new Point(0,.1));
    static readonly Brush EdgeFade=new LinearGradientBrush(Colors.Transparent,Colors.White,new Point(0,0),new Point(.1,0));

    protected override void OnRender(DrawingContext dc) {
        double w=ActualWidth,h=ActualHeight;
        if(w<=0 || h<=0)return;
        var bounds=new Rect(0,0,w,h);
        dc.PushClip(new RectangleGeometry(bounds));
        if(SettingsImage is {} image){
            double s=Math.Max(w/image.PixelWidth,h/image.PixelHeight);
            double x=image.PixelWidth*s,y=image.PixelHeight*s;
            dc.DrawImage(image,new Rect((w-x)/2,(h-y)/2,x,y));
        }else{
            dc.DrawRectangle(Sky,null,bounds);
            double palmWidth=Math.Min(w*.494,h*1.05);
            double palmHeight=Math.Min(h*.516,palmWidth*.63);
            var view=new Rect(w-palmWidth,h-palmHeight,palmWidth,palmHeight);
            dc.PushOpacityMask(TopFade);
            dc.PushOpacityMask(EdgeFade);
            dc.DrawRectangle(Palms,null,view);
            dc.Pop();
            dc.Pop();
        }
        dc.Pop();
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
