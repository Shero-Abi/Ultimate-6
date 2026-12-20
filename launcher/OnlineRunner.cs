using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using U6.Online;
using static Coast.Loc;

namespace Coast;

// One file the user confirmed for SixM: canonical local path, size and SHA-256.
internal sealed record PinnedFile(string Path,long Size,string Sha);
internal sealed record SavedRunner(int V,PinnedFile? Runner,PinnedFile? Game);

// Holds the runner (base) and the optional game file open for reading only. Nobody can
// write, replace, rename or delete them, or rename a parent folder, while the game runs.
sealed class RunnerLock(string path,FileStream? game)
    : FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1<<16,FileOptions.SequentialScan)
{
    protected override void Dispose(bool disposing)
    {
        try {if(disposing)game?.Dispose();}
        finally {base.Dispose(disposing);}
    }
    public override async ValueTask DisposeAsync()
    {
        try {if(game!=null)await game.DisposeAsync();}
        finally {await base.DisposeAsync();}
    }
}

// SixM can start a separately chosen, compatible LARP runner and game_scarlett_master.exe.
// Single player never reads this choice: only SixPlayClick passes runnerPath and gamePath.
// Each file is bound to its path, size and SHA-256 and checked again under a read lock
// before every start. A saved choice is protected with DPAPI for this Windows user and
// bound to this online data folder. Any change blocks the start until the user decides.
internal partial class OnlineWindow
{
    internal const string GameFileName="game_scarlett_master.exe";
    string? runnerPath,gamePath;
    PinnedFile? runnerPin,gamePin;
    volatile string? runnerBlock;
    bool runnerLoaded,keepRunner,keepGame;
    string RunnerStore=>Path.Combine(folder,"sixm-runner.dpapi");
#if DEBUG
    internal Func<bool,PinnedFile,MessageBoxResult>? confirmRunner;
#endif

    void RunnerTexts() {
        RunnerHeading.Text=T("SixM game files","SixM-Spieldateien");
        RunnerNote.Text=T("Online sessions can use your own compatible U6 runner and a separate game_scarlett_master.exe. "+
            "Single player always keeps the installed U6 engine, its settings and saves. SixM by Ultimate 6 keeps its own data. "+
            "Each file is bound to its SHA-256 and checked again before every start.",
            "Online-Sitzungen können einen eigenen kompatiblen U6-Runner und eine separate game_scarlett_master.exe verwenden. "+
            "Der Einzelspieler behält immer die installierte U6-Engine, ihre Einstellungen und Spielstände. SixM by Ultimate 6 nutzt eigene Daten. "+
            "Jede Datei wird an ihren SHA-256 gebunden und vor jedem Start erneut geprüft.");
        PickRunner.Content=T("Choose runner","Runner wählen");
        PickGame.Content=T("Choose game file","Spieldatei wählen");
        ResetRunner.Content=T("Use installed files","Installierte Dateien verwenden");
        PickRunner.ToolTip=T("A compatible x64 U6 runner (.exe) on a local drive","Kompatibler x64-U6-Runner (.exe) auf einem lokalen Laufwerk");
        PickGame.ToolTip=T("A separate game_scarlett_master.exe on a local drive","Separate game_scarlett_master.exe auf einem lokalen Laufwerk");
        ResetRunner.ToolTip=T("Installed U6 engine and game folder from game-dir.txt","Installierte U6-Engine und Spielordner aus game-dir.txt");
    }

    void SetupRunner()
    {
        RunnerTexts();
        AutomationProperties.SetLiveSetting(RunnerState,AutomationLiveSetting.Polite);
        if(!runnerLoaded){runnerLoaded=true;LoadRunner();}
        ShowRunner();
    }

