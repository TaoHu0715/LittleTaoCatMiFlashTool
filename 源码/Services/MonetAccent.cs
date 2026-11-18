using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace RomExtractor.Services;

/// <summary>
/// 莫奈取色（Material You 风格）：从当前桌面壁纸提取主色，生成一整套强调色盘，
/// 以应用级资源覆盖系统强调色刷（应用级字典优先于主题字典，深浅主题都能吃到）。
/// 长值文本刷随主题重算——由 MainWindow 在 ActualThemeChanged 时重新 Apply。
/// </summary>
internal static class MonetAccent
{
    private static readonly string[] OverriddenKeys =
    {
        "SystemAccentColor",
        "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3",
        "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3",
        "AccentFillColorDefaultBrush", "AccentFillColorSecondaryBrush", "AccentFillColorTertiaryBrush",
        "AccentTextFillColorPrimaryBrush", "AccentTextFillColorSecondaryBrush", "AccentTextFillColorTertiaryBrush",
        "TextOnAccentFillColorPrimaryBrush", "TextOnAccentFillColorSecondaryBrush",
    };

    private static readonly List<string> _applied = new();

    /// <summary>最近一次取色结果说明（设置页展示用）。</summary>
    public static string LastStatus { get; set; } = "";

    /// <summary>壁纸路径：注册表优先，指不到/文件不存在时用系统当前转码壁纸
    /// （TranscodedWallpaper 始终是正在显示的那张，聚焦壁纸也覆盖）。</summary>
    private static string? GetWallpaperPath()
    {
        try
        {
            var reg = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Control Panel\\Desktop")
                ?.GetValue("WallPaper") as string;
            if (!string.IsNullOrEmpty(reg) && File.Exists(reg)) return reg;
        }
        catch { }
        try
        {
            var transcoded = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
            if (File.Exists(transcoded)) return transcoded;
        }
        catch { }
        return null;
    }

    /// <summary>从壁纸提取强调基色：48×48 采样 → 按色相分桶（population×chroma 打分，
    /// 剔除近灰/过暗/过亮）→ 取最高分桶的均值色并把亮度归一到中段。</summary>
    public static Color? ExtractFromWallpaper()
    {
        var path = GetWallpaperPath();
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            LastStatus = "取色失败：找不到壁纸文件，已用系统强调色";
            return null;
        }

        try
        {
            using var fs = File.OpenRead(path);
            var decoder = BitmapDecoder.CreateAsync(fs.AsRandomAccessStream()).AsTask().GetAwaiter().GetResult();
            var transform = new BitmapTransform { ScaledWidth = 48, ScaledHeight = 48 };
            var pd = decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)
                .AsTask().GetAwaiter().GetResult();
            var px = pd.DetachPixelData();

            // 12 个色相桶：累计 population 与 (chroma, r,g,b) 均值
            var pop = new double[12];
            var chromaSum = new double[12];
            var rs = new double[12]; var gs = new double[12]; var bs = new double[12];

            for (int i = 0; i + 3 < px.Length; i += 4)
            {
                byte b = px[i], g = px[i + 1], r = px[i + 2];
                ToHsl(r / 255f, g / 255f, b / 255f, out var h, out var s, out var l);
                if (s < 0.12f || l < 0.12f || l > 0.94f) continue; // 近灰/近黑/近白不算

                int bin = Math.Clamp((int)(h / 30f), 0, 11);
                double c = s;
                pop[bin] += 1;
                chromaSum[bin] += c;
                rs[bin] += r; gs[bin] += g; bs[bin] += b;
            }

            int best = -1;
            double bestScore = 0;
            for (int i = 0; i < 12; i++)
            {
                if (pop[i] < 8) continue;
                double avgChroma = chromaSum[i] / pop[i];
                double score = avgChroma * Math.Sqrt(pop[i]); // 鲜艳度和出现面积都算分
                if (score > bestScore) { bestScore = score; best = i; }
            }

            if (best < 0)
            {
                LastStatus = "取色失败：壁纸色彩太素，已用系统强调色";
                return null;
            }

