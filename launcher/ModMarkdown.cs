using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Coast;

// A small, safe reading view of a GitHub README: headings, paragraphs, lists, tables and code
// as plain text. No HTML is executed, no remote content is loaded here.
internal static partial class ModMarkdown
{
    internal enum Kind { Heading1, Heading2, Heading3, Paragraph, Bullet, Code, Quote }
    internal sealed record Block(Kind Kind,string Text);

    [GeneratedRegex(@"<!--.*?-->",RegexOptions.Singleline,250)] private static partial Regex Comments();
    [GeneratedRegex(@"<h([1-3])[^>]*>(.*?)</h\1>",RegexOptions.Singleline|RegexOptions.IgnoreCase,250)] private static partial Regex HtmlHeading();
    [GeneratedRegex(@"<br\s*/?>|</p>|</div>|</li>",RegexOptions.IgnoreCase,250)] private static partial Regex HtmlBreak();
    [GeneratedRegex(@"<[^>]+>",RegexOptions.None,250)] private static partial Regex Tags();
    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)",RegexOptions.None,250)] private static partial Regex Images();
    [GeneratedRegex(@"\[!\[[^\]]*\]\([^)]*\)\]\([^)]*\)",RegexOptions.None,250)] private static partial Regex LinkedImages();
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)",RegexOptions.None,250)] private static partial Regex Links();
    [GeneratedRegex(@"`([^`]+)`",RegexOptions.None,250)] private static partial Regex InlineCode();
    [GeneratedRegex(@"^\s*\|?\s*:?-{2,}",RegexOptions.None,250)] private static partial Regex TableRule();
    [GeneratedRegex(@"^\s*(?:[-*+]|\d+[.)])\s+(.*)$",RegexOptions.None,250)] private static partial Regex ListItem();
    [GeneratedRegex(@"<img[^>]+src\s*=\s*[""']([^""']+)[""']",RegexOptions.IgnoreCase,250)] private static partial Regex HtmlImage();
    [GeneratedRegex(@"!\[[^\]]*\]\(\s*<?([^)\s>]+)",RegexOptions.None,250)] private static partial Regex MarkdownImage();

    static string Inline(string text) {
        text=LinkedImages().Replace(text,"");
        text=Images().Replace(text,"");
        text=Links().Replace(text,"$1");
        text=InlineCode().Replace(text,"$1");
        text=Tags().Replace(text,"");
        text=text.Replace("&nbsp;"," ").Replace("&middot;","·");
        return WebUtility.HtmlDecode(text).Replace("\\|","|").Trim();
    }

    // Sections that matter to developers or sponsors rather than to someone installing the mod.
    [GeneratedRegex(@"build|compil|contribut|licen[cs]e|credit|support|sponsor|donat|communit|discord|repository|layout|documentation|changelog|testing|tests|technical|architecture|internals|roadmap|star history|faq|legal|antivirus|virustotal|writing a mod|making mods|sdk",RegexOptions.IgnoreCase,250)]
    private static partial Regex NoiseSection();

    // Navigation rows, language switchers and badge lines: mostly links with little text of their own.
    static bool Noise(string raw) {
        int links=Links().Matches(raw).Count+Images().Matches(raw).Count+HtmlImage().Matches(raw).Count;
        if(links<2)return false;
        string rest=Inline(Links().Replace(LinkedImages().Replace(raw,""),""));
        return rest.Trim(' ','|','·','•','-','—','*','&',';').Length<24;
    }

    // Centered intro taglines ("A • B • C • D") repeat what the page already says.
    static bool Tagline(string text)=>text.Count(c=>c is '•' or '|')>=3 && !Regex.IsMatch(text,@"[a-z]\.\s+[A-Z]");

    // A README is foreign text: at most 256 KiB is read, and every pattern gives up after 250 ms
    // (then the page shows no README rather than freezing).
    static string Bounded(string text)=>text.Length>256*1024?text[..(256*1024)]:text;
    internal static List<Block> Parse(string markdown,int maxBlocks=160) {
        try{ return ParseText(Bounded(markdown),maxBlocks); }
        catch(RegexMatchTimeoutException){ return []; }
    }
    static List<Block> ParseText(string markdown,int maxBlocks) {
        var blocks=new List<Block>();
        string text=Comments().Replace(markdown.Replace("\r",""),"");
        text=HtmlHeading().Replace(text,m=>"\n"+new string('#',int.Parse(m.Groups[1].Value))+" "+m.Groups[2].Value+"\n");
        text=HtmlBreak().Replace(text,"\n");
        var paragraph=new List<string>();
        int skipLevel=0;
        void Flush(){
            var raw=string.Join(' ',paragraph);
            paragraph.Clear();
            if(skipLevel>0 || Noise(raw))return;
            var joined=Inline(raw);
            if(joined.Length>0 && !Tagline(joined))blocks.Add(new Block(Kind.Paragraph,joined));
        }
        bool code=false; var codeLines=new List<string>();
        foreach(var source in text.Split('\n')){
            if(blocks.Count>=maxBlocks)break;
            string line=source.TrimEnd();
            if(line.TrimStart().StartsWith("```")){
                if(code){
                    if(skipLevel==0 && codeLines.Count>0)
                        blocks.Add(new Block(Kind.Code,string.Join('\n',codeLines.Take(10))+(codeLines.Count>10?"\n…":"")));
                    codeLines.Clear(); code=false;
                }else { Flush(); code=true; }
                continue;
            }
            if(code){ codeLines.Add(line); continue; }
            string trimmed=line.Trim();
            if(trimmed.Length==0 || trimmed is "---" or "***"){ Flush(); continue; }
            if(trimmed.StartsWith('#')){
                Flush();
                int level=trimmed.TakeWhile(c=>c=='#').Count();
                var title=Inline(trimmed[level..]);
                if(skipLevel>0 && level<=skipLevel)skipLevel=0;
                if(skipLevel>0)continue;
                if(level>1 && NoiseSection().IsMatch(title)){ skipLevel=level; continue; }
                if(title.Length>0)blocks.Add(new Block(level<=1?Kind.Heading1:level==2?Kind.Heading2:Kind.Heading3,title));
                continue;
            }
            if(skipLevel>0)continue;
            if(trimmed.StartsWith('|')){
                Flush();
                if(TableRule().IsMatch(trimmed) || Noise(trimmed))continue;
                var cells=trimmed.Trim('|').Split('|').Select(Inline).Where(c=>c.Length>0);
                var row=string.Join("  ·  ",cells);
                if(row.Length>0)blocks.Add(new Block(Kind.Bullet,row));
                continue;
            }
            if(ListItem().Match(line) is {Success:true} item){
                Flush();
                if(Noise(item.Groups[1].Value))continue;
                var entry=Inline(item.Groups[1].Value);
                if(entry.Length>0)blocks.Add(new Block(Kind.Bullet,entry));
                continue;
            }
            // Callouts in these READMEs are invitations and tips, not part of what the mod does.
            if(trimmed.StartsWith('>')){ Flush(); continue; }
            paragraph.Add(trimmed);
        }
        Flush();
        return blocks;
    }

    // The first picture of a README that is hosted on GitHub, never a badge.
    internal static Uri? Picture(string markdown,string repo,string branch) {
        try{ return PictureIn(Bounded(markdown),repo,branch); }
        catch(RegexMatchTimeoutException){ return null; }
    }
    static Uri? PictureIn(string markdown,string repo,string branch) {
        foreach(Match m in HtmlImage().Matches(markdown).Concat(MarkdownImage().Matches(markdown)).OrderBy(m=>m.Index)){
            string src=WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
            if(src.Contains("badge",StringComparison.OrdinalIgnoreCase) || src.EndsWith(".svg",StringComparison.OrdinalIgnoreCase))continue;
            if(!Regex.IsMatch(src,@"\.(png|jpe?g|gif|bmp)(\?.*)?$",RegexOptions.IgnoreCase))continue;
            Uri? uri;
            if(Uri.TryCreate(src,UriKind.Absolute,out var absolute))uri=absolute;
            else {
                var path=src.TrimStart('.','/');
                if(path.Contains(".."))continue;
                uri=new Uri($"https://raw.githubusercontent.com/{repo}/{branch}/{path}");
            }
            if(uri.Host=="github.com" && uri.AbsolutePath.Contains("/blob/"))
                uri=new Uri("https://raw.githubusercontent.com"+uri.AbsolutePath.Replace("/blob/","/"));
            if(ModSource.Allowed(uri))return uri;
        }
        return null;
    }

    // **bold** and __bold__ become semibold runs; other markup was already removed by Parse.
    static void Fill(TextBlock t,string text) {
        t.Inlines.Clear();
        var parts=Regex.Split(text,@"(\*\*|__)");
        bool bold=false;
        foreach(var part in parts){
            if(part is "**" or "__"){ bold=!bold; continue; }
            if(part.Length>0)t.Inlines.Add(new Run(part){FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal});
        }
    }

    // Same type system as the rest of the launcher: Bebas headings over a pink rule, calm Outfit body text.
    internal static IEnumerable<FrameworkElement> Render(IEnumerable<Block> blocks,FrameworkElement scope) {
        TextBlock Body(string text,double size=15.5){
            var t=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=size,LineHeight=size*1.5,
                LineStackingStrategy=LineStackingStrategy.BlockLineHeight};
            Fill(t,text);
            t.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
            foreach(var run in t.Inlines.OfType<Run>().Where(r=>r.FontWeight==FontWeights.SemiBold))run.SetResourceReference(TextElement.ForegroundProperty,"White");
            return t;
        }
        foreach(var b in blocks){
            string plain=b.Text.Replace("**","").Replace("__","");
            switch(b.Kind){
                case Kind.Heading1: case Kind.Heading2:{
                    var head=new StackPanel{Margin=new Thickness(0,22,0,10)};
                    head.Children.Add(new TextBlock{Text=plain,Style=(Style)scope.FindResource("Heading"),FontSize=24,TextWrapping=TextWrapping.Wrap});
                    var rule=new Border{Height=2,Margin=new Thickness(0,5,0,0),MaxWidth=420,HorizontalAlignment=HorizontalAlignment.Left,Width=420};
                    rule.SetResourceReference(Border.BackgroundProperty,"Rule");
                    head.Children.Add(rule);
                    yield return head;
                    continue;
                }
                case Kind.Heading3:
                    yield return new TextBlock{Text=plain,Style=(Style)scope.FindResource("Heading"),FontSize=19,
                        TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,14,0,6)};
                    continue;
                case Kind.Bullet:{
                    var row=new DockPanel{Margin=new Thickness(2,3,0,3)};
                    var mark=new Border{Width=6,Height=6,Margin=new Thickness(0,9,12,0),VerticalAlignment=VerticalAlignment.Top};
                    mark.SetResourceReference(Border.BackgroundProperty,"Pink");
                    DockPanel.SetDock(mark,Dock.Left);
                    row.Children.Add(mark);
                    row.Children.Add(Body(b.Text,15));
                    yield return row;
                    continue;
                }
                case Kind.Code:{
                    var t=new TextBlock{Text=plain,FontFamily=new FontFamily("Cascadia Mono, Consolas"),FontSize=13,TextWrapping=TextWrapping.NoWrap};
                    t.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
                    var box=new Border{Child=t,Padding=new Thickness(14,10,14,10),Background=new SolidColorBrush(Color.FromArgb(0x45,0,0,0)),
                        BorderBrush=new SolidColorBrush(Color.FromArgb(0x26,255,255,255)),BorderThickness=new Thickness(1)};
                    yield return new ScrollViewer{Content=box,Margin=new Thickness(0,6,0,10),HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility=ScrollBarVisibility.Disabled,Focusable=false};
                    continue;
                }
                case Kind.Quote:
                    continue;
                default:{
                    var t=Body(b.Text);
                    t.Margin=new Thickness(0,2,0,10);
                    yield return t;
                    continue;
                }
            }
        }
    }
}