    internal static string? RunnerMessage(string code)=>code switch {
        "runner-path"=>T("Choose a file on a local drive, without a network path, link or junction.",
            "Datei auf einem lokalen Laufwerk wählen, ohne Netzwerkpfad, Verknüpfung oder Junction."),
        "runner-place"=>T("Keep runner and game file outside the online data and any SixM package folder.",
            "Runner und Spieldatei außerhalb der Online-Daten und jedes SixM-Paketordners ablegen."),
        "runner-name"=>T("Choose a runner .exe, and for the game a file named game_scarlett_master.exe.",
            "Als Runner eine .exe und als Spiel eine Datei namens game_scarlett_master.exe wählen."),
        "runner-incompatible"=>T("Not compatible with SixM by Ultimate 6. An x64 U6 runner with mod loader and separate data folders is required.",
            "Nicht mit SixM by Ultimate 6 kompatibel. Erforderlich ist ein x64-U6-Runner mit Mod-Loader und getrennten Datenordnern."),
        "runner-changed"=>T("A selected file is missing or was changed. Start blocked. Choose it again or use the installed files.",
            "Eine gewählte Datei fehlt oder wurde verändert. Start gesperrt. Erneut wählen oder installierte Dateien verwenden."),
        "runner-store"=>T("The saved selection is unreadable or was modified. Start blocked. Choose again or use the installed files.",
            "Die gespeicherte Auswahl ist unlesbar oder wurde verändert. Start gesperrt. Erneut wählen oder installierte Dateien verwenden."),
        "runner-read"=>T("The file could not be read.","Die Datei konnte nicht gelesen werden."),
        "six-collision"=>T("Other mods or a proxy are present in this runner.","Weitere Mods oder eine Proxy-DLL im Runner gefunden."),
        "six-disabled"=>T("LARP_NO_MODS=1 disables mods.","LARP_NO_MODS=1 deaktiviert Mods."),
        _=>null
    };

    void ShowRunner(string? note=null)
    {
        static string Line(string label,PinnedFile? pin,bool saved,string fallback)=>
            label+"  ·  "+(pin==null?fallback:Path.GetFileName(pin.Path)+"  ·  SHA-256 "+pin.Sha[..12]+"…  ·  "+
                (saved?T("Saved on this PC","Auf diesem PC gespeichert"):T("This session only","Nur diese Sitzung")));
        var lines=new List<string>{
            Line(T("U6 runner","U6-Runner"),runnerPin,keepRunner,T("installed U6 engine","installierte U6-Engine")),
            Line(T("Game","Spiel"),gamePin,keepGame,T("game folder from game-dir.txt","Spielordner aus game-dir.txt"))
        };
        if(runnerBlock is string block)lines.Add(RunnerMessage(block)??RunnerMessage("runner-changed")!);
        if(note!=null)lines.Add(note);
        RunnerState.Text=string.Join("\n",lines);
        ResetRunner.IsEnabled=runnerPin!=null || gamePin!=null || runnerBlock!=null || File.Exists(RunnerStore);
    }

    bool RunnerBusy()
    {
        if(!gameActive && request==null && !closing)return false;
        ShowRunner(T("Quit the game and wait for the current step first.","Zuerst das Spiel beenden und den laufenden Schritt abwarten."));
        return true;
    }

    void RunnerClick(object sender,RoutedEventArgs e)=>PickRunnerFile(true);
    void GameFileClick(object sender,RoutedEventArgs e)=>PickRunnerFile(false);

    void DefaultRunnerClick(object sender,RoutedEventArgs e)
    {
        if(RunnerBusy())return;
        ResetRunnerChoice();
    }

    internal void ResetRunnerChoice()
    {
        runnerPin=gamePin=null;
        runnerPath=gamePath=null;
        runnerBlock=null;
        keepRunner=keepGame=false;
        string? note=T("SixM uses the installed U6 engine and game folder.","SixM verwendet die installierte U6-Engine und den Spielordner.");
        try {File.Delete(RunnerStore);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
            note=T("Could not remove the saved selection.","Gespeicherte Auswahl konnte nicht entfernt werden.");
        }
        ShowRunner(note);
    }

    void PickRunnerFile(bool runner)
    {
        if(RunnerBusy())return;
        string? last=runner?runnerPin?.Path:gamePin?.Path;
        var dialog=new OpenFileDialog{
            Title=runner?T("Choose a compatible U6 runner for SixM by Ultimate 6","Kompatiblen U6-Runner für SixM by Ultimate 6 wählen"):
                T("Choose game_scarlett_master.exe for SixM by Ultimate 6","game_scarlett_master.exe für SixM by Ultimate 6 wählen"),
            Filter=runner?T("U6 runner","U6-Runner")+" (*.exe)|*.exe":GameFileName+"|"+GameFileName,
            CheckFileExists=true,DereferenceLinks=false,Multiselect=false
        };
        if(last!=null && Path.GetDirectoryName(last) is string dir && Directory.Exists(dir))dialog.InitialDirectory=dir;
        if(dialog.ShowDialog(Window.GetWindow(this))!=true)return;
        string path=dialog.FileName;
        operation=Run(async ct=>{
            Status.Text=T("Checking file and SHA-256 …","Prüfe Datei und SHA-256 …");
            PinnedFile pin;
            try {pin=await Task.Run(()=>InspectRunner(path,runner,folder),ct);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
                ShowRunner(ex is Rejected r?RunnerMessage(r.Code)??RunnerMessage("runner-incompatible"):RunnerMessage("runner-read"));
                Status.Text=PackageState();
                return;
            }
            ct.ThrowIfCancellationRequested();
            var answer=Installed(runner,pin)?MessageBoxResult.Yes:ConfirmRunner(runner,pin);
            if(answer is MessageBoxResult.Yes or MessageBoxResult.No)AcceptRunner(runner,pin,answer==MessageBoxResult.Yes);
            else ShowRunner(T("Selection unchanged.","Auswahl unverändert."));
            Status.Text=PackageState();
        });
    }

