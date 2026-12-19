using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using static Coast.Loc;

namespace Coast;

// "Report a bug": a card over the launcher. The player picks what kind of problem it is, writes what
// happened and may leave a contact; the PC summary and (switchable) cleaned log tails go along. Preview
// shows the exact request before Send. Nothing is sent without pressing Send.
public partial class Shell
{
    string reportCategory="crash";
    string reportText="", reportContact="";
    bool reportLogs, reportSending;
    // What Preview showed, sent as it is while nothing in the form changed since.
    (BugReport.Payload Payload,string Key)? reportPreviewed;
    string ReportKey=>string.Join("\u0001",reportCategory,reportText,reportContact,reportLogs);
    CancellationTokenSource? reportCancel;

    void ReportClick(object sender,RoutedEventArgs e)=>OpenReport();

    internal void OpenReport() {
        Picker.IsOpen=Flyout.IsOpen=false;
        ReportLayer.Visibility=Visibility.Visible;
        ShowReportForm();
    }

    void CloseReport() {
        reportCancel?.Cancel();
        ReportLayer.Visibility=Visibility.Collapsed;
        ReportLayer.Children.Clear();
        ReportButton.Focus();
    }

    Border ReportCard(UIElement body,double width=784) {
        // Let the parent constrain the card on every resize, including while previewing.
        var card=new Border{MaxWidth=width,Margin=new Thickness(32),VerticalAlignment=VerticalAlignment.Center,
            Background=ColorOf("Popup"),BorderBrush=ColorOf("PopupEdge"),BorderThickness=new Thickness(1),Padding=new Thickness(28,22,28,22),Child=body};
        TextElement.SetFontFamily(card,(FontFamily)FindResource("Body"));
        card.PreviewKeyDown+=(_,e)=>{ if(e.Key==Key.Escape && !reportSending){ CloseReport(); e.Handled=true; } };
        return card;
    }

    TextBlock ReportText(string text,double size,string brush="White",bool wrap=true)=>
        new(){Text=text,FontSize=size,Foreground=ColorOf(brush),TextWrapping=wrap?TextWrapping.Wrap:TextWrapping.NoWrap};

