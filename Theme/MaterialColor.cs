using System;
using System.Collections.Generic;
using MechControl.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace MechControl.Theme;

public readonly record struct Rgba(byte R, byte G, byte B, byte A = 255)
{
    public Color ToColor() => Color.FromArgb(A, R, G, B);
}

/// <summary>
/// Material 3 TonalSpot 调色板。浅色/深色各一套。
/// 算法与 MyFinderBatteryWinUI 的 MaterialColor.cpp 保持一致。
/// </summary>
public sealed class Scheme
{
    public Rgba Primary, OnPrimary, PrimaryContainer, OnPrimaryContainer;
    public Rgba Secondary, OnSecondary, SecondaryContainer, OnSecondaryContainer;
    public Rgba Tertiary, OnTertiary, TertiaryContainer, OnTertiaryContainer;
    public Rgba Error, OnError, ErrorContainer, OnErrorContainer;
    public Rgba Surface, OnSurface, SurfaceVariant, OnSurfaceVariant;
    public Rgba SurfaceDim, SurfaceBright;
    public Rgba SurfaceContainerLowest, SurfaceContainerLow, SurfaceContainer;
    public Rgba SurfaceContainerHigh, SurfaceContainerHighest;
    public Rgba Outline, OutlineVariant;
    public Rgba InverseSurface, InverseOnSurface, InversePrimary;
}

public static class MaterialColor
{
    private const double Pi = Math.PI;
    private static readonly object Gate = new();
    private static Scheme? _light;
    private static Scheme? _dark;
    private static Rgba _seed = new(103, 80, 164);

    // 运行时换主题色：所有 ThemeResource 画刷共用一条归一化进度，
    // 颜色轴 ζ=1.0 不过冲，约 380ms 完成整体色调过渡。
    private sealed class TransitionEntry
    {
        public required SolidColorBrush Brush;
        public Color From;
        public Color To;
    }

    private static readonly List<TransitionEntry> PendingTransitions = new();
    private static Spring.Handle? _transitionHandle;

    private readonly record struct Lab(double L, double A, double B);

    private static double SrgbToLinear(double c) =>
        c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double LinearToSrgb(double c) =>
        c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055;

