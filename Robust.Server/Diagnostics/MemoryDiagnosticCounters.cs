using System;
using System.Collections.Generic;

namespace Robust.Server.Diagnostics;

/// <summary>Bounded scalar measurements, not a heap walk or an estimate of retained object sizes.</summary>
public sealed class MemoryDiagnosticCounters
{
    public const int Limit = 128;
    private readonly Dictionary<string, long> _values = new();
    public IReadOnlyDictionary<string, long> Values => _values;
    public int Dropped { get; private set; }

    public void Add(string name, long value)
    {
        if (name.Length is 0 or > 96 || value < 0 || !ValidName(name)
            || (_values.Count >= Limit && !_values.ContainsKey(name)))
        {
            Dropped++;
            return;
        }
        _values[name] = value;
    }

    private static bool ValidName(string name)
    {
        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_')) return false;
        return true;
    }
}
