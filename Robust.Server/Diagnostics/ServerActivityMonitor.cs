using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Robust.Shared.Network;

namespace Robust.Server.Diagnostics;

/// <summary>One instance per server. No client RPC or packet format changes.</summary>
public sealed class ServerActivityMonitor : IDisposable
{
    private sealed class Sink(ActivityRecorder recorder) : NetManager.IInboundObserver
    {
        public long Begin(Guid user, Type type, int bytes) => recorder.Begin(user, type, bytes);
        public void End(long ticket, byte result) => recorder.End(ticket, result);
        public void Alert(Guid user, string reason) => recorder.Event(user, reason, 6);
    }

    private sealed record Settings(Dictionary<Guid, long> Users, ActivityRecorder? Created);
    private readonly NetManager _net;
    private readonly string _root;
    private Task<Settings>? _loading;
    private ActivityRecorder? _recorder;
    private Sink? _sink;
    private long _next;
    private bool _disposed;
    public IReadOnlyDictionary<Guid, long> Users { get; private set; } = new Dictionary<Guid, long>();

    public ServerActivityMonitor(IServerNetManager net, string root)
    {
        _net = (NetManager) net;
        _root = root;
        _loading = Task.Run(() => Read(root, true));
    }

    // Only UUIDs and expiry times cross into the game account. No Discord credential or destination.
    private static Settings Read(string root, bool create)
    {
        var path = Path.Combine(root, "control-observation.json");
        var info = new FileInfo(path);
        if (!info.Exists)
            return new(new(), null);
        if (info.LinkTarget != null || info.Length > 8192)
            throw new InvalidDataException("Invalid observation settings");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var users = JsonSerializer.Deserialize<Dictionary<Guid, long>>(file)
            ?? throw new InvalidDataException("Empty observation settings");
        if (users.Count > 32 || users.ContainsKey(Guid.Empty))
            throw new InvalidDataException("Invalid observation accounts");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var (uid, expiry) in users)
            if (expiry != 0 && expiry <= now)
                users.Remove(uid);
        return new(users, create && users.Count != 0 ? new ActivityRecorder(root) : null);
    }

    public void Update(int round)
    {
        if (_disposed)
            return;
        _recorder?.Tick();
        if (_recorder != null)
            _recorder.Round = round;

        var now = Environment.TickCount64;
        if (_loading == null && now >= _next)
        {
            var create = _recorder == null;
            _loading = Task.Run(() => Read(_root, create));
        }

        if (_loading is not { IsCompleted: true } task)
            return;
        _loading = null;
        _next = now + 2000;
        Settings settings;
        try
        {
            settings = task.GetAwaiter().GetResult();
        }
        catch
        {
            // Fail closed on an unreadable or damaged list. Do not monitor old targets indefinitely.
            _net.InboundObserver = null;
            Users = new Dictionary<Guid, long>();
            _recorder?.Configure(Users);
            _next = now + 15000;
            throw;
        }

        Users = settings.Users;
        if (settings.Created != null)
        {
            _recorder = settings.Created;
            _recorder.Round = round;
            _sink = new Sink(_recorder);
        }
        _recorder?.Configure(Users);
        _net.InboundObserver = Users.Count == 0 ? null : _sink;
    }

    public void Connection(Guid uid, bool connected) =>
        _recorder?.Event(uid, connected ? "connected" : "disconnected", connected ? (byte) 4 : (byte) 5);

    public void Status(Guid uid, string status) => _recorder?.Event(uid, status, 7);

    public void Dispose()
    {
        _disposed = true;
        if (_net.InboundObserver == _sink)
            _net.InboundObserver = null;
        _recorder?.Dispose();
        if (_loading != null)
            _ = _loading.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                    t.GetAwaiter().GetResult().Created?.Dispose();
                else
                    _ = t.Exception;
            }, TaskScheduler.Default);
    }
}
