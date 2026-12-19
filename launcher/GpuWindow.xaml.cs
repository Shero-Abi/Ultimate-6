using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using static Coast.Loc;

namespace Coast;

public partial class GpuWindow : Window
{
    readonly string folder;
    readonly Func<bool> ready;
    readonly Action<string> launch;
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(500)};
    GpuSession? session;
    bool running;
    bool refreshing;
    bool active=>running && session!=null;
    string Hash=>HashBox.Text.Trim().ToLowerInvariant();
    string CompareText=>T("Run A/B · F5","A/B starten · F5");

    internal GpuWindow(string folder,Func<bool> ready,Action<string> launch) {
        this.folder=folder;this.ready=ready;this.launch=launch;
        InitializeComponent();
        var area=SystemParameters.WorkArea;
        MinHeight=Math.Min(MinHeight,area.Height-20);
        MinWidth=Math.Min(MinWidth,area.Width-20);
        Width=Math.Min(Width,area.Width-20);
        Height=Math.Min(Height,area.Height-20);
        Title=T("Ultimate 6  ·  GPU analysis","Ultimate 6  ·  GPU-Analyse");
        GTitle.Text=T("Graphics","Grafik");
        NTitle.Text=T("Frames in sample","Bilder im Intervall");
        LostTitle.Text=T("Missed markers / frame","Fehlende Marken / Bild");
        Start.Content=T("Start with profiling","Mit Analyse starten");
        Folder.Content=T("Open reports","Berichte öffnen");
        Export.Content=T("Export original","Original exportieren");
        LoadFile.Content=T("Load DXIL…","DXIL laden…");
        Original.Content="Original";
        Apply.Content=T("Variant · F4","Variante · F4");
        Rankings.Columns[1].Header=T("ms / frame","ms / Bild");
        Rankings.Columns[2].Header=T("Spans / f.","Abschn. / B.");
        Rankings.SizeChanged+=(_,ev)=>Rankings.Columns[0].Width=Math.Max(300,ev.NewSize.Width-308-SystemParameters.VerticalScrollBarWidth);
        Summary.Text=T("GPU time per frame. Queues can overlap. Gaps are listed separately.",
            "GPU-Zeit je Bild. Grafik und Compute können parallel laufen. Lücken sind separat ausgewiesen.");
        Empty.Text=T("Start a profiling session to see the busiest pipelines here.",
            "Starte eine Analyse, um die teuersten Pipelines zu sehen.");
        Tips.Text=T("Select a compute shader or enter its 16-digit hash. Use only a trusted, compatible variant.",
            "Compute-Shader auswählen oder 16-stelligen Hash eingeben. Nur vertrauenswürdige, kompatible Varianten verwenden.");
        Feedback.Text=T("Normal Play keeps profiling off. Your settings are saved as usual.",
            "Beim normalen Spielstart bleibt die Analyse aus. Deine Einstellungen werden wie gewohnt gespeichert.");
        AutomationProperties.SetName(HashBox,T("Shader hash","Shader-Hash"));
        AutomationProperties.SetName(Rankings,T("GPU pipeline times","GPU-Zeiten nach Pipeline"));
        timer.Tick+=(_,_)=>Guard(Poll);
        Closing+=(_,args)=>{
            if(active) {
                args.Cancel=true;
                if(session?.Comparing==true)Guard(()=>session.Cancel());
                Hide();
            }
        };
        Closed+=(_,_)=>timer.Stop();
        UpdateControls();
    }

    internal void UpdateControls() {
        if(!IsInitialized)return;
        Start.IsEnabled=!running && ready();
        if(!running)State.Text=Start.IsEnabled
            ?T("Ready for a single-player session","Bereit für eine Einzelspielersitzung")
            :T("Select U6 + LMB 0.6.3 and close any running game.","Wähle U6 + LMB 0.6.3 und beende ein laufendes Spiel.");
        Folder.IsEnabled=Directory.Exists(session?.Root??folder);
        bool testing=session?.Comparing==true;
        bool edit=active && session!.Connected && !testing && !session.Pending;
        HashBox.IsEnabled=edit;
        bool valid=GpuSession.ValidHash(Hash);
        Export.IsEnabled=edit && valid;
        LoadFile.IsEnabled=Apply.IsEnabled=edit && valid && session!.Exported(Hash);
        Apply.IsEnabled=Apply.IsEnabled && session!.HasVariant(Hash);
        Compare.Content=testing?T("Stop A/B","A/B beenden"):CompareText;
        Compare.IsEnabled=active && (testing || Apply.IsEnabled);
        Original.IsEnabled=active && session!.Connected && !testing;
    }

    void Guard(Action action) {
        try{action();}
        catch(Exception ex){Feedback.Text=ex.Message;}
        UpdateControls();
    }
    void StartClicked(object sender,RoutedEventArgs e)=>Guard(()=>{
        if(!Start.IsEnabled || !ready())return;
        var path=Path.Combine(folder,DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        session=new(path);
        running=true;
        State.Text=T("Waiting for the first GPU sample…","Warte auf die erste GPU-Messung…");
        Result.Text=HashBox.Text="";
        Rankings.ItemsSource=null;
        Graphics.Text=Compute.Text=Count.Text=Lost.Text="—";
        Empty.Visibility=Visibility.Visible;
        Feedback.Text=T("Waiting for the engine.","Warte auf die Engine.");
        timer.Start();
        launch(path);
    });
    internal void Finish(string path) {
        if(session?.Root!=path)return;
        timer.Stop();
        running=false;
        Guard(()=>{
            Poll();
            session.End();
            Feedback.Text=T("Session ended. Reports are saved.","Sitzung beendet. Berichte sind gespeichert.");
        });
    }
    void Poll() {
        if(session==null)return;
        var sample=session.Poll();
        if(sample!=null) {
            State.Text=T("Last GPU sample","Letzte GPU-Messung")+"  ·  "+DateTime.Now.ToString("HH:mm:ss");
            Graphics.Text=sample.Graphics?.ToString("F2") is string g?g+" ms":"—";
            Compute.Text=sample.Compute?.ToString("F2") is string c?c+" ms":"—";
            Summary.ToolTip=sample.Missing;
            Count.Text=sample.Frames.ToString();
            Lost.Text=double.IsNaN(sample.Lost)?"—":sample.Lost.ToString("F2");
            refreshing=true;
            try {
                var old=(Rankings.SelectedItem as GpuRow)?.Name;
                Rankings.ItemsSource=sample.Rows;
                Rankings.SelectedItem=sample.Rows.FirstOrDefault(x=>x.Name==old);
            } finally {refreshing=false;}
            Empty.Visibility=sample.Rows.Count==0?Visibility.Visible:Visibility.Collapsed;
        }
        if(session.Message!=null)Feedback.Text=session.Message;
        Result.Text=session.Result;
    }
    void ChooseRow(object sender,SelectionChangedEventArgs e) {
        if(refreshing || !HashBox.IsEnabled || Rankings.SelectedItem is not GpuRow row)return;
        if(row.Target is string hash)HashBox.Text=hash;
        else {HashBox.Clear();Feedback.Text=T("Select a compute pipeline.","Wähle eine Compute-Pipeline.");}
    }
    void HashChanged(object sender,TextChangedEventArgs e)=>UpdateControls();
    void OpenFolder(object sender,RoutedEventArgs e)=>Guard(()=>Process.Start(new ProcessStartInfo(session?.Root??folder){UseShellExecute=true}));
    void ExportClicked(object sender,RoutedEventArgs e)=>Guard(()=>session!.Export(Hash));
    void ApplyClicked(object sender,RoutedEventArgs e)=>Guard(()=>session!.Apply(Hash));
    void RestoreClicked(object sender,RoutedEventArgs e)=>Guard(()=>session!.Restore());
    void ImportClicked(object sender,RoutedEventArgs e)=>Guard(()=>{
        var dialog=new OpenFileDialog{Filter="DXIL (*.dxil;*.cso)|*.dxil;*.cso",CheckFileExists=true};
        if(dialog.ShowDialog(this)==true && active && LoadFile.IsEnabled)session!.Import(Hash,dialog.FileName);
    });
    void CompareClicked(object sender,RoutedEventArgs e)=>Guard(()=>{
        if(session!.Comparing)session.Cancel();
        else session.Compare(Hash);
    });
    void KeyCommand(object sender,KeyEventArgs e) {
        if(e.IsRepeat)return;
        if(e.Key==Key.F4 && Keyboard.Modifiers==ModifierKeys.None && Apply.IsEnabled)ApplyClicked(this,e);
        else if(e.Key==Key.F5 && Compare.IsEnabled)CompareClicked(this,e);
        else if(e.Key==Key.Escape)Close();
        else return;
        e.Handled=true;
    }
}
