using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Utility;

namespace Robust.Shared.Physics.Systems;

public abstract partial class SharedPhysicsSystem
{
    // Reuse each contact's existing MapNode. No per-contact wrapper/allocation, no world scan.
    // Body and fixture lists still include dormant contacts for queries and island traversal.
    private readonly Dictionary<EntityUid, LinkedList<Contact>> _dormantGridContacts = new();
    private int _dormantGridContactCount;
    private bool _staticGridContactHooks;
    private bool _staticGridContactSleepEnabled = true;

    /// <summary>Pairs parked on static grids until a body or its grid changes.</summary>
    public int DormantGridContactCount => _dormantGridContactCount;

    /// <summary>Pairs on the active list, including sleeping pairs on dynamic carriers.</summary>
    public int ActiveContactCount => _activeContacts.Count;

    // Controlled local A/B regressions can select the original traversal. Client prediction
    // never suspends contacts, regardless of this switch. No CVar or wire/state change.
    internal bool StaticGridContactSleepEnabled
    {
        get => _staticGridContactSleepEnabled;
        set
        {
            if (_staticGridContactSleepEnabled == value)
                return;
            _staticGridContactSleepEnabled = value;
            if (!value)
                ReactivateAllDormantGridContacts();
        }
    }

    private void InitializeStaticGridContacts()
    {
        // The network role is not established yet in every startup path.
        // Clients never suspend contacts (TrySleepStaticGridContact checks the
        // current role); keeping the hook installed also covers server startup.
        _staticGridContactHooks = true;
        _transform.OnGlobalMoveEvent += OnDormantContactMove;
    }

    private void ShutdownStaticGridContacts()
    {
        if (_staticGridContactHooks)
            _transform.OnGlobalMoveEvent -= OnDormantContactMove;
        _staticGridContactHooks = false;
        ReactivateAllDormantGridContacts();
    }

    private void OnDormantContactMove(ref MoveEvent ev)
    {
        if (_dormantGridContactCount == 0)
            return;

        // Grid movement/reparenting invalidates the stationary-frame assumption. An
        // item's local movement also matters when it was moved without a physics impulse.
        ReactivateDormantGridContacts(ev.Sender);
        if (PhysicsQuery.TryComp(ev.Sender, out var body))
            ReactivateDormantBodyContacts(body, invalidate: true);
    }

    private void TrySleepStaticGridContact(Contact contact)
    {
        if (!_netMan.IsServer || !_staticGridContactSleepEnabled || contact.DormantGrid != null ||
            !contact.Enabled || (contact.Flags & (ContactFlags.Grid | ContactFlags.PreInit |
                ContactFlags.Filter | ContactFlags.Deleting | ContactFlags.Deleted | ContactFlags.ValidateDormant)) != 0)
            return;

        var a = contact.XformA!;
        if (a.GridUid is not { } grid)
            return;

        // Resting cargo on dynamic shuttles reaches this check every substep.
        // Reject the carrier before looking up its grid and checking both hierarchies.
        // Map-grids without a rigid body are intrinsically stationary (planet terrain).
        // A non-map grid must explicitly be a static body; zero speed alone is insufficient.
        if (PhysicsQuery.TryComp(grid, out var gridBody))
        {
            if (gridBody.BodyType != BodyType.Static)
                return;
        }
        else if (!MapQuery.HasComp(grid))
            return;

        var b = contact.XformB!;
        if (b.GridUid != grid || a.ParentUid != grid || b.ParentUid != grid ||
            a.Broadphase?.Uid != grid || b.Broadphase?.Uid != grid ||
            !_gridQuery.TryComp(grid, out var gridComp) || gridComp.LifeStage >= ComponentLifeStage.Stopping ||
            a.MapUid == null || a.MapUid != b.MapUid)
            return;

        if (!CanSuspendContactBody(contact.EntityA, contact.BodyA!) ||
            !CanSuspendContactBody(contact.EntityB, contact.BodyB!))
            return;

        RemoveActiveContact(contact);
        if (!_dormantGridContacts.TryGetValue(grid, out var contacts))
        {
            contacts = new LinkedList<Contact>();
            _dormantGridContacts.Add(grid, contacts);
        }
        contacts.AddLast(contact.MapNode);
        contact.DormantGrid = grid;
        contact.BodyA!.DormantGridContactCount++;
        contact.BodyB!.DormantGridContactCount++;
        _dormantGridContactCount++;
    }

    private bool CanSuspendContactBody(EntityUid uid, PhysicsComponent body)
    {
        return !body.Awake && body.CanCollide && !body.Deleted &&
               (body.BodyType == BodyType.Static || body.SleepingAllowed) &&
               body.Force == Vector2.Zero && body.Torque == 0 &&
               body.LinearVelocity == Vector2.Zero && body.AngularVelocity == 0 &&
               (!JointQuery.TryComp(uid, out var joints) || joints.JointCount == 0) &&
               !RelayTargetQuery.HasComp(uid);
    }

    internal void ReactivateDormantBodyContacts(PhysicsComponent body, bool invalidate = false)
    {
        if (body.DormantGridContactCount == 0)
            return;
        foreach (var contact in body.Contacts)
            ReactivateDormantContact(contact, invalidate);
        DebugTools.Assert(body.DormantGridContactCount == 0);
    }

    internal void ReactivateDormantGridContacts(EntityUid grid)
    {
        if (_dormantGridContactCount == 0 || !_dormantGridContacts.TryGetValue(grid, out var contacts))
            return;
        // No callbacks or simulation here: restoring a grid never wakes every item on it.
        // Both endpoints share the same direct parent, so a rigid frame move or changing
        // the carrier's body type does not change their relative geometry. Local moves
        // and proxy changes explicitly request validation through the other entry points.
        while (contacts.First is { } first)
            ReactivateDormantContact(first.Value);
    }

