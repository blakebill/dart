using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dart.Core.Parsers;
using Microsoft.UI.Xaml;
using Windows.Graphics.Imaging;
using Windows.Storage;
using WinRT.Interop;
using static System.Runtime.InteropServices.UnmanagedType;

namespace Dart.App.Services;

internal static partial class QrCodeCaptureService {
    private const string User32 = "user32.dll", Gdi32 = "gdi32.dll";
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SwMinimize = 6;
    private const int SwRestore = 9;
    private const uint MonitorDefaultToNearest = 2;
    private const int Halftone = 4;
    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;
    private const uint DibRgbColors = 0;
    private const uint BiRgb = 0;
    private const int WindowHideDelayMs = 220;

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp"];

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [LibraryImport(User32)] private static partial int GetSystemMetrics(int nIndex);
    [LibraryImport(User32)] private static partial nint GetDC(nint hWnd);
    [LibraryImport(User32)] private static partial int ReleaseDC(nint hWnd, nint hDC);
    [LibraryImport(User32)] private static partial nint MonitorFromWindow(nint hWnd, uint dwFlags);
    [LibraryImport(User32)][return: MarshalAs(Bool)] private static partial bool IsWindowVisible(nint hWnd);
    [LibraryImport(User32)][return: MarshalAs(Bool)] private static partial bool IsIconic(nint hWnd);
    [LibraryImport(User32)][return: MarshalAs(Bool)] private static partial bool ShowWindow(nint hWnd, int nCmdShow);
    [LibraryImport(User32)][return: MarshalAs(Bool)] private static partial bool SetForegroundWindow(nint hWnd);
    [LibraryImport(User32)]
    [return: MarshalAs(Bool)]
    private static unsafe partial bool EnumDisplayMonitors(
        nint hdc,
        nint lprcClip,
        delegate* unmanaged[Stdcall]<nint, nint, RECT*, nint, int> lpfnEnum,
        nint dwData);

