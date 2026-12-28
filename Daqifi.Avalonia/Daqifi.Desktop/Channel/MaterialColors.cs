namespace Daqifi.Desktop.Channel;

public static class MaterialColors
{
    public const string LightBlue500 = "#03A9F4";

    public const string Cyan700 = "#0097A7";

    public const string Purple700 = "#7B1FA2";

    public const string Teal700 = "#00796B";

    public const string Lime700 = "#AFB42B";

    public const string Orange700 = "#F57C00";

    // Downstream-only (#863): lighter entries of the hues whose 500 and 700 entries are too dark
    // to read on the dark card, so every channel of a Nyquist has a legible default of its own.
    public const string DeepPurple300 = "#9575CD";

    // Downstream-only (#987): the analog default colours that are not in the lists above. The 16
    // analog defaults are chosen for distance from each other, not by shade.
    public const string Red400 = "#EF5350";
    public const string Blue600 = "#1E88E5";
    public const string Green600 = "#43A047";
    public const string CyanA200 = "#18FFFF";
    public const string YellowA100 = "#FFFF8D";
    public const string PurpleA200 = "#E040FB";
    public const string Orange200 = "#FFCC80";
    public const string Pink200 = "#F48FB1";
    public const string Green200 = "#A5D6A7";
    public const string DeepPurple200 = "#B39DDB";
    public const string Blue200 = "#90CAF9";
    public const string LightGreenA400 = "#76FF03";
    public const string DeepOrange200 = "#FFAB91";

    // Downstream-only (#987): the digital default colours that are not in the lists above.
    public const string GreenA400 = "#00E676";
    public const string Yellow600 = "#FDD835";
    public const string Purple400 = "#AB47BC";
    public const string Teal200 = "#80CBC4";
    public const string Brown400 = "#8D6E63";
    public const string Pink600 = "#D81B60";
    public const string Indigo400 = "#5C6BC0";
    public const string IndigoA100 = "#8C9EFF";
    public const string DeepPurpleA200 = "#7C4DFF";
    public const string DeepOrangeA400 = "#FF3D00";
    public const string Teal400 = "#26A69A";
    public const string LightGreen400 = "#9CCC65";
    public const string TealA200 = "#64FFDA";
}
