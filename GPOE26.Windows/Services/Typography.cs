using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace GPOE26.Desktop.Services;

/// <summary>
/// Typographie, police au choix de l'utilisateur (Geist, Cascadia Mono, Inter, système)
/// et densité compacte de l'application Windows.
/// </summary>
public static class Typography
{
    public const string SettingKey = "text-size";
    public const string FontSettingKey = "ui-font";
    public const string DensitySettingKey = "ui-density";

    public static readonly (string Value, string Label)[] Choices =
    [
        ("normal", "Normale (100 %)"),
        ("plus", "Un peu plus grande (110 %)"),
        ("grand", "Plus grande (120 %)"),
    ];

    public static readonly (string Value, string Label)[] FontChoices =
    [
        ("geist", "Geist (par défaut)"),
        ("mono", "Cascadia Mono (OpenCode)"),
        ("inter", "Inter"),
        ("system", "Police Windows (Segoe UI)"),
    ];

    /// <summary>Points ajoutés à toutes les tailles : 0, 1 ou 2.</summary>
    public static int Step(string? value) => value switch { "plus" => 1, "grand" => 2, _ => 0 };

    public static int StepFromScale(int scale) => scale >= 115 ? 2 : scale >= 105 ? 1 : 0;

    public static int ScaleFromStep(int step) => step switch { >= 2 => 120, 1 => 110, _ => 100 };

    public static string NormalizeFont(string? font) =>
        font is "geist" or "mono" or "inter" or "system" ? font : "geist";

    public static string NormalizeDensity(string? density) =>
        density is "comfortable" ? "comfortable" : "compact";

    public static string FontStack(string? font) => NormalizeFont(font) switch
    {
        "mono" => "Cascadia Mono, Cascadia Code, Consolas",
        "inter" => "Inter, Segoe UI Variable Text, Segoe UI",
        "system" => "Segoe UI Variable Text, Segoe UI",
        _ => "Geist, Inter, Segoe UI Variable Text, Segoe UI"
    };

    /// <summary>Taille de base du texte de l'application (12 px en densité compacte).</summary>
    public static double Body(int step, string? density = "compact") =>
        (NormalizeDensity(density) == "comfortable" ? 13.0 : 12.0) + step;

    /// <summary>
    /// Met à jour la police, la densité et les tailles des contrôles WinUI.
    /// </summary>
    public static void Apply(ResourceDictionary resources, int step, string? font = null, string? density = null)
    {
        var compact = NormalizeDensity(density) == "compact";
        var baseFont = compact ? 12.0 : 13.0;
        var family = new FontFamily(FontStack(font));

        resources["AppFont"] = family;
        resources["ContentControlThemeFontFamily"] = family;
        resources["ControlContentThemeFontSize"] = baseFont + step;
        resources["ContentControlFontSize"] = baseFont + step;
        resources["BodyTextBlockFontSize"] = baseFont + step;
        resources["CaptionTextBlockFontSize"] = (compact ? 11.0 : 11.5) + step;
        resources["SubtitleTextBlockFontSize"] = 15.0 + step;
        resources["TitleTextBlockFontSize"] = 19.0 + step;
        resources["ToolTipContentThemeFontSize"] = 11.0 + step;
        resources["TextControlThemeMinHeight"] = (compact ? 26.0 : 30.0) + step * 2;
        resources["ListViewItemMinHeight"] = (compact ? 26.0 : 30.0) + step * 2;
        resources["ButtonPadding"] = compact ? new Thickness(8, 3, 8, 3) : new Thickness(10, 5, 10, 5);
    }
}
