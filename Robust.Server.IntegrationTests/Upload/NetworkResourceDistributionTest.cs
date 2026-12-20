using System.Buffers.Binary;
using System.Text;
using Moq;
using NUnit.Framework;
using Robust.Server.Console;
using Robust.Server.Player;
using Robust.Server.Upload;
using Robust.Shared.Asynchronous;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.IoC;
using Robust.Shared.Localization;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Transfer;
using Robust.Shared.Player;
using Robust.Shared.Replays;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Upload;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.Upload;

[TestFixture]
public sealed class NetworkResourceDistributionTest
{
    private static readonly byte[] Grid = "meta: {format: 7, category: Grid}\ngrids: [1]\nentities: []"u8.ToArray();
    private static readonly byte[] Asset = "- type: entity\n  id: CustomItem"u8.ToArray();
    private static readonly ResPath Path = new("fleet/shuttle.yml");
    private readonly List<MemoryStream> _sent = new();
    private readonly List<byte[]> _recorded = new();
    private readonly List<byte[]> _audited = new();
    private readonly List<byte[]> _stationAudit = new();
    private readonly INetChannel _channel = Mock.Of<INetChannel>();
    private NetworkResourceManager _manager = default!;
    private Mock<IReplayRecordingManager> _replay = default!;
    private MemoryContentRoot _root = default!;
    private Action<TransferReceivedEvent> _receive = default!;

    [SetUp]
    public void SetUp()
    {
        _sent.Clear();
        _recorded.Clear();
        _audited.Clear();
        _stationAudit.Clear();
        var deps = new DependencyCollection();
        var transfers = new Mock<ITransferManager>();
        transfers.Setup(x => x.RegisterTransferMessage(SharedNetworkResourceManager.TransferKeyNetworkUpload,
                It.IsAny<Action<TransferReceivedEvent>>(), NetMessageAccept.Both))
            .Callback<string, Action<TransferReceivedEvent>, NetMessageAccept>((_, handler, _) => _receive = handler);
        transfers.Setup(x => x.StartTransfer(_channel, It.IsAny<TransferStartInfo>()))
            .Returns(() => { var stream = new MemoryStream(); _sent.Add(stream); return stream; });
        var net = new Mock<IServerNetManager>();
        net.SetupGet(n => n.Channels).Returns([_channel]);
        var players = new Mock<IPlayerManager>();
        ICommonSession session = Mock.Of<ICommonSession>(s => s.Channel == _channel);
        players.Setup(p => p.TryGetSessionByChannel(_channel, out session!)).Returns(true);
        var tasks = new Mock<ITaskManager>();
        tasks.Setup(t => t.RunOnMainThread(It.IsAny<Action>())).Callback<Action>(a => a());
        var resources = new Mock<IResourceManager>();
        resources.Setup(r => r.AddRoot(new ResPath("/Uploaded"), It.IsAny<IContentRoot>()))
            .Callback<ResPath, IContentRoot>((_, root) => _root = (MemoryContentRoot)root);
        _replay = new Mock<IReplayRecordingManager>();
        _replay.Setup(r => r.RecordReplayMessage(It.IsAny<object>())).Callback<object>(x =>
            _recorded.Add(((SharedNetworkResourceManager.ReplayResourceUploadMsg)x).Data));
        deps.RegisterInstance<IReplayRecordingManager>(_replay.Object);
        deps.RegisterInstance<ITransferManager>(transfers.Object);
        deps.RegisterInstance<INetManager>(net.Object);
        deps.RegisterInstance<IServerNetManager>(net.Object);
        deps.RegisterInstance<IPlayerManager>(players.Object);
        deps.RegisterInstance<ITaskManager>(tasks.Object);
        deps.RegisterInstance<IResourceManager>(resources.Object);
        deps.RegisterInstance<IConGroupController>(Mock.Of<IConGroupController>(c => c.CanCommand(session, "uploadfile")));
        deps.RegisterInstance<IConfigurationManager>(Mock.Of<IConfigurationManager>());
        deps.RegisterInstance<ILocalizationManager>(Mock.Of<ILocalizationManager>());
        deps.Register<ILogManager, LogManager>();
        deps.Register<NetworkResourceManager>();
        deps.BuildGraph();
        _manager = deps.Resolve<NetworkResourceManager>();
        _manager.Initialize();
        _manager.ResourcesUploaded += ev => _audited.AddRange(ev.Files.Select(f => f.Data));
#pragma warning disable CS0618 // Station still subscribes to this per-file event.
        _manager.OnResourceUploaded += (_, message) => _stationAudit.Add(message.Data);
#pragma warning restore CS0618
    }

    [TearDown]
    public void TearDown() => _manager?.Dispose();

