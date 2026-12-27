using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Binding = System.Windows.Data.Binding;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace MundoBrowser;

public sealed class PinnedTabBorderBrushConverter : IMultiValueConverter
{
    private const int MaxCacheEntries = 256;
    private const int DecodeSize = 24;
    internal const int TextureWidth = 48;
    internal const int TextureHeight = 32;
    private const double SpatialSigma = 0.15;
    private const double FallbackSpatialSigma = 0.28;
    private const double BrightnessPreservationFactor = 0.55;

    private static readonly ConcurrentDictionary<string, Brush> Cache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, BitmapSource> ExtractedBitmapCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<ImageBrush>> PendingExtractions = new(StringComparer.Ordinal);
    private static readonly Lock ExtractionLock = new();
    private static readonly Color DefaultAccentColor = Color.FromRgb(0, 122, 204);
    private static readonly SolidColorBrush DefaultBrush = CreateDefaultBrush();

    private static SolidColorBrush CreateDefaultBrush()
    {
        var brush = new SolidColorBrush(DefaultAccentColor);
        brush.Freeze();
        return brush;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        string faviconUrl = values.ElementAtOrDefault(0) is string fav ? fav : string.Empty;
        string pageUrl = values.ElementAtOrDefault(1) is string page ? page : string.Empty;

        if (string.IsNullOrEmpty(faviconUrl) && string.IsNullOrEmpty(pageUrl))
            return DefaultBrush;

        string cacheKey = faviconUrl + "|" + pageUrl;
        if (Cache.TryGetValue(cacheKey, out var cachedBrush))
            return cachedBrush;

        if (Cache.Count > MaxCacheEntries)
            Cache.Clear();

        if (IsLocalFile(faviconUrl))
        {
            BitmapSource? preExtracted = null;
            lock (ExtractionLock)
                ExtractedBitmapCache.TryGetValue(faviconUrl, out preExtracted);

            if (preExtracted != null)
            {
                var readyBrush = CreateImageBrush(preExtracted);
                if (readyBrush.CanFreeze) readyBrush.Freeze();
                Cache[cacheKey] = readyBrush;
                return readyBrush;
            }

            var fallbackColors = GetFallbackColors(pageUrl);
            var liveBrush = CreateImageBrush(CreateBitmapFromPositionedColors(fallbackColors));
            Cache[cacheKey] = liveBrush;

            bool shouldStartExtraction = false;
            BitmapSource? completedBitmap = null;

            lock (ExtractionLock)
            {
                if (ExtractedBitmapCache.TryGetValue(faviconUrl, out completedBitmap))
                {
                    // Extraction finished before this brush registered.
                }
                else if (PendingExtractions.TryGetValue(faviconUrl, out var waiters))
                {
                    waiters.Add(liveBrush);
                }
                else
                {
                    PendingExtractions[faviconUrl] = [liveBrush];
                    shouldStartExtraction = true;
                }
            }

            if (completedBitmap != null)
            {
                if (!liveBrush.IsFrozen)
                {
                    liveBrush.ImageSource = completedBitmap;
                    if (liveBrush.CanFreeze) liveBrush.Freeze();
                }

                return liveBrush;
            }

            if (shouldStartExtraction)
                StartBackgroundExtraction(faviconUrl);

            return liveBrush;
        }

        var fallbackBrush = CreateFallbackBrush(GetFallbackColors(pageUrl));
        if (fallbackBrush.CanFreeze) fallbackBrush.Freeze();
        Cache[cacheKey] = fallbackBrush;
        return fallbackBrush;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        return targetTypes.Select(_ => Binding.DoNothing).ToArray();
    }