    MessageBoxResult ConfirmRunner(bool runner,PinnedFile pin)
    {
#if DEBUG
        if(confirmRunner!=null)return confirmRunner(runner,pin);
#endif
        string text=(runner?T("Use this runner for SixM?","Diesen Runner für SixM verwenden?"):
                T("Use this game file for SixM?","Diese Spieldatei für SixM verwenden?"))+
            "\n\n"+pin.Path+"\nSHA-256 "+pin.Sha+"\n\n"+
            T("It runs with your Windows rights. Choose only files you trust. "+
              "Single player keeps the installed U6 engine and its saves.",
              "Die Datei läuft mit den eigenen Windows-Rechten. Nur vertrauenswürdige Dateien wählen. "+
              "Der Einzelspieler behält die installierte U6-Engine und seine Spielstände.")+"\n\n"+
            T("Yes · remember on this PC (protected for this Windows user)\nNo · this session only\nCancel · keep the current choice",
              "Ja · auf diesem PC merken (für diesen Windows-Benutzer geschützt)\nNein · nur für diese Sitzung\nAbbrechen · bisherige Auswahl behalten");
        var owner=Window.GetWindow(this);
        return owner==null?
            MessageBox.Show(text,"Ultimate 6",MessageBoxButton.YesNoCancel,MessageBoxImage.Warning,MessageBoxResult.Cancel):
            MessageBox.Show(owner,text,"Ultimate 6",MessageBoxButton.YesNoCancel,MessageBoxImage.Warning,MessageBoxResult.Cancel);
    }

    // The installed engine and game folder are the default, never a pinned extra choice.
    bool Installed(bool runner,PinnedFile pin)
    {
        if(configuration==null)return false;
        try {
            string installed=runner?configuration.Engine:configuration.Game;
            return Path.IsPathFullyQualified(installed) && Path.GetFullPath(installed).Equals(pin.Path,StringComparison.OrdinalIgnoreCase);
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){
            return false;
        }
    }

    internal void AcceptRunner(bool runner,PinnedFile pin,bool remember)
    {
        PinnedFile? chosen=Installed(runner,pin)?null:pin;
        if(runner){runnerPin=chosen;runnerPath=chosen?.Path;keepRunner=remember && chosen!=null;}
        else {gamePin=chosen;gamePath=chosen?.Path;keepGame=remember && chosen!=null;}
        runnerBlock=QuickCheck();
        string? note=chosen==null?(runner?T("This is the installed U6 engine. SixM uses it by default.","Das ist die installierte U6-Engine. SixM verwendet sie standardmäßig."):
            T("This is the game file from game-dir.txt. SixM uses it by default.","Das ist die Spieldatei aus game-dir.txt. SixM verwendet sie standardmäßig.")):null;
        try {
            if(!keepRunner && !keepGame)File.Delete(RunnerStore);
            else SaveRunner();
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or CryptographicException){
            keepRunner=keepGame=false;
            note=T("Could not update saved files. A previous selection may return next time.",
                "Speichern fehlgeschlagen. Beim nächsten Start kann die frühere Auswahl wieder gelten.");
        }
        ShowRunner(note);
    }

    static byte[] RunnerEntropy(string data)=>
        Encoding.UTF8.GetBytes("U6 SixM runner v1|"+Path.TrimEndingDirectorySeparator(Path.GetFullPath(data)).ToUpperInvariant());

    void SaveRunner()
    {
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(new SavedRunner(1,keepRunner?runnerPin:null,keepGame?gamePin:null));
        byte[] sealedData=ProtectedData.Protect(plain,RunnerEntropy(folder),DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(folder);
        string temp=RunnerStore+"."+Guid.NewGuid().ToString("N");
        try {
            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                file.Write(sealedData);
                file.Flush(true);
            }
            File.Move(temp,RunnerStore,true);
        } finally {
            if(File.Exists(temp))File.Delete(temp);
        }
    }

