#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace Coast;

internal partial class OnlineWindow
{
    // Debug proof for saved host setups. Run on an isolated OnlineWindow whose folder is a
    // fresh temporary directory. Throws on the first failure. Never touches the real profile.
    internal void CheckHostProfiles()
    {
        string real=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Ultimate6","Online");
        if(Path.GetFullPath(folder).TrimEnd('\\').Equals(real,StringComparison.OrdinalIgnoreCase) || File.Exists(HostProfilePath))
            throw new InvalidOperationException("Use an isolated OnlineWindow with a fresh folder.");
        bool german=Loc.German;
        void Check(bool ok,string label){if(!ok)throw new InvalidOperationException("Host setups: "+label);}
        void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Button[] Rows(string tag)=>PresetList.Children.OfType<DockPanel>()
            .SelectMany(r=>r.Children.OfType<Button>()).Where(b=>(string)b.Tag==tag).ToArray();
        void Fill(string title,string description,string slots,string port){
            ServerTitle.Text=title;Description.Text=description;SixLimit.Text=slots;SixPort.Text=port;
        }
        HostProfile[] Stored()=>System.Text.Json.JsonSerializer.Deserialize<HostProfileStore>(File.ReadAllBytes(HostProfilePath))!.Profiles;
        try {
            Loc.German=false;
            SetupHostProfiles();
            Check(hostProfiles.Count==0 && Rows("load").Length==0 && PresetList.Children.Count==1 &&
                UndoPreset.Visibility==Visibility.Collapsed,"no default or demo setups");

            Fill("Harbor Night","Meet at the pier, slow roleplay.","16","30125");
            Click(SavePreset);
            Check(File.Exists(HostProfilePath) && hostProfiles.Count==1 && Rows("load").Length==1,"save");
            string json=File.ReadAllText(HostProfilePath);
            Check(Stored().Single()==new HostProfile("Harbor Night","Meet at the pier, slow roleplay.",16,30125) &&
                !json.Contains("127.0.0.1") && (hostBind.Length==0 || !json.Contains(hostBind)) && !json.Contains("Pin",StringComparison.OrdinalIgnoreCase) &&
                !json.Contains("Address",StringComparison.OrdinalIgnoreCase),"only title, description, slots and port are stored");

            var refused=new (string Title,string Description,string Slots,string Port,string Label)[]{
                ("x","ok","12","30120","short name"),
                ("Bad\u202EName","ok","12","30120","bidi name"),
                ("192.168.1.20","ok","12","30120","private address as title"),
                ("Fine Name","example.org","12","30120","external link"),
                ("Fine Name","::1","12","30120","short IPv6 address"),
                ("Fine Name","<b>Markup</b>","12","30120","markup"),
                ("Fine Name","Join me at 192.168.1.20","12","30120","IPv4 in description"),
                ("Fine Name","Host fe80::1c2b:3cff:fe4d:5e6f","12","30120","IPv6 in description"),
                ("Fine Name","Code U6-0123ABCD-0123ABCD-0123ABCD-0123ABCD","12","30120","code in description"),
                ("Fine Name","pin "+new string('a',64),"12","30120","fingerprint in description"),
                ("Fine Name","line\nbreak","12","30120","control character"),
                ("Fine Name",new string('d',201),"12","30120","201 characters"),
                ("Fine Name","ok","1","30120","one player"),
                ("Fine Name","ok","33","30120","33 players"),
                ("Fine Name","ok","12","80","port 80"),
                ("Fine Name","ok","12","70000","port 70000"),
                ("Fine Name","ok","twelve","30120","slots not a number")};
            foreach(var r in refused){
                Fill(r.Title,r.Description,r.Slots,r.Port);
                Click(SavePreset);
                Check(hostProfiles.Count==1 && Stored().Length==1 && PresetState.Text.Length>0,"refused "+r.Label);
            }
            Check(HostDescriptionError("Meet at 20:30:00, then join us at the beach!")=="" &&
                HostDescriptionError(string.Concat(Enumerable.Repeat("Beach day ",20)))=="","normal text, times and 200 characters accepted");
            Check(HostDescriptionError("  Am Pier! ")=="" && HostDescriptionError("Ｕ６-11223344").Length>0,"normalization before disclosure check");
            Check(HostDescriptionError("Rennen/Drift/Freeroam/Cruise/Stunts-Party")=="" &&
                HostDescriptionError("Code 0123ABCD-4567EF89-0123ABCD-4567EF89").Length>0 &&
                HostDescriptionError("U6–0123ABCD–4567EF89–0123ABCD–4567EF89").Length>0 &&
                DirectoryClient.PrivateLabel("Ｕ６-11223344"),"readable categories, reject unprefixed keys and alternate dashes");
            Check(Description.MaxLength==MaxHostDescription,"description limited to 200");

            Fill("harbor night","Updated plan.","20","30125");
            Click(SavePreset);
            Check(hostProfiles.Count==1 && Stored().Single().Slots==20 && Stored().Single().Title=="harbor night","same name updates");
            Fill("Desert Run","","8","30130");
            Click(SavePreset);
            Check(Stored().Select(p=>p.Title).SequenceEqual(new[]{"Desert Run","harbor night"}),"second setup, newest first");

            var other=new OnlineWindow(folder,configuration);
            Check(other.hostProfiles.SequenceEqual(hostProfiles) && other.LoadButtons().Length==2,"setups survive a new window");

            Fill("Scratch","Unsaved","4","40000");
            Click(Rows("load").Last());
            Check(ServerTitle.Text=="harbor night" && Description.Text=="Updated plan." && SixLimit.Text=="20" && SixPort.Text=="30125","load");
            gameActive=true;
            Fill("Scratch","Unsaved","4","40000");
            Click(Rows("load").Last());
            Click(SavePreset);
            Click(Rows("remove").First());
            Check(ServerTitle.Text=="Scratch" && hostProfiles.Count==2 && Stored().Length==2,"no changes while a game runs");
            gameActive=false;

            Click(Rows("remove").First());
            Check(Stored().Single().Title=="harbor night" && UndoPreset.Visibility==Visibility.Visible,"remove");
            Click(UndoPreset);
            Check(Stored().Select(p=>p.Title).SequenceEqual(new[]{"Desert Run","harbor night"}) &&
                UndoPreset.Visibility==Visibility.Collapsed,"undo restores position");

            for(int i=hostProfiles.Count;i<MaxHostProfiles;i++){
                Fill("Room "+i,"","12",(31000+i).ToString());
                Click(SavePreset);
            }
            Check(Stored().Length==MaxHostProfiles,"twenty setups");
            Fill("One Too Many","","12","32000");
            Click(SavePreset);
            Check(Stored().Length==MaxHostProfiles && !hostProfiles.Any(p=>p.Title=="One Too Many"),"limit of twenty");
            Fill("Room 5","Changed at the limit","12","31005");
            Click(SavePreset);
            Check(Stored().Single(p=>p.Title=="Room 5").Description=="Changed at the limit","update at the limit");

            // Tampered file: valid entries survive, invalid and duplicate entries are ignored.
            File.WriteAllText(HostProfilePath,"""
                {"V":1,"Profiles":[
                 {"Title":"Kept","Description":"fine","Slots":10,"Port":30140},
                 {"Title":"kept","Description":"duplicate","Slots":10,"Port":30141},
                 {"Title":"Leak","Description":"at 10.0.0.5","Slots":10,"Port":30142},
                 {"Title":"Low","Description":"","Slots":10,"Port":80},
                 {"Title":null,"Description":"","Slots":10,"Port":30143},
                 null]}
                """,new UTF8Encoding(false));
            LoadHostProfiles();DrawHostProfiles();
            Check(hostProfiles.Count==1 && hostProfiles[0].Title=="Kept" && Rows("load").Length==1 && PresetState.Text.Contains('5'),"invalid entries ignored");

            string partial=File.ReadAllText(HostProfilePath);
            Fill("Valid Entry","","12","30150");
            Click(SavePreset);
            Check(Stored().Length==2 && File.ReadAllText(HostProfilePath+".bak")==partial,"preserve skipped entries on save");

            // Unreadable file: nothing is lost silently, the next save keeps a backup.
            const string garbage="{not json";
            File.WriteAllText(HostProfilePath,garbage);
            LoadHostProfiles();DrawHostProfiles();
            Check(hostProfiles.Count==0 && hostProfilesBroken && PresetState.Text.Length>0 && File.ReadAllText(HostProfilePath)==garbage,"unreadable file kept");
            Fill("Fresh Start","","12","30150");
            Click(SavePreset);
            Check(File.ReadAllText(HostProfilePath+".bak")==partial && Stored().Single().Title=="Fresh Start" &&
                Directory.GetFiles(folder,"host-profiles.*.bak").Any(file=>File.ReadAllText(file)==garbage),"retain both backups");
            File.WriteAllText(HostProfilePath,"{\"V\":1,\"Profiles\":[]"+new string(' ',70000)+"}");
            LoadHostProfiles();
            Check(hostProfilesBroken && hostProfiles.Count==0,"oversized file refused");
            File.WriteAllText(HostProfilePath,"{\"V\":2,\"Profiles\":[]}");
            LoadHostProfiles();
            Check(hostProfilesBroken,"unknown version refused");
            File.Delete(HostProfilePath);
            LoadHostProfiles();DrawHostProfiles();

            foreach(bool de in new[]{false,true}){
                Loc.German=de;
                ApplyHostProfileTexts();
                Check((string)SavePreset.Content==(de?"Aktuelle speichern":"Save current") &&
                    PresetHeading.Text==(de?"Meine Servervorlagen":"My server setups") && PresetHint.Text.Length>0 &&
                    PresetList.Children.OfType<TextBlock>().Single().Text==(de?"Noch keine Vorlagen gespeichert.":"No saved setups yet."),
                    (de?"German":"English")+" texts");
                Check(HostDescriptionError("192.168.0.1").Length>0 && HostDescriptionError(new string('x',201)).Length>0,
                    (de?"German":"English")+" errors");
            }
        } finally {Loc.German=german;}
    }

    Button[] LoadButtons()=>PresetList.Children.OfType<DockPanel>()
        .SelectMany(r=>r.Children.OfType<Button>()).Where(b=>(string)b.Tag=="load").ToArray();
}
#endif