            var mean = Color.FromArgb(255, (byte)(rs[best] / pop[best]), (byte)(gs[best] / pop[best]), (byte)(bs[best] / pop[best]));
            ToHsl(mean.R / 255f, mean.G / 255f, mean.B / 255f, out var h2, out var s2, out var _);
            // 亮度归一中段（L≈0.55）：浅色主题文字用不刺眼，深色主题背景用不淹没
            var baseColor = FromHsl(h2, Math.Clamp(s2, 0.45f, 0.85f), 0.55f);
            LastStatus = $"已从壁纸取色 #{baseColor.R:X2}{baseColor.G:X2}{baseColor.B:X2}";
            return baseColor;
        }
        catch { return null; }
    }

    /// <summary>应用取色盘（isDark = 当前根元素是否深色主题，文本刷需按主题重算）。</summary>
    public static void Apply(Color baseColor, bool isDark)
    {
        var res = Application.Current.Resources;
        _applied.Clear();

        void SetColor(string key, Color c) { res[key] = c; _applied.Add(key); }
        void SetBrush(string key, Brush b) { res[key] = b; _applied.Add(key); }
        Brush Solid(Color c) => new SolidColorBrush(c);

        SetColor("SystemAccentColor", baseColor);
        SetColor("SystemAccentColorLight1", Lighten(baseColor, 0.15f));
        SetColor("SystemAccentColorLight2", Lighten(baseColor, 0.30f));
        SetColor("SystemAccentColorLight3", Lighten(baseColor, 0.45f));
        SetColor("SystemAccentColorDark1", Darken(baseColor, 0.15f));
        SetColor("SystemAccentColorDark2", Darken(baseColor, 0.30f));
        SetColor("SystemAccentColorDark3", Darken(baseColor, 0.45f));

        SetBrush("AccentFillColorDefaultBrush", Solid(baseColor));
        SetBrush("AccentFillColorSecondaryBrush", Solid(Alpha(baseColor, 0.90f)));
        SetBrush("AccentFillColorTertiaryBrush", Solid(Alpha(baseColor, 0.80f)));

        // 强调色文字：浅色主题下压深、深色主题下提亮，保证可读
        var text = isDark ? Lighten(baseColor, 0.35f) : Darken(baseColor, 0.30f);
        SetBrush("AccentTextFillColorPrimaryBrush", Solid(text));
        SetBrush("AccentTextFillColorSecondaryBrush", Solid(isDark ? Lighten(baseColor, 0.25f) : Darken(baseColor, 0.20f)));
        SetBrush("AccentTextFillColorTertiaryBrush", Solid(isDark ? Lighten(baseColor, 0.15f) : Darken(baseColor, 0.12f)));

        // 强调色底上的文字：按基色亮度取黑/白配对
        var onAccent = IsLight(baseColor) ? Color.FromArgb(228, 0, 0, 0) : Colors.White;
        SetBrush("TextOnAccentFillColorPrimaryBrush", Solid(onAccent));
        SetBrush("TextOnAccentFillColorSecondaryBrush", Solid(Color.FromArgb(180, onAccent.R, onAccent.G, onAccent.B)));
    }

    /// <summary>撤销覆盖：删掉应用级键，回落系统主题刷。</summary>
    public static void Clear()
    {
        var res = Application.Current.Resources;
        foreach (var k in _applied) res.Remove(k);
        _applied.Clear();
    }

    private static bool IsLight(Color c)
        => (0.299f * c.R + 0.587f * c.G + 0.114f * c.B) / 255f > 0.6f;

    private static Color Alpha(Color c, float a) => Color.FromArgb((byte)(255 * a), c.R, c.G, c.B);

    private static Color Lighten(Color c, float f)
        => Color.FromArgb(c.A, Lerp(c.R, 255, f), Lerp(c.G, 255, f), Lerp(c.B, 255, f));

    private static Color Darken(Color c, float f)
        => Color.FromArgb(c.A, Lerp(c.R, 0, f), Lerp(c.G, 0, f), Lerp(c.B, 0, f));

    private static byte Lerp(byte a, int b, float f) => (byte)Math.Clamp(a + (b - a) * f, 0, 255);

    private static void ToHsl(float r, float g, float b, out float h, out float s, out float l)
    {
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2f;
        if (max == min) { h = 0; s = 0; return; }
        float d = max - min;
        s = l > 0.5f ? d / (2f - max - min) : d / (max + min);
        h = max == r ? (g - b) / d + (g < b ? 6 : 0)
          : max == g ? (b - r) / d + 2
          : (r - g) / d + 4;
        h *= 60f;
    }

    private static Color FromHsl(float h, float s, float l)
    {
        float c = (1f - Math.Abs(2f * l - 1f)) * s;
        float x = c * (1f - Math.Abs(h / 60f % 2f - 1f));
        float m = l - c / 2f;
        (float r, float g, float b) = (h / 60f) switch
        {
            < 1 => (c, x, 0f),
            < 2 => (x, c, 0f),
            < 3 => (0f, c, x),
            < 4 => (0f, x, c),
            < 5 => (x, 0f, c),
            _ => (c, 0f, x),
        };
        return Color.FromArgb(255, (byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }
}
