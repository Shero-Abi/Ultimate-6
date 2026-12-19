namespace Coast;

// The launcher speaks English by default; German is the alternative
// (System → Launcher language). Texts are written as "English|Deutsch" pairs
// where they live in tables, or picked with T(en, de) in code.
static class Loc
{
    public static bool German { get; set; }
    public static string T(string en,string de)=>German?de:en;
    public static string P(string pair) {
        int i=pair.IndexOf('|');
        return i<0?pair:German?pair[(i+1)..]:pair[..i];
    }
}
