using System;
using System.Runtime.CompilerServices;

namespace Robust.Shared.GameObjects;

public abstract partial class EntityManager
{
    /// <summary>
    /// UIDs increase over the lifetime of the server. An empty page has the same
    /// read path as a populated one, but all empty pages share a single array.
    /// Only entity creation and deletion change occupancy. Transitions, including
    /// the precomputed spawn-plan path, must only touch occupied slots.
    /// </summary>
    private sealed class EntityArchetypeIndex
    {
        private const int PageShift = 8;
        private const int PageSize = 1 << PageShift;
        private const int PageMask = PageSize - 1;
        private static readonly int[] EmptyPage = CreatePage();

        private int[][] _pages = [];
        private ushort[] _counts = [];

        // A short-lived entity can empty its page on every spawn. Keep a single
        // detached buffer for the next page, independent of the highest UID.
        private int[]? _spare;

        private static int[] CreatePage()
        {
            var page = new int[PageSize];
            Array.Fill(page, NoArchetype);
            return page;
        }

        public int this[int id]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                var page = id >>> PageShift;
                return (uint) page < (uint) _pages.Length ? _pages[page][id & PageMask] : NoArchetype;
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                ref var slot = ref _pages[id >>> PageShift][id & PageMask];
                if (slot == NoArchetype || value == NoArchetype)
                    throw new InvalidOperationException("Invalid transition on the entity archetype index.");

                slot = value;
            }
        }

        public void Add(int id)
        {
            var page = id >>> PageShift;
            if (page >= _pages.Length)
                Grow(page);

            var entries = _pages[page];
            if (entries == EmptyPage)
            {
                _pages[page] = entries = _spare ?? CreatePage();
                _spare = null;
            }

            ref var slot = ref entries[id & PageMask];
            if (slot == NoArchetype)
                _counts[page]++;

            slot = 0;
        }

        private void Grow(int page)
        {
            var oldLength = _pages.Length;
            var size = Math.Max(page + 1, oldLength * 2);
            Array.Resize(ref _counts, size);
            Array.Resize(ref _pages, size);
            Array.Fill(_pages, EmptyPage, oldLength, size - oldLength);
        }

        public void Remove(int id)
        {
            var page = id >>> PageShift;
            if (page >= _pages.Length)
                return;

            ref var slot = ref _pages[page][id & PageMask];
            if (slot == NoArchetype)
                return;

            slot = NoArchetype;
            if (--_counts[page] == 0)
            {
                // All entries have already been reset to NoArchetype.
                _spare ??= _pages[page];
                _pages[page] = EmptyPage;
            }
        }
    }
}
