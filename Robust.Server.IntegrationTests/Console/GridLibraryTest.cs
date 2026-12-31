using Moq;
using NUnit.Framework;
using Robust.Server.Console.Commands;
using Robust.Shared.Console;
using Robust.Shared.ContentPack;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.Console;

[TestFixture]
public sealed class GridLibraryTest : RobustIntegrationTest
{
    private string _root = default!;
    private GridLibrary _main = default!;
    private GridLibrary _dev = default!;

    [SetUp]
    public void CreateLibrary()
    {
        _root = Directory.CreateTempSubdirectory("grids-").FullName;
        Directory.CreateDirectory(Path.Combine(_root, "main"));
        Directory.CreateDirectory(Path.Combine(_root, "dev"));
        _main = new GridLibrary(_root, "main");
        _dev = new GridLibrary(_root, "dev");
    }

    [TearDown]
    public void RemoveLibrary() => Directory.Delete(_root, true);

    private static void Put(GridLibrary library, string path, string value)
    {
        library.Save(path, writer =>
        {
            writer.Write(value);
            return true;
        });
    }

    private static string Read(GridLibrary library, string path)
    {
        using var reader = library.Open(path);
        return reader!.ReadToEnd();
    }

    [Test]
    public void RetainsFiveWholeRevisionsAndRejectsConcurrentWriters()
    {
        const string file = "Ships/Аврора 1.yml";
        Put(_main, file, "main");
        for (var n = 1; n <= 8; n++)
            Put(_dev, "/dev/" + file, n.ToString());

        Assert.That(Read(_main, "/" + file), Is.EqualTo("main"));
        Assert.That(Read(_dev, "/main/" + file), Is.EqualTo("main"));
        Assert.That(Read(_main, "/dev/" + file), Is.EqualTo("8"));
        using var previous = _main.Open("/dev/.history/4/" + file);
        _dev.Save(file, writer =>
        {
            writer.Write("9");
            writer.Flush();
            Assert.That(Read(_main, "/dev/" + file), Is.EqualTo("8"));
            Assert.Throws<IOException>(() => Put(_dev, file, "lost"));
            return true;
        });
        Assert.That(previous!.ReadToEnd(), Is.EqualTo("4"));
        Assert.That(Read(_main, "/dev/" + file), Is.EqualTo("9"));
        for (var i = 1; i < 5; i++)
            Assert.That(Read(_main, $"/dev/.history/{i}/" + file), Is.EqualTo((9 - i).ToString()));
        Assert.That(Directory.GetFiles(Path.Combine(_root, "dev", file), "*.yml"), Has.Length.EqualTo(5));

        Assert.Throws<InvalidOperationException>(() => _dev.Save(file, writer =>
        {
            writer.Write("partial");
            return false;
        }));
        Assert.Throws<IOException>(() => _dev.Save(file, _ => throw new IOException("disk full")));
        Assert.That(Read(_dev, file), Is.EqualTo("9"));
        Assert.That(Read(_main, "/dev/.history/4/" + file), Is.EqualTo("5"));
        Assert.That(File.Exists(Path.Combine(_root, "dev", file, ".pending")), Is.False);
    }

    [Test]
    public void PathsAreScopedAndHistoryIsReadOnly()
    {
        foreach (var name in new[] { "../x", "/dev/../x", "/main//test", "/main/.history/0/a",
                     "/main/.history/5/a", "/main/.history/01/a", "/main/", "a\\b", "C:/bad", "//dev/a", "a/.writer" })
        {
            Assert.Throws<InvalidOperationException>(() => _main.Open(name), name);
            Assert.Throws<InvalidOperationException>(() => Put(_main, name, "bad"), name);
        }
        foreach (var name in new[] { "/dev/foo", "dev/foo", "/main/.history/1/foo" })
            Assert.Throws<InvalidOperationException>(() => Put(_main, name, "bad"));

        Put(_main, "no-extension", "test");
        Assert.That(Read(_dev, "/main/no-extension"), Is.EqualTo("test"));
        Assert.That(_main.Open("/Maps/legacy.yml"), Is.Null);
        Assert.Throws<FileNotFoundException>(() => _main.Open("/dev/no-extension"));
        Assert.Throws<FileNotFoundException>(() => _main.Open("/main/.history/1/no-extension"));
        Assert.Throws<IOException>(() => new GridLibrary(Path.Combine(_root, "absent"), "dev").Open("missing"));
    }

