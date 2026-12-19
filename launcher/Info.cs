using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using static Coast.Loc;

namespace Coast;

// The panel on the right: the selected setting's name and what it does, with a picture only
// where one shows more than words (frames, render size, the overlay on screen).
public partial class Shell
{
    static readonly Color PinkC=Color.FromRgb(255,198,229), VioletC=Color.FromRgb(189,145,255),
        InkC=Color.FromRgb(26,13,34), SoftC=Color.FromRgb(214,202,232);
    static SolidColorBrush B(Color c,byte a=255)=>new(Color.FromArgb(a,c.R,c.G,c.B));
    static readonly BitmapImage Art=new(new Uri("pack://application:,,,/Art/Boulevard.png"));

    static TextBlock Text(string text,double size,Color color,FontWeight? weight=null,byte alpha=255)=>new(){
        Text=text,FontSize=size,Foreground=B(color,alpha),FontWeight=weight??FontWeights.Normal,TextWrapping=TextWrapping.Wrap};

    double InfoWidth=>Math.Max(320,InfoPanel.Width-InfoPanel.Padding.Left-InfoPanel.Padding.Right);


    void ShowInfo() {
        if(InfoPanel.Visibility!=Visibility.Visible)return;
#if !OFFLINE
        if(infoEngine!=null && !advanced && EnginePanel.Visibility==Visibility.Visible){ ShowEngineInfo(infoEngine); return; }
#endif
        InfoBody.Children.Clear();
        if(rows.Count==0)return;
        var row=rows[selected];
        var s=row.Setting;
        var title=new TextBlock{Text=s.Name,Style=(Style)FindResource("Heading"),FontSize=30,TextWrapping=TextWrapping.Wrap};
        InfoBody.Children.Add(title);
        InfoBody.Children.Add(new Border{Height=2,Background=ColorOf("Rule"),Margin=new Thickness(0,7,0,0)});
        var help=Text(Help(s),22,Colors.White);
        help.Margin=new Thickness(0,18,0,0);help.LineHeight=32;
        InfoBody.Children.Add(help);
        if(InfoPanel.MaxHeight>=400 && Picture(s,row) is FrameworkElement pic){
            pic.Margin=new Thickness(0,24,0,0);
            InfoBody.Children.Add(pic);
        }
    }

    // ---- Pictures ----

    // Pictures where games usually show one: upscaling and render size, frame pacing, the overlay
    // and HUD on screen, brightness calibration, motion blur and texture detail.
    FrameworkElement? Picture(Setting s,Row row)=>s.Key switch {
        "frame_rate" or "frame_generation" when cfg["frame_rate"]!="unlimited"=>Timeline(),
        "upscaler" or "upscaler_mode"=>RenderScale(),
        "resolution" when cfg["resolution"]!="default"=>RenderScale(),
        "perf_overlay" or "panel_corner" or "panel_scale" or "panel_opacity" or "panel_color" or "panel_small_detail" or "hud_placement" or "hud_scale"=>Screen(s.Key),
        "exposure" or "gamma" or "paper_white" or "hdr"=>Calibration(s.Key),
        "motion_blur" or "motion_blur_scale"=>MotionBlur(),
        "texture_detail"=>TextureDetail(),
        _=>null
    };

    // A picture as wide as the panel: 16:9 with a caption line under it, or a short strip.
    Canvas Surface(out double w,out double h,double width,bool tall=true){
        w=width;
        h=tall?Math.Min(width*9/16,Math.Max(120,InfoPanel.MaxHeight-230))+30:130;
        return new Canvas{Width=w,Height=h,ClipToBounds=false};
    }
    static void Put(Canvas c,UIElement e,double x,double y){ Canvas.SetLeft(e,x);Canvas.SetTop(e,y);c.Children.Add(e); }
    static TextBlock Quiet(string text)=>new(){Text=text,FontSize=13,FontWeight=FontWeights.Medium,Foreground=B(SoftC,190)};