    DockPanel ReportHeading(string title,string? note=null) {
        var header=new DockPanel{LastChildFill=false};
        header.Children.Add(new System.Windows.Shapes.Path{Data=(Geometry)FindResource("BugIcon"),Stretch=Stretch.Uniform,
            Width=25,Height=25,StrokeThickness=2,Stroke=ColorOf("Pink"),StrokeLineJoin=PenLineJoin.Round,
            VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,12,0)});
        header.Children.Add(new TextBlock{Text=title,Style=(Style)FindResource("Heading"),FontSize=34});
        if(note!=null) {
            var hint=ReportText(note,16,"Muted");
            hint.VerticalAlignment=VerticalAlignment.Center;
            DockPanel.SetDock(hint,Dock.Right);
            header.Children.Add(hint);
        }
        return header;
    }

    (Grid Box,TextBox Field) ReportInput(string placeholder,string text,int max,bool lines) {
        var field=new TextBox{Text=text,MaxLength=max,FontSize=17,Foreground=ColorOf("White"),Background=ColorOf("InputFill"),BorderBrush=ColorOf("InputEdge"),
            BorderThickness=new Thickness(1),Padding=new Thickness(10,8,10,8),CaretBrush=ColorOf("Pink"),AcceptsReturn=lines,AcceptsTab=false,
            TextWrapping=lines?TextWrapping.Wrap:TextWrapping.NoWrap,VerticalContentAlignment=lines?VerticalAlignment.Top:VerticalAlignment.Center,
            Height=lines?154:46,VerticalScrollBarVisibility=lines?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled,SelectionBrush=ColorOf("Pink")};
        field.Resources[typeof(ScrollBar)]=FindResource("Rail");
        field.IsKeyboardFocusWithinChanged+=(_,_)=>field.BorderBrush=ColorOf(field.IsKeyboardFocusWithin?"Pink":"InputEdge");
        AutomationProperties.SetName(field,placeholder);
        var hint=new TextBlock{Text=placeholder,FontSize=17,Foreground=ColorOf("Muted"),Opacity=.8,IsHitTestVisible=false,Margin=new Thickness(13,lines?9:0,13,0),
            VerticalAlignment=lines?VerticalAlignment.Top:VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap};
        void Sync()=>hint.Visibility=field.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
        field.TextChanged+=(_,_)=>Sync();
        Sync();
        var box=new Grid();
        box.Children.Add(field);box.Children.Add(hint);
        return (box,field);
    }

    static string SettingsSummary(Configuration c) {
        string Get(string key){ try{ return c[key]; }catch(KeyNotFoundException){ return "?"; } }
        return string.Join("; ",new[]{"lmb_profile","resolution","upscaler","upscaler_mode","frame_generation","frame_generator","ray_tracing","hdr","frame_rate","dlss_preset","stream_budget"}
            .Select(k=>k+"="+Get(k)));
    }

    string ReportEngine() {
        var e=cfg.Runtime;
        if(e==null || e.Builtin)return "Ultimate 6"+(U6Version() is {} v?" · "+v:"");
        return e.Name+(Engines.Record(e)?.Tag is {} tag?" · "+tag:"");
    }

    // The logs that tell what went wrong; their newest parts.
    List<(string Name,string Path,int Bytes)> ReportLogs() {
        var list=new List<(string,string,int)>{
            ("logs\\launcher.log",cfg.Log,48*1024),
            ("engines\\Ultimate 6\\logs\\play.log",Path.Combine(U6Root,"logs","play.log"),96*1024),
            ("logs\\warmup.log",cfg.At("logs","warmup.log"),12*1024)};
        try {
            var crash=new DirectoryInfo(cfg.At("data")).EnumerateFiles("crashes.log",new EnumerationOptions{RecurseSubdirectories=true,MaxRecursionDepth=2,IgnoreInaccessible=true})
                .OrderByDescending(f=>f.LastWriteTimeUtc).FirstOrDefault();
            if(crash!=null)list.Add(("data\\…\\crashes.log",crash.FullName,16*1024));
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
        return list;
    }

    async Task<(BugReport.Payload Payload,string Logs)> BuildReport() {
        var names=BugReport.LocalNames();
        string? game=null;
        try { game=Path.GetDirectoryName(cfg.Game); } catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException) { }
        var roots=BugReport.LocalRoots(cfg.Root,game);
        var logs=reportLogs?ReportLogs():[];
        string engine=ReportEngine(), settings=SettingsSummary(cfg), category=reportCategory, text=reportText, contact=reportContact;
        string name=BugReport.EngineName(cfg.Runtime?.Name??"Ultimate 6");
        bool withLogs=reportLogs;
        return await Task.Run(()=>{
            var system=BugReport.Describe(BugReport.Clean(engine,names,roots),BugReport.Clean(settings,names,roots));
            BugReport.Payload Make(string? packed)=>new(category,LauncherRelease.Installed.ToString(3),name,
                BugReport.Plain(text,BugReport.TextMax,true),BugReport.Plain(contact,BugReport.ContactMax,false) is {Length:>0} c?c:null,system,packed);
            string preview="";
            // The whole request stays under the service's limit: the logs give way first.
            for(int limit=BugReport.LogsMax;;limit/=2) {
                string? packed=withLogs?BugReport.PackLogs(logs,names,out preview,roots,limit):null;
                var payload=Make(packed);
                if(packed==null || BugReport.Size(payload)<=BugReport.RequestMax || limit<4096)
                    return BugReport.Size(payload)<=BugReport.RequestMax?(payload,preview):(Make(null),"");
            }
        });
    }

    void ShowReportForm(string? status=null) {
        ReportLayer.Children.Clear();
        var body=new StackPanel();
        body.Children.Add(ReportHeading(T("Report a bug","Fehler melden"),T("Direct to the developer · No account needed","Direkt zum Entwickler · Kein Konto nötig")));
        body.Children.Add(new Border{Height=2,Background=ColorOf("Rule"),Margin=new Thickness(0,8,0,16)});
        // Keep the skewed ends and keyboard focus inside the scroll viewport.
        var kinds=new Grid{Margin=new Thickness(2,0,2,16)};
        foreach(var c in BugReport.Categories) {
            var chip=new Button{Content=BugReport.CategoryLabel(c),Style=(Style)FindResource("Tab"),FontSize=21,Height=38,
                Padding=new Thickness(6,0,6,0),Margin=new Thickness(2,0,2,0),Tag=c==reportCategory?"active":"inactive"};
            kinds.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(c=="performance"?1.4:1,GridUnitType.Star)});
            Grid.SetColumn(chip,kinds.Children.Count);
            AutomationProperties.SetItemStatus(chip,c==reportCategory?T("Selected","Ausgewählt"):"");
            chip.Click+=(_,_)=>{
                reportCategory=c;
                foreach(Button other in kinds.Children) {
                    other.Tag=other==chip?"active":"inactive";
                    AutomationProperties.SetItemStatus(other,other==chip?T("Selected","Ausgewählt"):"");
                }
            };
            kinds.Children.Add(chip);
        }
        body.Children.Add(kinds);
        var (textBox,text)=ReportInput(T("What happened? What did you do just before?","Was ist passiert? Was hast du kurz vorher gemacht?"),reportText,BugReport.TextMax,true);
        var caption=new DockPanel{Margin=new Thickness(0,0,0,6)};
        var counter=ReportText("",15,"Muted",false);
        DockPanel.SetDock(counter,Dock.Right);
        caption.Children.Add(counter);
        caption.Children.Add(ReportText(T("Description","Beschreibung"),17));
        body.Children.Add(caption);
        var send=new Button{Content=T("Send","Senden"),FontFamily=(FontFamily)FindResource("Display"),FontWeight=FontWeights.Normal,FontSize=22,Height=48,Width=170,
            Foreground=new SolidColorBrush(Color.FromRgb(0x23,0x13,0x25)),Background=ColorOf("Pink"),Margin=new Thickness(16,0,0,0)};
        bool available=BugReport.Origin!=null;
        void Count(){
            bool ready=BugReport.Plain(text.Text,BugReport.TextMax,true).Length>=10;
            counter.Text=(ready?"":T("Minimum 10 characters","Mindestens 10 Zeichen")+"  ·  ")+$"{text.Text.Length} / {BugReport.TextMax}";
            send.IsEnabled=ready && !reportSending && available;
        }
        text.TextChanged+=(_,_)=>{ reportText=text.Text; Count(); };
        body.Children.Add(textBox);
        textBox.Margin=new Thickness(0,0,0,12);
        var (contactBox,contact)=ReportInput(T("Contact for questions (optional, e.g. Discord name)","Kontakt für Rückfragen (optional, z. B. Discord-Name)"),reportContact,BugReport.ContactMax,false);
        contact.TextChanged+=(_,_)=>reportContact=contact.Text;
        body.Children.Add(contactBox);
        var logs=new ToggleButton{Style=(Style)FindResource("Switch"),IsChecked=reportLogs,Margin=new Thickness(0,14,0,0),HorizontalAlignment=HorizontalAlignment.Left,
            Content=ReportText(T("Attach logs (without user name, folders and addresses)","Protokolle anhängen (ohne Benutzername, Ordner und Adressen)"),16)};
        logs.Checked+=(_,_)=>reportLogs=true;
        logs.Unchecked+=(_,_)=>reportLogs=false;
        body.Children.Add(logs);
        var gpu=Hardware.Adapters.OrderByDescending(a=>a.Memory).FirstOrDefault();
        body.Children.Add(new TextBlock{Text=T("Also sent: ","Außerdem gesendet: ")+string.Join("  ·  ",new[]{Hardware.Windows,gpu?.Name,gpu?.MemoryText,gpu?.Driver is {} d?T("driver ","Treiber ")+d.Split(' ')[0]:null,
            Hardware.Memory+" RAM","Launcher "+LauncherRelease.Installed.ToString(3),ReportEngine()}.Where(s=>!string.IsNullOrWhiteSpace(s)))+
            T(". Use Preview to review the report before sending.",". Prüfe den Bericht vor dem Senden in der Vorschau."),
            FontSize=15,Foreground=ColorOf("Muted"),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)});
        var line=ReportText(status??"",15,status!=null && status.StartsWith('!')?"Pink":"Muted");
        if(status!=null && status.StartsWith('!'))line.Text=status[1..];
        var footer=new StackPanel();
        footer.Children.Add(new Border{Height=1,Background=ColorOf("InputEdge"),Margin=new Thickness(0,16,0,12)});
        line.SetValue(AutomationProperties.LiveSettingProperty,AutomationLiveSetting.Polite);
        var row=new DockPanel();
        var preview=new Button{Content=T("Preview","Vorschau"),Style=(Style)FindResource("Command")};
        var cancel=new Button{Content=T("Cancel","Abbrechen"),Style=(Style)FindResource("Command")};
        DockPanel.SetDock(send,Dock.Right);DockPanel.SetDock(cancel,Dock.Right);
        row.Children.Add(preview);row.Children.Add(send);row.Children.Add(cancel);
        line.VerticalAlignment=VerticalAlignment.Center;
        line.Margin=new Thickness(16,0,12,0);
        row.Children.Add(line);
        footer.Children.Add(row);
        var panel=new DockPanel();
        DockPanel.SetDock(footer,Dock.Bottom);
        panel.Children.Add(footer);
        panel.Children.Add(new ScrollViewer{Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Resources={[typeof(ScrollBar)]=FindResource("Rail")}});
        var card=ReportCard(panel);
        cancel.Click+=(_,_)=>CloseReport();
        preview.Click+=async(_,_)=>{
            preview.IsEnabled=false;
            string key=ReportKey;
            var (payload,shown)=await BuildReport();
            preview.IsEnabled=true;
            if(!ReportLayer.Children.Contains(card) || reportSending || key!=ReportKey)return;
            reportPreviewed=(payload,key);
            ShowReportPreview(BugReport.Show(payload,shown));
        };
        send.Click+=async(_,_)=>await SendReport(line,send);
        Count();
        ReportLayer.Children.Add(card);
        if(!available)line.Text=T("This build has no online service, so it cannot send reports.","Dieser Build hat keinen Online-Dienst und kann keine Reports senden.");
        Dispatcher.BeginInvoke(()=>text.Focus(),System.Windows.Threading.DispatcherPriority.Input);
    }

    void ShowReportPreview(string shown) {
        ReportLayer.Children.Clear();
        var body=new DockPanel();
        var head=ReportHeading(T("What is sent","Das wird gesendet"));
        DockPanel.SetDock(head,Dock.Top);
        body.Children.Add(head);
        var back=new Button{Content=T("Back","Zurück"),Style=(Style)FindResource("Command"),HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,14,0,0)};
        back.Click+=(_,_)=>ShowReportForm();
        DockPanel.SetDock(back,Dock.Bottom);
        body.Children.Add(back);
        var view=new TextBox{Text=shown,IsReadOnly=true,FontFamily=new FontFamily("Cascadia Mono, Consolas"),FontSize=15,Foreground=ColorOf("White"),
            Background=ColorOf("InputFill"),BorderBrush=ColorOf("InputEdge"),Padding=new Thickness(10),TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Margin=new Thickness(0,12,0,0),MaxHeight=620};
        view.Resources[typeof(ScrollBar)]=FindResource("Rail");
        AutomationProperties.SetName(view,T("What is sent","Das wird gesendet"));
        body.Children.Add(view);
        ReportLayer.Children.Add(ReportCard(body,860));
        Dispatcher.BeginInvoke(()=>back.Focus(),System.Windows.Threading.DispatcherPriority.Input);
    }

    async Task SendReport(TextBlock line,Button send) {
        if(reportSending || BugReport.Origin is not {} origin)return;
        reportSending=true; send.IsEnabled=false;
        line.Foreground=ColorOf("Muted");
        line.Text=T("Sending …","Wird gesendet …");
        reportCancel=new CancellationTokenSource();
        string? failure=null;
        try {
            var payload=reportPreviewed is {} shown && shown.Key==ReportKey?shown.Payload:(await BuildReport()).Payload;
            string id=await BugReport.Send(payload,origin,reportCancel.Token);
            reportText=reportContact="";
            reportPreviewed=null;
            ShowReportThanks(id);
        } catch(BugReport.Refused e) {
            failure=e.Message;
        } catch(Exception e) when(e is System.Net.Http.HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException) {
            failure=T("The service is not reachable right now. Your text stays here; try again later.","Der Dienst ist gerade nicht erreichbar. Dein Text bleibt erhalten, versuch es später noch einmal.");
        } finally { reportSending=false; reportCancel?.Dispose(); reportCancel=null; }
        if(failure!=null && ReportLayer.Visibility==Visibility.Visible)ShowReportForm("!"+failure);
    }

    void ShowReportThanks(string id) {
        ReportLayer.Children.Clear();
        var body=new StackPanel();
        body.Children.Add(ReportHeading(T("Thank you!","Danke!")));
        body.Children.Add(new Border{Height=2,Background=ColorOf("Rule"),Margin=new Thickness(0,6,0,14)});
        body.Children.Add(ReportText(T("Your report has arrived. If you are asked about it, give this number:","Dein Report ist angekommen. Wenn du danach gefragt wirst, nenne diese Nummer:"),17));
        var number=new TextBox{Text=id,IsReadOnly=true,FontFamily=new FontFamily("Cascadia Mono, Consolas"),FontSize=24,Foreground=ColorOf("White"),Background=Brushes.Transparent,
            BorderThickness=new Thickness(0),Margin=new Thickness(0,10,0,0),HorizontalAlignment=HorizontalAlignment.Left};
        AutomationProperties.SetName(number,T("Report number","Report-Nummer"));
        body.Children.Add(number);
        var row=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,18,0,0)};
        var copy=new Button{Content=T("Copy number","Nummer kopieren"),Style=(Style)FindResource("Command")};
        copy.Click+=(_,_)=>{ try{ Clipboard.SetText(id); copy.Content=T("Copied","Kopiert"); }catch(System.Runtime.InteropServices.ExternalException){ } };
        var close=new Button{Content=T("Close","Schließen"),Style=(Style)FindResource("Command"),Margin=new Thickness(16,0,0,0)};
        close.Click+=(_,_)=>CloseReport();
        row.Children.Add(copy);row.Children.Add(close);
        body.Children.Add(row);
        ReportLayer.Children.Add(ReportCard(body,560));
        Dispatcher.BeginInvoke(()=>close.Focus(),System.Windows.Threading.DispatcherPriority.Input);
    }
}