    [LibraryImport(Gdi32)] private static partial nint CreateCompatibleDC(nint hdc);
    [LibraryImport(Gdi32)][return: MarshalAs(Bool)] private static partial bool DeleteDC(nint hdc);
    [LibraryImport(Gdi32)] private static partial nint CreateCompatibleBitmap(nint hdc, int cx, int cy);
    [LibraryImport(Gdi32)] private static partial nint SelectObject(nint hdc, nint h);
    [LibraryImport(Gdi32)][return: MarshalAs(Bool)] private static partial bool DeleteObject(nint ho);
    [LibraryImport(Gdi32)] private static partial int SetStretchBltMode(nint hdc, int mode);
    [LibraryImport(Gdi32)][return: MarshalAs(Bool)] private static partial bool SetBrushOrgEx(nint hdc, int x, int y, nint lppt);
    [LibraryImport(Gdi32)]
    [return: MarshalAs(Bool)]
    private static partial bool BitBlt(nint hdc, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, uint rop);
    [LibraryImport(Gdi32)]
    [return: MarshalAs(Bool)]
    private static partial bool StretchBlt(
        nint hdcDest, int xDest, int yDest, int wDest, int hDest,
        nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
    [LibraryImport(Gdi32)]
    private static unsafe partial int GetDIBits(
        nint hdc, nint hbm, uint start, uint cLines, byte* lpvBits, ref BITMAPINFO lpbmi, uint usage);

    public static bool IsSupportedImageFile(string? filePath) {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        var ext = Path.GetExtension(filePath);
        foreach (var candidate in ImageExtensions)
            if (ext.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static async Task<string?> CaptureScreenAndDecodeAsync(Window? ownerWindow, CancellationToken ct = default) {
        var hwnd = ownerWindow != null ? WindowNative.GetWindowHandle(ownerWindow) : 0;
        var ownerMonitor = hwnd != 0 ? MonitorFromWindow(hwnd, MonitorDefaultToNearest) : 0;
        var minimizedOwner = false;

        void RestoreOwnerWindow() {
            if (!minimizedOwner || hwnd == 0) return;
            minimizedOwner = false;
            ShowWindow(hwnd, SwRestore);
            SetForegroundWindow(hwnd);
        }

        try {
            if (hwnd != 0 && IsWindowVisible(hwnd) && !IsIconic(hwnd)) {
                ShowWindow(hwnd, SwMinimize);
                minimizedOwner = true;
                await Task.Delay(WindowHideDelayMs, ct);
            }

            var monitors = EnumerateMonitors(ownerMonitor);
            if (monitors.Count == 0) return null;

            for (var i = 0; i < monitors.Count; i++) {
                ct.ThrowIfCancellationRequested();
                var rect = monitors[i];
                byte[]? capturedBuffer = null;
                try {
                    var captured = await Task.Run(() => {
                        ct.ThrowIfCancellationRequested();
                        return TryCaptureMonitorBgra(rect, out var w, out var h, out var buf, out var len)
                            ? (Success: true, Width: w, Height: h, Buffer: buf, ByteCount: len)
                            : (Success: false, Width: 0, Height: 0, Buffer: (byte[]?)null, ByteCount: 0);
                    }, ct);
                    capturedBuffer = captured.Buffer;

                    if (i == 0) RestoreOwnerWindow();

                    if (!captured.Success || capturedBuffer is null) continue;

                    var decodeWidth = captured.Width;
                    var decodeHeight = captured.Height;
                    var decodeBytes = captured.ByteCount;
                    var decoded = await Task.Run(() => {
                        ct.ThrowIfCancellationRequested();
                        return QrCodeCodec.TryDecodeBgra(
                            capturedBuffer.AsSpan(0, decodeBytes),
                            decodeWidth,
                            decodeHeight,
                            out var text)
                            ? text : null;
                    }, ct);

                    if (!string.IsNullOrEmpty(decoded)) return decoded;
                } finally {
                    if (capturedBuffer is not null) ArrayPool<byte>.Shared.Return(capturedBuffer);
                }
            }

            return null;
        } finally {
            RestoreOwnerWindow();
        }
    }

    public static async Task<string?> DecodeImageFileAsync(string filePath, CancellationToken ct = default) {
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException("Selected image file does not exist.", filePath);
        if (info.Length > SubscriptionService.MaxSubscriptionBytes)
            throw new InvalidDataException("Image file exceeds the 32 MB limit.");

        ct.ThrowIfCancellationRequested();
        var file = await StorageFile.GetFileFromPathAsync(filePath);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var orientedWidth = decoder.OrientedPixelWidth;
        var orientedHeight = decoder.OrientedPixelHeight;
        if (orientedWidth == 0 || orientedHeight == 0) return null;
        if (!QrCodeCodec.IsPixelCountWithinLimit(orientedWidth, orientedHeight))
            throw new InvalidDataException("Image dimensions exceed the maximum supported size.");

        var sourceWidth = checked((int)orientedWidth);
        var sourceHeight = checked((int)orientedHeight);
        if (!QrCodeCodec.TryComputeBoundedDimensions(sourceWidth, sourceHeight, out var targetWidth, out var targetHeight))
            return null;

        var transform = new BitmapTransform();
        if (targetWidth != sourceWidth || targetHeight != sourceHeight) {
            var axesSwapped = decoder.OrientedPixelWidth != decoder.PixelWidth
                || decoder.OrientedPixelHeight != decoder.PixelHeight;
            transform.ScaledWidth = (uint)(axesSwapped ? targetHeight : targetWidth);
            transform.ScaledHeight = (uint)(axesSwapped ? targetWidth : targetHeight);
            transform.InterpolationMode = BitmapInterpolationMode.Fant;
        }

        ct.ThrowIfCancellationRequested();
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);
        var pixels = pixelData.DetachPixelData();

        return await Task.Run(() => {
            ct.ThrowIfCancellationRequested();
            return QrCodeCodec.TryDecodeBgra(pixels, targetWidth, targetHeight, out var text) ? text : null;
        }, ct);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int EnumMonitorProc(nint hMonitor, nint hdcMonitor, RECT* lprcMonitor, nint dwData) {
        try {
            if (lprcMonitor != null && dwData != 0) {
                var handle = GCHandle.FromIntPtr(dwData);
                if (handle.Target is List<(nint Handle, RECT Bounds)> list) {
                    var rect = *lprcMonitor;
                    if (rect.Right > rect.Left && rect.Bottom > rect.Top)
                        list.Add((hMonitor, rect));
                }
            }
            return 1;
        } catch {
            return 0;
        }
    }

    private static unsafe List<RECT> EnumerateMonitors(nint ownerMonitor) {
        var collected = new List<(nint Handle, RECT Bounds)>();
        var gcHandle = GCHandle.Alloc(collected);
        try {
            EnumDisplayMonitors(0, 0, &EnumMonitorProc, GCHandle.ToIntPtr(gcHandle));
        } finally {
            gcHandle.Free();
        }

        if (ownerMonitor != 0 && collected.Count > 1) {
            var ownerIdx = collected.FindIndex(m => m.Handle == ownerMonitor);
            if (ownerIdx > 0) {
                var owner = collected[ownerIdx];
                collected.RemoveAt(ownerIdx);
                collected.Insert(0, owner);
            }
        }

        var result = new List<RECT>(collected.Count);
        foreach (var (_, bounds) in collected) result.Add(bounds);

        if (result.Count == 0) {
            var width = GetSystemMetrics(SmCxVirtualScreen);
            var height = GetSystemMetrics(SmCyVirtualScreen);
            if (width > 0 && height > 0) {
                var left = GetSystemMetrics(SmXVirtualScreen);
                var top = GetSystemMetrics(SmYVirtualScreen);
                result.Add(new RECT { Left = left, Top = top, Right = left + width, Bottom = top + height });
            }
        }

        return result;
    }

    private static unsafe bool TryCaptureMonitorBgra(
        RECT bounds, out int width, out int height, out byte[]? pixels, out int byteCount) {
        width = 0;
        height = 0;
        pixels = null;
        byteCount = 0;

        var srcWidth = bounds.Right - bounds.Left;
        var srcHeight = bounds.Bottom - bounds.Top;
        if (!QrCodeCodec.TryComputeBoundedDimensions(srcWidth, srcHeight, out var destWidth, out var destHeight))
            return false;

        var totalBytes = (long)destWidth * destHeight * 4;
        if (totalBytes <= 0 || totalBytes > int.MaxValue) return false;

        nint screenDc = 0, memDc = 0, hBitmap = 0, oldObj = 0;
        try {
            screenDc = GetDC(0);
            if (screenDc == 0) return false;

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return false;

            hBitmap = CreateCompatibleBitmap(screenDc, destWidth, destHeight);
            if (hBitmap == 0) return false;

            oldObj = SelectObject(memDc, hBitmap);
            if (oldObj == 0) return false;

            var bltOk = destWidth == srcWidth && destHeight == srcHeight
                ? BitBlt(memDc, 0, 0, destWidth, destHeight, screenDc, bounds.Left, bounds.Top, SrcCopy | CaptureBlt)
                : StretchBltHalftone(memDc, destWidth, destHeight, screenDc, bounds.Left, bounds.Top, srcWidth, srcHeight);
            if (!bltOk) return false;
            SelectObject(memDc, oldObj);
            oldObj = 0;

            var bmi = new BITMAPINFO {
                bmiHeader = new BITMAPINFOHEADER {
                    biSize = (uint)sizeof(BITMAPINFOHEADER),
                    biWidth = destWidth,
                    biHeight = -destHeight,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb
                }
            };

            var buffer = ArrayPool<byte>.Shared.Rent((int)totalBytes);
            var succeeded = false;
            try {
                fixed (byte* ptr = buffer) {
                    if (GetDIBits(memDc, hBitmap, 0, (uint)destHeight, ptr, ref bmi, DibRgbColors) == 0)
                        return false;
                }

                width = destWidth;
                height = destHeight;
                pixels = buffer;
                byteCount = (int)totalBytes;
                succeeded = true;
                return true;
            } finally {
                if (!succeeded) ArrayPool<byte>.Shared.Return(buffer);
            }
        } finally {
            if (oldObj != 0 && memDc != 0) SelectObject(memDc, oldObj);
            if (hBitmap != 0) DeleteObject(hBitmap);
            if (memDc != 0) DeleteDC(memDc);
            if (screenDc != 0) _ = ReleaseDC(0, screenDc);
        }
    }

    private static bool StretchBltHalftone(
        nint memDc, int destWidth, int destHeight,
        nint screenDc, int srcLeft, int srcTop, int srcWidth, int srcHeight) {
        _ = SetStretchBltMode(memDc, Halftone);
        _ = SetBrushOrgEx(memDc, 0, 0, 0);
        return StretchBlt(memDc, 0, 0, destWidth, destHeight, screenDc, srcLeft, srcTop, srcWidth, srcHeight, SrcCopy | CaptureBlt);
    }
}
