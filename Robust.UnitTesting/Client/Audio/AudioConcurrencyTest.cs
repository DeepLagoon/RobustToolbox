using System.Reflection;
using Moq;
using NUnit.Framework;
using Robust.Client.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.Audio.Sources;
using Robust.Shared.GameObjects;

namespace Robust.UnitTesting.Client.Audio;

[TestFixture]
public sealed class AudioConcurrencyTest
{
    private static AudioSystem Create(int limit)
    {
        var system = new AudioSystem();
        typeof(AudioSystem).GetField("_maxConcurrent", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(system, limit);
        return system;
    }

    private static bool Acquire(AudioSystem system, int uid, string file) =>
        (bool) typeof(AudioSystem).GetMethod("TryAudioLimit", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(system, [new EntityUid(uid), file])!;

    private static void Release(AudioSystem system, int uid) =>
        typeof(AudioSystem).GetMethod("RemoveAudioLimit", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(system, [new EntityUid(uid)]);

    [Test]
    public void RemovingRejectedSoundsDoesNotFreeOtherSources()
    {
        var system = Create(2);
        Assert.That(Acquire(system, 1, "beep.ogg"), Is.True);
        Assert.That(Acquire(system, 2, "beep.ogg"), Is.True);
        for (var uid = 3; uid < 100; uid++)
        {
            Assert.That(Acquire(system, uid, "beep.ogg"), Is.False);
            Release(system, uid);
        }
        Assert.That(Acquire(system, 100, "beep.ogg"), Is.False);
        Release(system, 1);
        Assert.That(Acquire(system, 101, "beep.ogg"), Is.True);
        Assert.That(Acquire(system, 102, "beep.ogg"), Is.False);
    }

    [Test]
    public void FailedAllocationAndRepeatedShutdownReleaseExactlyOneSlot()
    {
        var system = Create(1);
        Assert.That(Acquire(system, 1, "first.ogg"), Is.True);
        Release(system, 1); // failed OpenAL allocation
        Assert.That(Acquire(system, 2, "first.ogg"), Is.True);
        Release(system, 1); // subsequent shutdown must not release entity 2's slot
        Assert.That(Acquire(system, 3, "first.ogg"), Is.False);
        Release(system, 2);
        Assert.That(Acquire(system, 3, "first.ogg"), Is.True);
    }

    [Test]
    public void ReservationsRemainIndependentAndEmptyStreamsDoNotAcquireSlots()
    {
        var system = Create(1);
        Assert.That(Acquire(system, 1, "first.ogg"), Is.True);
        Assert.That(Acquire(system, 1, "first.ogg"), Is.True);
        Assert.That(Acquire(system, 2, "second.ogg"), Is.True);
        Assert.That(Acquire(system, 3, ""), Is.True);
        Release(system, 3);
        Assert.That(Acquire(system, 4, "first.ogg"), Is.False);
        Assert.That(Acquire(system, 5, "second.ogg"), Is.False);
        Release(system, 1);
        Assert.That(Acquire(system, 4, "first.ogg"), Is.True);
        Assert.That(Acquire(system, 5, "second.ogg"), Is.False);
    }

    [Test]
    public void ReloadAndShutdownDisposeThePreviousSourceAndResetPlayback()
    {
        var system = Create(1);
        var source = new Mock<IAudioSource>(MockBehavior.Strict);
        source.Setup(s => s.Dispose());
        var component = new AudioComponent { Started = true };
        // Seed the engine-owned playback state without widening component access for content.
        typeof(AudioComponent).GetField(nameof(AudioComponent.Loaded))!.SetValue(component, true);
        var field = typeof(AudioComponent).GetField("Source", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(component, source.Object);
        Assert.That(Acquire(system, 1, "first.ogg"), Is.True);
        var release = typeof(AudioSystem).GetMethod("ReleaseAudioSource", BindingFlags.Instance | BindingFlags.NonPublic)!;
        release.Invoke(system, [new EntityUid(1), component]);
        Assert.That(component.Loaded, Is.False);
        Assert.That(component.Started, Is.False);
        Assert.That(field.GetValue(component), Is.TypeOf<DummyAudioSource>());
        source.Verify(s => s.Dispose(), Times.Once);
        Assert.That(Acquire(system, 2, "first.ogg"), Is.True);
        release.Invoke(system, [new EntityUid(1), component]);
        Assert.That(Acquire(system, 3, "first.ogg"), Is.False);
    }
}
