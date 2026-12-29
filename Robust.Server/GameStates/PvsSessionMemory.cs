using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Robust.Server.GameStates;

/// <summary>
/// Session state indexed by the global PVS index. A missing page contains only default entries.
/// The deletion worker may clear existing entries concurrently with state construction for other indices.
/// </summary>
internal sealed class PvsSessionMemory
{
    private const int PageShift = 8;
    internal const int EntriesPerPage = 1 << PageShift;
    private const int PageMask = EntriesPerPage - 1;

    private PvsData[]?[] _pages;
    public int CurrentSize { get; private set; }

    public PvsSessionMemory(int size)
    {
        _pages = new PvsData[PageCount(size)][];
        CurrentSize = size;
    }

    public int AllocatedPageCount
    {
        get
        {
            var count = 0;
            foreach (var page in _pages)
            {
                if (page != null)
                    count++;
            }
            return count;
        }
    }

    public void Resize(int size)
    {
        // The game thread grows the directory between serialization batches.
        // It only shrinks after Clear, once all jobs have been joined.
        Array.Resize(ref _pages, PageCount(size));
        CurrentSize = size;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref PvsData GetRef(int index)
    {
        if ((uint)index >= (uint)CurrentSize)
            throw new IndexOutOfRangeException();

        // A single state builder owns a session at a time. Retirement never
        // creates a page, and all newly allocated pages start with zero entries.
        var page = _pages[index >> PageShift] ??= new PvsData[EntriesPerPage];
        return ref page[index & PageMask];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PvsData Read(int index)
    {
        if ((uint)index >= (uint)CurrentSize)
            throw new IndexOutOfRangeException();

        var page = _pages[index >> PageShift];
        return page == null ? default : page[index & PageMask];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearEntry(int index)
    {
        var page = _pages[index >> PageShift];
        if (page != null)
            page[index & PageMask] = default;
    }

    // Called only at a barrier with no readers or deletion workers. Preserve all
    // four tick fields, including a byte-deferred entry with no LastSeen or ACK.
    internal void TrimEmptyPage(int index)
    {
        if (_pages[index] is { } page && !MemoryMarshal.AsBytes(page.AsSpan()).ContainsAnyExcept((byte) 0))
            _pages[index] = null;
    }

    public void Clear() => Array.Clear(_pages);

    public void Release()
    {
        _pages = [];
        CurrentSize = 0;
    }

    internal static int PageCount(int size) => (int)(((long)size + PageMask) >> PageShift);
}