    // 100 ms of frames: the game's own tall, generated ones short between them.
    FrameworkElement Timeline() {
        var c=Surface(out var w,out var h,InfoWidth,false);
        int fps=int.TryParse(cfg["frame_rate"],out var f)?f:60;
        int times=cfg["frame_generation"] is string g && g.EndsWith('x') && int.TryParse(g[..^1],out var n) && cfg["upscaler"]!="off"?n:1;
        double step=1000.0/fps, baseY=h-34;
        for(double t=0;t<=100.01;t+=step){
            double x=w*t/100;
            Put(c,new Rectangle{Width=4,Height=58,RadiusX=2,RadiusY=2,Fill=B(PinkC)},Math.Min(x,w-4),baseY-58);
            for(int i=1;i<times;i++){
                double gx=x+w*(step*i/times)/100;
                if(gx>w-3)break;
                Put(c,new Rectangle{Width=3,Height=34,RadiusX=1.5,RadiusY=1.5,Fill=B(VioletC,210)},gx,baseY-34);
            }
        }
        Put(c,new Rectangle{Width=w,Height=1,Fill=B(Colors.White,36)},0,baseY+6);
        Put(c,Quiet(times>1?T($"{fps} real fps  ·  {fps*times} on screen",$"{fps} echte fps  ·  {fps*times} auf dem Bildschirm"):T($"{fps} fps  ·  one frame every {step:0.0} ms",$"{fps} fps  ·  ein Bild alle {step:0.0} ms")),0,baseY+14);
        return c;
    }

    // The output as the scene, dimmed; the share the game renders before upscaling bright, framed.
    FrameworkElement RenderScale() {
        var c=Surface(out var w,out var h,InfoWidth);
        string res=cfg["resolution"];
        bool fixedSize=res!="default";
        (int ow,int oh)=fixedSize?(int.Parse(res.Split('x')[0]),int.Parse(res.Split('x')[1])):(16,9);
        double bw=w,bh=h-30;
        // (The game's own upscaler renders at two thirds; ours at the mode's share, performance by default.)
        double scale=cfg["upscaler"]=="off"?2.0/3:cfg["upscaler_mode"] switch {
            "native"=>1.0,"ultra quality"=>.77,"quality"=>2.0/3,"balanced"=>.58,"ultra performance"=>1.0/3,_=>.5 };
        var frame=new Canvas{Width=bw,Height=bh,Clip=new RectangleGeometry(new Rect(0,0,bw,bh),8,8)};
        Put(frame,new Rectangle{Width=bw,Height=bh,Fill=Scene(.35,.65)},0,0);
        // Everything outside the rendered share dimmed; the share framed in pink.
        double iw=bw*scale,ih=bh*scale;
        var inside=new Rect(0,bh-ih,iw,ih);
        Put(frame,new System.Windows.Shapes.Path{Fill=B(InkC,165),Data=new CombinedGeometry(GeometryCombineMode.Exclude,new RectangleGeometry(new Rect(0,0,bw,bh)),new RectangleGeometry(inside))},0,0);
        Put(frame,new Rectangle{Width=iw,Height=ih,Stroke=B(PinkC),StrokeThickness=2},0,bh-ih);
        var tag=new Border{Background=B(PinkC),CornerRadius=new CornerRadius(0,0,5,0),Padding=new Thickness(8,3,8,4),
            Child=new TextBlock{Text=T($"RENDER  {scale*100:0} %",$"RENDER  {scale*100:0} %"),FontSize=11,FontWeight=FontWeights.Bold,Foreground=B(InkC)}};
        Put(frame,tag,0,bh-ih);
        var outTag=new TextBlock{Text=T("OUTPUT","AUSGABE"),FontSize=11,FontWeight=FontWeights.Bold,Foreground=B(Colors.White,200)};
        Put(frame,outTag,bw-70,10);
        Put(c,frame,0,0);
        Put(c,new Rectangle{Width=bw,Height=bh,RadiusX=8,RadiusY=8,Stroke=B(Colors.White,70),StrokeThickness=1},0,0);
        var method=cfg["upscaler"] switch { "off"=>T("game's own upscaler","spieleigenes Upscaling"), "dlss"=>"DLSS", "dlss-rr"=>"DLSS RR", "fsr"=>"FSR", _=>T("DLSS or FSR","DLSS oder FSR") };
        string text=fixedSize
            ?$"{T("Renders","Rendert")} {Math.Round(ow*scale/16)*16:0} × {Math.Round(oh*scale/16)*16:0}  →  {ow} × {oh}  ·  {method}"
            :T($"Renders {scale*100:0} % of the output  ·  {method}",$"Rendert {scale*100:0} % der Ausgabe  ·  {method}");
        Put(c,Quiet(text),0,bh+10);
        return c;
    }

