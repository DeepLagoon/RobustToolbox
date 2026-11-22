using System;
using Robust.Shared.Maths;

namespace Robust.Client.WebView.Cef;

internal static class WebViewGeometry
{
    // CEF requires a nonempty view rectangle, including during asynchronous close.
    public static Vector2i NonEmpty(int width, int height) => new(Math.Max(1, width), Math.Max(1, height));

    public static Vector2i UploadSize(Vector2i texture, Vector2i frame) =>
        new(Math.Min(texture.X, frame.X), Math.Min(texture.Y, frame.Y));
}
