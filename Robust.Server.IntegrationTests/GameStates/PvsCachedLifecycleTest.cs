using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsCachedLifecycleTest : RobustIntegrationTest
{
    [Test]
    public async Task CachedLifecycleFollowsDeferredStartupAndDeletion()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitRunTicks(1);
        await server.WaitPost(() =>
        {
            var entities = server.EntMan;
            var pvs = entities.System<PvsSystem>();
            var memory = (ResizableMemoryRegion<PvsMetadata>) typeof(PvsSystem)
                .GetField("_metadataMemory", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pvs)!;
            var uid = entities.CreateEntityUninitialized(null);
            var metadata = entities.GetComponent<MetaDataComponent>(uid);
            var index = metadata.PvsData;
            Assert.That(index, Is.Not.EqualTo(PvsIndex.Invalid));
            Assert.That(metadata.EntityLifeStage, Is.LessThan(EntityLifeStage.Initialized));
            Assert.That(memory.GetRef(index.Index).LifeStage, Is.EqualTo(metadata.EntityLifeStage));

            entities.InitializeEntity(uid);
            Assert.That(memory.GetRef(index.Index).LifeStage, Is.EqualTo(EntityLifeStage.Initialized));
            entities.StartEntity(uid);
            Assert.That(memory.GetRef(index.Index).LifeStage, Is.EqualTo(metadata.EntityLifeStage));
            entities.RunMapInit(uid, metadata);
            Assert.That(memory.GetRef(index.Index).LifeStage, Is.EqualTo(EntityLifeStage.MapInitialized));

            entities.DeleteEntity(uid);
            Assert.That(memory.GetRef(index.Index).LifeStage, Is.EqualTo(EntityLifeStage.Deleted));
            Assert.That(metadata.PvsData, Is.EqualTo(PvsIndex.Invalid));
        });
    }
}
