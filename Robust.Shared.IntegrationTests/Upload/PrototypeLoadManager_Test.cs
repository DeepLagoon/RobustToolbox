using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Localization;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.Upload;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Shared.Upload;

[TestFixture]
internal sealed class PrototypeLoadManager_Test : OurRobustUnitTest
{
    protected override Type[] ExtraComponents => [typeof(UploadTestTargetComponent)];

    private const string FirstId = "first";
    private const string SecondId = "second";
    private const string UploadTestIdA = "UploadTestA";
    private const string UploadTestIdB = "UploadTestB";

    private IComponentFactory _facts = default!;
    private IPrototypeManager _prototype = default!;
    private TestPrototypeLoadManager _prototypeLoad = default!;

    [OneTimeSetUp]
    public void Setup()
    {
        IoCManager.Resolve<ISerializationManager>().Initialize();
        IoCManager.Resolve<ILocalizationManager>().Initialize();
        _prototype = IoCManager.Resolve<IPrototypeManager>();
        // Upload failures no longer perform a global reset that implicitly registers other kinds.
        _prototype.RegisterKind(typeof(PrototypeUploadTestPrototype), typeof(EntityPrototype), typeof(EntityCategoryPrototype));

        _facts = IoCManager.Resolve<IComponentFactory>();

        _prototypeLoad = new TestPrototypeLoadManager();
        IoCManager.InjectDependencies(_prototypeLoad);
        _prototypeLoad.Initialize();
    }

    [Test]
    public void TestBadPrototypeUploadIsDropped()
    {
        const string badFirstPrototype = @"- type: prototypeUploadTest
  id: first
  number: not an integer";

        const string firstPrototype = @"- type: prototypeUploadTest
  id: first
  number: 5";

        const string badSecondPrototype = @"- type: prototypeUploadTest
  id: second
  number: not an integer";

        const string partiallyBadPrototype = @"- type: prototypeUploadTest
  id: first
  number: 10
- type: prototypeUploadTest
  id: second
  number: not an integer";

        const string invalidPathPrototype = @"- type: prototypeUploadTest
  id: second
  path: Textures/not-a-real-upload-test-file.png";

        const string secondPrototype = @"- type: prototypeUploadTest
  id: second";

        Assert.That(_prototypeLoad.TryLoad(badFirstPrototype), Is.False);
        Assert.That(_prototypeLoad.LoadedPrototypes, Is.Empty);
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.False);

        Assert.That(_prototypeLoad.TryLoad(firstPrototype), Is.True);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.Index<PrototypeUploadTestPrototype>(FirstId).Number, Is.EqualTo(5));

        var accepted = _prototype.Index<PrototypeUploadTestPrototype>(FirstId);
        var reloads = 0;
        void OnReload(PrototypesReloadedEventArgs args) => reloads++;
        _prototype.PrototypesReloaded += OnReload;

        Assert.That(_prototypeLoad.TryLoad(badFirstPrototype), Is.False);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.Index<PrototypeUploadTestPrototype>(FirstId).Number, Is.EqualTo(5));

        Assert.That(_prototypeLoad.TryLoad(badSecondPrototype), Is.False);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(SecondId), Is.False);

        Assert.That(_prototypeLoad.TryLoad(partiallyBadPrototype), Is.False);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.Index<PrototypeUploadTestPrototype>(FirstId).Number, Is.EqualTo(5));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(SecondId), Is.False);

        Assert.That(_prototypeLoad.TryLoad(invalidPathPrototype, out var error), Is.False);
        Assert.That(error, Does.Contain("not-a-real-upload-test-file.png"));
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(SecondId), Is.False);

        Assert.That(_prototypeLoad.TryLoad(firstPrototype + "\n- type: unknownUploadKind\n  id: bad"), Is.False);
        Assert.That(_prototypeLoad.TryLoad(firstPrototype + "\n---\n- type: ["), Is.False);
        _prototype.PrototypesReloaded -= OnReload;
        Assert.That(reloads, Is.Zero);
        Assert.That(_prototype.Index<PrototypeUploadTestPrototype>(FirstId), Is.SameAs(accepted));

        Assert.That(_prototypeLoad.TryLoad(secondPrototype), Is.True);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(2));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(SecondId), Is.True);
        Assert.That(_prototypeLoad.TryLoad(firstPrototype.Replace("number: 5", "number: 8")), Is.True);
        Assert.That(_prototype.Index<PrototypeUploadTestPrototype>(FirstId).Number, Is.EqualTo(8));
    }

    [Test]
    public void TestUploadWithCrossReferencingPrototypes()
    {
        const string upload = @$"
- type: entity
  id: {UploadTestIdA}
  components:
  - type: UploadTestTarget
    target: {UploadTestIdB}
- type: entity
  id: {UploadTestIdB}
  components:
  - type: UploadTestTarget
    target: {UploadTestIdA}
";

        Assert.That(_prototypeLoad.TryLoad(upload, out var error), Is.True, error);
        Assert.That(_prototype.HasIndex<EntityPrototype>(UploadTestIdA), Is.True);
        Assert.That(_prototype.HasIndex<EntityPrototype>(UploadTestIdB), Is.True);

        var a = _prototype.Index<EntityPrototype>(UploadTestIdA);
        var b = _prototype.Index<EntityPrototype>(UploadTestIdB);
        Assert.That(a.Components.TryGetComponent(_facts, out UploadTestTargetComponent? compA), Is.True);
        Assert.That(b.Components.TryGetComponent(_facts, out UploadTestTargetComponent? compB), Is.True);
        Assert.That(compA!.Target, Is.EqualTo(new EntProtoId(UploadTestIdB)));
        Assert.That(compB!.Target, Is.EqualTo(new EntProtoId(UploadTestIdA)));

        const string child = "UploadTestChild";
        Assert.That(_prototypeLoad.TryLoad($"- type: entity\n  id: {child}\n  parent: {UploadTestIdA}"), Is.True);
        var originalChild = _prototype.Index<EntityPrototype>(child);
        var badBatch = $"""
            - type: entity
              id: {UploadTestIdA}
              name: rejected
            - type: prototypeUploadTest
              id: missingPath
              path: /Uploaded/does-not-exist.ogg
            """;
        Assert.That(_prototypeLoad.TryLoad(badBatch, out var reason), Is.False);
        Assert.That(reason, Does.Contain("does-not-exist.ogg"));
        Assert.That(_prototype.Index<EntityPrototype>(UploadTestIdA), Is.SameAs(a));
        Assert.That(_prototype.Index<EntityPrototype>(child), Is.SameAs(originalChild));
        Assert.That(_prototypeLoad.TryLoad($"- type: entity\n  id: {UploadTestIdA}\n  parent: {child}"), Is.False);
        Assert.That(_prototypeLoad.TryLoad(upload), Is.True);
        Assert.That(_prototype.Index<EntityPrototype>(child), Is.Not.SameAs(originalChild));
    }

    private sealed class TestPrototypeLoadManager : SharedPrototypeLoadManager
    {
        public bool TryLoad(string prototype) => TryLoadPrototypeData(prototype);
        public bool TryLoad(string prototype, out string error) => TryLoadPrototypeData(prototype, out error);

        public override void SendGamePrototype(string prototype)
        {
            TryLoadPrototypeData(prototype);
        }
    }
}

[Prototype]
internal sealed partial class PrototypeUploadTestPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField]
    public int Number { get; private set; }

    [DataField]
    public ResPath? Path { get; private set; }
}

internal sealed partial class UploadTestTargetComponent : Component
{
    [DataField]
    public EntProtoId Target;
}
