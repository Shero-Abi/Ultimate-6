namespace Coast;

internal readonly record struct HeaderLayout(double Top,double Title,double TabTop,double Tab,double Height,double Font,double Pad)
{
    internal static readonly HeaderLayout Fallback=new(20,60,98,34,146,22,14);
}
