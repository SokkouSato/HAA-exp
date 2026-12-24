using System.Windows.Media;

namespace Haa.Wpf.Infrastructure;

public readonly record struct ThemeAccentTokens(
    Color AccentFill,
    Color AccentHoverFill,
    Color AccentSoft,
    Color OnAccent,
    Color OnAccentHover,
    Color AccentText,
    Color AccentBorder,
    Color FocusRing);

/// <summary>
/// Pure WCAG 2.2 relative luminance, contrast ratio, and semantic theme token derivation helpers.
/// </summary>
public static class WcagContrastHelper
{
    public const double MinNormalTextContrast = 4.5;
    public const double MinNonTextContrast = 3.0;

    public static readonly Color DarkInk = Color.FromRgb(0x1F, 0x23, 0x29);
    public static readonly Color WhiteInk = Colors.White;

    public static readonly Color LightSurface = Color.FromRgb(0xFF, 0xFF, 0xFF);
    public static readonly Color LightSubtleSurface = Color.FromRgb(0xF5, 0xF6, 0xF8);
    public static readonly Color DarkSurface = Color.FromRgb(0x1E, 0x20, 0x25);
    public static readonly Color DarkSubtleSurface = Color.FromRgb(0x27, 0x2A, 0x32);

    /// <summary>
    /// Computes WCAG 2.2 relative luminance in [0, 1] for an sRGB color.
    /// </summary>
    public static double RelativeLuminance(Color color)
    {
        var r = LinearizeChannel(color.R / 255.0);
        var g = LinearizeChannel(color.G / 255.0);
        var b = LinearizeChannel(color.B / 255.0);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    /// <summary>
    /// Computes WCAG 2.2 contrast ratio in [1, 21] between two opaque colors.
    /// </summary>
    public static double ContrastRatio(Color c1, Color c2)
    {
        var l1 = RelativeLuminance(c1);
        var l2 = RelativeLuminance(c2);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    public static Color MixColor(Color baseColor, Color target, double targetWeight)
    {
        var w = Math.Clamp(targetWeight, 0.0, 1.0);
        var b = 1.0 - w;
        return Color.FromRgb(
            (byte)Math.Round(baseColor.R * b + target.R * w),
            (byte)Math.Round(baseColor.G * b + target.G * w),
            (byte)Math.Round(baseColor.B * b + target.B * w));
    }

    /// <summary>
    /// Derives contrast-compliant accent fills, foregrounds, accent text, accent borders, and focus ring
    /// for Light or Dark themes from any user-chosen accent color.
    /// </summary>
    public static ThemeAccentTokens DeriveAccentTokens(Color rawAccent, bool isDark)
    {
        var surface = isDark ? DarkSurface : LightSurface;
        var subtleSurface = isDark ? DarkSubtleSurface : LightSubtleSurface;

        // 1. Soft background tint
        var accentSoft = isDark
            ? MixColor(rawAccent, DarkSurface, 0.78)
            : MixColor(rawAccent, Colors.White, 0.88);

        // 2. Button fill + hover fill + compliant foregrounds (>= 4.5:1)
        var (accentFill, onAccent) = EnsureButtonFillContrast(rawAccent, MinNormalTextContrast);
        var rawHover = MixColor(accentFill, Colors.Black, 0.14);
        var (accentHoverFill, onAccentHover) = EnsureHoverFillContrast(rawHover, onAccent, MinNormalTextContrast);

        // 3. Accent text over both Surface and AccentSoft (>= 4.5:1)
        var accentText = EnsureContrastAgainstSurfaces(
            rawAccent,
            isDark ? WhiteInk : DarkInk,
            MinNormalTextContrast,
            surface,
            accentSoft);

        // 4. Accent border over both Surface and SubtleSurface (>= 3.0:1)
        var accentBorder = EnsureContrastAgainstSurfaces(
            rawAccent,
            isDark ? WhiteInk : DarkInk,
            MinNonTextContrast,
            surface,
            subtleSurface);

        // 5. Focus ring (>= 3.0:1 against Surface, SubtleSurface, and AccentFill)
        var focusRing = DeriveFocusRingColor(rawAccent, accentFill, surface, subtleSurface, isDark);

        return new ThemeAccentTokens(
            AccentFill: accentFill,
            AccentHoverFill: accentHoverFill,
            AccentSoft: accentSoft,
            OnAccent: onAccent,
            OnAccentHover: onAccentHover,
            AccentText: accentText,
            AccentBorder: accentBorder,
            FocusRing: focusRing);
    }

    private static (Color Fill, Color Foreground) EnsureButtonFillContrast(Color rawFill, double minRatio)
    {
        var darkContrast = ContrastRatio(rawFill, DarkInk);
        var whiteContrast = ContrastRatio(rawFill, WhiteInk);

        if (darkContrast >= minRatio || whiteContrast >= minRatio)
        {
            return darkContrast >= whiteContrast
                ? (rawFill, DarkInk)
                : (rawFill, WhiteInk);
        }

        // Mid-luminance accent (e.g. #0D9488 Teal or #EA580C Coral):
        // Find the minimal adjustment toward black (for WhiteInk) vs white (for DarkInk).
        var darkenForWhite = AdjustUntilContrast(rawFill, Colors.Black, WhiteInk, minRatio, out var darkenSteps);
        var lightenForDark = AdjustUntilContrast(rawFill, Colors.White, DarkInk, minRatio, out var lightenSteps);

        return darkenSteps <= lightenSteps
            ? (darkenForWhite, WhiteInk)
            : (lightenForDark, DarkInk);
    }

    private static (Color HoverFill, Color HoverForeground) EnsureHoverFillContrast(
        Color rawHover,
        Color preferredForeground,
        double minRatio)
    {
        if (ContrastRatio(rawHover, preferredForeground) >= minRatio)
            return (rawHover, preferredForeground);

        var alternate = preferredForeground == WhiteInk ? DarkInk : WhiteInk;
        if (ContrastRatio(rawHover, alternate) >= minRatio)
            return (rawHover, alternate);

        var target = preferredForeground == WhiteInk ? Colors.Black : Colors.White;
        var adjusted = AdjustUntilContrast(rawHover, target, preferredForeground, minRatio, out _);
        return (adjusted, preferredForeground);
    }

    private static Color AdjustUntilContrast(
        Color start,
        Color mixTarget,
        Color reference,
        double minRatio,
        out int steps)
    {
        if (ContrastRatio(start, reference) >= minRatio)
        {
            steps = 0;
            return start;
        }

        for (int i = 1; i <= 100; i++)
        {
            var candidate = MixColor(start, mixTarget, i / 100.0);
            if (ContrastRatio(candidate, reference) >= minRatio)
            {
                steps = i;
                return candidate;
            }
        }

        steps = 100;
        return mixTarget;
    }

    private static Color EnsureContrastAgainstSurfaces(
        Color start,
        Color mixTarget,
        double minRatio,
        params Color[] surfaces)
    {
        if (MeetsAll(start, minRatio, surfaces))
            return start;

        for (int i = 1; i <= 100; i++)
        {
            var candidate = MixColor(start, mixTarget, i / 100.0);
            if (MeetsAll(candidate, minRatio, surfaces))
                return candidate;
        }

        return mixTarget;
    }

    private static Color DeriveFocusRingColor(
        Color rawAccent,
        Color accentFill,
        Color surface,
        Color subtleSurface,
        bool isDark)
    {
        var target = isDark ? WhiteInk : DarkInk;
        // Prefer an accent-derived ring that meets >= 3.0:1 against surface, subtleSurface, and accentFill.
        for (int i = 0; i <= 100; i += 2)
        {
            var candidate = MixColor(rawAccent, target, i / 100.0);
            if (ContrastRatio(candidate, surface) >= MinNonTextContrast &&
                ContrastRatio(candidate, subtleSurface) >= MinNonTextContrast &&
                ContrastRatio(candidate, accentFill) >= MinNonTextContrast)
            {
                return candidate;
            }
        }

        // Fallback: pick high-contrast neutral or blue ring that stands out against surface, subtleSurface, and accentFill.
        var fallbacks = isDark
            ? new[] { Color.FromRgb(0xF8, 0xFA, 0xFC), Color.FromRgb(0x60, 0xA5, 0xFA), Color.FromRgb(0xF5, 0xB5, 0x47) }
            : new[] { DarkInk, Color.FromRgb(0x1D, 0x4E, 0xD8), Color.FromRgb(0x9A, 0x58, 0x00) };

        foreach (var fb in fallbacks)
        {
            if (ContrastRatio(fb, surface) >= MinNonTextContrast &&
                ContrastRatio(fb, subtleSurface) >= MinNonTextContrast &&
                ContrastRatio(fb, accentFill) >= MinNonTextContrast)
            {
                return fb;
            }
        }

        return target;
    }

    private static bool MeetsAll(Color candidate, double minRatio, Color[] surfaces)
    {
        foreach (var s in surfaces)
        {
            if (ContrastRatio(candidate, s) < minRatio)
                return false;
        }
        return true;
    }

    private static double LinearizeChannel(double channel)
        => channel <= 0.03928
            ? channel / 12.92
            : Math.Pow((channel + 0.055) / 1.055, 2.4);
}
