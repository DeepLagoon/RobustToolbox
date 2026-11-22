using NUnit.Framework;
using Robust.Client.WebView.Cef;

namespace Robust.Client.WebView.Tests;

[TestFixture]
public sealed class BrowserLifetimeTests
{
    [Test]
    public void DelayedNativeCloseRetainsResourcesAndRepeatedRequestsAreHarmless()
    {
        var requests = 0;
        var releases = 0;
        var lifetime = new BrowserLifetime(() => requests++, () => releases++);
        lifetime.RequestClose();
        lifetime.RequestClose();
        Assert.That(requests, Is.EqualTo(1));
        Assert.That(lifetime.ReleaseIfClosed(), Is.False);
        Assert.That(releases, Is.Zero);
        lifetime.OnBeforeClose();
        Assert.That(releases, Is.Zero, "Cleanup must wait until the native callback returns");
        Assert.That(lifetime.ReleaseIfClosed(), Is.True);
        lifetime.RequestClose();
        lifetime.OnBeforeClose();
        lifetime.ReleaseIfClosed();
        Assert.That(releases, Is.EqualTo(1));
        Assert.That(requests, Is.EqualTo(1));
    }

    [Test]
    public void CompletingOldBrowserDoesNotReleaseItsReplacement()
    {
        var oldReleased = false;
        var newReleased = false;
        var old = new BrowserLifetime(() => { }, () => oldReleased = true);
        old.RequestClose();
        var replacement = new BrowserLifetime(() => { }, () => newReleased = true);
        old.OnBeforeClose();
        old.ReleaseIfClosed();
        Assert.That(oldReleased, Is.True);
        Assert.That(replacement.ReleaseIfClosed(), Is.False);
        Assert.That(newReleased, Is.False);
    }

    [Test]
    public async Task NativeCallbackSignalsCompletionWithoutReleasingOnItsThread()
    {
        var released = false;
        var lifetime = new BrowserLifetime(() => { }, () => released = true);
        lifetime.RequestClose();
        await Task.Run(lifetime.OnBeforeClose);
        Assert.That(released, Is.False);
        Assert.That(lifetime.ReleaseIfClosed(), Is.True);
        Assert.That(released, Is.True);
    }

    [Test]
    public void WindowClosedByOperatingSystemNeedsNoSecondNativeClose()
    {
        var lifetime = new BrowserLifetime(() => Assert.Fail("Browser is already closed"), () => { });
        lifetime.OnBeforeClose();
        lifetime.RequestClose();
        Assert.That(lifetime.ReleaseIfClosed(), Is.True);
    }
}
