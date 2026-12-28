using System.Buffers;
using Net.Codecrete.QrCodeGenerator;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace Dart.Core.Parsers;

public readonly record struct QrCodeBgraBuffer(int Width, int Height, byte[] Pixels);

public enum QrPayloadKind {
    None = 0,
    SubscriptionUrl = 1,
    CustomNodes = 2,
    Invalid = 3
}

public static class QrCodeCodec {
    public const int DefaultBorderModules = 4;
    public const int DefaultPixelsPerModule = 8;
    public const int MaxPayloadLength = 4096;
    internal const int MaxDecodeDimension = 2048;
    internal const long MaxDecodePixelCount = 100_000_000L;

    private static readonly Dictionary<DecodeHintType, object> FastDecodeHints = new() {
        [DecodeHintType.CHARACTER_SET] = "UTF-8"
    };

    private static readonly Dictionary<DecodeHintType, object> HardDecodeHints = new() {
        [DecodeHintType.TRY_HARDER] = true,
        [DecodeHintType.CHARACTER_SET] = "UTF-8"
    };

    private static readonly Dictionary<DecodeHintType, object> PureDecodeHints = new() {
        [DecodeHintType.PURE_BARCODE] = true,
        [DecodeHintType.CHARACTER_SET] = "UTF-8"
    };

    internal static bool IsPixelCountWithinLimit(long width, long height, long maxPixelCount = MaxDecodePixelCount) {
        if (width <= 0 || height <= 0 || maxPixelCount <= 0) return false;
        if (width > int.MaxValue || height > int.MaxValue) return false;
        return width <= maxPixelCount / height;
    }

    internal static bool TryComputeBoundedDimensions(
        int width, int height, out int scaledWidth, out int scaledHeight, int maxLongEdge = MaxDecodeDimension) {
        scaledWidth = 0;
        scaledHeight = 0;
        if (width <= 0 || height <= 0 || maxLongEdge <= 0) return false;

        if (width <= maxLongEdge && height <= maxLongEdge) {
            scaledWidth = width;
            scaledHeight = height;
            return true;
        }

        if (width >= height) {
            scaledWidth = maxLongEdge;
            scaledHeight = Math.Max(1, (int)Math.Round((double)height * maxLongEdge / width));
        } else {
            scaledHeight = maxLongEdge;
            scaledWidth = Math.Max(1, (int)Math.Round((double)width * maxLongEdge / height));
        }
        return true;
    }

    public static QrCodeBgraBuffer EncodeBgra(
        string text, int pixelsPerModule = DefaultPixelsPerModule, int borderModules = DefaultBorderModules) {
        if (!TryEncodeBgra(text, out var buffer, out var error, pixelsPerModule, borderModules))
            throw new ArgumentException(error ?? "Failed to encode QR code.", nameof(text));
        return buffer;
    }

    public static bool TryEncodeBgra(
        string? text, out QrCodeBgraBuffer buffer, out string? error,
        int pixelsPerModule = DefaultPixelsPerModule, int borderModules = DefaultBorderModules) {
        buffer = default;
        error = null;
        if (string.IsNullOrWhiteSpace(text)) {
            error = "QR code payload cannot be empty.";
            return false;
        }
        if (pixelsPerModule is < 1 or > 64) {
            error = "QR pixelsPerModule must be between 1 and 64.";
            return false;
        }
        if (borderModules is < 0 or > 32) {
            error = "QR borderModules must be between 0 and 32.";
            return false;
        }
        if (text.Length > MaxPayloadLength) {
            error = "QR code payload exceeds maximum supported length.";
            return false;
        }

        QrCode qr;
        try {
            qr = QrCode.EncodeText(text, QrCode.Ecc.Medium);
        } catch (DataTooLongException) {
            try {
                qr = QrCode.EncodeText(text, QrCode.Ecc.Low);
            } catch (DataTooLongException) {
                error = "QR code payload is too long to encode.";
                return false;
            }
        }

        var totalModules = qr.Size + (borderModules * 2);
        var dimension = totalModules * pixelsPerModule;
        var pixels = new byte[dimension * dimension * 4];
        pixels.AsSpan().Fill(255);

        for (var my = 0; my < qr.Size; my++) {
            for (var mx = 0; mx < qr.Size; mx++) {
                if (!qr.GetModule(mx, my)) continue;
                var startX = (mx + borderModules) * pixelsPerModule;
                var startY = (my + borderModules) * pixelsPerModule;
                for (var py = 0; py < pixelsPerModule; py++) {
                    var rowOffset = ((startY + py) * dimension + startX) * 4;
                    for (var px = 0; px < pixelsPerModule; px++) {
                        var idx = rowOffset + (px * 4);
                        pixels[idx] = 0;
                        pixels[idx + 1] = 0;
                        pixels[idx + 2] = 0;
                        pixels[idx + 3] = 255;
                    }
                }
            }
        }

        buffer = new QrCodeBgraBuffer(dimension, dimension, pixels);
        return true;
    }

