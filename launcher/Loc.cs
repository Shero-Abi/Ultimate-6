using System.IO;

namespace Coast;

// Keep the English and German source pairs. The English text is also the key
// for the local Spanish and French resources. Never translate configuration IDs.
static class Loc
{
    internal const string Choices="en|de|es|fr";
    internal static string ActiveLocale { get; private set; }="en";
    internal static string LocaleTag=>ActiveLocale switch {"de"=>"de-DE","es"=>"es-ES","fr"=>"fr-FR",_=>"en-US"};
    internal static string LanguageName(string code)=>code switch {"de"=>"Deutsch","es"=>"Español","fr"=>"Français",_=>"English"};
    internal static void SetLocale(string? code)=>ActiveLocale=code is "de" or "es" or "fr"?code:"en";
#if DEBUG
    internal static bool German {get=>ActiveLocale=="de";set=>SetLocale(value?"de":"en");}
#endif

    static readonly Lazy<Dictionary<string,(string Es,string Fr)>> translations=new(LoadTranslations);
    static Dictionary<string,(string Es,string Fr)> LoadTranslations() {
        var result=new Dictionary<string,(string,string)>(StringComparer.Ordinal);
        void Read(string resource) {
            using var input=typeof(Loc).Assembly.GetManifestResourceStream(resource)??throw new InvalidDataException(resource);
            using var reader=new StreamReader(input);
            while(reader.ReadLine() is {} line){
                if(line.Length==0)continue;
                var cells=line.Replace(@"\n","\n").Split('\t');
                if(cells.Length!=3 || cells.Any(string.IsNullOrWhiteSpace) || !result.TryAdd(cells[0],(cells[1],cells[2])))
                    throw new InvalidDataException(resource+" · "+cells[0]);
            }
        }
        Read("U6.Texts.tsv");
#if !OFFLINE
        Read("U6.OnlineTexts.tsv");
#endif
        return result;
    }

    internal static string Translate(string text) {
        string code=ActiveLocale;
        if(code is not ("es" or "fr"))return text;
        string key=text.Trim();
        if(!translations.Value.TryGetValue(key,out var value))return text;
        string translated=code=="es"?value.Es:value.Fr;
        if(text.Length==key.Length)return translated;
        int first=text.Length-text.TrimStart().Length;
        return text[..first]+translated+text[(first+key.Length)..];
    }

    public static string T(string en,string de)=>ActiveLocale=="de"?de:Translate(en);
    internal static string F(string en,string de,params object[] values)=>string.Format(T(en,de),values);
    public static string P(string pair) {
        int i=pair.IndexOf('|');
        return i<0?Translate(pair):ActiveLocale=="de"?pair[(i+1)..]:Translate(pair[..i]);
    }
}
