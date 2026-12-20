using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Coast;

// F1 and the settings thumbnail share a sample. The live engine uses completed frames.
static class OverlaySample
{
    static readonly Typeface Face=new(new FontFamily("Bahnschrift"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Condensed);
    static readonly SolidColorBrush Pink=new SolidColorBrush(Color.FromRgb(255,112,183));
    static readonly Brush Soft=new SolidColorBrush(Color.FromRgb(213,201,231));
    static readonly SolidColorBrush Purple=new SolidColorBrush(Color.FromRgb(189,145,255));
    static readonly BitmapImage Graph=new(new Uri("pack://application:,,,/Preview/graph.png"));
    static readonly BitmapImage Metrics=new(new Uri("pack://application:,,,/Preview/metrics.png"));

    // Same -10 degree skew as the top navigation in Theme.xaml. Text stays upright.
    const double TabAngle=-10;
    static readonly double Slope=Math.Tan(-TabAngle*Math.PI/180);

    static Geometry Cut(double x,double y,double w,double h,double cut) {
        var shape=new StreamGeometry();
        using var c=shape.Open();
        c.BeginFigure(new Point(x+cut,y),true,true);
        c.PolyLineTo([new(x+w,y),new(x+w,y+h-cut),new(x+w-cut,y+h),new(x,y+h),new(x,y+cut)],true,false);
        return shape;
    }

    static void Text(DrawingContext dc,string text,double x,double y,double w,double size,Brush ink) {
        var t=new FormattedText(text,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,Face,size,ink,1);
        if(t.Width>w)t.SetFontSize(size*w/t.Width);
        dc.DrawText(t,new Point(x+(w-t.Width)/2,y-t.Height/2));
    }

    static void Frame(DrawingContext dc,Configuration cfg,double w,double h,bool tab=false) {
        var (top,low)=cfg["panel_color"] switch {
            "violet"=>("5A3496","28124C"), "plum"=>("924D8A","452456"),
            "wine"=>("7C1E34","3A0A16"), "navy"=>("203468","0A1236"),
            "petrol"=>("105864","06262C"), "forest"=>("14582E","062A14"),
            "graphite"=>("3E4146","1E2023"), "brown"=>("683E2A","341C12"),
            "black"=>("16161A","000000"), "ultimate"=>("34233F","10111F"), _=>("1A1E40","060816")
        };
        var bg=new LinearGradientBrush((Color)ColorConverter.ConvertFromString("#"+top),
            (Color)ColorConverter.ConvertFromString("#"+low),new Point(1,0),new Point(0,1)){
            Opacity=int.Parse(cfg["panel_opacity"])/100.0
        };
        var rim=new Pen(new SolidColorBrush(Color.FromArgb(tab?(byte)61:(byte)40,255,255,255)),1);
        double start=tab?h*Slope:14;
        if(tab){
            dc.PushTransform(new TranslateTransform(start,0));
            dc.PushTransform(new SkewTransform(TabAngle,0));
            dc.DrawRectangle(bg,null,new Rect(0,0,w-start,h));
            dc.DrawRectangle(null,rim,new Rect(.5,.5,w-start-1,h-1));
            dc.Pop();
            dc.Pop();
        }else{
            dc.DrawGeometry(bg,null,Cut(0,0,w,h,start));
            dc.DrawGeometry(null,rim,Cut(.5,.5,w-1,h-1,start));
        }
        dc.DrawRectangle(new LinearGradientBrush(Pink.Color,Purple.Color,0),null,new Rect(start,0,112,1));
    }

    internal static DrawingImage Draw(Configuration cfg,string mode) {
        var beta=cfg.CurrentBeta is {Problem:null} p?p:null;
        int factor=beta?.Factor ?? (cfg["frame_generation"] switch { "2x"=>2,"3x"=>3,"4x"=>4,"5x"=>5,"6x"=>6,_=>1 });
        bool fg=factor>1;
        string method=(beta?.Generator??cfg["frame_generator"]) switch {
            "skodar"=>"Skodar","mvfg"=>"MVFG","fsr"=>"FSR","dlss"=>"DLSS","u6-hybrid"=>"U6 Hybrid","f5low"=>"F5Low",_=>"Auto"
        };
        const string fps="59";
        string primary=fg?Math.Round(58.8*factor).ToString(CultureInfo.InvariantCulture):fps;
        string label=fg?"FG FPS":"FPS";
        var g=new DrawingGroup();
        using(var dc=g.Open()){
            if(mode=="minimal"){
                string? scale=(beta?.Input??cfg["upscaler"]) switch {
                    "dlss-rr"=>"DLSS RR","dlss"=>"DLSS SR","fsr"=>"FSR",_=>null
                };
                double scaleWidth=scale switch { null=>0,"FSR"=>52,_=>72 };
                double rateWidth=fg?110:70;
                Frame(dc,cfg,47+rateWidth+scaleWidth+69+(fg?82:0)+6,34,tab:true);
                Logo.Draw(dc,Logo.Monogram,new Rect(12,8.5,26.3,17),Logo.Monogram.Bounds);
                var rule=new Pen(new SolidColorBrush(Color.FromArgb(102,213,201,231)),1);
                void Divider(double x)=>dc.DrawLine(rule,new Point(x+.5+8*Slope,9),new Point(x+.5-8*Slope,25));
                double x=47;
                Divider(x);
                Text(dc,primary,x+3,17,38,23,Brushes.White);
                Text(dc,"FPS",x+41,17,23,15,Brushes.White);
                if(fg){
                    var arrow=new Pen(Pink,2){LineJoin=PenLineJoin.Round};
                    foreach(double dx in new[]{69,74}){
                        var chevron=new StreamGeometry();
                        using(var path=chevron.Open()){
                            path.BeginFigure(new Point(x+dx+3,12),false,false);
                            path.PolyLineTo([new(x+dx,17),new(x+dx+3,22)],true,false);
                        }
                        dc.DrawGeometry(null,arrow,chevron);
                    }
                    Text(dc,fps,x+78,17,31,16,Soft);
                }
                x+=rateWidth;
                if(scale!=null){
                    Divider(x);
                    Text(dc,scale,x+3,17,scaleWidth-6,16,Brushes.White);
                    x+=scaleWidth;
                }
                Divider(x);
                Text(dc,"17.0",x+6,17,34,17,Brushes.White);
                Text(dc,"ms",x+40,17,21,15,Soft);
                if(fg){
                    x+=69;
                    Divider(x);
                    Text(dc,"FG",x+6,17,20,15,Soft);
                    Text(dc,method,x+27,17,50,16,Purple);
                }
            }else{
                bool expanded=mode=="expanded";
                var art=expanded?Metrics:Graph;
                double w=art.PixelWidth,h=art.PixelHeight;
                Frame(dc,cfg,w,h);
                dc.DrawImage(art,new Rect(0,0,w,h));
                Logo.Draw(dc,Logo.Lettering,new Rect(23,8,90.8,15.5),Logo.Lettering.Bounds);
                Text(dc,Loc.Translate(expanded?"F1    HIDE":"F1    EXPAND"),w-110,17,94,13,Soft);
                dc.DrawRectangle(Pink,null,new Rect(16,29,w-32,1));
                Text(dc,primary,10,53,74,40,Brushes.White);
                Text(dc,label,86,57,54,16,Pink);
                if(fg){
                    Text(dc,fps,158,56,42,23,Brushes.White);
                    Text(dc,"FPS",205,57,28,14,Soft);
                    if(expanded)Text(dc,"FG "+method,150,h-43,106,13,Soft);
                }
                if(expanded)Text(dc,"17.0 ms",w-110,54,94,21,Brushes.White);
            }
        }
        var image=new DrawingImage(g);
        image.Freeze();
        return image;
    }
}