    private static void StartBackgroundExtraction(string faviconUrl)
    {
        Task.Run(() =>
        {
            BitmapSource? extractedBitmap = null;
            try
            {
                extractedBitmap = ExtractSpatialBitmap(faviconUrl);
            }
            catch
            {
                extractedBitmap = null;
            }

            List<ImageBrush>? waiters;
            lock (ExtractionLock)
            {
                if (extractedBitmap != null)
                {
                    if (ExtractedBitmapCache.Count > MaxCacheEntries)
                        ExtractedBitmapCache.Clear();
                    ExtractedBitmapCache[faviconUrl] = extractedBitmap;
                }

                PendingExtractions.Remove(faviconUrl, out waiters);
            }

            if (waiters is not { Count: > 0 })
                return;

            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                foreach (var brush in waiters)
                {
                    try
                    {
                        if (!brush.IsFrozen)
                        {
                            if (extractedBitmap != null)
                                brush.ImageSource = extractedBitmap;
                            if (brush.CanFreeze)
                                brush.Freeze();
                        }
                    }
                    catch
                    {
                    }
                }
            });
        });
    }

    private static bool IsLocalFile(string faviconUrl)
    {
        return !string.IsNullOrWhiteSpace(faviconUrl)
            && Uri.TryCreate(faviconUrl, UriKind.Absolute, out var uri)
            && uri.IsFile
            && File.Exists(uri.LocalPath);
    }

    private static BitmapSource? ExtractSpatialBitmap(string faviconUrl)
    {
        if (!Uri.TryCreate(faviconUrl, UriKind.Absolute, out var uri)
            || !uri.IsFile
            || !File.Exists(uri.LocalPath))
            return null;

        try
        {
            using var stream = File.Open(uri.LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bitmapImage = new BitmapImage();
            bitmapImage.BeginInit();
            bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
            bitmapImage.StreamSource = stream;
            bitmapImage.DecodePixelWidth = DecodeSize;
            bitmapImage.DecodePixelHeight = DecodeSize;
            bitmapImage.EndInit();
            bitmapImage.Freeze();

            var bitmap = new FormatConvertedBitmap(bitmapImage, PixelFormats.Bgra32, null, 0);
            bitmap.Freeze();
            int width = bitmap.PixelWidth;
            int height = bitmap.PixelHeight;
            if (width <= 0 || height <= 0)
                return null;

            int stride = width * 4;
            var pixels = new byte[stride * height];
            bitmap.CopyPixels(pixels, stride, 0);

            var texturePixels = BuildSpatialTextureFromBgra32(pixels, width, height, TextureWidth, TextureHeight);
            if (texturePixels == null)
                return null;

            return CreateFrozenBitmap(texturePixels, TextureWidth, TextureHeight);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Projects the spatial color distribution of a BGRA32 icon onto a smooth 2D BGRA32 texture
    /// so each zone of a pinned tab's border reflects the color located in the corresponding region of the icon.
    /// </summary>
    internal static byte[]? BuildSpatialTextureFromBgra32(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int textureWidth = TextureWidth,
        int textureHeight = TextureHeight)
    {
        if (width <= 0 || height <= 0 || textureWidth <= 0 || textureHeight <= 0)
            return null;

        int stride = width * 4;
        if (pixels.Length < stride * height)
            return null;

        var allSamples = new List<PixelSample>(width * height);
        var chromaticSamples = new List<PixelSample>(width * height);
        double invW = width > 1 ? 1.0 / (width - 1) : 0.0;
        double invH = height > 1 ? 1.0 / (height - 1) : 0.0;

        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * stride;
            double normY = height > 1 ? y * invH : 0.5;
            for (int x = 0; x < width; x++)
            {
                int offset = rowOffset + x * 4;
                byte b = pixels[offset];
                byte g = pixels[offset + 1];
                byte r = pixels[offset + 2];
                byte a = pixels[offset + 3];
                byte max = Math.Max(r, Math.Max(g, b));
                byte min = Math.Min(r, Math.Min(g, b));
                int chroma = max - min;

                if (a < 96 || max < 45 || (min > 225 && chroma < 18))
                    continue;

                double saturation = max == 0 ? 0.0 : chroma / (double)max;
                double normX = width > 1 ? x * invW : 0.5;
                var sample = new PixelSample(normX, normY, r, g, b, a / 255.0, saturation);
                allSamples.Add(sample);

                if (chroma >= 24 && saturation >= 0.15)
                    chromaticSamples.Add(sample);
            }
        }

        var selectedSamples = chromaticSamples.Count >= Math.Max(6, allSamples.Count / 20)
            ? chromaticSamples
            : allSamples;

        if (selectedSamples.Count == 0)
            return null;

        double minX = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity;
        double maxY = double.NegativeInfinity;

        foreach (var sample in selectedSamples)
        {
            if (sample.X < minX) minX = sample.X;
            if (sample.X > maxX) maxX = sample.X;
            if (sample.Y < minY) minY = sample.Y;
            if (sample.Y > maxY) maxY = sample.Y;
        }

        double rangeX = maxX - minX;
        double rangeY = maxY - minY;

        int cellCount = textureWidth * textureHeight;
        var gridR = new double[cellCount];
        var gridG = new double[cellCount];
        var gridB = new double[cellCount];
        var gridMax = new double[cellCount];
        var gridW = new double[cellCount];

        foreach (var sample in selectedSamples)
        {
            double nx = rangeX < 0.04 ? 0.5 : (sample.X - minX) / rangeX;
            double ny = rangeY < 0.04 ? 0.5 : (sample.Y - minY) / rangeY;
            double dxCenter = nx - 0.5;
            double dyCenter = ny - 0.5;
            double edgeDist = Math.Sqrt(dxCenter * dxCenter + dyCenter * dyCenter);
            double baseWeight = sample.Alpha * (0.2 + sample.Saturation * 2.2) * (0.6 + edgeDist);

            var visible = EnsureVisible(Color.FromRgb(sample.R, sample.G, sample.B));
            double maxChannel = Math.Max(visible.R, Math.Max(visible.G, visible.B));

            SplatBilinear(
                gridR, gridG, gridB, gridMax, gridW,
                textureWidth, textureHeight,
                nx, ny,
                visible.R, visible.G, visible.B, maxChannel, baseWeight);
        }

        return ConvolveSeparableGaussian(
            gridR, gridG, gridB, gridMax, gridW,
            textureWidth, textureHeight,
            SpatialSigma);
    }

    internal static byte[] BuildSpatialTextureFromPositionedColors(
        IReadOnlyList<PositionedColor> positionedColors,
        int textureWidth = TextureWidth,
        int textureHeight = TextureHeight)
    {
        if (positionedColors.Count == 0)
            return CreateSolidTexture(DefaultAccentColor, textureWidth, textureHeight);

        if (positionedColors.Count == 1)
            return CreateSolidTexture(EnsureVisible(positionedColors[0].Color), textureWidth, textureHeight);

        int cellCount = textureWidth * textureHeight;
        var gridR = new double[cellCount];
        var gridG = new double[cellCount];
        var gridB = new double[cellCount];
        var gridMax = new double[cellCount];
        var gridW = new double[cellCount];

        foreach (var positioned in positionedColors)
        {
            var visible = EnsureVisible(positioned.Color);
            double maxChannel = Math.Max(visible.R, Math.Max(visible.G, visible.B));
            SplatBilinear(
                gridR, gridG, gridB, gridMax, gridW,
                textureWidth, textureHeight,
                Math.Clamp(positioned.X, 0.0, 1.0),
                Math.Clamp(positioned.Y, 0.0, 1.0),
                visible.R, visible.G, visible.B, maxChannel, 1.0);
        }

        return ConvolveSeparableGaussian(
            gridR, gridG, gridB, gridMax, gridW,
            textureWidth, textureHeight,
            FallbackSpatialSigma);
    }

    private static void SplatBilinear(
        double[] gridR,
        double[] gridG,
        double[] gridB,
        double[] gridMax,
        double[] gridW,
        int width,
        int height,
        double normX,
        double normY,
        double r,
        double g,
        double b,
        double maxChannel,
        double weight)
    {
        double gx = normX * (width - 1);
        double gy = normY * (height - 1);
        int x0 = (int)Math.Floor(gx);
        int y0 = (int)Math.Floor(gy);
        int x1 = Math.Min(width - 1, x0 + 1);
        int y1 = Math.Min(height - 1, y0 + 1);
        double tx = gx - x0;
        double ty = gy - y0;

        AccumulateCell(x0, y0, weight * (1.0 - tx) * (1.0 - ty));
        if (tx > 0.0)
            AccumulateCell(x1, y0, weight * tx * (1.0 - ty));
        if (ty > 0.0)
            AccumulateCell(x0, y1, weight * (1.0 - tx) * ty);
        if (tx > 0.0 && ty > 0.0)
            AccumulateCell(x1, y1, weight * tx * ty);

        void AccumulateCell(int cx, int cy, double cellWeight)
        {
            if (cellWeight <= 0.0)
                return;

            int idx = cy * width + cx;
            gridR[idx] += r * cellWeight;
            gridG[idx] += g * cellWeight;
            gridB[idx] += b * cellWeight;
            gridMax[idx] += maxChannel * cellWeight;
            gridW[idx] += cellWeight;
        }
    }

    private static byte[] ConvolveSeparableGaussian(
        double[] gridR,
        double[] gridG,
        double[] gridB,
        double[] gridMax,
        double[] gridW,
        int width,
        int height,
        double sigma)
    {
        double invTwoSigmaSq = 1.0 / (2.0 * sigma * sigma);
        var kernelX = new double[width];
        for (int d = 0; d < width; d++)
        {
            double dist = width > 1 ? d / (double)(width - 1) : 0.0;
            kernelX[d] = Math.Exp(-(dist * dist) * invTwoSigmaSq);
        }

        var kernelY = new double[height];
        for (int d = 0; d < height; d++)
        {
            double dist = height > 1 ? d / (double)(height - 1) : 0.0;
            kernelY[d] = Math.Exp(-(dist * dist) * invTwoSigmaSq);
        }

        int cellCount = width * height;
        var horizR = new double[cellCount];
        var horizG = new double[cellCount];
        var horizB = new double[cellCount];
        var horizMax = new double[cellCount];
        var horizW = new double[cellCount];

        // Horizontal 1D Gaussian pass
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * width;
            for (int x = 0; x < width; x++)
            {
                double sumR = 0.0, sumG = 0.0, sumB = 0.0, sumMax = 0.0, sumW = 0.0;
                for (int sx = 0; sx < width; sx++)
                {
                    int srcIdx = rowStart + sx;
                    double wSrc = gridW[srcIdx];
                    if (wSrc == 0.0)
                        continue;

                    double kw = kernelX[Math.Abs(x - sx)];
                    sumR += gridR[srcIdx] * kw;
                    sumG += gridG[srcIdx] * kw;
                    sumB += gridB[srcIdx] * kw;
                    sumMax += gridMax[srcIdx] * kw;
                    sumW += wSrc * kw;
                }

                int dstIdx = rowStart + x;
                horizR[dstIdx] = sumR;
                horizG[dstIdx] = sumG;
                horizB[dstIdx] = sumB;
                horizMax[dstIdx] = sumMax;
                horizW[dstIdx] = sumW;
            }
        }

        // Vertical 1D Gaussian pass + BGRA32 output
        var output = new byte[cellCount * 4];
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * width;
            for (int x = 0; x < width; x++)
            {
                double sumR = 0.0, sumG = 0.0, sumB = 0.0, sumMax = 0.0, sumW = 0.0;
                for (int sy = 0; sy < height; sy++)
                {
                    int srcIdx = sy * width + x;
                    double wSrc = horizW[srcIdx];
                    if (wSrc == 0.0)
                        continue;

                    double kw = kernelY[Math.Abs(y - sy)];
                    sumR += horizR[srcIdx] * kw;
                    sumG += horizG[srcIdx] * kw;
                    sumB += horizB[srcIdx] * kw;
                    sumMax += horizMax[srcIdx] * kw;
                    sumW += wSrc * kw;
                }

                Color finalColor;
                if (sumW > 1e-18)
                {
                    double r = sumR / sumW;
                    double g = sumG / sumW;
                    double b = sumB / sumW;
                    double targetMax = sumMax / sumW;
                    double currentMax = Math.Max(r, Math.Max(g, b));

                    if (currentMax > 1.0 && targetMax > currentMax)
                    {
                        double boost = 1.0 + BrightnessPreservationFactor * ((targetMax / currentMax) - 1.0);
                        r = Math.Min(255.0, r * boost);
                        g = Math.Min(255.0, g * boost);
                        b = Math.Min(255.0, b * boost);
                    }

                    finalColor = EnsureVisible(Color.FromRgb(
                        (byte)Math.Clamp(Math.Round(r), 0, 255),
                        (byte)Math.Clamp(Math.Round(g), 0, 255),
                        (byte)Math.Clamp(Math.Round(b), 0, 255)));
                }
                else
                {
                    finalColor = DefaultAccentColor;
                }

                int outOffset = (rowStart + x) * 4;
                output[outOffset] = finalColor.B;
                output[outOffset + 1] = finalColor.G;
                output[outOffset + 2] = finalColor.R;
                output[outOffset + 3] = 255;
            }
        }

        return output;
    }

    private static byte[] CreateSolidTexture(Color color, int width, int height)
    {
        var output = new byte[width * height * 4];
        for (int i = 0; i < output.Length; i += 4)
        {
            output[i] = color.B;
            output[i + 1] = color.G;
            output[i + 2] = color.R;
            output[i + 3] = 255;
        }

        return output;
    }

    private static BitmapSource CreateBitmapFromPositionedColors(IReadOnlyList<PositionedColor> positionedColors)
    {
        if (positionedColors.Count <= 1)
        {
            var singleColor = positionedColors.Count == 1
                ? EnsureVisible(positionedColors[0].Color)
                : DefaultAccentColor;
            return CreateFrozenBitmap([singleColor.B, singleColor.G, singleColor.R, 255], 1, 1);
        }

        var pixels = BuildSpatialTextureFromPositionedColors(positionedColors, TextureWidth, TextureHeight);
        return CreateFrozenBitmap(pixels, TextureWidth, TextureHeight);
    }

    private static Brush CreateFallbackBrush(IReadOnlyList<PositionedColor> positionedColors)
    {
        if (positionedColors.Count == 0)
            return DefaultBrush;

        if (positionedColors.Count == 1)
            return new SolidColorBrush(EnsureVisible(positionedColors[0].Color));

        return CreateImageBrush(CreateBitmapFromPositionedColors(positionedColors));
    }

    private static ImageBrush CreateImageBrush(BitmapSource bitmap)
    {
        return new ImageBrush(bitmap)
        {
            Stretch = Stretch.Fill,
            TileMode = TileMode.None,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center
        };
    }

    private static BitmapSource CreateFrozenBitmap(byte[] bgraPixels, int width, int height)
    {
        var bitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            bgraPixels,
            width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    internal static List<PositionedColor> GetFallbackColors(string pageUrl)
    {
        string host = string.Empty;
        if (Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri))
            host = uri.Host.ToLowerInvariant();

        if (host.Contains("google."))
        {
            // Matches the Google "G" zones: red top, yellow left, green bottom, blue right
            return
            [
                new PositionedColor(Color.FromRgb(234, 67, 53), 0.52, 0.12),
                new PositionedColor(Color.FromRgb(251, 188, 4), 0.12, 0.50),
                new PositionedColor(Color.FromRgb(52, 168, 83), 0.50, 0.88),
                new PositionedColor(Color.FromRgb(66, 133, 244), 0.88, 0.56)
            ];
        }

        if (host.Contains("youtube."))
            return [new PositionedColor(Color.FromRgb(255, 0, 0), 0.5, 0.5)];

        int hash = 17;
        foreach (char character in host)
            hash = hash * 31 + character;

        return [new PositionedColor(FromHsv(Math.Abs(hash % 360), 0.72, 0.9), 0.5, 0.5)];
    }

    private static Color EnsureVisible(Color color)
    {
        byte max = Math.Max(color.R, Math.Max(color.G, color.B));
        if (max >= 125) return color;

        double scale = 155d / Math.Max(max, (byte)1);
        return Color.FromRgb(
            (byte)Math.Min(255, color.R * scale),
            (byte)Math.Min(255, color.G * scale),
            (byte)Math.Min(255, color.B * scale));
    }

    private static Color FromHsv(double hue, double saturation, double value)
    {
        double chroma = value * saturation;
        double x = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        double match = value - chroma;
        (double r, double g, double b) = hue switch
        {
            < 60 => (chroma, x, 0d),
            < 120 => (x, chroma, 0d),
            < 180 => (0d, chroma, x),
            < 240 => (0d, x, chroma),
            < 300 => (x, 0d, chroma),
            _ => (chroma, 0d, x)
        };

        return Color.FromRgb(
            (byte)((r + match) * 255),
            (byte)((g + match) * 255),
            (byte)((b + match) * 255));
    }

    private readonly record struct PixelSample(
        double X,
        double Y,
        byte R,
        byte G,
        byte B,
        double Alpha,
        double Saturation);

    internal readonly record struct PositionedColor(Color Color, double X, double Y);
}
