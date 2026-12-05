using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Robust.Shared.Timing;

namespace Robust.Shared.GameObjects;

public abstract partial class EntityManager
{
    /// <summary>
    /// Engine-only fast path for fields whose indices are defined alongside their state serializer.
    /// Retains classified delta dirtiness, including additional fields dirtied in the same tick.
    /// No public content API or network field ordering is changed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void DirtyFieldMask(EntityUid uid, IComponentDelta comp, ulong fields, MetaDataComponent? meta = null)
    {
        var ticks = comp.LastModifiedFields;
        var tick = _gameTiming.CurTick;
        while (fields != 0)
        {
            var index = BitOperations.TrailingZeroCount(fields);
            ticks[index] = tick;
            fields &= fields - 1;
        }
        DirtyInternal(uid, comp, meta, false);
    }

    public static ulong GetModifiedAspects(IComponentDelta delta, GameTick fromTick)
    {
        if (delta.LastUnclassifiedDirty > fromTick)
        {
            // By returning max value here, we short-circuit the more expensive evaluation below while returning a value
            // with the unclassified change bit set. This will over-represent changes, technically, but in this specific
            // case components should be doing a full update anyway.
            return ulong.MaxValue;
        }

        ulong fields = 0;
        var modified = delta.LastModifiedFields;
        var i = 0;
        // GameTick is one unsigned 32-bit value. Compare four independent field
        // timestamps at once; each comparison contributes exactly one mask bit.
        // No overread is allowed, and unsigned comparisons retain long-uptime ticks.
        if (Vector128.IsHardwareAccelerated && modified.Length >= 4)
        {
            ref var first = ref Unsafe.As<GameTick, uint>(ref MemoryMarshal.GetArrayDataReference(modified));
            var baseline = Vector128.Create(fromTick.Value);
            for (; i <= modified.Length - 4; i += 4)
            {
                var newer = Vector128.GreaterThan(Vector128.LoadUnsafe(ref first, (nuint)i), baseline);
                fields |= (ulong)Vector128.ExtractMostSignificantBits(newer) << i;
            }
        }
        for (; i < modified.Length; i++)
        {
            var lastUpdate = modified[i];

            // Field not dirty
            if (lastUpdate <= fromTick)
                continue;

            fields |= 1UL << i;
        }

        return fields;
    }

    public void DirtyField(EntityUid uid, IComponentDelta comp, string fieldName, MetaDataComponent? metadata = null)
    {
        var compReg = ComponentFactory.GetRegistration(comp);

        if (!compReg.NetworkedFieldLookup.TryGetValue(fieldName, out var idx))
        {
            _sawmill.Error($"Tried to dirty delta field {fieldName} on {ToPrettyString(uid)} that isn't implemented.");
            return;
        }

        var curTick = _gameTiming.CurTick;
        comp.LastModifiedFields[idx] = curTick;
        DirtyInternal(uid, comp, metadata, false);
    }

    public virtual void DirtyField<T>(EntityUid uid, T comp, [ValidateMember] string fieldName, MetaDataComponent? metadata = null)
        where T : IComponentDelta
    {
        var compReg = ComponentFactory.GetRegistration(CompIdx.Index<T>());

        // TODO
        // consider storing this on MetaDataComponent?
        // We alsready store other dirtying information there anyways, and avoids having to fetch the registration.
        if (!compReg.NetworkedFieldLookup.TryGetValue(fieldName, out var idx))
        {
            _sawmill.Error($"Tried to dirty delta field {fieldName} on {ToPrettyString(uid)} that isn't implemented.");
            return;
        }

        var curTick = _gameTiming.CurTick;
        comp.LastModifiedFields[idx] = curTick;
        DirtyInternal(uid, comp, metadata, false);
    }

    public virtual void DirtyFields<T>(EntityUid uid, T comp, MetaDataComponent? meta, params string[] fields)
        where T : IComponentDelta
    {
        var compReg = ComponentFactory.GetRegistration(CompIdx.Index<T>());

        var curTick = _gameTiming.CurTick;
        foreach (var field in fields)
        {
            if (!compReg.NetworkedFieldLookup.TryGetValue(field, out var idx))
                _sawmill.Error($"Tried to dirty delta field {field} on {ToPrettyString(uid)} that isn't implemented.");
            else
                comp.LastModifiedFields[idx] = curTick;
        }

        DirtyInternal(uid, comp, meta, false);
    }
}

/// <summary>
/// Indicates this component supports delta states.
/// </summary>
public partial interface IComponentDelta : IComponent
{
    /// <summary>
    /// The last unclassified modification to this component.
    /// </summary>
    public GameTick LastUnclassifiedDirty { get; set; }

    /// <summary>
    /// Stores the last modified tick for fields.
    /// </summary>
    public GameTick[] LastModifiedFields { get; set; }
}

/// <summary>
/// Component delta system aspects. These are flags returned via <see cref="EntityManager.GetModifiedAspects"/>. Fields
/// occupy the lower bits and grow upwards. System aspects occupy the upper bits and grow downwards.
/// </summary>
public static class DeltaAspect
{
    public const ulong Unclassified = 1UL << 63;
}
