using System.IO;
using NUnit.Framework;
using Robust.Shared.IoC;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.UnitTesting.Shared.Serialization;

namespace Robust.Shared.IntegrationTests.Serialization;

[TestFixture]
public sealed class LegacyFixtureShapeTests : OurSerializationTest
{
    [Flags, FlagsFor(typeof(CollisionMask)), FlagsFor(typeof(CollisionLayer))]
    private enum TestCollisionFlags
    {
        None = 0,
        One = 1,
        Two = 2,
        Four = 4,
        Eight = 8,
    }

    private static MappingDataNode Shape(string type) => (MappingDataNode)DataNodeParser.ParseYamlStream(new StringReader(type switch
    {
        "PolygonShape" => "vertices: [\"-0.45,-0.45\", \"0.45,-0.45\", \"0.45,0.45\", \"-0.45,0.45\"]\nradius: 0.01",
        "PhysShapeCircle" => "radius: 0.35\nposition: 0.25,-0.75",
        "PhysShapeAabb" => "bounds: -0.5,-0.25,0.75,1.25",
        "EdgeShape" => "vertex1: -1,0\nvertex2: 1,0\nvertex0: -2,-1\nvertex3: 2,1\noneSided: true\nradius: 0.02",
        "ChainShape" => "vertices: [\"-1,0\", \"0,1\", \"1,0\"]\nprevVertex: -2,-1\nnextVertex: 2,-1\nradius: 0.03",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    })).Single().Root;

    [TestCase("PolygonShape")]
    [TestCase("PhysShapeCircle")]
    [TestCase("PhysShapeAabb")]
    [TestCase("EdgeShape")]
    [TestCase("ChainShape")]
    public void MissingTagRetainsTheSavedShapeAndFixtureParameters(string type)
    {
        var shape = Shape(type);
        var data = new MappingDataNode
        {
            { "shape", shape }, { "density", new ValueDataNode("190") },
            { "friction", new ValueDataNode("0.4") }, { "restitution", new ValueDataNode("0.2") },
            { "hard", new ValueDataNode("false") },
        };
        var before = data.ToString();
        var typed = data.Copy();
        typed.Get<MappingDataNode>("shape").Tag = "!type:" + type;
        var expected = Serialization.Read<Fixture>(typed, notNullableOverride: true);
        var serializer = new FixtureSerializer();
        Assert.That(serializer.Validate(Serialization, new MappingDataNode { { "fix1", data } },
            IoCManager.Instance!).Valid, Is.True);
        var result = serializer.Read(Serialization, new MappingDataNode { { "fix1", data } },
            IoCManager.Instance!, SerializationHookContext.DontSkipHooks)["fix1"];

        var expectedData = Serialization.WriteValue(expected, alwaysWrite: true, notNullableOverride: true);
        var actualData = Serialization.WriteValue(result, alwaysWrite: true, notNullableOverride: true);
        Assert.That(actualData, Is.EqualTo(expectedData), "Only the missing type tag may be recovered");
        Assert.That(data.ToString(), Is.EqualTo(before), "Reading a save must not mutate shared input nodes");
        Assert.That(shape.Tag, Is.Null);

        var saved = (MappingDataNode)serializer.Write(Serialization, new() { ["fix1"] = result },
            IoCManager.Instance!, alwaysWrite: true);
        Assert.That(saved.Get<MappingDataNode>("fix1").Get<MappingDataNode>("shape").Tag, Does.StartWith("!type:"));
        var reloaded = serializer.Read(Serialization, saved, IoCManager.Instance!,
            SerializationHookContext.DontSkipHooks)["fix1"];
        Assert.That(Serialization.WriteValue(reloaded, alwaysWrite: true, notNullableOverride: true), Is.EqualTo(actualData));
    }

    [TestCase("radius: 0.35")]
    [TestCase("vertices: [\"0,0\", \"1,0\", \"0,1\"]")]
    [TestCase("radius: 0.35\nposition: 0,0\nvertices: [\"0,0\", \"1,0\", \"0,1\"]")]
    [TestCase("bounds: -1,-1,1,1\nposition: 0,0")]
    public void AmbiguousUntaggedShapesAreRejectedRatherThanReplaced(string yaml)
    {
        var shape = (MappingDataNode)DataNodeParser.ParseYamlStream(new StringReader(yaml)).Single().Root;
        var serializer = new FixtureSerializer();
        var before = shape.ToString();
        Assert.That(serializer.Validate(Serialization,
            new MappingDataNode { { "ambiguous", new MappingDataNode { { "shape", shape } } } },
            IoCManager.Instance!).Valid, Is.False);
        var error = Assert.Throws<InvalidDataException>(() => serializer.Read(Serialization,
            new MappingDataNode { { "ambiguous", new MappingDataNode { { "shape", shape } } } },
            IoCManager.Instance!, SerializationHookContext.DontSkipHooks));
        Assert.That(error!.Message, Does.Contain("ambiguous"));
        Assert.That(shape.ToString(), Is.EqualTo(before));
    }

    [Test]
    public void ExplicitTagsAreNeverReinterpreted()
    {
        var shape = Shape("PhysShapeCircle");
        shape.Tag = "!type:PhysShapeCircle";
        var source = new MappingDataNode { { "fix1", new MappingDataNode { { "shape", shape } } } };
        var before = source.ToString();
        var result = new FixtureSerializer().Read(Serialization, source, IoCManager.Instance!,
            SerializationHookContext.DontSkipHooks);
        Assert.That(result["fix1"].Shape, Is.TypeOf<Robust.Shared.Physics.Collision.Shapes.PhysShapeCircle>());
        Assert.That(source.ToString(), Is.EqualTo(before));
    }
}
