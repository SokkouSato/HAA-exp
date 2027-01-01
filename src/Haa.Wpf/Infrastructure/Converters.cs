using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Haa.Core.Maa;
using Haa.Core.Formation;
using Haa.Core.Runner;

namespace Haa.Wpf.Infrastructure;

public static class BitmapHelper
{
    private static readonly ConcurrentDictionary<string, BitmapSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, BitmapSource?> AtlasSheetCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetCachedIcon(string? path, int decodeWidth, out BitmapSource? bitmap)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            bitmap = null;
            return true;
        }
        return IconCache.TryGetValue($"{path}|{decodeWidth}", out bitmap);
    }

    public static BitmapSource? LoadFrozenIcon(string? path, int decodeWidth = 128)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var key = $"{path}|{decodeWidth}";
        return IconCache.GetOrAdd(key, _ =>
        {
            try
            {
                if (path.StartsWith(FormationCatalog.AtlasIconPathPrefix, StringComparison.Ordinal))
                    return LoadFrozenAtlasTile(path, decodeWidth);
                if (!File.Exists(path))
                    return null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                if (decodeWidth > 0)
                    img.DecodePixelWidth = decodeWidth;
                img.StreamSource = fs;
                img.EndInit();
                img.Freeze();
                return img;
            }
            catch
            {
                return null;
            }
        });
    }

    /// <summary>
    /// Loads a single tile from the packaged avatar atlas sheet.
    /// Path format: "atlas:&lt;pngPath&gt;|&lt;col&gt;|&lt;row&gt;|&lt;tileW&gt;|&lt;tileH&gt;"
    /// (see FormationCatalog.AvatarAtlasIndex). WPF cannot decode the WebP atlas, so the
    /// build ships a lossless PNG twin for icon consumers.
    /// </summary>
    private static BitmapSource? LoadFrozenAtlasTile(string path, int decodeWidth)
    {
        try
        {
            var parts = path[FormationCatalog.AtlasIconPathPrefix.Length..].Split('|');
            if (parts.Length != 5)
                return null;
            if (!int.TryParse(parts[1], out var col) ||
                !int.TryParse(parts[2], out var row) ||
                !int.TryParse(parts[3], out var tileW) ||
                !int.TryParse(parts[4], out var tileH))
            {
                return null;
            }
            if (tileW <= 0 || tileH <= 0 || col < 0 || row < 0)
                return null;

            var sheet = AtlasSheetCache.GetOrAdd(parts[0], static sheetPath =>
            {
                if (!File.Exists(sheetPath))
                    return null;
                using var fs = new FileStream(sheetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.StreamSource = fs;
                img.EndInit();
                img.Freeze();
                return img;
            });
            if (sheet is null)
                return null;

            var x = col * tileW;
            var y = row * tileH;
            if (x + tileW > sheet.PixelWidth || y + tileH > sheet.PixelHeight)
                return null;

            var crop = new CroppedBitmap(sheet, new Int32Rect(x, y, tileW, tileH));
            if (decodeWidth > 0 && crop.PixelWidth > decodeWidth)
            {
                var scale = (double)decodeWidth / crop.PixelWidth;
                var scaled = new TransformedBitmap(crop, new ScaleTransform(scale, scale));
                scaled.Freeze();
                return scaled;
            }
            crop.Freeze();
            return crop;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>加载透明底图标并把所有不透明像素改为黑色（保留 alpha）。</summary>
    public static BitmapSource? LoadFrozenBlackIcon(string? path, int decodeWidth = 128)
    {
        var src = LoadFrozenIcon(path, decodeWidth);
        if (src is null) return null;
        var key = $"black|{path}|{decodeWidth}";
        return IconCache.GetOrAdd(key, _ =>
        {
            try
            {
                var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
                int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
                var px = new byte[stride * h];
                bgra.CopyPixels(px, stride, 0);
                for (int i = 0; i < px.Length; i += 4) { px[i] = 0; px[i + 1] = 0; px[i + 2] = 0; }
                var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
                bmp.Freeze();
                return bmp;
            }
            catch { return src; }
        });
    }

    public static BitmapSource? ToFrozenBitmapSource(MaaImageFrame? frame)
    {
        if (frame is null || frame.Width <= 0 || frame.Height <= 0 || frame.RawBgrData.Length == 0)
            return null;

        var format = frame.Channels == 4 ? PixelFormats.Bgra32 : PixelFormats.Bgr24;
        var stride = frame.Width * frame.Channels;
        var bmp = BitmapSource.Create(frame.Width, frame.Height, 96, 96, format, null, frame.RawBgrData, stride);
        bmp.Freeze();
        return bmp;
    }

    public static byte[]? EncodeHighResJpeg(MaaImageFrame? frame, int quality = 92)
    {
        var bmp = ToFrozenBitmapSource(frame);
        if (bmp is null) return null;

        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 60, 100) };
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public static BitmapSource? DecodeFrozenImage(byte[]? encoded)
    {
        if (encoded is null || encoded.Length == 0)
            return null;

        using var ms = new MemoryStream(encoded, writable: false);
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();
        return img;
    }
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasVal = value is not null;
        if (Invert) hasVal = !hasVal;
        return hasVal ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public bool UseHidden { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : (UseHidden ? Visibility.Hidden : Visibility.Collapsed);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

public sealed class NonEmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => !string.IsNullOrWhiteSpace(value as string) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class EqualToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var eq = string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);
        return eq ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class EnumToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not null && parameter is not null &&
           string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is not null)
        {
            var enumType = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (enumType.IsEnum)
                return Enum.Parse(enumType, parameter.ToString()!, ignoreCase: true);
        }
        return Binding.DoNothing;
    }
}