    private void ReactivateAllDormantGridContacts()
    {
        while (_dormantGridContacts.Count != 0)
        {
            EntityUid grid;
            using (var enumerator = _dormantGridContacts.GetEnumerator())
            {
                enumerator.MoveNext();
                grid = enumerator.Current.Key;
            }
            ReactivateDormantGridContacts(grid);
        }
    }

    private void ReactivateDormantContact(Contact contact, bool invalidate = false)
    {
        if (contact.DormantGrid == null)
            return;
        if (invalidate)
            contact.Flags |= ContactFlags.ValidateDormant;
        RemoveDormantContact(contact);
        AddActiveContact(contact);
    }

    internal void InvalidateDormantFixtureContacts(Fixture fixture)
    {
        if (_dormantGridContactCount == 0)
            return;
        // Proxy removal/recreation (shape changes, anchoring and broadphase transfers)
        // may happen without an impulse. Retain one geometry pass after reactivation.
        foreach (var contact in fixture.Contacts.Values)
            ReactivateDormantContact(contact, invalidate: true);
    }

    internal void RefilterContact(Contact contact)
    {
        contact.Flags |= ContactFlags.Filter;
        ReactivateDormantContact(contact);
    }

    // Appends (including reactivation) assign the same order as the global contact list.
    private ulong _activeContactRevision;


    // A compact ordered view of the linked list for large world passes. Vacated
    // slots are cleared immediately. Relative order always matches ActiveOrder.
    private Contact?[] _orderedContacts = [];
    private int _orderedLength;

    private void AppendOrdered(Contact contact)
    {
        if (_orderedLength == _orderedContacts.Length)
        {
            if (_activeContacts.Count * 5 < _orderedLength * 4)
            {
                var old = _orderedLength;
                _orderedLength = 0;
                for (var i = 0; i < old; ++i)
                {
                    if (_orderedContacts[i] is not { } entry)
                        continue;

                    entry.ActiveOrder = (ulong) _orderedLength;
                    _orderedContacts[_orderedLength++] = entry;
                }

                Array.Clear(_orderedContacts, _orderedLength, old - _orderedLength);
            }
            else
                Array.Resize(ref _orderedContacts, _orderedContacts.Length * 2);
        }

        contact.ActiveOrder = (ulong) _orderedLength;
        _orderedContacts[_orderedLength++] = contact;
    }

    private int CopyOrdered(Contact[] target)
    {
        var count = _activeContacts.Count;
        if (_orderedContacts.Length == 0)
        {
            _orderedContacts = new Contact[count + count / 4];
            for (var node = _activeContacts.First?.Value; node != null; node = node.NextActiveContact)
                AppendOrdered(node);
        }

        if (_orderedLength - count > count)
        {
            // Recover from a large burst even when no new contacts are appended.
            // Reuse storage and keep the original relative order.
            var old = _orderedLength;
            _orderedLength = 0;
            for (var node = _activeContacts.First?.Value; node != null; node = node.NextActiveContact)
                AppendOrdered(node);
            Array.Clear(_orderedContacts, _orderedLength, old - _orderedLength);
        }
        if (_orderedLength == count)
        {
            Array.Copy(_orderedContacts, target, count);
            return count;
        }

        var written = 0;
        for (var i = 0; i < _orderedLength; i++)
            if (_orderedContacts[i] is { } node)
                target[written++] = node;
        DebugTools.Assert(written == count);
        return written;
    }

    private void AddActiveContact(Contact contact)
    {
        DebugTools.Assert(contact.MapNode.List == null && contact.DormantGrid == null);
        if (_activeContacts.Last?.Value is { } previous)
            previous.NextActiveContact = contact;
        contact.NextActiveContact = null;
        contact.ActiveOrder = ++_activeContactRevision;
        if (_orderedContacts.Length != 0)
            AppendOrdered(contact);
        _activeContacts.AddLast(contact.MapNode);
    }

    private void RemoveActiveContact(Contact contact)
    {
        DebugTools.Assert(contact.MapNode.List == _activeContacts);
        if (contact.MapNode.Previous?.Value is { } previous)
            previous.NextActiveContact = contact.NextActiveContact;
        contact.NextActiveContact = null;
        _activeContactRevision++;
        if (_orderedContacts.Length != 0)
        {
            var index = (int) contact.ActiveOrder;
            DebugTools.Assert(ReferenceEquals(_orderedContacts[index], contact));
            _orderedContacts[index] = null;
            if (_activeContacts.Count == 1)
            {
                _orderedLength = 0;
                _orderedContacts = [];
            }
        }
        _activeContacts.Remove(contact.MapNode);
    }

    private void RemoveDormantContact(Contact contact)
    {
        var grid = contact.DormantGrid!.Value;
        var contacts = _dormantGridContacts[grid];
        DebugTools.Assert(contact.MapNode.List == contacts);
        contacts.Remove(contact.MapNode);
        if (contacts.Count == 0)
            _dormantGridContacts.Remove(grid);
        contact.DormantGrid = null;
        contact.BodyA!.DormantGridContactCount--;
        contact.BodyB!.DormantGridContactCount--;
        _dormantGridContactCount--;
        DebugTools.Assert(contact.BodyA.DormantGridContactCount >= 0 && contact.BodyB.DormantGridContactCount >= 0);
    }

    private void RemoveWorldContact(Contact contact)
    {
        if (contact.DormantGrid != null)
            RemoveDormantContact(contact);
        else
            RemoveActiveContact(contact);
    }
}
