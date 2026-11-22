using NUnit.Framework;
using Robust.Client.WebView.Cef;
using Robust.Shared.Maths;
using SixLabors.ImageSharp.PixelFormats;
using Xilium.CefGlue;

namespace Robust.Client.WebView.Tests;

[TestFixture]
public sealed class ImageBufferTests
{
    [Test]
    public unsafe void ResizeCopiesWholeFrameAndReleasesPreviousImage()
    {
        using var image = new ImageBuffer();
        var previous = image.Buffer;
        var pixels = new[] { new Rgba32(1, 2, 3), new Rgba32(4, 5, 6), new Rgba32(7, 8, 9), new Rgba32(10, 11, 12) };
        fixed (Rgba32* data = pixels)
            Assert.That(image.UpdateBuffer(2, 2, (IntPtr) data, new CefRectangle(1, 1, 1, 1)), Is.True);
        Assert.That(image.Buffer[0, 0], Is.EqualTo(pixels[0]), "A partial damage rectangle cannot leave a resized frame uninitialized");
        Assert.That(image.Buffer[1, 1], Is.EqualTo(pixels[3]));
        Assert.Throws<ObjectDisposedException>(() => { _ = previous[0, 0]; });
        pixels[0] = new Rgba32(255, 0, 0);
        Assert.That(image.Buffer[0, 0], Is.Not.EqualTo(pixels[0]), "CEF owns the pointer only during OnPaint");
    }

    [Test]
    public unsafe void DamageRectanglesAreClippedAndInvalidFramesLeavePreviousImageIntact()
    {
        using var image = new ImageBuffer();
        var pixels = new Rgba32[4];
        fixed (Rgba32* data = pixels)
        {
            Assert.That(image.UpdateBuffer(2, 2, (IntPtr) data, new CefRectangle(0, 0, 2, 2)), Is.True);
            pixels[3] = new Rgba32(42, 43, 44);
            Assert.That(image.UpdateBuffer(2, 2, (IntPtr) data, new CefRectangle(1, 1, int.MaxValue, int.MaxValue)), Is.True);
            Assert.That(image.Buffer[1, 1], Is.EqualTo(pixels[3]));
            var valid = image.Buffer;
            Assert.That(image.UpdateBuffer(2, 2, (IntPtr) data, new CefRectangle(3, 3, 1, 1)), Is.False);
            Assert.That(image.UpdateBuffer(0, 2, (IntPtr) data, new CefRectangle(0, 0, 2, 2)), Is.False);
            Assert.That(image.UpdateBuffer(int.MaxValue, 2, (IntPtr) data, new CefRectangle(0, 0, 2, 2)), Is.False);
            Assert.That(image.UpdateBuffer(2, 2, IntPtr.Zero, new CefRectangle(0, 0, 2, 2)), Is.False);
            Assert.That(image.Buffer, Is.SameAs(valid));
            image.Dispose();
            Assert.That(image.UpdateBuffer(2, 2, (IntPtr) data, new CefRectangle(0, 0, 2, 2)), Is.False);
        }
    }

    [TestCase(1, 1, 1920, 1080, 1, 1)]
    [TestCase(600, 400, 1200, 800, 600, 400)]
    [TestCase(1200, 800, 600, 400, 600, 400)]
    [TestCase(600, 800, 1200, 400, 600, 400)]
    public void UploadFitsBothTextureAndAsynchronouslyPaintedFrame(int tw, int th, int fw, int fh, int width, int height)
    {
        Assert.That(WebViewGeometry.UploadSize(new Vector2i(tw, th), new Vector2i(fw, fh)), Is.EqualTo(new Vector2i(width, height)));
    }

    [TestCase(0, 0, 1, 1)]
    [TestCase(-1, 600, 1, 600)]
    [TestCase(800, 600, 800, 600)]
    public void ZeroSizeDuringDetachNeverReachesCef(int width, int height, int safeWidth, int safeHeight)
    {
        Assert.That(WebViewGeometry.NonEmpty(width, height), Is.EqualTo(new Vector2i(safeWidth, safeHeight)));
    }
}