public sealed class TaskStateToBrushConverter : IValueConverter
{
    private static readonly Brush PendingFallback = CreateFrozen("#646A73");
    private static readonly Brush RunningFallback = CreateFrozen("#9A5C00");
    private static readonly Brush SucceededFallback = CreateFrozen("#167934");
    private static readonly Brush FailedFallback = CreateFrozen("#C5221F");
    private static readonly Brush StoppedFallback = CreateFrozen("#995800");
    private static readonly Brush SkippedFallback = CreateFrozen("#646A73");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is TaskRunState state
            ? state switch
            {
                TaskRunState.Running => Resolve("HaaAccentTextBrush", RunningFallback),
                TaskRunState.Succeeded => Resolve("HaaLogSuccessBrush", SucceededFallback),
                TaskRunState.Failed => Resolve("HaaLogErrorBrush", FailedFallback),
                TaskRunState.Stopped => Resolve("HaaLogWarningBrush", StoppedFallback),
                TaskRunState.Skipped => Resolve("HaaTextSecondaryBrush", SkippedFallback),
                _ => Resolve("HaaTextSecondaryBrush", PendingFallback)
            }
            : Resolve("HaaTextSecondaryBrush", PendingFallback);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;

    private static Brush Resolve(string key, Brush fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? fallback;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class LogLevelToBrushConverter : IValueConverter
{
    private static readonly Brush InfoFallback = CreateFrozen("#1F2329");
    private static readonly Brush DebugFallback = CreateFrozen("#666B73");
    private static readonly Brush SuccessFallback = CreateFrozen("#167934");
    private static readonly Brush WarnFallback = CreateFrozen("#995800");
    private static readonly Brush ErrorFallback = CreateFrozen("#C5221F");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not LogLevel level)
            return Resolve("HaaLogInfoBrush", InfoFallback);

        return level switch
        {
            LogLevel.Debug => Resolve("HaaLogDebugBrush", DebugFallback),
            LogLevel.Success => Resolve("HaaLogSuccessBrush", SuccessFallback),
            LogLevel.Warning => Resolve("HaaLogWarningBrush", WarnFallback),
            LogLevel.Error => Resolve("HaaLogErrorBrush", ErrorFallback),
            _ => Resolve("HaaLogInfoBrush", InfoFallback)
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;

    private static Brush Resolve(string key, Brush fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? fallback;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class TaskStateToGeometryConverter : IValueConverter
{
    public static readonly Geometry RunningFallback = ParseFrozen("M 4,2.5 L 13,8 L 4,13.5 Z");
    public static readonly Geometry SucceededFallback = ParseFrozen("M 2.5,8.5 L 6.2,12.2 L 13.5,4.2");
    public static readonly Geometry FailedFallback = ParseFrozen("M 3.5,3.5 L 12.5,12.5 M 12.5,3.5 L 3.5,12.5");
    public static readonly Geometry StoppedFallback = ParseFrozen("M 4,4 H 12 V 12 H 4 Z");
    public static readonly Geometry SkippedFallback = ParseFrozen("M 3,8 H 13");
    public static readonly Geometry PendingFallback = ParseFrozen("M 8,3 A 5,5 0 1 1 7.99,3 Z");

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not TaskRunState state)
            return Resolve("StatusInfoGeometry", PendingFallback);

        return state switch
        {
            TaskRunState.Running => Resolve("StatusRunningGeometry", RunningFallback),
            TaskRunState.Succeeded => Resolve("StatusSucceededGeometry", SucceededFallback),
            TaskRunState.Failed => Resolve("StatusFailedGeometry", FailedFallback),
            TaskRunState.Stopped => Resolve("StatusStoppedGeometry", StoppedFallback),
            TaskRunState.Skipped => Resolve("StatusSkippedGeometry", SkippedFallback),
            _ => Resolve("StatusInfoGeometry", PendingFallback)
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;

    private static Geometry Resolve(string key, Geometry fallback)
        => Application.Current?.TryFindResource(key) as Geometry ?? fallback;

    private static Geometry ParseFrozen(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }
}

public sealed class TaskStateToLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is TaskRunState state
            ? state switch
            {
                TaskRunState.Running => "运行中",
                TaskRunState.Succeeded => "已完成",
                TaskRunState.Failed => "失败",
                TaskRunState.Stopped => "已停止",
                TaskRunState.Skipped => "已跳过",
                _ => "等待中"
            }
            : "等待中";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class LogLevelToGeometryConverter : IValueConverter
{
    public static readonly Geometry InfoFallback = ParseFrozen("M 8,2.5 A 5.5,5.5 0 1 1 7.99,2.5 Z M 8,7.2 V 11.2 M 8,4.8 V 5.6");
    public static readonly Geometry DebugFallback = ParseFrozen("M 4,5.5 L 6.5,8 L 4,10.5 M 8,10.5 H 12");
    public static readonly Geometry SuccessFallback = ParseFrozen("M 2.5,8.5 L 6.2,12.2 L 13.5,4.2");
    public static readonly Geometry WarningFallback = ParseFrozen("M 8,2.5 L 14,13 H 2 Z M 8,6.5 V 9.5 M 8,11 V 11.8");
    public static readonly Geometry ErrorFallback = ParseFrozen("M 3.5,3.5 L 12.5,12.5 M 12.5,3.5 L 3.5,12.5");

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not LogLevel level)
            return Resolve("StatusInfoGeometry", InfoFallback);

        return level switch
        {
            LogLevel.Debug => Resolve("StatusSkippedGeometry", DebugFallback),
            LogLevel.Success => Resolve("StatusSucceededGeometry", SuccessFallback),
            LogLevel.Warning => Resolve("StatusWarningGeometry", WarningFallback),
            LogLevel.Error => Resolve("StatusFailedGeometry", ErrorFallback),
            _ => Resolve("StatusInfoGeometry", InfoFallback)
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;

    private static Geometry Resolve(string key, Geometry fallback)
        => Application.Current?.TryFindResource(key) as Geometry ?? fallback;

    private static Geometry ParseFrozen(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }
}

public sealed class LogLevelToLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is LogLevel level
            ? level switch
            {
                LogLevel.Debug => "调试",
                LogLevel.Success => "成功",
                LogLevel.Warning => "警告",
                LogLevel.Error => "错误",
                _ => "信息"
            }
            : "信息";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class EqualsIgnoreCaseConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values is not { Length: >= 2 })
            return false;

        var left = values[0]?.ToString()?.Trim();
        var right = values[1]?.ToString()?.Trim();
        return !string.IsNullOrEmpty(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
