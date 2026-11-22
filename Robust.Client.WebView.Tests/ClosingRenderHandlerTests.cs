using System.Reflection;
using NUnit.Framework;
using Robust.Client.WebView.Cef;
using Xilium.CefGlue;

namespace Robust.Client.WebView.Tests;

[TestFixture]
public sealed class ClosingRenderHandlerTests
{
    [Test]
    public void LateViewportAndPaintCallbacksDoNotNeedTheDestroyedUiOwner()
    {
        var type = typeof(WebViewManagerCef).GetNestedType("ControlRenderHandler", BindingFlags.NonPublic)!;
        // There deliberately is no UI owner: CEF must use its retained viewport,
        // rather than querying a removed/disposed control during native close.
        var renderer = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object?[] { null }, null)!;
        type.GetMethod("BeginClose")!.Invoke(renderer, null);
        type.GetMethod("DisposeBuffer")!.Invoke(renderer, null);
        var args = new object?[] { null, default(CefRectangle) };
        type.GetMethod("GetViewRect", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(renderer, args);
        var rect = (CefRectangle) args[1]!;
        Assert.That(rect.Width, Is.GreaterThan(0));
        Assert.That(rect.Height, Is.GreaterThan(0));
        Assert.DoesNotThrow(() => type.GetMethod("OnPaint", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(renderer, new object?[] { null, CefPaintElementType.View, new[] { new CefRectangle(0, 0, 32, 32) }, IntPtr.Zero, 32, 32 }));
    }
}
