#if DEBUG
using System.IO;
using System.Windows;

namespace Coast;

public partial class Shell
{
    static void CheckPresetSharing(string output) {
        var a=new Configuration(Path.Combine(output,"sender"));
        var b=new Configuration(Path.Combine(output,"receiver"));
        Directory.CreateDirectory(a.Root);
        Directory.CreateDirectory(b.Root);
        File.WriteAllText(a.At("controls.ini"),"profile = custom\nmove_up = W, E\nprivate_key = local\n");
        File.WriteAllText(b.At("launcher.ini"),"launcher_language = de\n");
        File.WriteAllText(b.At("controls.ini"),"profile = custom\nmove_down = Z\n");
        Directory.CreateDirectory(b.At("data","7952987A"));
        File.WriteAllText(b.At("data","7952987A","settings.ini"),
            "[picture]\r\nresolution = 2560x1440\r\n[untested]\r\nobject_detail_distance = 1\r\ntexture_distance_all = 1\r\ntexture_upgrades_a_frame = 5\r\npeople_texture_limit = medium\r\nvehicle_texture_limit = high\r\n");
        a.Load(); b.Load();
        a["frame_generator"]="skodar";
        a["ray_tracing"]="high";
        a["depth_of_field"]="off";
        a["vignette"]="off";
        a["rt_ultra"]="max";
        a["mvfg_hudless"]="off";
        a["sun_alpha_shadows"]="4ray";
        a["volumetrics_raymarch_quality"]="high";
        a["tex_lod_scale_mat_high"]="0.5";
        a["aniso_16"]="on";
        a["rr_mode"]="balanced";
        a["rr_preset"]="f";
        a["rr_reflections"]="game"; a["rr_responsivity"]="on"; a["rr_phase"]="on";
        a["texture_bias"]="0.25";
        a["manual_mip_bias"]="0";
        a["object_detail_distance"]="2";
        a["texture_distance_all"]="4";
        a["tex_lod_scale_buildings"]="2";
        a["tex_lod_scale_slod4"]="64";
        a["small_cull_threshold"]="2";
        a["texture_upgrades_a_frame"]="40";
        a["people_texture_limit"]="ultra";
        a["vehicle_texture_limit"]="ultra";
        a["pom_quality"]="ultra";
        a["timecycle_quality"]="ultra";
        Warmup.SaveTier(a.LmbRoot,"essential");
        var code=a.CopyPreset();
        var shared=Configuration.ReadPreset(code);
        Check(shared.Values["rr_reflections"]=="game" && shared.Values["rr_responsivity"]=="on" &&
              shared.Values["rr_phase"]=="on","RR guide preferences survive a share code");
        Check(shared.Values["rt_ultra"]=="max" && shared.Values["mvfg_hudless"]=="off" &&
              shared.Values["sun_alpha_shadows"]=="4ray" && shared.Values["tex_lod_scale_mat_high"]=="0.5" &&
              shared.Values["volumetrics_raymarch_quality"]=="high","1.0.5 advanced choices included in P1");
        foreach(var bad in new[]{code[..^5],"Other-"+code,code[..20]+(code[20]=='A'?"B":"A")+code[21..],new string('x',25000)}) {
            try { Configuration.ReadPreset(bad); throw new Exception("Invalid preset accepted"); }
            catch(InvalidDataException) { }
        }
        bool language=Loc.German;
        try {
            foreach(bool german in new[]{false,true}) {
                Loc.German=german;
                string clipboard="";
                var window=new PresetWindow(b,()=>clipboard,b.InjectPreset);
                void Click(System.Windows.Controls.Button button)=>button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                void Snapshot(string name) {
                    var page=window.Page;
                    page.Measure(new Size(470,500));
                    page.Arrange(new Rect(0,0,470,page.DesiredSize.Height));
                    page.UpdateLayout();
                    Check(page.ActualHeight<=420,"Preset editor fits the minimum launcher height");
                    File.WriteAllBytes(Path.Combine(output,name+(german?"-de":"")+".png"),Png(page,470,(int)Math.Ceiling(page.ActualHeight)));
                }
                Check(!window.Inject.IsEnabled && window.Placeholder.Visibility==Visibility.Visible,"Empty field blocks import");
                Snapshot("presets");
                window.Code.Text="  \r\n";
                Check(!window.Inject.IsEnabled,"Blank code blocks import");
                window.Code.Text=code;
                Check(window.Inject.IsEnabled && window.Placeholder.Visibility==Visibility.Collapsed,"Typed code enables review");
                Click(window.Inject);
                string confirm=Loc.T("Apply preset","Übernehmen");
                Check(window.InjectText.Text==confirm && b["frame_generator"]!="skodar","Field preview does not apply");
                Snapshot("preset-review");
                window.Code.Text=code[..^5];
                Check(window.InjectText.Text!=confirm,"An edit invalidates the previously reviewed code");
                Click(window.Inject);
                Check(window.InjectText.Text!=confirm && b["frame_generator"]!="skodar","Invalid input cannot apply the previous code");
                Click(window.PasteButton);
                Check(window.Code.Text==code[..^5],"Empty clipboard keeps the text being edited");
                clipboard="  "+code+"\r\n";
                Click(window.PasteButton);
                Check(window.Code.Text==code && window.InjectText.Text!=confirm,"Paste only fills the field");
                clipboard="Other-"+code;
                Click(window.Inject);
                Check(window.InjectText.Text==confirm,"Review uses the visible code even after the clipboard changes");
                Click(window.Copy);
                Check(window.InjectText.Text!=confirm && b["frame_generator"]!="skodar","Cancel preserves the receiver");
                window.Close();
            }
        } finally { Loc.German=language; }
        b.InjectPreset(Configuration.ReadPreset(code));
        b.Load();
        string bIni=File.ReadAllText(b.At("data","7952987A","settings.ini"));
        string bMenu=File.ReadAllText(b.At("data","7952987A","menu_style.ini"));
        Check(b.CopyPreset()==code && b["launcher_language"]=="de" && !File.ReadAllText(b.At("controls.ini")).Contains("private_key"),
            "U6 preset including RT, FG, bindings, tier and local-only isolation");
        Check(b["depth_of_field"]=="off" && bMenu.Contains("depth_of_field = off") &&
            b["rr_mode"]=="balanced" && b["rr_preset"]=="f" && b["texture_bias"]=="0.25" &&
            b["object_detail_distance"]=="2" && b["texture_distance_all"]=="4" &&
            b["tex_lod_scale_buildings"]=="2" && b["tex_lod_scale_slod4"]=="64" &&
            b["small_cull_threshold"]=="2" && b["pom_quality"]=="ultra" && b["timecycle_quality"]=="ultra",
            "Full graphics, DoF, RR, bias, and far LOD settings survive preset injection");
        Check(bIni.Contains("lod_scale = 2") && bIni.Contains("tex_lod_scale_global = 4") &&
            bIni.Contains("max_tex_upgrades_per_frame = 40") && bIni.Contains("ped_max_texture_quality = ultra") &&
            bIni.Contains("vehicle_max_texture_quality = ultra") &&
            !bIni.Contains("object_detail_distance =") && !bIni.Contains("texture_distance_all =") &&
            !bIni.Contains("texture_upgrades_a_frame =") && !bIni.Contains("people_texture_limit =") &&
            !bIni.Contains("vehicle_texture_limit ="),
            "Canonical engine keys written and ignored legacy keys stripped from settings.ini");
        File.AppendAllText(b.At("launcher.ini"),"; external change\n");
        try { b.InjectPreset(Configuration.ReadPreset(code)); throw new Exception("Conflict not detected"); }
        catch(IOException) { }
    }
}
#endif