    private async Task Upload(params (ResPath Path, byte[] Data)[] files)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Complete(NetworkResourcesUploadedEvent _) => done.TrySetResult();
        _manager.ResourcesUploaded += Complete;
        using var stream = new MemoryStream();
        await SharedNetworkResourceManager.WriteFileStream(stream, files);
        stream.Position = 0;
        _receive(new TransferReceivedEvent(SharedNetworkResourceManager.TransferKeyNetworkUpload, _channel, stream));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _manager.ResourcesUploaded -= Complete;
        Assert.That(_stationAudit, Is.EqualTo(_audited));
    }

    private byte[][] Snapshot()
    {
        var entries = new List<object>();
        _replay.Raise(r => r.RecordingStarted += null, new MappingDataNode(), entries);
        return entries.Cast<SharedNetworkResourceManager.ReplayResourceUploadMsg>().Select(m => m.Data).ToArray();
    }

    private async Task AssertTransfer(int ack, params (ResPath, byte[])[] files)
    {
        using var expected = new MemoryStream();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, ack);
        expected.Write(header);
        await SharedNetworkResourceManager.WriteFileStream(expected, files);
        Assert.That(_sent, Has.Count.EqualTo(1));
        Assert.That(_sent.Single().ToArray(), Is.EqualTo(expected.ToArray()));
        _sent.Clear();
    }

    [Test]
    public async Task MapsOnlyDoNotStartTransfersOrRequireAnInitialAck()
    {
        await Upload((Path, Grid));
        Assert.That(_manager.FileExists(Path), Is.True);
        Assert.That(_root.GetAllFiles().Single().Item2, Is.EqualTo(Grid));
        Assert.That(_audited.Single(), Is.EqualTo(Grid));
        Assert.That(_manager.SendToNewUser(_channel), Is.False);
        Assert.That(_sent, Is.Empty);
        Assert.That(_recorded, Is.Empty);
        Assert.That(Snapshot(), Is.Empty);
    }

    [Test]
    public async Task MixedFolderSharesOnlyPublicFilesWithOnlineAndJoiningPlayersAndReplays()
    {
        var yaml = new ResPath("fleet/prototypes.yml");
        var sound = new ResPath("audio/jingle.ogg");
        var ogg = "OggS"u8.ToArray();
        await Upload((Path, Grid), (yaml, Asset), (sound, ogg));
        Assert.That(_audited, Has.Count.EqualTo(3));
        Assert.That(_root.GetAllFiles().Count(), Is.EqualTo(3));
        await AssertTransfer(0, (yaml, Asset), (sound, ogg));
        Assert.That(_manager.SendToNewUser(_channel), Is.True);
        await AssertTransfer(NetworkResourceManager.AckInitial, (yaml, Asset), (sound, ogg));
        Assert.That(_recorded, Is.EqualTo(new[] { Asset, ogg }));
        Assert.That(Snapshot(), Is.EqualTo(new[] { Asset, ogg }));
    }

    [Test]
    public async Task ReplacingSamePathInBothDirectionsUsesTheCurrentBytes()
    {
        await Upload((Path, Asset));
        await AssertTransfer(0, (Path, Asset));
        await Upload((Path, Grid));
        Assert.That(_manager.SendToNewUser(_channel), Is.False);
        Assert.That(Snapshot(), Is.Empty);
        Assert.That(_sent, Is.Empty);
        await Upload((Path, Asset));
        await AssertTransfer(0, (Path, Asset));
        Assert.That(_manager.SendToNewUser(_channel), Is.True);
        await AssertTransfer(NetworkResourceManager.AckInitial, (Path, Asset));
        Assert.That(_recorded, Is.EqualTo(new[] { Asset, Asset }));
        Assert.That(Snapshot().Single(), Is.EqualTo(Asset));
    }

    [TestCase("map.YAML", "\uFEFF# comment\r\n---\r\nmeta:\r\n  category: 'Map'\r\n  format: 7\r\nmaps: [1]", true)]
    [TestCase("old.yml", "meta: {format: 6, postmapinit: false}\ntilemap: {}\nentities: [{proto: '', entities: [{components: [{type: MapGrid}]}]}]", true)]
    [TestCase("old.yml", "meta: {format: 6}\ntilemap: {}\nentities: [{proto: '', entities: [{components: [{type: Map}]}]}]", true)]
    [TestCase("entity.yml", "meta: {format: 6}\ntilemap: {}\nentities: [{proto: Actor}]", false)]
    [TestCase("entity.yml", "meta: {format: 6}\ntilemap: {}\nentities: [{type: MapGrid}]", false)]
    [TestCase("v6", "entities: [{components: [{type: MapGrid}]}]\ntilemap: {}\nmeta: {format: 6}", true)]
    [TestCase("renamed.txt", "# exported grid\nmeta: {format: 7, category: Grid}\ngrids: [1]", true)]
    [TestCase("numeric.yml", "meta: {format: 7, category: 2}\ngrids: [1]", true)]
    [TestCase("numeric.yml", "meta: {format: 7, category: 3}\nmaps: [1]", true)]
    [TestCase("unknown.yml", "meta: {format: 7, category: 0}\nmaps: [1]", true)]
    [TestCase("unknown.yml", "meta: {format: 7, category: custom}\ngrids: [1]", true)]
    [TestCase("escaped.yml", "\"m\\u0065ta\": {format: 7, category: Map}\nmaps: [1]", true)]
    [TestCase("multi.yml", "meta: {format: 7, category: Unknown}\nmaps: []\ngrids: [1, 2]", true)]
    [TestCase("save.yml", "meta: {format: 7, category: Save}\nmaps: [1]", false)]
    [TestCase("bad.yml", "meta: {format: 7}\ngrids: [", false)]
    [TestCase("empty.yml", "", false)]
    [TestCase("entity.yml", "meta: {format: 7, category: Entity}\nentities: []", false)]
    [TestCase("custom.yml", "category: Grid\nother: {meta: {format: 7, category: Map}}", false)]
    [TestCase("invalid.yml", "meta: [broken", false)]
    [TestCase("a.yml", "- type: entity\n  id: MapGrid", false)]
    public async Task ClassifiesByMapMetadata(string file, string yaml, bool serverOnly)
    {
        var bytes = Encoding.UTF8.GetBytes(yaml);
        await Upload((new ResPath(file), bytes));
        Assert.That(_audited.Single(), Is.EqualTo(bytes));
        Assert.That(_sent.Count, Is.EqualTo(serverOnly ? 0 : 1));
        Assert.That(_manager.SendToNewUser(_channel), Is.EqualTo(!serverOnly));
        Assert.That(Snapshot().Length, Is.EqualTo(serverOnly ? 0 : 1));
    }
}
