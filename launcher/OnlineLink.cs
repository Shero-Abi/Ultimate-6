using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using U6.Online;
using static Coast.Loc;

namespace Coast;

internal sealed partial class SixRuntime
{
    internal sealed record LinkReport(int Handshake,int? Ping,int? Jitter,int Received,int Sent,int? Online,int? Capacity);

    internal static string TunnelShare(string invitation,string route)
    {
        var local=Invitation(invitation);
        return Share(Unpack(invitation).Title,route.Trim(),local.Pin,true);
    }

    internal static async Task<LinkReport?> Probe(string package,string command,bool allowPublic,CancellationToken cancel)
    {
        var target=Invitation(command,allowPublic);
        using var session=await Task.Run(()=>Verify(package),cancel).ConfigureAwait(false);
        if(!session.IsConnect)throw new Rejected("six-hash");
        var plan=new ProcessStartInfo(Path.Combine(session.root,"server","sixm-server.exe")){
            WorkingDirectory=Path.Combine(session.root,"server"),CreateNoWindow=true,UseShellExecute=false,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        Clean(plan,session.root);
        plan.ArgumentList.Add("--u6-check");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        cancel.ThrowIfCancellationRequested();
        using var child=Process.Start(plan)??throw new Rejected("six-missing");
        try {
            var errors=child.StandardError.BaseStream.CopyToAsync(Stream.Null);
            var output=child.StandardOutput.ReadToEndAsync();
            // The endpoint and certificate never appear in argv, files or diagnostics.
            await child.StandardInput.WriteLineAsync($"{target.Address} {target.Pin}").ConfigureAwait(false);
            child.StandardInput.Close();
            await child.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            string json=await output.ConfigureAwait(false);
            if(child.ExitCode!=0 || json.Length>512)return null;
            return JsonSerializer.Deserialize<LinkReport>(json,JsonSerializerOptions.Web);
        } catch(OperationCanceledException) when(!cancel.IsCancellationRequested){
            return null;
        } finally {
            if(!child.HasExited){
                try {child.Kill();}catch(InvalidOperationException){}
                await child.WaitForExitAsync().ConfigureAwait(false);
            }
        }
    }
}

internal partial class OnlineWindow
{
    bool connectPackage;

    void TunnelClick(object sender,RoutedEventArgs e)
    {
        TunnelSetup.Visibility=UseTunnel.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
        TunnelStatus.Text="";
        if(UseTunnel.IsChecked==true)TunnelEndpoint.Focus();
    }

    void TunnelChanged(object sender,System.Windows.Controls.TextChangedEventArgs e)
    {
        if(TunnelStatus!=null)TunnelStatus.Text="";
    }

    void TunnelCopyClick(object sender,RoutedEventArgs e)
    {
        if(!connectPackage || six?.Running!=true || UseTunnel.IsChecked!=true || gameActive)return;
        string original,invite;
        try {
            original=HostInvitation();
            invite=SixRuntime.TunnelShare(original,TunnelEndpoint.Text);
        }catch(Rejected){
            TunnelStatus.Text=T("Use a public IPv4 address and a UDP port from 1024 to 65535.",
                "Öffentliche IPv4-Adresse mit UDP-Port von 1024 bis 65535 eingeben.");
            return;
        }
        operation=Run(async ct=>{
            TunnelStatus.Text="";
            Progress(0,T("Check tunnel and server certificate","Tunnel und Serverzertifikat prüfen"));
            var report=await SixRuntime.Probe(Package.Text,invite,true,ct);
            ct.ThrowIfCancellationRequested();
            if(original!=HostInvitation() || invite!=SixRuntime.TunnelShare(original,TunnelEndpoint.Text))
                throw new Rejected("six-stale");
            Status.Text=PackageState();
            if(report is not {Received:>0}){
                TunnelStatus.Text=T("The tunnel did not reach your verified server.",
                    "Dein Server konnte über den Tunnel nicht bestätigt werden.");
                return;
            }
            try{
                Clipboard.SetText(invite);
                TunnelStatus.Text=T("Verified · Tunnel invitation copied. Share privately.",
                    "Geprüft · Tunnel-Einladung kopiert. Nur privat teilen.");
            }catch(System.Runtime.InteropServices.ExternalException){
                TunnelStatus.Text=T("Clipboard busy. Try again.","Zwischenablage belegt. Bitte erneut versuchen.");
            }
        });
    }
    void ConfigureProbe(bool valid,bool busy)
    {
        LinkPanel.Visibility=remote && verified && connectPackage && !gameActive?Visibility.Visible:Visibility.Collapsed;
        LinkCheck.IsEnabled=valid && !busy && verified && connectPackage;
        LinkCheck.Content=T("Test ping","Ping testen");
        LinkCheck.ToolTip=T("Contacts this server without joining. The host can see your IP address.",
            "Kontaktiert den Server ohne Beitritt. Der Host sieht deine IP-Adresse.");
    }

    void ProbeClick(object sender,RoutedEventArgs e)
    {
        if(!remote || !verified || !connectPackage || !LinkCheck.IsEnabled)return;
        string command=RemoteCommand.Text;
        bool allow=PublicJoin.IsChecked==true;
        operation=Run(async ct=>{
            LinkResult.Text="";
            Status.Text=T("Testing connection…","Teste Verbindung…");
            Progress(0,T("Check certificate and measure ping","Zertifikat prüfen und Ping messen"));
            var report=await SixRuntime.Probe(Package.Text,command,allow,ct);
            ct.ThrowIfCancellationRequested();
            if(RemoteCommand.Text!=command || allow!=(PublicJoin.IsChecked==true))return;
            Status.Text=PackageState();
            LinkResult.Text=report switch {
                null=>T("No verified connection. Check the host, port and fingerprint.",
                    "Keine bestätigte Verbindung. Host, Port und Fingerabdruck prüfen."),
                {Sent:0}=>T("Certificate verified · This server has no ping test.",
                    "Zertifikat bestätigt · Dieser Server bietet keinen Ping-Test."),
                {Received:0}=>T("Verified · No ping replies.","Bestätigt · Keine Ping-Antworten."),
                var r=>$"Ping {r.Ping} ms"+(r.Jitter is int j?$"   ·   Jitter {j} ms":"")+
                    $"   ·   {r.Received}/{r.Sent} "+T("replies","Antworten")+
                    $"   ·   {r.Online}/{r.Capacity} "+T("players","Spieler")
            };
        });
    }
}
