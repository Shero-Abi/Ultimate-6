using System.Windows;
using System.Windows.Media;

namespace Coast;

// Lettering and a single palm are paths, shared by the WPF artwork and SVG export.
static class Logo
{
    internal const string U="M0 0 H63 V122 Q63 144 79 144 Q95 144 95 122 V0 H158 V124 Q158 200 79 200 Q0 200 0 124 Z";
    const string L="M0 0 H64 V145 H125 V200 H0 Z";
    const string T="M0 0 H152 V55 H108 V200 H44 V55 H0 Z";
    const string I="M0 0 H68 V200 H0 Z";
    const string M="M0 200 V0 H66 L104 64 L142 0 H208 V200 H146 V105 L104 174 L62 105 V200 Z";
    const string A="M0 200 L63 0 H129 L192 200 H125 L118 171 H74 L67 200 Z M85 125 H107 L96 78 Z";
    const string E="M0 0 H134 V52 H62 V75 H124 V124 H62 V148 H134 V200 H0 Z";
    internal const string Six="M76 0 H154 L99 69 C145 65 170 93 170 130 C170 174 135 200 84 200 C32 200 0 171 0 130 Q0 100 24 68 Z M63 131 C63 159 106 159 106 131 C106 103 63 103 63 131 Z";
    internal const double SixX=1242;
    internal static readonly (string path,double x)[] Letters=[
        (U,0),(L,171),(T,267),(I,432),(M,513),(A,734),(T,898),(E,1063)
    ];

    // A single palm follows the inside curve of the 6.
    internal const string Palm=
        "M31 176 Q27 138 48 99 Q31 105 16 132 Q13 108 33 97 Q22 94 6 104 Q18 81 45 89 "+
        "Q36 75 13 73 Q39 62 52 84 C52 61 67 43 92 42 Q66 59 61 83 "+
        "C78 66 101 62 121 77 Q96 73 70 89 Q104 83 121 108 Q91 92 64 99 "+
        "Q75 104 76 121 Q67 109 56 105 Q42 133 47 181 Z";
    internal sealed class Design(bool initial) {
        internal readonly Size Size=initial?new(512,512):new(1600,580);
        internal readonly double SixLeft=initial?174:SixX+10;
        internal readonly (string path,double x)[] Glyphs=initial?[(U,0)]:Letters;
        internal double Width=>SixLeft+170*1.25;
        internal Point Origin=>new((Size.Width-Width)/2,Size.Height/2-100);
    }
    internal static readonly Design Full=new(false), Initials=new(true);

    // Samples from the blue upper left to the pink lower right of the supplied artwork.
    internal static readonly string[] Sky=["#1241C5","#5349BF","#8D53B6","#CB5FAB","#FE69A2"];
    internal static Point GradientEnd(Size size) {
        // Keep the color at each corner constant for both the square and wide versions.
        double x=.41/size.Width, y=.76/size.Height;
        return new Point(x/(x*x+y*y),y/(x*x+y*y));
    }
    static LinearGradientBrush Gradient(Size size,string[] colors) {
        var brush=new LinearGradientBrush{MappingMode=BrushMappingMode.Absolute,StartPoint=new Point(0,0),
            EndPoint=GradientEnd(size)};
        for(int i=0;i<colors.Length;i++)
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(colors[i]),(double)i/(colors.Length-1)));
        return brush;
    }
    internal static Geometry Glyph(string path,double x) {
        var shape=Geometry.Parse("F0 "+path).Clone();
        shape.Transform=new TranslateTransform(x,0);
        return shape;
    }
    static DrawingGroup SidebarLettering(Design design) {
        var group=new DrawingGroup();
        using(var dc=group.Open()){
            foreach(var (path,x) in design.Glyphs)dc.DrawGeometry(Brushes.White,null,Glyph(path,x));
            dc.PushTransform(new TranslateTransform(design.SixLeft,-25));
            dc.PushTransform(new ScaleTransform(1.25,1.25));
            var six=new CombinedGeometry(GeometryCombineMode.Exclude,Glyph(Six,0),Geometry.Parse(Palm));
            var blush=new LinearGradientBrush(Color.FromRgb(255,231,245),Color.FromRgb(255,111,174),90);
            dc.DrawGeometry(blush,null,six);
            dc.Pop();dc.Pop();
        }
        group.Freeze();
        return group;
    }
    internal static readonly DrawingGroup Lettering=SidebarLettering(Full);
    internal static readonly DrawingGroup Monogram=SidebarLettering(Initials);
    internal static DrawingGroup Artwork(Design design) {
        var group=new DrawingGroup();
        using(var dc=group.Open()){
            dc.DrawRectangle(Gradient(design.Size,Sky),null,new Rect(design.Size));
            dc.PushTransform(new TranslateTransform(design.Origin.X,design.Origin.Y));
            dc.DrawDrawing(design==Initials?Monogram:Lettering);
            dc.Pop();
        }
        group.Freeze();
        return group;
    }
    internal static readonly DrawingGroup SmallBadge=Artwork(Initials);

    internal static void Draw(DrawingContext dc,DrawingGroup artwork,Rect destination,Rect source) {
        dc.PushTransform(new TranslateTransform(destination.Left,destination.Top));
        dc.PushTransform(new ScaleTransform(destination.Width/source.Width,destination.Height/source.Height));
        dc.PushTransform(new TranslateTransform(-source.Left,-source.Top));
        dc.DrawDrawing(artwork);
        dc.Pop();dc.Pop();dc.Pop();
    }
}

public sealed class Mark : FrameworkElement
{
    protected override Size MeasureOverride(Size available) {
        double h=double.IsNaN(Height)?40:Height;
        return new Size(h*Logo.Monogram.Bounds.Width/Logo.Monogram.Bounds.Height,h);
    }
    protected override void OnRender(DrawingContext dc)=>
        Logo.Draw(dc,Logo.Monogram,new Rect(RenderSize),Logo.Monogram.Bounds);
}

public sealed class Wordmark : FrameworkElement
{
    protected override void OnRender(DrawingContext dc) {
        var ink=Logo.Lettering.Bounds;
        double h=ActualWidth*ink.Height/ink.Width;
        Logo.Draw(dc,Logo.Lettering,new Rect(0,(ActualHeight-h)/2,ActualWidth,h),ink);
    }
}