    // A small screen with the game's picture and the setting on it.
    FrameworkElement Screen(string key) {
        var c=Surface(out var w,out var h,InfoWidth);
        double sw=w,sh=h-30;
        Put(c,new Rectangle{Width=sw,Height=sh,RadiusX=8,RadiusY=8,Fill=new ImageBrush(Art){Stretch=Stretch.UniformToFill,AlignmentX=AlignmentX.Right}},0,0);
        if(key.StartsWith("hud")){
            double r=sh*.15*int.Parse(cfg["hud_scale"].TrimEnd('%'))/100;
            double rx=cfg["hud_placement"]=="screen edges"?8:sw*.12;
            Put(c,new Ellipse{Width=r*2,Height=r*2,Fill=B(InkC,170),Stroke=B(PinkC),StrokeThickness=1.5},rx,sh-r*2-8);
            return c;
        }
        if(cfg["perf_overlay"]=="0" && key=="perf_overlay")return c;
        var mode=cfg["perf_overlay"]=="1"?"expanded":cfg["panel_small_detail"]=="0"?"minimal":"compact";
        var img=OverlaySample.Draw(cfg,mode);
        double k=sh/1080*2.0*int.Parse(cfg["panel_scale"])/100;
        k=Math.Min(k,Math.Min((sw-10)/img.Width,(sh-10)/img.Height));
        double ow=img.Width*k,oh=img.Height*k;
        bool right=cfg["panel_corner"].EndsWith("right"),bottom=cfg["panel_corner"].StartsWith("bottom");
        Put(c,new Image{Width=ow,Height=oh,Source=img,Stretch=Stretch.Fill},right?sw-ow-5:5,bottom?sh-oh-5:5);
        return c;
    }

    // A crop of the artwork, as a brush: the right part, where the car and the buildings are.
    static ImageBrush Scene(double fromX=.55,double width=.45)=>new(Art){Stretch=Stretch.UniformToFill,Viewbox=new Rect(fromX,.15,width,width*.75),ViewboxUnits=BrushMappingMode.RelativeToBoundingBox};

