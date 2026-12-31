using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Robust.Shared.Configuration;
using Robust.Shared.Console;
using Robust.Shared.ContentPack;
using Robust.Shared.IoC;
using Robust.Shared.Log;

namespace Robust.Server.Console.Commands;

/// <summary>
/// Only manual grid commands use this library. Each logical name is a directory
/// of immutable YAML revisions. A single rename publishes the next revision.
/// Control provisions the slot directories and imports the same on-disk format.
/// </summary>
[CVarDefs]
internal sealed class GridLibrary(string root, string local)
{
    public static readonly CVarDef<string> Root = CVarDef.Create("grid_library.root", "", CVar.SERVERONLY | CVar.CONFIDENTIAL);
    public static readonly CVarDef<string> Slot = CVarDef.Create("grid_library.slot", "", CVar.SERVERONLY);
    internal const int Retained = 5;
    private const string History = ".history";
    private const string Pattern = ".grid-*.yml";

    // Console commands are constructed once, after command-line overrides are applied.
    // A runtime cvar edit must not change either the directory or the writer's slot.
    internal static GridLibrary? FromConfiguration()
    {
        var config = IoCManager.Resolve<IConfigurationManager>();
        var path = config.GetCVar(Root);
        var slot = config.GetCVar(Slot);
        // Partial configuration must never silently redirect saves to UserData.
        return path == "" && slot == "" ? null : new GridLibrary(path, slot);
    }

    private readonly record struct Address(string Slot, string[] Parts, int Version, bool Explicit);

    private static bool SlotName(string value) => value is "main" or "dev";

