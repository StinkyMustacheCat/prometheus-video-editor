using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Microsoft.Win32.SafeHandles;
using SkiaSharp;

namespace Prometheus.Client.Services;

internal static class FrameClipboard
{
    private const uint DibFormat = 8; // CF_DIB

    internal static async Task CopyAsync(TopLevel owner, SKBitmap frame, byte[] png)
    {
        if (!OperatingSystem.IsWindows())
        {
            var clipboard = owner.Clipboard ?? throw new InvalidOperationException("No hay portapapeles disponible.");
            var data = new DataObject();
            data.Set("image/png", png);
            await clipboard.SetDataObjectAsync(data);
            return;
        }

        var window = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (window == IntPtr.Zero) throw new InvalidOperationException("No hay portapapeles disponible.");
        var pngFormat = RegisterClipboardFormat("PNG");
        if (pngFormat == 0) throw new Win32Exception();

        using var pngMemory = new ClipboardMemory(png);
        using var dibMemory = new ClipboardMemory(EncodeDib(frame));
        for (var attempt = 1; !OpenClipboard(window); attempt++)
        {
            if (attempt == 10) throw new Win32Exception();
            await Task.Delay(50);
        }
        try
        {
            if (!EmptyClipboard()) throw new Win32Exception();
            pngMemory.Publish(pngFormat);
            dibMemory.Publish(DibFormat);
        }
        finally { CloseClipboard(); }
    }

    // Windows expects a BITMAPINFOHEADER and bottom-up BGRX pixels. The rendered bitmap
    // uses premultiplied BGRA, so consumers without alpha see it composited over black.
    internal static byte[] EncodeDib(SKBitmap frame)
    {
        if (frame.ColorType != SKColorType.Bgra8888 || frame.AlphaType == SKAlphaType.Unpremul)
            throw new ArgumentException("La captura requiere un mapa BGRA premultiplicado.", nameof(frame));
        const int headerSize = 40;
        var rowSize = checked(frame.Width * 4);
        var pixelSize = checked(rowSize * frame.Height);
        var dib = new byte[checked(headerSize + pixelSize)];
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), frame.Width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), frame.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 32);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20), pixelSize);
        var pixels = frame.GetPixels();
        for (var y = 0; y < frame.Height; y++)
            Marshal.Copy(IntPtr.Add(pixels, y * frame.RowBytes), dib,
                headerSize + (frame.Height - 1 - y) * rowSize, rowSize);
        for (var offset = headerSize + 3; offset < dib.Length; offset += 4)
            dib[offset] = 0;
        return dib;
    }

    private sealed class ClipboardMemory : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal ClipboardMemory(byte[] bytes) : base(ownsHandle: true)
        {
            const uint moveable = 2;
            SetHandle(GlobalAlloc(moveable, (nuint)bytes.Length));
            if (IsInvalid) throw new Win32Exception();
            var buffer = GlobalLock(handle);
            if (buffer == IntPtr.Zero) throw new Win32Exception();
            try { Marshal.Copy(bytes, 0, buffer, bytes.Length); }
            finally { GlobalUnlock(handle); }
        }

        internal void Publish(uint format)
        {
            if (SetClipboardData(format, handle) == IntPtr.Zero) throw new Win32Exception();
            SetHandleAsInvalid(); // Windows owns the allocation after SetClipboardData succeeds.
        }

        protected override bool ReleaseHandle() => GlobalFree(handle) == IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr memory);
}
