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

    private static readonly Dictionary<DecodeHintType, object> DecodeHints = new() {
        [DecodeHintType.TRY_HARDER] = true,
        [DecodeHintType.CHARACTER_SET] = "UTF-8"
    };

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
        var pixelCount = (long)width * height;
        if (pixelCount <= 0 || pixelCount > int.MaxValue / 4) return false;
        var requiredBytes = (int)(pixelCount * 4);
        if (bgra.Length < requiredBytes) return false;

        var luminance = new byte[(int)pixelCount];
        for (int i = 0, p = 0; i < luminance.Length; i++, p += 4) {
            var a = bgra[p + 3];
            if (a == 0) {
                luminance[i] = 255;
                continue;
            }
            var luma = (bgra[p] * 29 + bgra[p + 1] * 150 + bgra[p + 2] * 77) >> 8;
            luminance[i] = a == 255 ? (byte)luma : (byte)((luma * a + 255 * (255 - a)) / 255);
        }

        return TryDecodeLuminance(luminance, width, height, out text);
    }

    public static bool TryDecodeLuminance(byte[]? luminance, int width, int height, out string text) {
        text = "";
        if (luminance == null || width <= 0 || height <= 0) return false;
        var pixelCount = (long)width * height;
        if (pixelCount <= 0 || pixelCount > luminance.Length) return false;

        var source = new RawLuminanceSource(luminance, width, height);
        var reader = new QRCodeReader();
        if (TryDecodeSource(reader, source, out text)) return true;
        if (TryDecodeSource(reader, source.invert(), out text)) return true;
        return false;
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

    private static bool TryDecodeSource(QRCodeReader reader, LuminanceSource source, out string text) {
        if (TryDecodeBitmap(reader, new BinaryBitmap(new HybridBinarizer(source)), out text)) return true;
        if (TryDecodeBitmap(reader, new BinaryBitmap(new GlobalHistogramBinarizer(source)), out text)) return true;
        return false;
    }

    private static bool TryDecodeBitmap(QRCodeReader reader, BinaryBitmap bitmap, out string text) {
        text = "";
        try {
            reader.reset();
            var result = reader.decode(bitmap, DecodeHints);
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
            var inverted = new byte[_luminances.Length];
            for (var i = 0; i < _luminances.Length; i++)
                inverted[i] = (byte)(255 - _luminances[i]);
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