    void LoadRunner()
    {
        runnerPin=gamePin=null;
        runnerPath=gamePath=null;
        runnerBlock=null;
        keepRunner=keepGame=false;
        try {
            var info=new FileInfo(RunnerStore);
            if(!info.Exists)return;
            if(info.Length is <1 or >65536 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new Rejected("runner-store");
            byte[] plain=ProtectedData.Unprotect(File.ReadAllBytes(RunnerStore),RunnerEntropy(folder),DataProtectionScope.CurrentUser);
            var saved=JsonSerializer.Deserialize<SavedRunner>(plain);
            if(saved is not {V:1} || saved.Runner==null && saved.Game==null ||
               saved.Runner!=null && !Plausible(saved.Runner,true) || saved.Game!=null && !Plausible(saved.Game,false))
                throw new Rejected("runner-store");
            runnerPin=saved.Runner;gamePin=saved.Game;
            runnerPath=runnerPin?.Path;gamePath=gamePin?.Path;
            keepRunner=runnerPin!=null;
            keepGame=gamePin!=null;
            runnerBlock=QuickCheck();
        } catch(Exception ex) when(ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException or
                                     ArgumentException or NotSupportedException){
            runnerPin=gamePin=null;
            runnerPath=gamePath=null;
            keepRunner=keepGame=false;
            runnerBlock="runner-store";
        }
    }

    static bool Plausible(PinnedFile pin,bool runner)=>
        pin.Path!=null && pin.Sha!=null && Path.IsPathFullyQualified(pin.Path) && !pin.Path.StartsWith(@"\\") &&
        Regex.IsMatch(pin.Sha,"^[0-9a-f]{64}\\z") && pin.Size>0 &&
        (runner?!Path.GetFileName(pin.Path).Equals(GameFileName,StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(pin.Path).Equals(".exe",StringComparison.OrdinalIgnoreCase):
            Path.GetFileName(pin.Path).Equals(GameFileName,StringComparison.OrdinalIgnoreCase));

    // Cheap check at load and selection. The hash check runs under the lock before each start.
    string? QuickCheck()
    {
        foreach(var pin in new[]{runnerPin,gamePin}){
            if(pin==null)continue;
            try {
                RunnerLocation(pin.Path,folder);
                var info=new FileInfo(pin.Path);
                if(!info.Exists || info.Length!=pin.Size)return "runner-changed";
            } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return "runner-changed";}
        }
        return null;
    }

    // Called off the UI thread right before GamePlan. Returns null for the installed files.
    FileStream? LockRunner()
    {
        if(runnerBlock is string block)throw new Rejected(block);
        PinnedFile? runner=runnerPin,game=gamePin;
        if(runner==null && game==null)return null;
        FileStream? gameLock=null;
        RunnerLock? both=null;
        try {
            if(game!=null){
                RunnerLocation(game.Path,folder);
                gameLock=new FileStream(game.Path,FileMode.Open,FileAccess.Read,FileShare.Read,1<<16,FileOptions.SequentialScan);
                CheckPinned(gameLock,game);
            }
            if(runner==null){
                var result=gameLock;gameLock=null;
                return result;
            }
            RunnerLocation(runner.Path,folder);
            both=new RunnerLock(runner.Path,gameLock);
            gameLock=null;
            CheckPinned(both,runner);
            var locked=both;both=null;
            return locked;
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
            string code=ex is Rejected r && RunnerMessage(r.Code)!=null?r.Code:"runner-changed";
            runnerBlock=code;
            if(Dispatcher.CheckAccess())ShowRunner();
            else _=Dispatcher.InvokeAsync(()=>ShowRunner());
            throw new Rejected(code);
        } finally {
            gameLock?.Dispose();
            both?.Dispose();
        }
    }

    static void CheckPinned(FileStream stream,PinnedFile pin)
    {
        if(!FinalPath(stream).Equals(pin.Path,StringComparison.OrdinalIgnoreCase) || stream.Length!=pin.Size)
            throw new Rejected("runner-changed");
        if(!Convert.ToHexStringLower(SHA256.HashData(stream)).Equals(pin.Sha,StringComparison.Ordinal))
            throw new Rejected("runner-changed");
        stream.Position=0;
    }

    // Local drive, no UNC/device path, no alternate stream, no reparse point on the way,
    // and never inside the online data (SixM package, client data, saves) or any SixM package.
    internal static string RunnerLocation(string path,string data)
    {
        if(string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\") || path.StartsWith("//") || !Path.IsPathFullyQualified(path))
            throw new Rejected("runner-path");
        string full=Path.GetFullPath(path);
        string root=Path.GetPathRoot(full)??"";
        if(root.Length!=3 || full.IndexOf(':',2)>=0)throw new Rejected("runner-path");
        if(new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))throw new Rejected("runner-path");
        for(string? p=full;p!=null;p=Path.GetDirectoryName(p)){
            if((File.Exists(p) || Directory.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new Rejected("runner-path");
        }
        string own=Path.TrimEndingDirectorySeparator(Path.GetFullPath(data));
        if(full.Equals(own,StringComparison.OrdinalIgnoreCase) ||
           full.StartsWith(own+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) ||
           full.Split(Path.DirectorySeparatorChar).Any(s=>s.Equals("U6-SixM-"+SixRuntime.Release,StringComparison.OrdinalIgnoreCase)))
            throw new Rejected("runner-place");
        return full;
    }

    // Validates one user-selected file and returns its pin. Never starts it.
    internal static PinnedFile InspectRunner(string path,bool runner,string data)
    {
        string full=RunnerLocation(path,data);
        CheckName(full,runner);
        using var stream=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read,1<<16,FileOptions.SequentialScan);
        string actual=FinalPath(stream);
        if(!actual.Equals(full,StringComparison.OrdinalIgnoreCase)){
            // 8.3 names or a substituted drive: validate and keep the real long path.
            full=RunnerLocation(actual,data);
            CheckName(full,runner);
        }
        if(stream.Length<1<<20 || stream.Length>(runner?512L<<20:4L<<30))throw new Rejected("runner-incompatible");
        try {
            using var pe=new PEReader(stream,PEStreamOptions.LeaveOpen);
            var headers=pe.PEHeaders;
            var flags=headers.CoffHeader.Characteristics;
            if(headers.CoffHeader.Machine!=Machine.Amd64 || headers.PEHeader?.Magic!=PEMagic.PE32Plus ||
               !flags.HasFlag(Characteristics.ExecutableImage) || flags.HasFlag(Characteristics.Dll) ||
               runner && headers.PEHeader.Subsystem is not (Subsystem.WindowsCui or Subsystem.WindowsGui))
                throw new Rejected("runner-incompatible");
        } catch(BadImageFormatException){throw new Rejected("runner-incompatible");}
        stream.Position=0;
        string sha=Convert.ToHexStringLower(SHA256.HashData(stream));
        if(runner){
            // The open handle keeps the bytes fixed while the shared SixM checks read them.
            try {
                SixRuntime.RunnerFolders(full,Environment.GetEnvironmentVariable("LARP_NO_MODS"));
                SixRuntime.CheckRunner(full);
            } catch(Rejected e) when(e.Code=="six-engine"){throw new Rejected("runner-incompatible");}
        }
        return new PinnedFile(full,stream.Length,sha);
    }

    static void CheckName(string full,bool runner)
    {
        string name=Path.GetFileName(full);
        bool ok=runner?Path.GetExtension(name).Equals(".exe",StringComparison.OrdinalIgnoreCase) &&
                !name.Equals(GameFileName,StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("Ultimate6.exe",StringComparison.OrdinalIgnoreCase):
            name.Equals(GameFileName,StringComparison.OrdinalIgnoreCase);
        if(!ok)throw new Rejected("runner-name");
    }

    [DllImport("kernel32.dll",EntryPoint="GetFinalPathNameByHandleW",ExactSpelling=true,CharSet=CharSet.Unicode,SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetFinalPathName(SafeFileHandle file,[Out] char[] buffer,uint length,uint flags);

    static string FinalPath(FileStream stream)
    {
        var buffer=new char[1024];
        uint length=GetFinalPathName(stream.SafeFileHandle,buffer,(uint)buffer.Length,0);
        if(length>=buffer.Length){
            buffer=new char[length+1];
            length=GetFinalPathName(stream.SafeFileHandle,buffer,(uint)buffer.Length,0);
        }
        if(length==0 || length>=buffer.Length)throw new Rejected("runner-path");
        string path=new(buffer,0,(int)length);
        if(path.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase))throw new Rejected("runner-path");
        return path.StartsWith(@"\\?\",StringComparison.Ordinal)?path[4..]:path;
    }
}