    public static bool TryDecodeBgra(ReadOnlySpan<byte> bgra, int width, int height, out string text) {
        text = "";
        if (width <= 0 || height <= 0) return false;
        var pixelCountLong = (long)width * height;
        if (pixelCountLong <= 0 || pixelCountLong > int.MaxValue / 4) return false;
        var pixelCount = (int)pixelCountLong;
        var requiredBytes = pixelCount * 4;
        if (bgra.Length < requiredBytes) return false;

        var luminance = ArrayPool<byte>.Shared.Rent(pixelCount);
        try {
            byte minLuma = 255, maxLuma = 0;
            for (int i = 0, p = 0; i < pixelCount; i++, p += 4) {
                var a = bgra[p + 3];
                byte value;
                if (a == 0) {
                    value = 255;
                } else {
                    var luma = (bgra[p] * 29 + bgra[p + 1] * 150 + bgra[p + 2] * 77) >> 8;
                    value = a == 255 ? (byte)luma : (byte)((luma * a + 255 * (255 - a)) / 255);
                }
                luminance[i] = value;
                if (value < minLuma) minLuma = value;
                if (value > maxLuma) maxLuma = value;
            }

            if (minLuma == maxLuma) return false;

            return TryDecodeLuminanceCore(luminance, width, height, invertInPlace: true, out text);
        } finally {
            ArrayPool<byte>.Shared.Return(luminance);
        }
    }

    public static bool TryDecodeLuminance(byte[]? luminance, int width, int height, out string text) {
        text = "";
        if (luminance == null || width <= 0 || height <= 0) return false;
        var pixelCountLong = (long)width * height;
        if (pixelCountLong <= 0 || pixelCountLong > luminance.Length) return false;

        var pixelCount = (int)pixelCountLong;
        if (luminance.AsSpan(0, pixelCount).IndexOfAnyExcept(luminance[0]) < 0) return false;

        return TryDecodeLuminanceCore(luminance, width, height, invertInPlace: false, out text);
    }

    public static QrPayloadKind ClassifyPayload(string? decodedText, out string normalized) {
        normalized = (decodedText ?? "").Trim().TrimStart('\uFEFF');
        if (normalized.Length == 0) return QrPayloadKind.None;

        if (!normalized.Contains('\n') && !normalized.Contains('\r')
            && Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            && (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(uri.Host)) {
            return QrPayloadKind.SubscriptionUrl;
        }

        if (ShareLinkParser.ParseCustomNodeBatchInput(normalized).Count > 0)
            return QrPayloadKind.CustomNodes;

        return QrPayloadKind.Invalid;
    }

    private static bool TryDecodeLuminanceCore(
        byte[] luminance, int width, int height, bool invertInPlace, out string text) {
        var pixelCount = width * height;
        var source = new RawLuminanceSource(luminance, width, height);
        var reader = new QRCodeReader();
        if (TryDecodeSource(reader, source, out text)) return true;

        if (invertInPlace) {
            InvertSpan(luminance.AsSpan(0, pixelCount));
            return TryDecodeSource(reader, new RawLuminanceSource(luminance, width, height), out text);
        }

        var inverted = ArrayPool<byte>.Shared.Rent(pixelCount);
        try {
            InvertCopy(luminance.AsSpan(0, pixelCount), inverted.AsSpan(0, pixelCount));
            return TryDecodeSource(reader, new RawLuminanceSource(inverted, width, height), out text);
        } finally {
            ArrayPool<byte>.Shared.Return(inverted);
        }
    }

    private static void InvertSpan(Span<byte> data) {
        for (var i = 0; i < data.Length; i++)
            data[i] = (byte)(255 - data[i]);
    }

    private static void InvertCopy(ReadOnlySpan<byte> src, Span<byte> dst) {
        for (var i = 0; i < src.Length; i++)
            dst[i] = (byte)(255 - src[i]);
    }

    private static bool TryDecodeSource(QRCodeReader reader, LuminanceSource source, out string text) {
        var hybrid = new BinaryBitmap(new HybridBinarizer(source));
        if (TryDecodeBitmap(reader, hybrid, FastDecodeHints, out text)) return true;
        if (TryDecodeBitmap(reader, hybrid, PureDecodeHints, out text)) return true;
        if (TryDecodeBitmap(reader, hybrid, HardDecodeHints, out text)) return true;
        if (TryDecodeBitmap(reader, new BinaryBitmap(new GlobalHistogramBinarizer(source)), HardDecodeHints, out text)) return true;
        return false;
    }

    private static bool TryDecodeBitmap(
        QRCodeReader reader, BinaryBitmap bitmap, Dictionary<DecodeHintType, object> hints, out string text) {
        text = "";
        try {
            reader.reset();
            var result = reader.decode(bitmap, hints);
            if (result != null && !string.IsNullOrEmpty(result.Text)) {
                text = result.Text;
                return true;
            }
        } catch {
            // ZXing throws or returns null on malformed / non-QR frames.
        }
        return false;
    }

    private sealed class RawLuminanceSource : LuminanceSource {
        private readonly byte[] _luminances;

        public RawLuminanceSource(byte[] luminances, int width, int height) : base(width, height) {
            _luminances = luminances;
        }

        public override byte[] Matrix => _luminances;

        public override byte[] getRow(int y, byte[]? row) {
            var width = Width;
            if (row == null || row.Length < width) row = new byte[width];
            Buffer.BlockCopy(_luminances, y * width, row, 0, width);
            return row;
        }

        public override bool CropSupported => true;

        public override bool InversionSupported => true;

        public override LuminanceSource invert() {
            var pixelCount = Width * Height;
            var inverted = new byte[pixelCount];
            InvertCopy(_luminances.AsSpan(0, pixelCount), inverted);
            return new RawLuminanceSource(inverted, Width, Height);
        }

        public override LuminanceSource crop(int left, int top, int width, int height) {
            var cropped = new byte[width * height];
            var srcWidth = Width;
            for (var y = 0; y < height; y++)
                Buffer.BlockCopy(_luminances, (top + y) * srcWidth + left, cropped, y * width, width);
            return new RawLuminanceSource(cropped, width, height);
        }
    }
}
