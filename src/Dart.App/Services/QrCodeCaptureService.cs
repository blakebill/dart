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
    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;
    private const uint DibRgbColors = 0;
    private const uint BiRgb = 0;
    private const int WindowHideDelayMs = 220;

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp"];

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
    [LibraryImport(User32)][return: MarshalAs(Bool)] private static partial bool IsWindowVisible(nint hWnd);
    [LibraryImport(User32)][return: MarshalAs(Bool)] private static partial bool IsIconic(nint hWnd);
    [LibraryImport(User32)][return: MarshalAs(Bool)] private static partial bool ShowWindow(nint hWnd, int nCmdShow);
    [LibraryImport(User32)][return: MarshalAs(Bool)] private static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport(Gdi32)] private static partial nint CreateCompatibleDC(nint hdc);
    [LibraryImport(Gdi32)][return: MarshalAs(Bool)] private static partial bool DeleteDC(nint hdc);
    [LibraryImport(Gdi32)] private static partial nint CreateCompatibleBitmap(nint hdc, int cx, int cy);
    [LibraryImport(Gdi32)] private static partial nint SelectObject(nint hdc, nint h);
    [LibraryImport(Gdi32)][return: MarshalAs(Bool)] private static partial bool DeleteObject(nint ho);
    [LibraryImport(Gdi32)]
    [return: MarshalAs(Bool)]
    private static partial bool BitBlt(nint hdc, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, uint rop);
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
        var minimizedOwner = false;
        try {
            if (hwnd != 0 && IsWindowVisible(hwnd) && !IsIconic(hwnd)) {
                ShowWindow(hwnd, SwMinimize);
                minimizedOwner = true;
                await Task.Delay(WindowHideDelayMs, ct);
            }

            return await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                return CaptureVirtualScreenBgra(out var width, out var height, out var pixels)
                    && QrCodeCodec.TryDecodeBgra(pixels, width, height, out var text)
                    ? text : null;
            }, ct);
        } finally {
            if (minimizedOwner && hwnd != 0) {
                ShowWindow(hwnd, SwRestore);
                SetForegroundWindow(hwnd);
            }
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
        var width = checked((int)decoder.OrientedPixelWidth);
        var height = checked((int)decoder.OrientedPixelHeight);
        if (width <= 0 || height <= 0) return null;

        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);
        var pixels = pixelData.DetachPixelData();

        return await Task.Run(() => {
            ct.ThrowIfCancellationRequested();
            return QrCodeCodec.TryDecodeBgra(pixels, width, height, out var text) ? text : null;
        }, ct);
    }

    private static unsafe bool CaptureVirtualScreenBgra(out int width, out int height, out byte[] pixels) {
        width = GetSystemMetrics(SmCxVirtualScreen);
        height = GetSystemMetrics(SmCyVirtualScreen);
        pixels = [];
        if (width <= 0 || height <= 0) return false;

        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        var totalBytes = (long)width * height * 4;
        if (totalBytes <= 0 || totalBytes > int.MaxValue) return false;

        nint screenDc = 0, memDc = 0, hBitmap = 0, oldObj = 0;
        try {
            screenDc = GetDC(0);
            if (screenDc == 0) return false;

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return false;

            hBitmap = CreateCompatibleBitmap(screenDc, width, height);
            if (hBitmap == 0) return false;

            oldObj = SelectObject(memDc, hBitmap);
            if (oldObj == 0) return false;

            if (!BitBlt(memDc, 0, 0, width, height, screenDc, left, top, SrcCopy | CaptureBlt))
                return false;

            var bmi = new BITMAPINFO {
                bmiHeader = new BITMAPINFOHEADER {
                    biSize = (uint)sizeof(BITMAPINFOHEADER),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb
                }
            };

            var buffer = new byte[(int)totalBytes];
            fixed (byte* ptr = buffer) {
                if (GetDIBits(memDc, hBitmap, 0, (uint)height, ptr, ref bmi, DibRgbColors) == 0)
                    return false;
            }

            pixels = buffer;
            return true;
        } finally {
            if (oldObj != 0 && memDc != 0) SelectObject(memDc, oldObj);
            if (hBitmap != 0) DeleteObject(hBitmap);
            if (memDc != 0) DeleteDC(memDc);
            if (screenDc != 0) _ = ReleaseDC(0, screenDc);
        }
    }
}
