using System;
using System.Diagnostics;
using Robust.Shared.Physics.Dynamics.Contacts;

namespace Robust.Shared.Physics.Systems;

public abstract partial class SharedPhysicsSystem
{
    // Tick-thread only. Save/restore around CollideContacts because content callbacks
    // may reenter physics. No per-pair strings, allocations, or clocks at level 0/1.
    private bool _measureContactFilter;
    private ContactFilterSample _contactFilterSample;

    private struct ContactFilterSample
    {
        public int Visited, Excluded, Sleeping, SameGrid, CrossGrid, MapPairs, Refiltered, Removed;
        public int GeometryChecks, Appended, SleepAttempts;
        public long Geometry, Refilter, EndEvents, Wake, Mutations, Append, Sleep;
    }

    private void AppendFilteredContact(ref Contact[] contacts, ref int count, Contact contact)
    {
        var started = _measureContactFilter ? Stopwatch.GetTimestamp() : 0;
        AppendContact(ref contacts, ref count, contact);
        if (!_measureContactFilter) return;
        _contactFilterSample.Append += Stopwatch.GetTimestamp() - started;
        _contactFilterSample.Appended++;
    }

    private void SleepFilteredContact(Contact contact)
    {
        var started = _measureContactFilter ? Stopwatch.GetTimestamp() : 0;
        TrySleepStaticGridContact(contact);
        if (!_measureContactFilter) return;
        _contactFilterSample.Sleep += Stopwatch.GetTimestamp() - started;
        _contactFilterSample.SleepAttempts++;
    }

    private void RecordContactFilterSample(Action<string, long, int> diagnostic, int active, int dormant)
    {
        var s = _contactFilterSample;
        diagnostic("contacts.filter.geometry", s.Geometry, s.GeometryChecks);
        diagnostic("contacts.filter.refilter_and_events", s.Refilter, s.Refiltered);
        diagnostic("contacts.filter.end_events", s.EndEvents, s.Removed);
        diagnostic("contacts.filter.wake_and_events", s.Wake, s.Removed);
        diagnostic("contacts.filter.remove_and_pool", s.Mutations, s.Removed);
        diagnostic("contacts.filter.append", s.Append, s.Appended);
        diagnostic("contacts.filter.sleep_lists", s.Sleep, s.SleepAttempts);
        diagnostic("counter.contacts.filter.active_at_start", 0, active);
        diagnostic("counter.contacts.filter.dormant_at_start", 0, dormant);
        diagnostic("counter.contacts.filter.total_at_start", 0, active + dormant);
        diagnostic("counter.contacts.filter.visited", 0, s.Visited);
        diagnostic("counter.contacts.filter.excluded", 0, s.Excluded);
        diagnostic("counter.contacts.filter.sleeping_skipped", 0, s.Sleeping);
        diagnostic("counter.contacts.filter.same_grid", 0, s.SameGrid);
        diagnostic("counter.contacts.filter.cross_grid", 0, s.CrossGrid);
        diagnostic("counter.contacts.filter.map_pairs", 0, s.MapPairs);
        diagnostic("counter.contacts.filter.refiltered", 0, s.Refiltered);
        diagnostic("counter.contacts.filter.removed", 0, s.Removed);
        diagnostic("counter.contacts.filter.geometry_checks", 0, s.GeometryChecks);
        diagnostic("counter.contacts.filter.manifold_candidates", 0, s.Appended);
    }
}
