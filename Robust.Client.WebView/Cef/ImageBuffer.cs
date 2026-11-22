using System;
using Robust.Client.Utility;
using Robust.Shared.Maths;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xilium.CefGlue;

namespace Robust.Client.WebView.Cef
{
    internal sealed class ImageBuffer : IDisposable
    {
        public Image<Rgba32> Buffer { get; private set; } = new(1, 1);
        private bool _disposed;

        // The renderer holds its lock across both paint updates and texture uploads.
        public unsafe bool UpdateBuffer(int width, int height, IntPtr buffer, CefRectangle dirtyRect)
        {
            if (_disposed || buffer == IntPtr.Zero || width <= 0 || height <= 0 ||
                (long) width * height > int.MaxValue || dirtyRect.Width <= 0 || dirtyRect.Height <= 0)
                return false;

            var left = Math.Clamp(dirtyRect.X, 0, width);
            var top = Math.Clamp(dirtyRect.Y, 0, height);
            var right = (int) Math.Clamp((long) dirtyRect.X + dirtyRect.Width, 0, width);
            var bottom = (int) Math.Clamp((long) dirtyRect.Y + dirtyRect.Height, 0, height);
            if (left >= right || top >= bottom)
                return false;

            if (width != Buffer.Width || height != Buffer.Height)
            {
                var previous = Buffer;
                Buffer = new Image<Rgba32>(width, height);
                previous.Dispose();
                // A resized buffer has no previous frame to preserve. CEF supplies
                // the whole image even when its damage rectangle is smaller.
                left = top = 0;
                right = width;
                bottom = height;
            }

            // NOTE: Image data from CEF is actually BGRA32, not RGBA32.
            // OpenGL ES does not allow uploading BGRA data, so we pretend it's RGBA32 and use a shader to swizzle it.
            var span = new ReadOnlySpan<Rgba32>((void*) buffer, width * height);

            ImageSharpExt.Blit(
                span,
                width,
                new UIBox2i(left, top, right, bottom),
                Buffer,
                (left, top));
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Buffer.Dispose();
        }
    }
}
