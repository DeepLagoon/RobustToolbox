using System;
using System.IO;
using System.Runtime.CompilerServices;
using Robust.Shared.EntitySerialization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Robust.Server.Upload;

/// <summary>Identifies map sources without loading prototypes or constructing an entity graph.</summary>
internal static class UploadedMap
{
    // Upload buffers are immutable. Replacing a path supplies a new buffer, and
    // old entries can be collected once in-flight transfers release their data.
    private sealed record Classification(bool IsMap);
    private static readonly ConditionalWeakTable<byte[], Classification> Cache = new();

    public static bool IsMap(byte[] data)
        => Cache.GetValue(data, static bytes => new Classification(ReadHeader(bytes))).IsMap;

    private static bool ReadHeader(byte[] data)
    {
        // uploadfile accepts arbitrary destination names. Avoid feeding binary
        // resources to the YAML parser, while preserving Unicode BOM detection.
        if (data.AsSpan(0, Math.Min(data.Length, 256)).Contains((byte) 0)
            && data is not [0xff, 0xfe, ..] and not [0xfe, 0xff, ..] and not [0, 0, 0xfe, 0xff, ..])
            return false;

        using var stream = new MemoryStream(data, writable: false);
        using var reader = new StreamReader(stream);
        try
        {
            var parser = new Parser(reader);
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            if (!parser.TryConsume<MappingStart>(out _))
                return false;

            var format = 0;
            var category = FileCategory.Unknown;
            var tileMap = false;
            var hasRoots = false;
            var mapComponent = false;
            while (parser.TryConsume<Scalar>(out var key))
            {
                if (key.Value == "meta" && parser.TryConsume<MappingStart>(out _))
                {
                    while (parser.TryConsume<Scalar>(out var field))
                    {
                        if (!parser.TryConsume<Scalar>(out var value))
                        {
                            parser.SkipThisAndNestedEvents();
                            continue;
                        }

                        if (field.Value == "format")
                            int.TryParse(value.Value, out format);
                        else if (field.Value == "category")
                            Enum.TryParse(value.Value, out category);
                    }

                    parser.Consume<MappingEnd>();
                    if (category is FileCategory.Grid or FileCategory.Map)
                        return format > 0;
                    if (category is FileCategory.Entity or FileCategory.Save)
                        return false;
                }
                else if (key.Value is "maps" or "grids" && parser.TryConsume<SequenceStart>(out _))
                {
                    // A file with multiple map/grid roots can have category Unknown.
                    while (!parser.TryConsume<SequenceEnd>(out _))
                    {
                        hasRoots = true;
                        parser.SkipThisAndNestedEvents();
                    }
                }
                else if (key.Value == "entities" && parser.Accept<SequenceStart>(out _))
                {
                    // Older files have no category. An entity export can have
                    // a tilemap too, so require a map or grid component.
                    mapComponent = HasMapComponent(parser, format is > 0 and <= 6 && tileMap);
                }
                else
                {
                    if (key.Value == "tilemap" && parser.Accept<MappingStart>(out _))
                        tileMap = true;
                    parser.SkipThisAndNestedEvents();
                }

                if ((format >= 7 && hasRoots) || (format is > 0 and <= 6 && tileMap && mapComponent))
                    return true;
            }
        }
        catch (YamlException)
        {
            // Uploading ordinary resources has never required valid map YAML.
        }

        return false;
    }

    private static bool HasMapComponent(IParser parser, bool canStopEarly)
    {
        var depth = 0;
        var components = -1;
        var found = false;
        do
        {
            var current = parser.Current!;
            depth += current.NestingIncrease;
            parser.MoveNext();
            if (depth < components)
                components = -1;
            if (current is Scalar { Value: "components" } && parser.Current is SequenceStart)
                components = depth + 1;
            if (components >= 0 && depth == components + 1 && current is Scalar { Value: "type" }
                && parser.Current is Scalar { Value: "Map" or "MapGrid" })
            {
                if (canStopEarly)
                    return true;
                found = true;
            }
        } while (depth > 0 && parser.Current != null);

        return found;
    }
}
