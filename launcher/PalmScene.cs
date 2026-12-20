using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Coast;

static class PalmScene
{
    // Design units match the launcher's original 1440p background.
    public static BitmapSource Draw(Brush sky) {
        var scene = new DrawingVisual();
        using (var dc = scene.RenderOpen()) {
            dc.DrawRectangle(sky,null,new Rect(0,0,2560,1440));
            Tree(dc,1518,1270,162,-66,.17,103);
            Tree(dc,1760,1135,223,31,.20,102);
            Tree(dc,2008,1072,242,-33,.21,101);
            Tree(dc,2440,1150,198,66,.23,104);
            Tree(dc,1670,1156,201,-58,.33,9);
            Tree(dc,2248,976,279,-63,.38,3);
            Tree(dc,2530,782,316,-35,.42,8);
            Tree(dc,1904,842,344,126,.49,4);
        }
        var result = new RenderTargetBitmap(2560,1440,96,96,PixelFormats.Pbgra32);
        result.Render(scene);
        result.Freeze();
        return result;
    }

    static void Tree(DrawingContext dc,double x,double y,double size,double lean,double opacity,int seed) {
        var rng = new Random(seed);
        var shape = new StreamGeometry { FillRule=FillRule.Nonzero };
        using (var pen=shape.Open()) {
            // Tapered leaflets swept along each frond. Keep a consistent winding
            // so that overlapping blades form an unbroken silhouette.
            void leaf(Point a,Vector drop,double width) {
                var across = new Vector(-drop.Y,drop.X);
                across.Normalize();
                var tip = a+drop;
                var mid = a+new Vector(drop.X*.77,drop.Y*.34);
                pen.BeginFigure(a-across*width,true,true);
                pen.QuadraticBezierTo(mid-across*width,tip,true,false);
                pen.QuadraticBezierTo(mid+across*width,a+across*width,true,false);
            }
            double baseX=x+lean;
            pen.BeginFigure(new Point(x-size*.032,y),true,true);
            pen.QuadraticBezierTo(new Point(baseX,y+size*.7),new Point(baseX-size*.07,1490),true,false);
            pen.LineTo(new Point(baseX+size*.07,1490),true,false);
            pen.QuadraticBezierTo(new Point(baseX+size*.08,y+size*.7),new Point(x+size*.032,y),true,false);
            // Opening spear leaves, side fronds and the older hanging leaves
            // have different curves. Avoid equally spaced, mirrored crowns.
            (double x,double y,double rise)[] fronds = [
                (-.24,-.58,.43),(.16,-.71,.48),(.47,-.57,.53),(-.58,-.38,.49),
                (-.85,-.16,.41),(.83,-.24,.49),(.98,.13,.34),(-1,.11,.33),
                (-.80,.36,.25),(.71,.48,.23),(-.48,.61,.12),(.39,.66,.16),
                (-.24,.57,.10),(.10,.51,.08),(-.57,.08,.23),(.50,.07,.29)
            ];
            foreach(var (fx,fy,rise) in fronds) {
                double dx=size*(fx+.14*rng.NextDouble()-.07);
                double dy=size*(fy+.19*rng.NextDouble()-.095);
                double height=size*rise*(.74+.30*rng.NextDouble());
                Point Spine(double t)=>new(x+dx*t*(1.34-.34*t),y+t*dy-4*height*t*(1-t));
                Point last=Spine(0);
                for(int j=1;j<=38;j++) {
                    double t=j/38d;
                    var pt=Spine(t);
                    var tangent=pt-last;
                    tangent.Normalize();
                    var normal=new Vector(-tangent.Y,tangent.X);
                    double w=size*(.018-.016*t);
                    pen.BeginFigure(last-normal*w,true,true);
                    pen.LineTo(pt-normal*w,true,false);
                    pen.LineTo(pt+normal*w,true,false);
                    pen.LineTo(last+normal*w,true,false);
                    double span=size*(.24-.12*t)*(.68+.47*rng.NextDouble())*Math.Pow(Math.Sin(t*Math.PI),.48);
                    foreach(var side in new[]{-1,1}) {
                        var drop=tangent*(span*.65)+normal*(span*.60*side)+new Vector(Math.Sign(dx)*span*.10,span*.42);
                        if(drop.Length>.01)leaf(pt,drop,size*(.015+.009*rng.NextDouble())*(1-.63*t));
                    }
                    last=pt;
                }
            }
        }
        shape.Freeze();
        dc.PushOpacity(opacity);
        dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(32,13,51)),null,shape);
        dc.Pop();
    }
}