    private static bool ValidPart(string value) =>
        value.Length > 0 && value[0] != '.' && value[^1] is not ('.' or ' ') &&
        !value.Any(char.IsControl) && value.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) < 0;

    private Address Parse(string path, bool write, bool directory = false)
    {
        if (!SlotName(local) || !Path.IsPathFullyQualified(root))
            throw new InvalidOperationException("Grid library configuration is incomplete.");

        var parts = (path.StartsWith('/') ? path[1..] : path).Split('/');
        if (directory && parts[^1].Length == 0)
            parts = parts[..^1];

        var scoped = parts.Length != 0 && SlotName(parts[0]);
        var slot = scoped ? parts[0] : local;
        if (scoped)
            parts = parts[1..];

        if (write && slot != local)
            throw new InvalidOperationException($"Only /{local}/ is writable on this server.");

        var version = 0;
        if (scoped && parts.Length > 0 && parts[0] == History)
        {
            if (write)
                throw new InvalidOperationException("Grid history is read-only.");
            if (parts.Length < 2 || parts[1].Length != 1 || parts[1][0] is < '1' or > '4')
                throw new InvalidOperationException("Use a grid history number from 1 to 4.");
            version = parts[1][0] - '0';
            parts = parts[2..];
        }

        if ((!directory && parts.Length == 0) || parts.Any(part => !ValidPart(part)))
            throw new InvalidOperationException("Invalid grid path. Use plain names separated by /.");

        return new Address(slot, parts, version, scoped);
    }

    private static bool DirectoryPresent(string path)
    {
        try
        {
            var flags = File.GetAttributes(path);
            if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Unexpected entry in grid library.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private string? Resolve(Address address, bool create)
    {
        var dir = Path.Combine(root, address.Slot);
        if (!DirectoryPresent(root) || !DirectoryPresent(dir))
            throw new IOException("Grid library is offline.");

        foreach (var part in address.Parts)
        {
            dir = Path.Combine(dir, part);
            if (DirectoryPresent(dir))
                continue;
            if (!create)
                return null;
            Directory.CreateDirectory(dir);
            if (!DirectoryPresent(dir))
                throw new IOException("Cannot create grid folder.");
        }
        return dir;
    }

    private static IEnumerable<long> Revisions(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir, Pattern))
        {
            var name = Path.GetFileName(file);
            if (name.Length == 29 && name.StartsWith(".grid-", StringComparison.Ordinal) &&
                name.EndsWith(".yml", StringComparison.Ordinal) &&
                long.TryParse(name.AsSpan(6, 19), NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
                n > 0)
                yield return n;
        }
    }

    private static string Revision(string dir, long n) =>
        Path.Combine(dir, ".grid-" + n.ToString("D19", CultureInfo.InvariantCulture) + ".yml");

    private static void RejectLink(string file)
    {
        if (new FileInfo(file).LinkTarget != null)
            throw new IOException("Links are not supported in the grid library.");
    }

    internal string Save(string path, Func<TextWriter, bool> serialize)
    {
        var address = Parse(path, true);
        var dir = Resolve(address, true)!;
        // Hold the same lock as the offline importer until pruning is complete.
        var lockFile = Path.Combine(dir, ".writer");
        RejectLink(lockFile);
        using var lease = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var old = Revisions(dir).OrderDescending().ToArray();
        var next = checked(old.FirstOrDefault() + 1);
        var temp = Path.Combine(dir, ".pending");
        File.Delete(temp); // Incomplete write left by an interrupted process.
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
                {
                    if (!serialize(writer))
                        throw new InvalidOperationException("Grid serialization failed.");
                }
                if (stream.Length == 0)
                    throw new InvalidOperationException("Grid serialization produced no data.");
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, Revision(dir, next));
        }
        finally
        {
            File.Delete(temp);
        }

        foreach (var expired in old.Skip(Retained - 1))
        {
            try
            {
                File.Delete(Revision(dir, expired));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Already published. Hidden older revisions will be retried on the next save.
                Logger.WarningS("grid.library", "Failed to trim an old revision: {0}", e.Message);
            }
        }

        return $"/{local}/{string.Join('/', address.Parts)}";
    }

    /// <summary>Null only permits the legacy loader for an unqualified local miss.</summary>
    internal TextReader? Open(string path)
    {
        var address = Parse(path, false);
        var dir = Resolve(address, false);
        if (dir != null)
        {
            var version = Revisions(dir).OrderDescending().ElementAtOrDefault(address.Version);
            if (version != 0)
            {
                var file = Revision(dir, version);
                RejectLink(file);
                return new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete));
            }
        }

        if (address.Explicit)
            throw new FileNotFoundException("No such grid revision.");
        return null;
    }

    private static CompletionOption Folder(string path) =>
        new(path + "/", Flags: CompletionOptionFlags.PartialCompletion);

    internal CompletionOption[] Complete(string input, bool write, IResourceManager resources)
    {
        var options = new List<CompletionOption>();
        var prefix = input[..(input.LastIndexOf('/') + 1)];
        if (prefix == "" && input == "")
            prefix = "/";

        try
        {
            if (!write && prefix is "/main/.history/" or "/dev/.history/" or "main/.history/" or "dev/.history/")
            {
                for (var n = 1; n < Retained; n++)
                    options.Add(Folder(prefix + n));
                return options.ToArray();
            }

            var address = Parse(prefix, write, directory: true);
            if (prefix is "" or "/")
            {
                options.Add(Folder(prefix + local));
                if (!write)
                    options.Add(Folder(prefix + (local == "main" ? "dev" : "main")));
            }
            if (!write && address.Explicit && address.Parts.Length == 0 && address.Version == 0)
                options.Add(Folder(prefix + History));

            if (Resolve(address, false) is { } dir)
            {
                foreach (var subdir in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(subdir);
                    if (!ValidPart(name) || !DirectoryPresent(subdir) ||
                        (!address.Explicit && address.Parts.Length == 0 && SlotName(name)))
                        continue;
                    if (Revisions(subdir).Skip(address.Version).Any())
                        options.Add(new CompletionOption(prefix + name));
                    if (Directory.EnumerateDirectories(subdir).Any())
                        options.Add(Folder(prefix + name));
                }
            }

            if (!write && !address.Explicit)
            {
                var arg = input.StartsWith('/') || input == "" ? input : "/" + input;
                foreach (var option in CompletionHelper.UserFilePath(arg, resources.UserData)
                             .Concat(CompletionHelper.ContentFilePath(arg, resources)))
                {
                    if (SlotName(option.Value.TrimStart('/').Split('/')[0]))
                        continue;
                    options.Add(prefix == "" || !prefix.StartsWith('/')
                        ? option with { Value = option.Value.TrimStart('/') } : option);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            // Missing folders and partial input are normal during tab completion.
        }

        return options.DistinctBy(o => o.Value).OrderBy(o => o.Value, StringComparer.Ordinal).ToArray();
    }
}
