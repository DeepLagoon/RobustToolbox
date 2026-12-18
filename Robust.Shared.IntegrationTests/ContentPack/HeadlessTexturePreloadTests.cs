using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client.ResourceManagement;
using Robust.Shared;
using Robust.Shared.ContentPack;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Shared.ContentPack;

[TestFixture]
public sealed class HeadlessTexturePreloadTests : RobustIntegrationTest
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task DisabledPreloadingDefersRsiUntilRequested(bool preload, bool preloadRsis)
    {
        var options = new ClientIntegrationOptions { Pool = false, LoadTestAssembly = false };
        var client = StartClient(options);
        await client.WaitIdleAsync();
        await client.WaitPost(() =>
        {
            var cache = client.ResolveDependency<IResourceCache>();
            // debugRotation itself is used by the debug overlay during startup.
            // Mount a new, otherwise unreferenced copy to isolate bulk preloading
            // from legitimate on-demand loads performed by client systems.
            var resources = client.ResolveDependency<IResourceManagerInternal>();
            var name = "headless-preload-" + Guid.NewGuid().ToString("N");
            var fixture = Path.Combine(TestContext.CurrentContext.TestDirectory, name);
            var textureDirectory = Path.Combine(fixture, "Textures", name + ".rsi");
            Directory.CreateDirectory(textureDirectory);
            foreach (var file in resources.ContentFindFiles(new ResPath("/Textures/debugRotation.rsi")))
            {
                using var input = resources.ContentFileRead(file);
                using var output = File.Create(Path.Combine(textureDirectory, Path.GetFileName(file.ToString())));
                input.CopyTo(output);
            }
            resources.MountContentDirectory(fixture);
            var path = new ResPath("/Textures/" + name + ".rsi");
            Assert.That(cache.GetAllResources<RSIResource>().Any(pair => pair.Key == path), Is.False);
            client.CfgMan.SetCVar(CVars.ResTexturePreloadingEnabled, preload);
            client.CfgMan.SetCVar(CVars.ResRsiPreloadingEnabled, preloadRsis);
            ((IResourceCacheInternal)cache).PreloadTextures();
            Assert.That(cache.GetAllResources<RSIResource>().Any(pair => pair.Key == path), Is.EqualTo(preload && preloadRsis));
            var resource = cache.GetResource<RSIResource>(path);
            Assert.That(resource.RSI, Is.Not.Null);
            Assert.That(cache.GetResource<RSIResource>(path), Is.SameAs(resource));
        });
    }
}