    // The calibration picture of games' brightness pages: three marks from almost black to
    // white on black, drawn as bright as the setting makes them (an illustration of the change).
    FrameworkElement Calibration(string key) {
        var c=Surface(out var w,out var h,InfoWidth);
        double ev=key=="exposure" && double.TryParse(cfg["exposure"],NumberStyles.Float,CultureInfo.InvariantCulture,out var e)?e:0;
        double gamma=key=="gamma" && int.TryParse(cfg["gamma"],out var g)?g:15;
        double nits=key=="paper_white"?int.Parse(cfg["paper_white"]):150;
        double gain=Math.Pow(2,ev)*Math.Pow(1.06,gamma-15)*(key=="paper_white"?Math.Sqrt(nits/150):1);
        double bh=h-30,bw=w;
        Put(c,new Rectangle{Width=bw,Height=bh,RadiusX=8,RadiusY=8,Fill=Brushes.Black},0,0);
        double[] levels={0.035,0.16,0.9};
        string[] names={T("Barely visible","Kaum sichtbar"),T("Visible","Sichtbar"),T("Bright","Hell")};
        for(int i=0;i<3;i++){
            byte v=(byte)Math.Clamp(255*Math.Min(1,levels[i]*gain),0,255);
            var mark=new Grid{Width=bw/3,Height=bh};
            var logo=new Viewbox{Width=bw/3*.58,Height=bh*.5,Child=new Mark{Height=40,Opacity=1},HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
            mark.Children.Add(new Border{Width=bw/3*.62,Height=bh*.5,Background=new SolidColorBrush(Color.FromRgb(v,v,v)),CornerRadius=new CornerRadius(6),
                OpacityMask=new VisualBrush(logo){Stretch=Stretch.Uniform}});
            Put(c,mark,i*bw/3,0);
            var t=Quiet(names[i]);t.Width=bw/3;t.TextAlignment=TextAlignment.Center;Put(c,t,i*bw/3,bh-24);
        }
        Put(c,Quiet(T("Adjust until the left mark is just visible","So einstellen, dass das linke Zeichen gerade sichtbar ist")),0,bh+10);
        return c;
    }

    // The scene smeared sideways as the camera turns: none when off, longer with the strength.
    FrameworkElement MotionBlur() {
        var c=Surface(out var w,out var h,InfoWidth);
        double bh=h-30,bw=w;
        bool off=cfg["motion_blur"]=="off";
        double strength=double.TryParse(cfg["motion_blur_scale"],NumberStyles.Float,CultureInfo.InvariantCulture,out var k)?k:1;
        var clip=new Canvas{Width=bw,Height=bh,ClipToBounds=true,Clip=new RectangleGeometry(new Rect(0,0,bw,bh),8,8)};
        Put(clip,new Rectangle{Width=bw,Height=bh,Fill=Scene()},0,0);
        if(!off){
            double spread=bw*.03*strength;
            for(int i=1;i<=8;i++){
                double dx=(i%2==0?1:-1)*spread*Math.Ceiling(i/2.0)/4;
                Put(clip,new Rectangle{Width=bw,Height=bh,Fill=Scene(),Opacity=.22},dx,0);
            }
        }
        Put(c,clip,0,0);
        Put(c,Quiet(off?T("Off  ·  every frame sharp","Aus  ·  jedes Bild scharf"):T($"On  ·  strength {strength*100:0} %",$"Ein  ·  Stärke {strength*100:0} %")),0,bh+10);
        return c;
    }

    // A close-up of the artwork at the level asked: full, half or a quarter of its texels.
    FrameworkElement TextureDetail() {
        var c=Surface(out var w,out var h,InfoWidth);
        double bh=h-30,bw=w;
        int drop=cfg["texture_detail"] switch { "1 level down"=>1, "2 levels down"=>2, _=>0 };
        // The crop resampled down by the levels and drawn back up without smoothing.
        var crop=new CroppedBitmap(Art,new Int32Rect((int)(Art.PixelWidth*.62),(int)(Art.PixelHeight*.28),(int)(Art.PixelWidth*.2),(int)(Art.PixelHeight*.2)));
        double f=1.0/Math.Pow(4,drop)*Math.Min(1,bw/crop.PixelWidth*1.0);
        BitmapSource src=drop==0?crop:new TransformedBitmap(crop,new ScaleTransform(f,f));
        var img=new Image{Source=src,Width=bw,Height=bh,Stretch=Stretch.UniformToFill};
        RenderOptions.SetBitmapScalingMode(img,drop==0?BitmapScalingMode.HighQuality:BitmapScalingMode.NearestNeighbor);
        Put(c,new Border{Width=bw,Height=bh,CornerRadius=new CornerRadius(8),ClipToBounds=true,Child=img,Clip=new RectangleGeometry(new Rect(0,0,bw,bh),8,8)},0,0);
        Put(c,Quiet(drop==0?T("Full detail at every distance","Volle Details in jeder Entfernung"):T($"{drop} level{(drop>1?"s":"")} coarser  ·  less video memory",$"{drop} Stufe{(drop>1?"n":"")} gröber  ·  weniger Grafikspeicher")),0,bh+10);
        return c;
    }
}