    [Test]
    public void RejectsLinkedDirectoriesAndRevisions()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Creating symlinks requires an additional Windows privilege.");
        var main = Path.Combine(_root, "main");
        Directory.CreateSymbolicLink(Path.Combine(main, "alias"), Path.Combine(_root, "dev"));
        Assert.Throws<IOException>(() => _dev.Open("/main/alias/x"));
        Assert.Throws<IOException>(() => Put(_main, "alias/x", "bad"));
        Put(_main, "file", "first");
        var revision = Directory.GetFiles(Path.Combine(main, "file"), "*.yml").Single();
        File.CreateSymbolicLink(Path.Combine(main, "file", ".grid-0000000000000000002.yml"), revision);
        Assert.Throws<IOException>(() => _dev.Open("/main/file"));
    }

    [Test]
    public async Task DisabledLibraryKeepsUserData()
    {
        var server = StartServer(new() { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            var maps = server.System<SharedMapSystem>();
            maps.CreateMap(out var map, runMapInit: false);
            var grid = maps.CreateGridEntity(map);
            var console = server.ResolveDependency<IConsoleHost>();
            console.AvailableCommands["savegrid"].Execute(console.LocalShell, "",
                [server.EntMan.GetNetEntity(grid.Owner).ToString(), "legacy.yml"]);
            Assert.That(server.ResolveDependency<IResourceManager>().UserData.Exists(new ResPath("/legacy.yml")), Is.True);
            console.AvailableCommands["loadgrid"].Execute(console.LocalShell, "", [map.ToString(), "legacy.yml"]);
            Assert.That(maps.GetAllGrids(map).Count(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task BothServersShareGridCommandsButNotAutomaticLoads()
    {
        ServerIntegrationInstance Start(string slot) => StartServer(new()
        {
            Pool = false,
            CVarOverrides = { ["grid_library.root"] = _root, ["grid_library.slot"] = slot }
        });
        var main = Start("main");
        var dev = Start("dev");
        await main.WaitIdleAsync();
        await dev.WaitIdleAsync();

        const string path = "Ships/Aurora.yml";
        static (SaveGridCommand Save, LoadGridCommand Load, IConsoleShell Shell) Commands(
            ServerIntegrationInstance server)
        {
            var console = server.ResolveDependency<IConsoleHost>();
            var save = (SaveGridCommand) console.AvailableCommands["savegrid"];
            var load = (LoadGridCommand) console.AvailableCommands["loadgrid"];
            return (save, load, console.LocalShell);
        }

        static void Save(ServerIntegrationInstance server, string name)
        {
            var (save, _, shell) = Commands(server);
            var maps = server.System<SharedMapSystem>();
            maps.CreateMap(out var map, runMapInit: false);
            var grid = maps.CreateGridEntity(map);
            server.System<MetaDataSystem>().SetEntityName(grid.Owner, name);
            save.Execute(shell, "", [server.EntMan.GetNetEntity(grid.Owner).ToString(), path]);
        }

        static void Load(ServerIntegrationInstance server, string file, string expected)
        {
            var (_, load, shell) = Commands(server);
            var maps = server.System<SharedMapSystem>();
            maps.CreateMap(out var map, runMapInit: false);
            load.Execute(shell, "", [map.ToString(), file, "7", "12", "90", "true"]);
            var grid = maps.GetAllGrids(map).Single();
            Assert.That(server.EntMan.GetComponent<MetaDataComponent>(grid.Owner).EntityName, Is.EqualTo(expected));
            Assert.That(server.EntMan.GetComponent<TransformComponent>(grid.Owner).LocalPosition,
                Is.EqualTo(new System.Numerics.Vector2(7, 12)));
        }

        await main.WaitAssertion(() => Save(main, "main-ship"));
        await dev.WaitAssertion(() =>
        {
            Save(dev, "first");
            Save(dev, "second");
            Load(dev, "/main/" + path, "main-ship");
            Load(dev, path, "second");
        });
        await main.WaitAssertion(() =>
        {
            var (save, load, shell) = Commands(main);
            Assert.That(Read(_main, "/dev/" + path).Replace("\r\n", "\n"),
                Does.StartWith("meta:\n  format: 7\n  category: Grid\n"));
            Load(main, "/dev/" + path, "second");
            Load(main, "/dev/.history/1/" + path, "first");
            Load(main, path, "main-ship");
            var user = main.ResolveDependency<IResourceManager>().UserData;
            Assert.That(user.Exists(new ResPath("/" + path)), Is.False);
            var loader = main.System<MapLoaderSystem>();
            var maps = main.System<SharedMapSystem>();
            maps.CreateMap(out var map, runMapInit: false);
            var legacy = maps.CreateGridEntity(map);
            main.System<MetaDataSystem>().SetEntityName(legacy.Owner, "legacy");
            var denied = new Mock<IConsoleShell>();
            save.Execute(denied.Object, "", [main.EntMan.GetNetEntity(legacy.Owner).ToString(), "/dev/" + path]);
            denied.Verify(s => s.WriteError(It.IsAny<string>()), Times.Once);
            Load(main, "/dev/" + path, "second");
            var missing = new Mock<IConsoleShell>();
            load.Execute(missing.Object, "", ["9999", "/dev/missing.yml"]);
            missing.Verify(s => s.WriteError(It.IsAny<string>()), Times.Once);
            Assert.That(maps.MapExists(new MapId(9999)), Is.False);
            Assert.That(loader.TrySaveGrid(legacy.Owner, new ResPath("/old.yml")), Is.True);
            Assert.That(loader.TrySaveGrid(legacy.Owner, new ResPath("/" + path)), Is.True);
            Load(main, "old.yml", "legacy");
            Load(main, path, "main-ship");
            Assert.That(loader.TryLoadGrid(map, new ResPath("/" + path), out var automatic), Is.True);
            Assert.That(main.EntMan.GetComponent<MetaDataComponent>(automatic!.Value.Owner).EntityName, Is.EqualTo("legacy"));

            string[] Options(IConsoleCommand command, string input) =>
                command.GetCompletion(shell, ["1", input]).Options.Select(o => o.Value).ToArray();
            Assert.That(Options(load, "/"), Does.Contain("/dev/").And.Contain("/main/").And.Contain("/old.yml"));
            Assert.That(Options(load, "/dev/"), Does.Contain("/dev/.history/").And.Contain("/dev/Ships/"));
            Assert.That(Options(load, "/dev/.history/"), Has.Length.EqualTo(4));
            Assert.That(Options(load, "/dev/.history/1/Ships/"), Does.Contain("/dev/.history/1/" + path));
            Assert.That(Options(load, "/dev/.history/2/Ships/"), Is.Empty);
            Assert.That(Options(save, "/dev/"), Is.Empty);
            Assert.That(Options(save, "/"), Does.Contain("/main/").And.Not.Contain("/dev/"));
        });
    }
}