    private static Lab RgbToLab(double r, double g, double b)
    {
        double rl = SrgbToLinear(r), gl = SrgbToLinear(g), bl = SrgbToLinear(b);

        double x = 0.4124564 * rl + 0.3575761 * gl + 0.1804375 * bl;
        double y = 0.2126729 * rl + 0.7151522 * gl + 0.0721750 * bl;
        double z = 0.0193339 * rl + 0.1191920 * gl + 0.9503041 * bl;

        const double xn = 0.95047, yn = 1.0, zn = 1.08883;

        static double F(double t) =>
            t > 0.008856 ? Math.Cbrt(t) : (7.787 * t + 16.0 / 116.0);

        double fx = F(x / xn), fy = F(y / yn), fz = F(z / zn);
        return new Lab(116.0 * fy - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz));
    }

    private static bool LabToRgb(Lab lab, out double r, out double g, out double b)
    {
        double fy = (lab.L + 16.0) / 116.0;
        double fx = fy + lab.A / 500.0;
        double fz = fy - lab.B / 200.0;

        static double Finv(double t)
        {
            double t3 = t * t * t;
            return t3 > 0.008856 ? t3 : (t - 16.0 / 116.0) / 7.787;
        }

        const double xn = 0.95047, yn = 1.0, zn = 1.08883;

        double x = xn * Finv(fx);
        double y = yn * Finv(fy);
        double z = zn * Finv(fz);

        double rl = 3.2404542 * x - 1.5371385 * y - 0.4985314 * z;
        double gl = -0.9692660 * x + 1.8760108 * y + 0.0415560 * z;
        double bl = 0.0556434 * x - 0.2040259 * y + 1.0572252 * z;

        r = LinearToSrgb(rl);
        g = LinearToSrgb(gl);
        b = LinearToSrgb(bl);

        const double eps = 0.0005;
        return r >= -eps && r <= 1.0 + eps &&
               g >= -eps && g <= 1.0 + eps &&
               b >= -eps && b <= 1.0 + eps;
    }

    private static byte ToByte(double v) =>
        (byte)Math.Round(Math.Clamp(v, 0.0, 1.0) * 255.0);

    /// <summary>给定色相、chroma、L*（tone），超出 sRGB 色域时逐级降 chroma。</summary>
    private static Rgba Tonal(double hue, double chroma, double tone)
    {
        double hueRad = hue * Pi / 180.0;
        double cosH = Math.Cos(hueRad);
        double sinH = Math.Sin(hueRad);

        for (double c = chroma; c >= 0.0; c -= 0.5)
        {
            if (LabToRgb(new Lab(tone, c * cosH, c * sinH), out double r, out double g, out double b))
            {
                return new Rgba(ToByte(r), ToByte(g), ToByte(b));
            }
        }

        byte gray = ToByte(tone / 100.0);
        return new Rgba(gray, gray, gray);
    }

    public static Rgba AccentSeed()
    {
        try
        {
            var settings = new UISettings();
            var color = settings.GetColorValue(UIColorType.Accent);
            var seed = new Rgba(color.R, color.G, color.B);
            if (!((seed.R < 8 && seed.G < 8 && seed.B < 8) ||
                  (seed.R > 247 && seed.G > 247 && seed.B > 247)))
            {
                return seed;
            }
        }
        catch
        {
            // UISettings 在部分非打包环境不可用，走注册表回退。
        }

        return AccentSeedFromRegistry();
    }

    /// <summary>固定主题色种子；system 或未知值回退系统强调色。</summary>
    /// <summary>#RRGGBB / #AARRGGBB 转种子；解析失败回退系统强调色。</summary>
    public static Rgba AccentSeedFromHex(string hex)
    {
        try
        {
            string value = hex.TrimStart('#');
            if (value.Length == 8)
            {
                value = value[2..];
            }

            if (value.Length == 6 &&
                byte.TryParse(value[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
                byte.TryParse(value[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
                byte.TryParse(value[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            {
                return new Rgba(r, g, b);
            }
        }
        catch
        {
        }

        return AccentSeed();
    }

    public static Rgba AccentSeedFromName(string name) => name switch
    {
        "purple" => new Rgba(103, 80, 164),
        "green" => new Rgba(46, 125, 87),
        "blue" => new Rgba(31, 111, 178),
        "orange" => new Rgba(192, 106, 30),
        "pink" => new Rgba(168, 58, 122),
        "teal" => new Rgba(0, 122, 122),
        _ => AccentSeed()
    };

    public static Rgba AccentSeedFromRegistry()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentColorMenu") is int value)
            {
                var seed = new Rgba(
                    (byte)(value & 0xFF),
                    (byte)((value >> 8) & 0xFF),
                    (byte)((value >> 16) & 0xFF));
                if (!(seed.R < 8 && seed.G < 8 && seed.B < 8))
                {
                    return seed;
                }
            }
        }
        catch
        {
        }

        return new Rgba(103, 80, 164);
    }

    public static Scheme BuildScheme(Rgba seed, bool dark)
    {
        Lab seedLab = RgbToLab(seed.R / 255.0, seed.G / 255.0, seed.B / 255.0);
        double chroma = Math.Sqrt(seedLab.A * seedLab.A + seedLab.B * seedLab.B);
        double hue = Math.Atan2(seedLab.B, seedLab.A) * 180.0 / Pi;
        if (!double.IsFinite(hue) || chroma < 10.0)
        {
            hue = 264.0;
        }

        const double cP = 36.0, cS = 16.0, cT = 24.0, cN = 6.0, cNV = 8.0, cE = 72.0;
        double pHue = hue, sHue = hue, tHue = hue + 60.0, eHue = 25.0;

        Rgba P(double tone) => Tonal(pHue, cP, tone);
        Rgba S(double tone) => Tonal(sHue, cS, tone);
        Rgba T(double tone) => Tonal(tHue, cT, tone);
        Rgba N(double tone) => Tonal(hue, cN, tone);
        Rgba NV(double tone) => Tonal(hue, cNV, tone);
        Rgba E(double tone) => Tonal(eHue, cE, tone);

        var s = new Scheme();
        if (dark)
        {
            s.Primary = P(80); s.OnPrimary = P(20);
            s.PrimaryContainer = P(30); s.OnPrimaryContainer = P(90);
            s.Secondary = S(80); s.OnSecondary = S(20);
            s.SecondaryContainer = S(30); s.OnSecondaryContainer = S(90);
            s.Tertiary = T(80); s.OnTertiary = T(20);
            s.TertiaryContainer = T(30); s.OnTertiaryContainer = T(90);
            s.Error = E(80); s.OnError = E(20);
            s.ErrorContainer = E(30); s.OnErrorContainer = E(90);
            s.Surface = N(6); s.OnSurface = N(90);
            s.SurfaceVariant = NV(30); s.OnSurfaceVariant = NV(80);
            s.SurfaceDim = N(6); s.SurfaceBright = N(24);
            s.SurfaceContainerLowest = N(4);
            s.SurfaceContainerLow = N(10);
            s.SurfaceContainer = N(12);
            s.SurfaceContainerHigh = N(17);
            s.SurfaceContainerHighest = N(22);
            s.Outline = NV(60); s.OutlineVariant = NV(30);
            s.InverseSurface = N(90); s.InverseOnSurface = N(20);
            s.InversePrimary = P(40);
        }
        else
        {
            s.Primary = P(40); s.OnPrimary = P(100);
            s.PrimaryContainer = P(90); s.OnPrimaryContainer = P(10);
            s.Secondary = S(40); s.OnSecondary = S(100);
            s.SecondaryContainer = S(90); s.OnSecondaryContainer = S(10);
            s.Tertiary = T(40); s.OnTertiary = T(100);
            s.TertiaryContainer = T(90); s.OnTertiaryContainer = T(10);
            s.Error = E(40); s.OnError = E(100);
            s.ErrorContainer = E(90); s.OnErrorContainer = E(10);
            s.Surface = N(98); s.OnSurface = N(10);
            s.SurfaceVariant = NV(90); s.OnSurfaceVariant = NV(30);
            s.SurfaceDim = N(87); s.SurfaceBright = N(98);
            s.SurfaceContainerLowest = N(100);
            s.SurfaceContainerLow = N(96);
            s.SurfaceContainer = N(94);
            s.SurfaceContainerHigh = N(92);
            s.SurfaceContainerHighest = N(90);
            s.Outline = NV(50); s.OutlineVariant = NV(80);
            s.InverseSurface = N(20); s.InverseOnSurface = N(95);
            s.InversePrimary = P(80);
        }

        return s;
    }

    public static void ApplyToResources(bool animate = false) =>
        ApplyToResourcesWithSeed(AccentSeed(), animate);

    public static void ApplyToResourcesWithSeed(Rgba seed, bool animate = false)
    {
        var light = BuildScheme(seed, false);
        var dark = BuildScheme(seed, true);

        lock (Gate)
        {
            _seed = seed;
            _light = light;
            _dark = dark;
        }

        var resources = Application.Current.Resources;
        var dictionaries = resources.ThemeDictionaries;

        PendingTransitions.Clear();
        WriteScheme(GetOrCreate(dictionaries, "Light"), light, animate);
        WriteScheme(GetOrCreate(dictionaries, "Default"), dark, animate);
        CommitTransitions(animate);
    }

    private static void CommitTransitions(bool animate)
    {
        if (!animate || PendingTransitions.Count == 0)
        {
            PendingTransitions.Clear();
            return;
        }

        var entries = PendingTransitions.ToArray();
        PendingTransitions.Clear();
        _transitionHandle?.Cancel();
        _transitionHandle = Spring.Start(0, 1, 1.0, 1100, p =>
        {
            foreach (TransitionEntry entry in entries)
            {
                entry.Brush.Color = Color.FromArgb(
                    Lerp(entry.From.A, entry.To.A, p),
                    Lerp(entry.From.R, entry.To.R, p),
                    Lerp(entry.From.G, entry.To.G, p),
                    Lerp(entry.From.B, entry.To.B, p));
            }
        });
    }

    private static byte Lerp(byte from, byte to, double p) =>
        (byte)Math.Round(from + (to - from) * p);

    private static ResourceDictionary GetOrCreate(IDictionary<object, object> themeDictionaries, string key)
    {
        if (themeDictionaries.TryGetValue(key, out object? existing) &&
            existing is ResourceDictionary dict)
        {
            return dict;
        }

        var created = new ResourceDictionary();
        themeDictionaries[key] = created;
        return created;
    }

    private static void WriteScheme(ResourceDictionary target, Scheme s, bool animate)
    {
        // 关键：复用已有的 SolidColorBrush 实例并原地改 Color。
        // ThemeResource 在加载时拿到的是这个画刷对象本身，替换资源不会更新已加载的控件；
        // 原地改色才能让运行时切换主题色立即作用到所有引用它的元素。
        void Put(string key, Rgba value, byte alpha = 255)
        {
            Windows.UI.Color color = new Rgba(value.R, value.G, value.B, alpha).ToColor();

            // ContainsKey 与索引器在 ThemeDictionary 尚未完成初始化时可能不一致：
            // 曾经出现 ContainsKey 为 true 但索引器抛 "Cannot find a resource with the given key"。
            // 这里把查找包起来，取不到就当作不存在，重新创建画刷，避免启动崩溃。
            SolidColorBrush? existing = null;
            try
            {
                if (target.ContainsKey(key))
                {
                    existing = target[key] as SolidColorBrush;
                }
            }
            catch
            {
                existing = null;
            }

            if (existing is not null)
            {
                if (animate)
                {
                    PendingTransitions.Add(new TransitionEntry
                    {
                        Brush = existing,
                        From = existing.Color,
                        To = color
                    });
                }
                else
                {
                    existing.Color = color;
                }
            }
            else
            {
                target[key] = new SolidColorBrush(color);
            }
        }

        // 面板层保留一定透明度，让系统亚克力透上来。
        const byte panelAlpha = 200;

        Put("McPrimaryBrush", s.Primary);
        Put("McOnPrimaryBrush", s.OnPrimary);
        Put("McPrimaryContainerBrush", s.PrimaryContainer);
        Put("McOnPrimaryContainerBrush", s.OnPrimaryContainer);
        Put("McSecondaryBrush", s.Secondary);
        Put("McOnSecondaryBrush", s.OnSecondary);
        Put("McSecondaryContainerBrush", s.SecondaryContainer);
        Put("McOnSecondaryContainerBrush", s.OnSecondaryContainer);
        Put("McTertiaryBrush", s.Tertiary);
        Put("McOnTertiaryBrush", s.OnTertiary);
        Put("McTertiaryContainerBrush", s.TertiaryContainer);
        Put("McOnTertiaryContainerBrush", s.OnTertiaryContainer);
        Put("McErrorBrush", s.Error);
        Put("McOnErrorBrush", s.OnError);
        Put("McErrorContainerBrush", s.ErrorContainer);
        Put("McOnErrorContainerBrush", s.OnErrorContainer);
        Put("McSurfaceBrush", s.Surface);
        Put("McOnSurfaceBrush", s.OnSurface);
        Put("McSurfaceVariantBrush", s.SurfaceVariant);
        Put("McOnSurfaceVariantBrush", s.OnSurfaceVariant);
        Put("McSurfaceDimBrush", s.SurfaceDim);
        Put("McSurfaceBrightBrush", s.SurfaceBright);
        Put("McSurfaceContainerLowestBrush", s.SurfaceContainerLowest, panelAlpha);
        Put("McSurfaceContainerLowBrush", s.SurfaceContainerLow, panelAlpha);
        Put("McSurfaceContainerBrush", s.SurfaceContainer, panelAlpha);
        Put("McSurfaceContainerHighBrush", s.SurfaceContainerHigh, panelAlpha);
        Put("McSurfaceContainerHighestBrush", s.SurfaceContainerHighest, panelAlpha);
        // 实色版本：弹窗/取色面板需要完全不透底，避免后面的界面透出来。
        Put("McSurfaceContainerSolidBrush", s.SurfaceContainerHigh, 255);
        Put("McOutlineBrush", s.Outline);
        Put("McOutlineVariantBrush", s.OutlineVariant);
        Put("McInverseSurfaceBrush", s.InverseSurface);
        Put("McInverseOnSurfaceBrush", s.InverseOnSurface);
        Put("McInversePrimaryBrush", s.InversePrimary);

        // 覆盖 WinUI 默认 Button 的灰色底：透明底 + M3 state layer。
        void PutUi(string key, Rgba color, byte alpha = 255) =>
            target[key] = new SolidColorBrush(new Rgba(color.R, color.G, color.B, alpha).ToColor());

        PutUi("ButtonBackground", s.OnSurface, 0);
        PutUi("ButtonBackgroundPointerOver", s.OnSurface, 14);
        PutUi("ButtonBackgroundPressed", s.OnSurface, 22);
        PutUi("ButtonBackgroundDisabled", s.OnSurface, 0);
        PutUi("ButtonBorderBrush", s.OnSurface, 0);
        PutUi("ButtonBorderBrushPointerOver", s.OnSurface, 0);
        PutUi("ButtonBorderBrushPressed", s.OnSurface, 0);
        PutUi("ButtonBorderBrushDisabled", s.OnSurface, 0);
        target["ButtonBorderThemeThickness"] = new Thickness(0);

        // ContentDialog：28 圆角 + surfaceContainerHigh 容器。
        target["ContentDialogBackground"] = new SolidColorBrush(s.SurfaceContainerHigh.ToColor());
        target["ContentDialogCornerRadius"] = new CornerRadius(28);
        target["ContentDialogBorderBrush"] = new SolidColorBrush(s.OutlineVariant.ToColor());
        target["ContentDialogMaxWidth"] = 480.0;
        target["ContentDialogMinWidth"] = 320.0;
        target["ContentDialogSmokeFill"] = new SolidColorBrush(
            new Rgba(0, 0, 0, s.Surface.R < 128 ? (byte)96 : (byte)48).ToColor());
    }

    public static Scheme Current(bool dark)
    {
        lock (Gate)
        {
            _light ??= BuildScheme(_seed, false);
            _dark ??= BuildScheme(_seed, true);
            return dark ? _dark : _light;
        }
    }
}
