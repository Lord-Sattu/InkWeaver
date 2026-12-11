using System;
using System.Windows.Media;
using Wpf.Ui.Appearance;

namespace StudySuit.PdfReader.Services;

/// <summary>
/// Generates harmonious, theme-synchronized accent color variants ensuring optimal
/// contrast, vibrant visibility in Dark mode, and deep readability in Light mode.
/// </summary>
public static class AccentColorHelper
{
    public static void ColorToHsl(Color color, out double h, out double s, out double l)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;

        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        l = (max + min) / 2.0;

        if (Math.Abs(delta) < 1e-5)
        {
            h = 0;
            s = 0;
        }
        else
        {
            s = l <= 0.5 ? delta / (max + min) : delta / (2.0 - max - min);

            if (Math.Abs(max - r) < 1e-5)
            {
                h = ((g - b) / delta) + (g < b ? 6.0 : 0.0);
            }
            else if (Math.Abs(max - g) < 1e-5)
            {
                h = ((b - r) / delta) + 2.0;
            }
            else
            {
                h = ((r - g) / delta) + 4.0;
            }

            h *= 60.0;
        }
    }

    public static Color HslToColor(double h, double s, double l, byte a = 255)
    {
        h = (h % 360.0 + 360.0) % 360.0;
        s = Math.Clamp(s, 0.0, 1.0);
        l = Math.Clamp(l, 0.0, 1.0);

        if (s == 0.0)
        {
            byte gray = (byte)Math.Round(l * 255.0);
            return Color.FromArgb(a, gray, gray, gray);
        }

        double q = l < 0.5 ? l * (1.0 + s) : l + s - (l * s);
        double p = (2.0 * l) - q;

        double r = HueToRgb(p, q, (h / 360.0) + (1.0 / 3.0));
        double g = HueToRgb(p, q, h / 360.0);
        double b = HueToRgb(p, q, (h / 360.0) - (1.0 / 3.0));

        return Color.FromArgb(
            a,
            (byte)Math.Clamp(Math.Round(r * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(g * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(b * 255.0), 0, 255));
    }

    private static double HueToRgb(double p, double q, double t)
    {
        if (t < 0.0) t += 1.0;
        if (t > 1.0) t -= 1.0;
        if (t < 1.0 / 6.0) return p + ((q - p) * 6.0 * t);
        if (t < 1.0 / 2.0) return q;
        if (t < 2.0 / 3.0) return p + ((q - p) * ((2.0 / 3.0) - t) * 6.0);
        return p;
    }

    public static Color GetContrastingTextColor(Color bg)
    {
        // Standard relative luminance (WCAG 2.1)
        double lum = ((0.2126 * bg.R) + (0.7152 * bg.G) + (0.0722 * bg.B)) / 255.0;
        return lum > 0.55 ? Colors.Black : Colors.White;
    }

    /// <summary>
    /// Generates primary, secondary, tertiary, and text accent variants for the target theme.
    /// In Dark mode: Accent is lifted and vibrantly tuned so it glows clearly against dark surfaces.
    /// In Light mode: Accent is deepened and saturated so it maintains strong contrast against white.
    /// </summary>
    public static (Color defaultFill, Color secondaryFill, Color tertiaryFill, Color textFill, Color onAccentText)
        GeneratePalette(Color baseColor, ApplicationTheme theme)
    {
        ColorToHsl(baseColor, out double h, out double s, out double l);

        if (theme == ApplicationTheme.Dark)
        {
            // Dark Mode: surfaces are dark (#181818 / #202020).
            // Lift lightness to 0.55-0.65 so defaultFill pops against black.
            double targetL = Math.Clamp(Math.Max(l, 0.56), 0.52, 0.66);
            double targetS = Math.Clamp(Math.Max(s, 0.70), 0.55, 0.95);

            Color defaultFill = HslToColor(h, targetS, targetL);
            Color secondaryFill = HslToColor(h, targetS, Math.Clamp(targetL + 0.07, 0.56, 0.75));
            Color tertiaryFill = HslToColor(h, targetS, Math.Clamp(targetL + 0.14, 0.62, 0.82));

            // Text on dark background: high luminance (lightness >= 0.74) for crisp readability
            Color textFill = HslToColor(h, Math.Clamp(targetS, 0.65, 0.95), Math.Clamp(targetL + 0.16, 0.74, 0.88));
            Color onAccentText = GetContrastingTextColor(defaultFill);

            return (defaultFill, secondaryFill, tertiaryFill, textFill, onAccentText);
        }
        else
        {
            // Light Mode: surfaces are white (#FFFFFF).
            // Deepen lightness to 0.36-0.45 so defaultFill is rich and never washed out.
            double targetL = Math.Clamp(Math.Min(l, 0.44), 0.34, 0.48);
            double targetS = Math.Clamp(Math.Max(s, 0.75), 0.60, 0.95);

            Color defaultFill = HslToColor(h, targetS, targetL);
            Color secondaryFill = HslToColor(h, targetS, Math.Clamp(targetL - 0.06, 0.26, 0.42));
            Color tertiaryFill = HslToColor(h, targetS, Math.Clamp(targetL - 0.12, 0.20, 0.36));

            // Text on white background: deep saturated tone (lightness <= 0.35) for crisp contrast
            Color textFill = HslToColor(h, Math.Clamp(targetS, 0.75, 1.0), Math.Clamp(targetL - 0.08, 0.24, 0.36));
            Color onAccentText = GetContrastingTextColor(defaultFill);

            return (defaultFill, secondaryFill, tertiaryFill, textFill, onAccentText);
        }
    }
}
