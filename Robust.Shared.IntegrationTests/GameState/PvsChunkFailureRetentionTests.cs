using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Utility;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class PvsChunkFailureRetentionTests
{
    [Test]
    public void IdentityHashSurvivesReuseWithoutChangingReferenceEquality()
    {
        var chunk = new PvsChunk();
        var other = new PvsChunk();
        var hash = RuntimeHelpers.GetHashCode(chunk);
        var set = new HashSet<PvsChunk> { chunk, other };
        Assert.That(chunk.GetHashCode(), Is.EqualTo(hash));
        chunk.Location = new PvsChunkLocation(new EntityUid(123), Vector2i.One);
        chunk.Children.Add(new EntityUid(456));
        chunk.Wipe();
        Assert.That(chunk.GetHashCode(), Is.EqualTo(hash));
        Assert.That(chunk.Equals(other), Is.False);
        Assert.That(set, Has.Count.EqualTo(2));
        Assert.That(set.Contains(chunk), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FailedPopulationReleasesPartialReferencesAndCanRetry(bool invalidDescendant)
    {
        var simulation = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = simulation.Resolve<IEntityManager>();
        var map = simulation.CreateMap();
        var first = entities.SpawnEntity(null, new EntityCoordinates(map.Uid, 0, 0));
        var second = entities.SpawnEntity(null, new EntityCoordinates(map.Uid, 1, 0));
        var nested = entities.SpawnEntity(null, new EntityCoordinates(first, 0, 0));
        entities.GetComponent<MetaDataComponent>(first).Flags |= MetaDataFlags.PvsPriority;
        var invalid = new EntityUid(int.MaxValue);
        var childTransform = entities.GetComponent<TransformComponent>(first);
        var chunk = new PvsChunk();
        var meta = entities.GetEntityQuery<MetaDataComponent>();
        var transforms = entities.GetEntityQuery<TransformComponent>();
        chunk.Initialize(new PvsChunkLocation(map.Uid, Vector2i.Zero), meta, transforms);
        chunk.Children.Add(first); chunk.Children.Add(second);
        if (invalidDescendant) childTransform._children.Add(invalid);
        else chunk.Children.Add(invalid);

#if DEBUG
        Assert.Throws<DebugAssertException>(() => chunk.PopulateContents(meta, transforms));
#else
        Assert.That(chunk.PopulateContents(meta, transforms), Is.False);
#endif
        Assert.That(chunk.Dirty, Is.True);
        Assert.That(chunk.Contents, Is.Empty, "A failed population must not keep partial metadata references.");
        foreach (var name in new[] { "_childSets", "_nextChildSets", "_lowPriorityChildren", "_anchoredChildren" })
        {
            var list = (System.Collections.ICollection) typeof(PvsChunk)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chunk)!;
            Assert.That(list.Count, Is.Zero, name + " must not retain a partially traversed graph.");
        }

        childTransform._children.Remove(invalid); chunk.Children.Remove(invalid);
        Assert.That(chunk.PopulateContents(meta, transforms), Is.True);
        Assert.That(chunk.Contents.Select(entry => entry.Uid), Is.EquivalentTo(new[] { first, second, nested }));
        chunk.Wipe();
        Assert.That(chunk.Contents, Is.Empty);
        Assert.That(chunk.Children, Is.Empty);
        Assert.That(chunk.Root, Is.EqualTo(default(Entity<MetaDataComponent>)));
    }
}
