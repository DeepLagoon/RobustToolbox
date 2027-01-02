// Copyright (c) 2017 Kastellanos Nikolaos

/* Original source Farseer Physics Engine:
 * Copyright (c) 2014 Ian Qvist, http://farseerphysics.codeplex.com
 * Microsoft Permissive License (Ms-PL) v1.1
 */

/*
* Farseer Physics Engine:
* Copyright (c) 2012 Ian Qvist
*
* Original source Box2D:
* Copyright (c) 2006-2011 Erin Catto http://www.box2d.org
*
* This software is provided 'as-is', without any express or implied
* warranty.  In no event will the authors be held liable for any damages
* arising from the use of this software.
* Permission is granted to anyone to use this software for any purpose,
* including commercial applications, and to alter it and redistribute it
* freely, subject to the following restrictions:
* 1. The origin of this software must not be misrepresented; you must not
* claim that you wrote the original software. If you use this software
* in a product, an acknowledgment in the product documentation would be
* appreciated but is not required.
* 2. Altered source versions must be plainly marked as such, and must not be
* misrepresented as being the original software.
* 3. This notice may not be removed or altered from any source distribution.
*/

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using JetBrains.Annotations;
using Microsoft.Extensions.ObjectPool;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Collision;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Events;
using Robust.Shared.Threading;
using Robust.Shared.Utility;

namespace Robust.Shared.Physics.Systems;

public abstract partial class SharedPhysicsSystem
{
    // TODO: Jesus we should really have a test for this
    /// <summary>
    ///     Ordering is under <see cref="ShapeType"/>
    ///     uses enum to work out which collision evaluation to use.
    /// </summary>
    private static Contact.ContactType[,] _registers =
    {
       {
           // Circle register
           Contact.ContactType.Circle,
           Contact.ContactType.EdgeAndCircle,
           Contact.ContactType.PolygonAndCircle,
           Contact.ContactType.ChainAndCircle,
       },
       {
           // Edge register
           Contact.ContactType.EdgeAndCircle,
           Contact.ContactType.NotSupported, // Edge
           Contact.ContactType.EdgeAndPolygon,
           Contact.ContactType.NotSupported, // Chain
       },
       {
           // Polygon register
           Contact.ContactType.PolygonAndCircle,
           Contact.ContactType.EdgeAndPolygon,
           Contact.ContactType.Polygon,
           Contact.ContactType.ChainAndPolygon,
       },
       {
           // Chain register
           Contact.ContactType.ChainAndCircle,
           Contact.ContactType.NotSupported, // Edge
           Contact.ContactType.ChainAndPolygon,
           Contact.ContactType.NotSupported, // Chain
       }
   };

    private int ContactCount => _activeContacts.Count + _dormantGridContactCount;

    private const int ContactPoolInitialSize = 128;
    private const int ContactsPerThread = 32;

    private ObjectPool<Contact> _contactPool = default!;

    private readonly LinkedList<Contact> _activeContacts = new();

    private sealed class ContactPoolPolicy : IPooledObjectPolicy<Contact>
    {
        private readonly SharedDebugPhysicsSystem _debugPhysicsSystem;
        private readonly IManifoldManager _manifoldManager;

        public ContactPoolPolicy(SharedDebugPhysicsSystem debugPhysicsSystem, IManifoldManager manifoldManager)
        {
            _debugPhysicsSystem = debugPhysicsSystem;
            _manifoldManager = manifoldManager;
        }

        public Contact Create()
        {
            var contact = new Contact(_manifoldManager);
#if DEBUG
            contact._debugPhysics = _debugPhysicsSystem;
#endif
            contact.Manifold = new Manifold();

            return contact;
        }

        public bool Return(Contact obj)
        {
            DebugTools.Assert(obj.Flags is ContactFlags.None or ContactFlags.Deleted);
            SetContact(obj,
                false,
                new Entity<PhysicsComponent?, TransformComponent?>(EntityUid.Invalid, null, null),
                new Entity<PhysicsComponent?, TransformComponent?>(EntityUid.Invalid, null, null),
                string.Empty, string.Empty,
                null, 0,
                null, 0);
            return true;
        }
    }

    private static void SetContact(Contact contact,
        bool enabled,
        Entity<PhysicsComponent?, TransformComponent?> entA,
        Entity<PhysicsComponent?, TransformComponent?> entB,
        string fixtureAId, string fixtureBId,
        Fixture? fixtureA, int indexA,
        Fixture? fixtureB, int indexB)
    {
        var uidA = entA.Owner;
        var uidB = entB.Owner;

        contact.Enabled = enabled;
        contact.IsTouching = false;
        DebugTools.Assert(contact.DormantGrid == null && contact.MapNode.List == null);
        DebugTools.Assert(contact.Flags is ContactFlags.None or ContactFlags.PreInit or ContactFlags.Deleted);
        // TOIFlag = false;

        contact.EntityA = uidA;
        contact.EntityB = uidB;

        contact.FixtureAId = fixtureAId;
        contact.FixtureBId = fixtureBId;

        contact.FixtureA = fixtureA;
        contact.FixtureB = fixtureB;

        contact.BodyA = entA.Comp1;
        contact.BodyB = entB.Comp1;

        contact.XformA = entA.Comp2;
        contact.XformB = entB.Comp2;

        contact.ChildIndexA = indexA;
        contact.ChildIndexB = indexB;

        contact.Manifold.PointCount = 0;

        //FPE: We only set the friction and restitution if we are not destroying the contact
        if (fixtureA != null && fixtureB != null)
        {
            contact.Friction = MathF.Sqrt(fixtureA.Friction * fixtureB.Friction);
            contact.Restitution = MathF.Max(fixtureA.Restitution, fixtureB.Restitution);
        }

        contact.TangentSpeed = 0;
    }

    private void InitializeContacts()
    {
        _contactPool = new DefaultObjectPool<Contact>(
            new ContactPoolPolicy(_debugPhysics, _manifoldManager),
            4096);

        InitializePool();
        EntityManager.EntityQueueDeleted += OnContactEntityQueueDel;
        InitializeStaticGridContacts();
    }

    private void ShutdownContacts()
    {
        EntityManager.EntityQueueDeleted -= OnContactEntityQueueDel;
        ShutdownStaticGridContacts();
    }

    private void OnContactEntityQueueDel(EntityUid obj)
    {
        ReactivateDormantGridContacts(obj);
        // If an entity is queuedeleted then we want to purge its contacts before SimulateWorld runs in the same tick.
        if (!TryComp<PhysicsComponent>(obj, out var physicsComp))
            return;

        DestroyContacts(physicsComp);
    }

    private void InitializePool()
    {
        var dummy = new Contact[ContactPoolInitialSize];

        for (var i = 0; i < ContactPoolInitialSize; i++)
        {
            dummy[i] = _contactPool.Get();
        }

        for (var i = 0; i < ContactPoolInitialSize; i++)
        {
            _contactPool.Return(dummy[i]);
        }
    }

    private Contact CreateContact(
        Entity<PhysicsComponent?, TransformComponent?> entA, Entity<PhysicsComponent?, TransformComponent?> entB,
        string fixtureAId, string fixtureBId,
        Fixture fixtureA, int indexA,
        Fixture fixtureB, int indexB)
    {
        var type1 = fixtureA.Shape.ShapeType;
        var type2 = fixtureB.Shape.ShapeType;

        DebugTools.Assert(ShapeType.Unknown < type1 && type1 < ShapeType.TypeCount);
        DebugTools.Assert(ShapeType.Unknown < type2 && type2 < ShapeType.TypeCount);

        // Pull out a spare contact object
        var contact = _contactPool.Get();
        DebugTools.Assert(contact.Flags is ContactFlags.None or ContactFlags.Deleted);
        contact.Flags = ContactFlags.PreInit;

        // Edge+Polygon is non-symmetrical due to the way Erin handles collision type registration.
        if ((type1 >= type2 || (type1 == ShapeType.Edge && type2 == ShapeType.Polygon)) && !(type2 == ShapeType.Edge && type1 == ShapeType.Polygon))
        {
            SetContact(contact, true, entA, entB, fixtureAId, fixtureBId, fixtureA, indexA, fixtureB, indexB);
        }
        else
        {
            SetContact(contact, true, entB, entA, fixtureBId, fixtureAId, fixtureB, indexB, fixtureA, indexA);
        }

        contact.Type = _registers[(int)type1, (int)type2];

        return contact;
    }

    /// <summary>
    /// Try to create a contact between these 2 fixtures.
    /// </summary>
    internal void AddPair(
        Entity<PhysicsComponent, TransformComponent> entA, Entity<PhysicsComponent, TransformComponent> entB,
        string fixtureAId, string fixtureBId,
        Fixture fixtureA, int indexA,
        Fixture fixtureB, int indexB,
        PhysicsComponent bodyA, PhysicsComponent bodyB,
        ContactFlags flags = ContactFlags.None, FixtureProxy? proxyA = null, FixtureProxy? proxyB = null)
    {
        // Broadphase has already done the faster check for collision mask / layers
        // so no point duplicating

        var xformA = entA.Comp2;
        var xformB = entB.Comp2;

        // The broadphase buffers proxy pairs before registering contacts. Several child proxies, or
        // callbacks while processing an earlier pair, can therefore produce an already registered pair.
        if (fixtureA.Contacts.ContainsKey(fixtureB) || fixtureB.Contacts.ContainsKey(fixtureA) ||
            !IsCurrentContactFixture(entA, fixtureAId, fixtureA, indexA, proxyA) ||
            !IsCurrentContactFixture(entB, fixtureBId, fixtureB, indexB, proxyB) ||
            xformA.MapUid == null || xformA.MapUid != xformB.MapUid || entA.Owner == entB.Owner)
            return;

        // Does a joint override collision? Is at least one body dynamic?
        if (!ShouldCollideSlow(entA.Owner, entB.Owner, bodyA, bodyB, fixtureA, fixtureB, xformA, xformB))
            return;

        // PreventCollideEvent can create this contact, remove a fixture, or move a body to another map.
        // Revalidate before taking a pooled contact or linking anything into the world/body lists.
        if (fixtureA.Contacts.ContainsKey(fixtureB) || fixtureB.Contacts.ContainsKey(fixtureA) ||
            !IsCurrentContactFixture(entA, fixtureAId, fixtureA, indexA, proxyA) ||
            !IsCurrentContactFixture(entB, fixtureBId, fixtureB, indexB, proxyB) ||
            xformA.MapUid == null || xformA.MapUid != xformB.MapUid)
            return;

        // Call the factory.
        var contact = CreateContact((entA.Owner, entA.Comp1, entA.Comp2), (entB.Owner, entB.Comp1, entB.Comp2), fixtureAId, fixtureBId, fixtureA, indexA, fixtureB, indexB);
        contact.Flags = flags;

        // Contact creation may swap fixtures.
        var fixA = contact.FixtureA!;
        var fixB = contact.FixtureB!;
        var bodA = contact.BodyA!;
        var bodB = contact.BodyB!;

        // Insert into world
        AddActiveContact(contact);

        // Connect to body A
        DebugTools.Assert(!fixA.Contacts.ContainsKey(fixB),
            $"{ToPrettyString(contact.EntityB)} fixture {contact.FixtureBId} was already added to contacts of {ToPrettyString(contact.EntityA)} fixture {contact.FixtureAId}");
        fixA.Contacts.Add(fixB, contact);
        bodA.Contacts.AddLast(contact.BodyANode);

        // Connect to body B
        DebugTools.Assert(!fixB.Contacts.ContainsKey(fixA),
            $"{ToPrettyString(contact.EntityA)} fixture {contact.FixtureAId} was already added to contacts of {ToPrettyString(contact.EntityB)} fixture {contact.FixtureBId}");
        fixB.Contacts.Add(fixA, contact);
        bodB.Contacts.AddLast(contact.BodyBNode);

        // If it's a spawned static ent then need to wake any contacting entities.
        // The issue is that static ents can never be awake and if it spawns on an asleep entity never gets a contact.
        // Checking only bodyA should be okay because if bodyA is the other ent (i.e. dynamic / kinematic) then it should already be awake.
        if (bodyA.BodyType == BodyType.Static && !bodyB.Awake)
        {
            WakeBody(entB.Owner, body: bodyB);
        }
    }

    private bool IsCurrentContactFixture(Entity<PhysicsComponent, TransformComponent> ent,
        string fixtureId, Fixture fixture, int childIndex, FixtureProxy? proxy)
    {
        return !ent.Comp1.Deleted && ent.Comp1.CanCollide && !ent.Comp2.Deleted &&
               childIndex >= 0 && childIndex < fixture.Shape.ChildCount &&
               // Grid contacts use shapes directly. Buffered pairs must still own the exact proxies
               // from the query, even if a callback rebuilt them on the same fixture.
               (proxy == null || childIndex < fixture.ProxyCount && ReferenceEquals(fixture.Proxies[childIndex], proxy)) &&
               _fixturesQuery.TryComp(ent.Owner, out var fixtures) &&
               fixtures.Fixtures.TryGetValue(fixtureId, out var current) && ReferenceEquals(current, fixture);
    }

    /// <summary>
    ///     Go through the cached broadphase movement and update contacts.
    /// </summary>
    internal void AddPair(string fixtureAId, string fixtureBId, in FixtureProxy proxyA, in FixtureProxy proxyB, ContactFlags flags = ContactFlags.None)
    {
        AddPair((proxyA.Entity, proxyA.Body, proxyA.Xform),
            (proxyB.Entity, proxyB.Body, proxyB.Xform),
            fixtureAId, fixtureBId,
            proxyA.Fixture, proxyA.ChildIndex,
            proxyB.Fixture, proxyB.ChildIndex,
            proxyA.Body, proxyB.Body, flags, proxyA, proxyB);
    }

    internal static bool ShouldCollide(Fixture fixtureA, Fixture fixtureB)
    {
        return !((fixtureA.CollisionMask & fixtureB.CollisionLayer) == 0x0 &&
                 (fixtureB.CollisionMask & fixtureA.CollisionLayer) == 0x0);
    }

    public void DestroyContact(Contact contact)
    {
        DestroyContact(contact, null, out _);
    }

    internal void DestroyContact(Contact contact, LinkedListNode<Contact>? node, out LinkedListNode<Contact>? next)
    {
        // EndCollideEvent may cause knock on effects that cause contacts to be destroyed.
        // This check prevents us from trying to destroy a contact that is already being, or already has been, destroyed.
        if ((contact.Flags & (ContactFlags.Deleting | ContactFlags.Deleted)) != 0x0)
        {
            next = node?.Next;
            return;
        }

        DebugTools.Assert((contact.Flags & ContactFlags.PreInit) == 0);
        // Contact flag might be None here as CollideContacts() might destroy the contact after having removed the PreInit flag

        var fixtureA = contact.FixtureA!;
        var fixtureB = contact.FixtureB!;
        var bodyA = contact.BodyA!;
        var bodyB = contact.BodyB!;
        var aUid = contact.EntityA;
        var bUid = contact.EntityB;
        contact.Flags |= ContactFlags.Deleting;

        if (contact.IsTouching)
        {
            var eventStarted = _measureContactFilter ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            var ev1 = new EndCollideEvent(aUid, bUid, contact.FixtureAId, contact.FixtureBId, fixtureA, fixtureB, bodyA, bodyB);
            var ev2 = new EndCollideEvent(bUid, aUid, contact.FixtureBId, contact.FixtureAId, fixtureB, fixtureA, bodyB, bodyA);
            RaiseLocalEvent(aUid, ref ev1);
            RaiseLocalEvent(bUid, ref ev2);
            if (_measureContactFilter)
                _contactFilterSample.EndEvents += System.Diagnostics.Stopwatch.GetTimestamp() - eventStarted;
        }

        var wakeStarted = _measureContactFilter ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (contact.Manifold.PointCount > 0 && contact.FixtureA?.Hard == true && contact.FixtureB?.Hard == true)
        {
            if (bodyA.CanCollide && !TerminatingOrDeleted(aUid))
                SetAwake((aUid, bodyA), true);

            if (bodyB.CanCollide && !TerminatingOrDeleted(bUid))
                SetAwake((bUid, bodyB), true);
        }
        if (_measureContactFilter)
            _contactFilterSample.Wake += System.Diagnostics.Stopwatch.GetTimestamp() - wakeStarted;

        // Fetch next node AFTER all event raising has finished.
        // This ensures that we actually get the next node in case the linked list was modified by the events that were
        // raised
        next = node?.Next;

        var mutationStarted = _measureContactFilter ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        // Remove from the world
        RemoveWorldContact(contact);

        // Remove from body 1
        DebugTools.Assert(fixtureA.Contacts.ContainsKey(fixtureB));
        fixtureA.Contacts.Remove(fixtureB);
        DebugTools.Assert(bodyA.Contacts.Contains(contact.BodyANode.Value));
        bodyA.Contacts.Remove(contact.BodyANode);

        // Remove from body 2
        DebugTools.Assert(fixtureB.Contacts.ContainsKey(fixtureA));
        fixtureB.Contacts.Remove(fixtureA);
        DebugTools.Assert(bodyB.Contacts.Contains(contact.BodyBNode.Value));
        bodyB.Contacts.Remove(contact.BodyBNode);

        contact.Flags = ContactFlags.Deleted;
        _contactPool.Return(contact);
        if (_measureContactFilter)
        {
            _contactFilterSample.Mutations += System.Diagnostics.Stopwatch.GetTimestamp() - mutationStarted;
            _contactFilterSample.Removed++;
        }
    }

    internal void CollideContacts() => CollideContacts(default);

    // Specialize the hot loop so ordinary ticks have no per-contact local-scope branch.
    private interface IContactCursor
    {
        void Prepare(SharedPhysicsSystem physics, Contact[] buffer, ref int count);
        Contact? Next(Contact? successor, ulong revision);
    }

    private readonly struct WorldContactCursor : IContactCursor
    {
        public void Prepare(SharedPhysicsSystem physics, Contact[] buffer, ref int count) { }
        public Contact? Next(Contact? successor, ulong revision) => successor;
    }

    private struct LocalContactCursor(HashSet<EntityUid> bodies, int budget) : IContactCursor
    {
        private Contact[]? _buffer;
        private int _count;
        private int _index;
        private ulong _revision;

        public void Prepare(SharedPhysicsSystem physics, Contact[] buffer, ref int count)
        {
            // Count dormant links too. A single body's adjacency can be larger than the active list.
            foreach (var uid in bodies)
            {
                if (!physics.PhysicsQuery.TryComp(uid, out var body))
                    return;

                budget -= body.ContactCount;
                if (budget < 0)
                    return;

                foreach (var contact in body.Contacts)
                {
                    if (contact.MapNode.List != physics._activeContacts)
                        continue;

                    // If both endpoints are in the set, collect the pair only from A.
                    if (contact.EntityA == uid || !bodies.Contains(contact.EntityA))
                        buffer[count++] = contact;
                }
            }

            // Match the global append order even after dormant contacts have been reactivated.
            buffer.AsSpan(0, count).Sort(static (a, b) => a.ActiveOrder.CompareTo(b.ActiveOrder));
            _buffer = buffer;
            _count = count;
            _revision = physics._activeContactRevision;
        }

        public Contact? Next(Contact? successor, ulong revision)
        {
            // Callbacks and dormancy changes invalidate the snapshot. Continue at the
            // successor captured before the mutation, just like global traversal.
            if (_buffer == null || revision != _revision)
                return successor;

            return _index == _count ? null : _buffer[_index++];
        }
    }

    private static bool HasEarlyRefilter(Contact? node)
    {
        for (var i = 0; i < 128 && node != null; i++, node = node.NextActiveContact)
            if ((node.Flags & ContactFlags.Filter) != 0)
                return true;
        return false;
    }

    private enum OverlapResult : byte { Recheck, Keep, Exclude }

    // Only classify contacts. Do not write to bodies, flags or adjacency lists in a worker.
    private readonly record struct OverlapJob(SharedPhysicsSystem System, Contact[] Contacts, OverlapResult[] Results, SubstepScope Scope, int Slice)
        : IParallelJobWithCaller
    {
        // Fewer work items for large world passes. Balance the final batch on the caller.
        public int BatchSize => Slice;

        public void ExecuteRange(int start, int end)
        {
            Span<CachedPhysicsPose<Matrix3x2>> poses = stackalloc CachedPhysicsPose<Matrix3x2>[PhysicsPoseCacheSize];
            poses.Clear();
            for (var i = start; i < end; i++)
            {
                var contact = Contacts[i];
                if (!contact.Enabled || !Scope.Includes(contact))
                {
                    Results[i] = OverlapResult.Exclude;
                    continue;
                }
                // Results start at Recheck even if a worker fails partway through its range.
                if ((contact.Flags & (ContactFlags.Grid | ContactFlags.Filter)) != 0 ||
                    contact.BodyA is not { CanCollide: true } a || contact.BodyB is not { CanCollide: true } b ||
                    contact.XformA is not { } xa || contact.XformB is not { } xb ||
                    xa.MapID == MapId.Nullspace || xb.MapID == MapId.Nullspace)
                    continue;

                // Sleeping bodies on dynamic carriers cannot enter the static-grid
                // sleep list. The original loop would skip this pair unchanged.
                if (!HasAwakeContactBody(a, b) && (contact.Flags & ContactFlags.ValidateDormant) == 0)
                {
                    if ((contact.Flags & ContactFlags.PreInit) == 0 &&
                        (xa.GridUid is not { } grid ||
                         System.PhysicsQuery.TryComp(grid, out var carrier) && carrier.BodyType != BodyType.Static))
                        Results[i] = OverlapResult.Exclude;
                    continue;
                }

                if (xa.Broadphase is not { } ba || xb.Broadphase is not { } bb ||
                    xa.MapUid is not { } map || xb.MapUid != map ||
                    contact.FixtureA is not { ProxyCount: > 0 } fa || contact.FixtureB is not { ProxyCount: > 0 } fb ||
                    (uint)contact.ChildIndexA >= fa.Proxies.Length || (uint)contact.ChildIndexB >= fb.Proxies.Length)
                    continue;

                var boxA = fa.Proxies[contact.ChildIndexA].AABB;
                var boxB = fb.Proxies[contact.ChildIndexB].AABB;
                if (ba.Uid != bb.Uid)
                {
                    if (!System.XformQuery.HasComp(ba.Uid) || !System.XformQuery.HasComp(bb.Uid))
                        continue;
                    boxA = System.GetContactBroadphaseMatrix(ba.Uid, poses).TransformBox(boxA);
                    boxB = System.GetContactBroadphaseMatrix(bb.Uid, poses).TransformBox(boxB);
                }
                if (boxA.Intersects(boxB))
                    Results[i] = OverlapResult.Keep;
            }
        }
    }

    // Large, read-only overlap classifications. Never wait for work which is
    // still in the pool queue. A late helper may join a subsequent dispatch,
    // but only after it has acquired the gate for that dispatch.
    private sealed class AssistedOverlap
    {
        private const int Helpers = 2;
        private const int Chunk = 512;
        private readonly object _gate = new();
        private int _queued;
        private int _active;
        private bool _open;
        private OverlapJob _job;
        private int _limit;
        private int _next;
        private Exception? _error;

        public void Run(OverlapJob job, int count)
        {
            lock (_gate)
            {
                _job = job;
                _limit = count;
                _next = 0;
                _error = null;
                _open = true;
                while (_queued < Helpers)
                {
                    if (!System.Threading.ThreadPool.UnsafeQueueUserWorkItem(
                            static owner => owner.Help(), this, preferLocal: false))
                        break;
                    _queued++;
                }
            }

            try
            {
                Drain();
            }
            finally
            {
                lock (_gate)
                {
                    _open = false;
                    while (_active != 0)
                        System.Threading.Monitor.Wait(_gate);
                    _job = default;
                }
            }
            if (_error != null)
                throw new InvalidOperationException("Contact overlap classification failed", _error);
        }

        private void Help()
        {
            lock (_gate)
            {
                _queued--;
                if (!_open)
                    return;
                _active++;
            }

            Exception? error = null;
            try
            {
                Drain();
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                lock (_gate)
                {
                    _error ??= error;
                    if (--_active == 0 && !_open)
                        System.Threading.Monitor.Pulse(_gate);
                }
            }
        }

        private void Drain()
        {
            while (true)
            {
                var start = System.Threading.Interlocked.Add(ref _next, Chunk) - Chunk;
                if (start >= _limit)
                    return;
                _job.ExecuteRange(start, Math.Min(_limit, start + Chunk));
            }
        }
    }

    private readonly AssistedOverlap _assistedOverlap = new();

    private OverlapResult[] _overlapResults = Array.Empty<OverlapResult>();

    private bool CollideContacts(SubstepScope scope)
    {
        var budget = _activeContacts.Count / 4;
        if (scope.Bodies is { } bodies && !scope.Complement && bodies.Count <= budget)
            return CollideContacts(scope, new LocalContactCursor(bodies, budget));

        return CollideContacts(scope, new WorldContactCursor());
    }

    private bool CollideContacts<TCursor>(SubstepScope scope, TCursor cursor) where TCursor : struct, IContactCursor
    {
        var diagnostic = DiagnosticTiming;
        var started = diagnostic != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        // Due to the fact some contacts may be removed (and we need to update this array as we iterate).
        // the length may not match the actual contact count, hence we track the index.
        var contacts = ArrayPool<Contact>.Shared.Rent(_activeContacts.Count);
        var index = 0;
        ContactStatus[]? status = null;
        FixedArray4<Vector2>[]? worldPoints = null;
        var previousMeasure = _measureContactFilter;
        var previousSample = _contactFilterSample;
        _measureContactFilter = DetailedDiagnostics && diagnostic != null;
        _contactFilterSample = default;
        var localCount = 0;
        var activeAtStart = _activeContacts.Count;
        var dormantAtStart = _dormantGridContactCount;
        try
        {
            var callbacksRan = false;

            // Cross-grid pairs repeatedly use the same broadphase world transforms.
            // Contact callbacks may move/reparent those grids, so invalidate before every callback.
            Span<CachedPhysicsPose<Matrix3x2>> broadphasePoses =
                stackalloc CachedPhysicsPose<Matrix3x2>[PhysicsPoseCacheSize];
            broadphasePoses.Clear();

            // Compact accepted contacts in place, always behind the read cursor.
            cursor.Prepare(this, contacts, ref localCount);
            var nextContact = _activeContacts.First?.Value;

            // Full-world and coarse passes visit the entire list in order. Discard
            // speculative overlap results after any callback or change of order.
            const int assistedThreshold = 6144;
            var classified = 0;
            if ((scope.Complement && activeAtStart >= 1536 ||
                 scope.Bodies == null && activeAtStart >= assistedThreshold && !HasEarlyRefilter(nextContact)) &&
                _netMan.IsServer &&
                !_measureContactFilter && _parallel.ParallelProcessCount >= 8)
            {
                if (activeAtStart >= assistedThreshold)
                    localCount = CopyOrdered(contacts);
                else
                    for (var node = nextContact; node != null; node = node.NextActiveContact)
                        contacts[localCount++] = node;
                if (_overlapResults.Length < localCount)
                    _overlapResults = new OverlapResult[Math.Max(localCount, _overlapResults.Length * 2)];
                else
                    Array.Clear(_overlapResults, 0, localCount);
                var job = new OverlapJob(this, contacts, _overlapResults, scope, 256);
                if (localCount >= assistedThreshold)
                    _assistedOverlap.Run(job, localCount);
                else
                    _parallel.ProcessNow(job, localCount);
                classified = localCount;
            }
            var ordinal = 0;
            while (true)
            {
                Contact contact;
                if (classified > 0 && !callbacksRan)
                {
                    if (ordinal == classified)
                        break;
                    contact = contacts[ordinal];
                    switch (_overlapResults[ordinal++])
                    {
                        case OverlapResult.Exclude:
                            continue;
                        case OverlapResult.Keep:
                            contact.Flags &= ~(ContactFlags.PreInit | ContactFlags.Island | ContactFlags.ValidateDormant);
                            contacts[index++] = contact;
                            continue;
                    }
                }
                else if (cursor.Next(nextContact, _activeContactRevision) is { } current)
                    contact = current;
                else
                    break;

                // Capture the successor before any callback. Once a callback
                // runs, resume ordinary live traversal from this exact node.
                nextContact = contact.NextActiveContact;

                if (_measureContactFilter) _contactFilterSample.Visited++;
                if (!contact.Enabled || !scope.Includes(contact))
                {
                    if (_measureContactFilter) _contactFilterSample.Excluded++;
                    continue;
                }

                var flags = contact.Flags;
                // A newly validated contact can now participate in the solver.
                if ((flags & ContactFlags.PreInit) != 0)
                    contact.Flags = flags &= ~ContactFlags.PreInit;

                var bodyA = contact.BodyA!;
                var bodyB = contact.BodyB!;

                // Do not try to collide disabled bodies
                if (!bodyA.CanCollide || !bodyB.CanCollide)
                {
                    callbacksRan = true;
                    broadphasePoses.Clear();
                    DestroyContact(contact);
                    continue;
                }

                var xformA = contact.XformA!;
                var xformB = contact.XformB!;
                if (_measureContactFilter)
                {
                    if (xformA.GridUid == null || xformB.GridUid == null)
                        _contactFilterSample.MapPairs++;
                    else if (xformA.GridUid == xformB.GridUid)
                        _contactFilterSample.SameGrid++;
                    else
                        _contactFilterSample.CrossGrid++;
                }

                if (xformA.MapID == MapId.Nullspace || xformB.MapID == MapId.Nullspace)
                {
                    callbacksRan = true;
                    broadphasePoses.Clear();
                    DestroyContact(contact);
                    continue;
                }

                // Ordinary dormant pairs can skip fixture lookup. Explicit invalidation also
                // retains one geometry pass after movement/proxy changes without an impulse.
                var needsFilter = (flags & ContactFlags.Filter) != 0;
                var validateDormant = (flags & ContactFlags.ValidateDormant) != 0;
                if (!needsFilter && !validateDormant && !HasAwakeContactBody(bodyA, bodyB))
                {
                    if (_measureContactFilter) _contactFilterSample.Sleeping++;
                    SleepFilteredContact(contact);
                    continue;
                }

                var fixtureA = contact.FixtureA!;
                var fixtureB = contact.FixtureB!;
                var indexA = contact.ChildIndexA;
                var indexB = contact.ChildIndexB;
                var uidA = contact.EntityA;
                var uidB = contact.EntityB;

                if (needsFilter)
                {
                    // Filtering can raise PreventCollideEvent.
                    broadphasePoses.Clear();
                    callbacksRan = true;
                    var refilterStarted = _measureContactFilter ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    var rejected = !ShouldCollide(fixtureA, fixtureB) ||
                        !ShouldCollideSlow(uidA, uidB, bodyA, bodyB, fixtureA, fixtureB, xformA, xformB) ||
                        !ShouldCollideJoints(uidA, uidB);
                    if (_measureContactFilter)
                    {
                        _contactFilterSample.Refilter += System.Diagnostics.Stopwatch.GetTimestamp() - refilterStarted;
                        _contactFilterSample.Refiltered++;
                    }
                    if (rejected)
                    {
                        callbacksRan = true;
                        broadphasePoses.Clear();
                        DestroyContact(contact);
                        continue;
                    }

                    // Clear the filtering flag.
                    contact.Flags &= ~ContactFlags.Filter;
                    if (!validateDormant && !HasAwakeContactBody(bodyA, bodyB))
                    {
                        if (_measureContactFilter) _contactFilterSample.Sleeping++;
                        SleepFilteredContact(contact);
                        continue;
                    }
                }

                if (xformA.MapUid == null || xformA.MapUid != xformB.MapUid)
                {
                    callbacksRan = true;
                    broadphasePoses.Clear();
                    DestroyContact(contact);
                    continue;
                }

                // Special-case grid contacts.
                if ((contact.Flags & ContactFlags.Grid) != 0x0)
                {
                    var geometryStarted = _measureContactFilter ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    var gridABounds = fixtureA.Shape.ComputeAABB(GetPhysicsTransform(uidA, xformA), 0);
                    var gridBBounds = fixtureB.Shape.ComputeAABB(GetPhysicsTransform(uidB, xformB), 0);
                    var intersects = gridABounds.Intersects(gridBBounds);
                    if (_measureContactFilter)
                    {
                        _contactFilterSample.Geometry += System.Diagnostics.Stopwatch.GetTimestamp() - geometryStarted;
                        _contactFilterSample.GeometryChecks++;
                    }

                    if (!intersects)
                    {
                        callbacksRan = true;
                        broadphasePoses.Clear();
                        DestroyContact(contact);
                    }
                    else
                    {
                        // Grid contact is still alive.
                        contact.Flags &= ~(ContactFlags.Island | ContactFlags.ValidateDormant);
                        AppendFilteredContact(ref contacts, ref index, contact);
                    }

                    continue;
                }

                // A fixture may have been detached from its broadphase since the last pass.
                // Its contacts must end normally, including EndCollide events and world list cleanup.
                if (fixtureA.ProxyCount == 0 || fixtureB.ProxyCount == 0)
                {
                    callbacksRan = true;
                    broadphasePoses.Clear();
                    DestroyContact(contact);
                    continue;
                }

                var proxiesA = fixtureA.Proxies;
                if ((uint) indexA >= proxiesA.Length)
                {
                    Log.Error($"Found invalid contact index of {indexA} on {contact.FixtureAId} / {ToPrettyString(uidA)}, expected {proxiesA.Length}");
                    callbacksRan = true;
                    broadphasePoses.Clear();
                    DestroyContact(contact);
                    continue;
                }

                var proxiesB = fixtureB.Proxies;
                if ((uint) indexB >= proxiesB.Length)
                {
                    Log.Error($"Found invalid contact index of {indexB} on {contact.FixtureBId} / {ToPrettyString(uidB)}, expected {proxiesB.Length}");
                    callbacksRan = true;
                    broadphasePoses.Clear();
                    DestroyContact(contact);
                    continue;
                }

                var proxyA = proxiesA[indexA];
                var proxyB = proxiesB[indexB];
                var overlap = false;
                var overlapStarted = _measureContactFilter ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

                // We can have cross-broadphase proxies hence need to change them to worldspace
                if (xformA.Broadphase is { } broadphaseA && xformB.Broadphase is { } broadphaseB)
                {
                    if (broadphaseA.Uid == broadphaseB.Uid)
                    {
                        overlap = proxyA.AABB.Intersects(proxyB.AABB);
                    }
                    else
                    {
                        // TODO maybe change this? Needs benchmarking.
                        // Instead of transforming both boxes (which enlarges both aabbs), maybe just transform one box.
                        // I.e. use (matrixA * invMatrixB).TransformBox(). Or (invMatrixB * matrixA), whichever is correct.
                        // Alternatively, maybe just directly construct the relative transform matrix?
                        var proxyAWorldAABB = GetContactBroadphaseMatrix(broadphaseA.Uid, broadphasePoses).TransformBox(proxyA.AABB);
                        var proxyBWorldAABB = GetContactBroadphaseMatrix(broadphaseB.Uid, broadphasePoses).TransformBox(proxyB.AABB);
                        overlap = proxyAWorldAABB.Intersects(proxyBWorldAABB);
                    }
                }
                if (_measureContactFilter)
                {
                    _contactFilterSample.Geometry += System.Diagnostics.Stopwatch.GetTimestamp() - overlapStarted;
                    _contactFilterSample.GeometryChecks++;
                }

                // Here we destroy contacts that cease to overlap in the broad-phase.
                if (!overlap)
                {
                    callbacksRan = true;
                    broadphasePoses.Clear();
                    DestroyContact(contact);
                    continue;
                }

                // Contact is actually going to live for manifold generation and solving.
                // This can also short-circuit above for grid contacts.
                contact.Flags &= ~(ContactFlags.Island | ContactFlags.ValidateDormant);
                AppendFilteredContact(ref contacts, ref index, contact);
            }

            status = ArrayPool<ContactStatus>.Shared.Rent(index);
            worldPoints = ArrayPool<FixedArray4<Vector2>>.Shared.Rent(index);
            diagnostic?.Invoke("contacts.filter_and_prune", System.Diagnostics.Stopwatch.GetTimestamp() - started, index);
            if (classified > 0)
                diagnostic?.Invoke("counter.physics.contacts.parallel_candidates", 0, classified);
            if (_measureContactFilter)
                RecordContactFilterSample(diagnostic!, activeAtStart, dormantAtStart);
            _measureContactFilter = false;

            // Update contacts all at once.
            started = diagnostic != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            callbacksRan |= BuildManifolds(contacts, index, status, worldPoints);
            diagnostic?.Invoke("contacts.manifolds_and_wake", System.Diagnostics.Stopwatch.GetTimestamp() - started, index);

            // Single-threaded so content doesn't need to worry about race conditions.
            started = diagnostic != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            var eventContacts = 0;
            for (var i = 0; i < index; i++)
            {
                var contactStatus = status[i];
                if (contactStatus is ContactStatus.Touching or ContactStatus.NoContact)
                    continue;

                var contact = contacts[i];

                // It's possible the contact was disabled above if DestroyContact lead to even more being destroyed.
                if (!contact.Enabled)
                {
                    continue;
                }

                callbacksRan = true;
                eventContacts++;
                RunContactEvents(contactStatus, contact, worldPoints[i]);
            }

            diagnostic?.Invoke("contacts.content_events", System.Diagnostics.Stopwatch.GetTimestamp() - started, eventContacts);
            return callbacksRan;
        }
        finally
        {
            _measureContactFilter = previousMeasure;
            _contactFilterSample = previousSample;
            // Content callbacks can throw. Always return scratch buffers, and do
            // not let the shared array pool retain contact/body graphs afterwards.
            Array.Clear(contacts, 0, Math.Min(Math.Max(index, localCount), contacts.Length));
            ArrayPool<Contact>.Shared.Return(contacts);
            if (status != null) ArrayPool<ContactStatus>.Shared.Return(status);
            if (worldPoints != null) ArrayPool<FixedArray4<Vector2>>.Shared.Return(worldPoints);
        }
    }

    private static void AppendContact(ref Contact[] contacts, ref int count, Contact contact)
    {
        // Filtering/teardown callbacks may register more contacts than existed
        // when this pass started. Grow scratch storage instead of overrunning it.
        if (count == contacts.Length)
        {
            var larger = ArrayPool<Contact>.Shared.Rent(checked(contacts.Length * 2));
            contacts.AsSpan(0, count).CopyTo(larger);
            Array.Clear(contacts, 0, count);
            ArrayPool<Contact>.Shared.Return(contacts);
            contacts = larger;
        }
        contacts[count++] = contact;
    }

    // Allows controlled engine benchmarks to compare the equivalent uncached path.
    internal bool CacheContactBroadphaseTransforms = true;

    private Matrix3x2 GetContactBroadphaseMatrix(EntityUid uid, Span<CachedPhysicsPose<Matrix3x2>> poses)
    {
        if (!CacheContactBroadphaseTransforms)
            return _transform.GetWorldMatrix(XformQuery.GetComponent(uid));
        ref var cached = ref poses[uid.Id & (PhysicsPoseCacheSize - 1)];
        if (cached.Entity != uid || uid == EntityUid.Invalid)
            cached = new(uid, _transform.GetWorldMatrix(XformQuery.GetComponent(uid)));
        return cached.Value;
    }

    private static bool HasAwakeContactBody(PhysicsComponent bodyA, PhysicsComponent bodyB)
    {
        return (bodyA.Awake && bodyA.BodyType != BodyType.Static) ||
               (bodyB.Awake && bodyB.BodyType != BodyType.Static);
    }

    internal void RunContactEvents(ContactStatus status, Contact contact, FixedArray4<Vector2> worldPoint)
    {
        switch (status)
        {
            case ContactStatus.StartTouching:
            {
                if (!contact.IsTouching) return;

                var fixtureA = contact.FixtureA!;
                var fixtureB = contact.FixtureB!;
                var bodyA = contact.BodyA!;
                var bodyB = contact.BodyB!;
                var uidA = contact.EntityA;
                var uidB = contact.EntityB;
                var points = new FixedArray2<Vector2>(worldPoint[0], worldPoint[1]);
                var worldNormal = worldPoint[2];

                var ev1 = new StartCollideEvent(uidA, uidB, contact.FixtureAId, contact.FixtureBId, fixtureA, fixtureB, bodyA, bodyB, points, contact.Manifold.PointCount, worldNormal);
                var ev2 = new StartCollideEvent(uidB, uidA, contact.FixtureBId, contact.FixtureAId, fixtureB, fixtureA, bodyB, bodyA, points, contact.Manifold.PointCount, worldNormal);

                RaiseLocalEvent(uidA, ref ev1, true);
                RaiseLocalEvent(uidB, ref ev2, true);
                break;
            }
            case ContactStatus.Touching:
                break;
            case ContactStatus.EndTouching:
            {
                var fixtureA = contact.FixtureA;
                var fixtureB = contact.FixtureB;

                // If something under StartCollideEvent potentially nukes other contacts (e.g. if the entity is deleted)
                // then we'll just skip the EndCollide.
                if (fixtureA == null || fixtureB == null) return;

                var bodyA = contact.BodyA!;
                var bodyB = contact.BodyB!;
                var uidA = contact.EntityA;
                var uidB = contact.EntityB;

                var ev1 = new EndCollideEvent(uidA, uidB, contact.FixtureAId, contact.FixtureBId, fixtureA, fixtureB, bodyA, bodyB);
                var ev2 = new EndCollideEvent(uidB, uidA, contact.FixtureBId, contact.FixtureAId, fixtureB, fixtureA, bodyB, bodyA);

                RaiseLocalEvent(uidA, ref ev1);
                RaiseLocalEvent(uidB, ref ev2);
                break;
            }
            case ContactStatus.NoContact:
                break;
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    // For small server jobs the worker handoff can cost more than the contact work.
    // Count moved proxies or candidate contacts, before splitting them into batches.
    private const int InlineContactLimit = 256;

    internal bool ShouldProcessContactsInline(int count) => count <= InlineContactLimit && _netMan.IsServer;

    private bool BuildManifolds(Contact[] contacts, int count, ContactStatus[] status, FixedArray4<Vector2>[] worldPoints)
    {
        if (count == 0)
            return false;

        using var _mz = _prof.Group("Generate Manifolds");
        var wake = ArrayPool<bool>.Shared.Rent(count);
        try
        {
            var job = new ManifoldsJob
            {
                Physics = this,
                Status = status,
                WorldPoints = worldPoints,
                Contacts = contacts,
                Wake = wake,
            };

            if (ShouldProcessContactsInline(count))
                job.ExecuteRange(0, count);
            else
                _parallel.ProcessNow(job, count);

            // Can't do this during UpdateContacts due to IoC threading issues.
            var wokeBody = false;
            for (var i = 0; i < count; i++)
            {
                var shouldWake = wake[i];
                if (!shouldWake) continue;

                var contact = contacts[i];
                var bodyA = contact.BodyA!;
                var bodyB = contact.BodyB!;
                var aUid = contact.EntityA;
                var bUid = contact.EntityB;

                wokeBody |= !bodyA.Awake || !bodyB.Awake;
                SetAwake((aUid, bodyA), true);
                SetAwake((bUid, bodyB), true);
            }
            return wokeBody;
        }
        finally { ArrayPool<bool>.Shared.Return(wake); }
    }

    private record struct ManifoldsJob : IParallelBulkRobustJob
    {
        public int BatchSize => ContactsPerThread;

        public SharedPhysicsSystem Physics;

        public Contact[] Contacts;
        public ContactStatus[] Status;
        public FixedArray4<Vector2>[] WorldPoints;
        public bool[] Wake;

        public void ExecuteRange(int startIndex, int endIndex)
        {
            // A body can appear in many pairs. During this job its world pose is read-only.
            Span<CachedPhysicsPose<Transform>> poses = stackalloc CachedPhysicsPose<Transform>[PhysicsPoseCacheSize];
            poses.Clear();
            for (var i = startIndex; i < endIndex; i++)
                Physics.UpdateContact(Contacts, i, Status, Wake, WorldPoints, poses);
        }
    }

    private Transform GetContactPose(EntityUid uid, Span<CachedPhysicsPose<Transform>> poses)
    {
        ref var cached = ref poses[uid.Id & (PhysicsPoseCacheSize - 1)];
        if (cached.Entity != uid || uid == EntityUid.Invalid)
            cached = new(uid, GetPhysicsTransform(uid));
        return cached.Value;
    }

    private void UpdateContact(Contact[] contacts, int index, ContactStatus[] status, bool[] wake,
        FixedArray4<Vector2>[] worldPoints, Span<CachedPhysicsPose<Transform>> poses)
    {
        var contact = contacts[index];

        // TODO: Temporary measure. When Box2D 3.0 comes out expect a major refactor
        // of everything
        // It's okay past sloth it can't hurt you anymore.
        // This can happen if DestroyContact is called and content deletes contacts that were already processed.
        if (!contact.Enabled)
        {
            status[index] = ContactStatus.NoContact;
            wake[index] = false;
            return;
        }

        var bodyATransform = GetContactPose(contact.EntityA, poses);
        var bodyBTransform = GetContactPose(contact.EntityB, poses);

        var contactStatus = contact.Update(bodyATransform, bodyBTransform, out wake[index]);
        status[index] = contactStatus;

        if (contactStatus == ContactStatus.StartTouching)
        {
            var points = new FixedArray4<Vector2>();
            contact.GetWorldManifold(bodyATransform, bodyBTransform, out var worldNormal, points.AsSpan);
            // Use the 3rd Vector2 as the world normal, 4th is blank.
            points[2] = worldNormal;
            worldPoints[index] = points;
        }
    }

    /// <summary>
    /// Is there a joint blocking collision between these bodies.
    /// </summary>
    internal bool ShouldCollideJoints(Entity<JointComponent?> entA, Entity<JointComponent?> entB)
    {
        // Does a joint prevent collision?
        // if one of them doesn't have jointcomp then they can't share a common joint.
        // otherwise, only need to iterate over the joints of one component as they both store the same joint.
        if (JointQuery.Resolve(entA.Owner, ref entA.Comp, false) && JointQuery.HasComp(entB))
        {
            foreach (var joint in entA.Comp.Joints.Values)
            {
                // Check if either: the joint even allows collisions OR the other body on the joint is actually the other body we're checking.
                if (!joint.CollideConnected && (entB.Owner == joint.BodyAUid || entB.Owner == joint.BodyBUid))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Used to prevent bodies from colliding; may lie depending on joints.
    /// </summary>
    internal bool ShouldCollideSlow(
        EntityUid uid,
        EntityUid other,
        PhysicsComponent body,
        PhysicsComponent otherBody,
        Fixture fixture,
        Fixture otherFixture,
        TransformComponent xform,
        TransformComponent otherXform)
    {
        if (((body.BodyType & (BodyType.Kinematic | BodyType.Static)) != 0 &&
             (otherBody.BodyType & (BodyType.Kinematic | BodyType.Static)) != 0) ||
            // Kinematic controllers can't collide.
            (fixture.Hard && body.BodyType == BodyType.KinematicController &&
             otherFixture.Hard && otherBody.BodyType == BodyType.KinematicController))
        {
            return false;
        }

        if (fixture.Hard && otherFixture.Hard)
        {
            // Prevent self-propelling entities. I.e., prevent a fixture on a static child entity from propelling the
            // parent forwards.
            // TODO Add recursive parent checks, without somehow killing performance.
            if (uid == other)
                return false;

            if (other == xform.ParentUid && body.BodyType == BodyType.Static)
                return false;

            if (uid == otherXform.ParentUid && otherBody.BodyType == BodyType.Static)
                return false;
        }

        // Joints already handled before the contact pair is made.

        var preventCollideMessage = new PreventCollideEvent(uid, other, body, otherBody, fixture, otherFixture);
        RaiseLocalEvent(uid, ref preventCollideMessage);

        if (preventCollideMessage.Cancelled)
            return false;

        preventCollideMessage = new PreventCollideEvent(other, uid, otherBody, body, otherFixture, fixture);
        RaiseLocalEvent(other, ref preventCollideMessage);

        if (preventCollideMessage.Cancelled)
            return false;

        return true;
    }

    /// <summary>
    /// Will destroy all contacts and queue for rebuild.
    /// Useful if you have one that may no longer be relevant and don't want to destroy it directly.
    /// </summary>
    public void RegenerateContacts(Entity<PhysicsComponent?> entity)
    {
        if (!PhysicsQuery.Resolve(entity.Owner, ref entity.Comp))
            return;

        _broadphase.RegenerateContacts(entity);
    }

    /// <summary>
    /// Returns the number of touching contacts this entity has.
    /// </summary>
    /// <param name="ignoredFixtureId">Fixture we should ignore if applicable</param>
    [Pure]
    public int GetTouchingContacts(Entity<FixturesComponent?> entity, string? ignoredFixtureId = null)
    {
        if (!_fixturesQuery.Resolve(entity.Owner, ref entity.Comp))
            return 0;

        var count = 0;

        foreach (var (id, fixture) in entity.Comp.Fixtures)
        {
            if (ignoredFixtureId == id)
                continue;

            foreach (var contact in fixture.Contacts.Values)
            {
                if (!contact.IsTouching)
                    continue;

                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Returns all of this entity's contacts.
    /// </summary>
    [Pure]
    public ContactEnumerator GetContacts(Entity<FixturesComponent?> entity, bool includeDeleting = false)
    {
        _fixturesQuery.Resolve(entity.Owner, ref entity.Comp);
        return new ContactEnumerator(entity.Comp, includeDeleting);
    }
}

public record struct ContactEnumerator
{
    public static readonly ContactEnumerator Empty = new(null);

    private Dictionary<string, Fixture>.ValueCollection.Enumerator _fixtureEnumerator;
    private Dictionary<Fixture, Contact>.ValueCollection.Enumerator _contactEnumerator;

    /// <summary>
    /// Also include deleting contacts.
    /// This typically includes the current contact if you're invoking this in the eventbus for an EndCollideEvent.
    /// </summary>
    public bool IncludeDeleting;

    public ContactEnumerator(FixturesComponent? fixtures, bool includeDeleting = false)
    {
        IncludeDeleting = includeDeleting;

        if (fixtures == null || fixtures.Fixtures.Count == 0)
        {
            this = Empty;
            return;
        }

        _fixtureEnumerator = fixtures.Fixtures.Values.GetEnumerator();
        _fixtureEnumerator.MoveNext();
        _contactEnumerator = _fixtureEnumerator.Current.Contacts.Values.GetEnumerator();
    }

    public bool MoveNext([NotNullWhen(true)] out Contact? contact)
    {
        if (!_contactEnumerator.MoveNext())
        {
            if (!_fixtureEnumerator.MoveNext())
            {
                contact = null;
                return false;
            }

            _contactEnumerator = _fixtureEnumerator.Current.Contacts.Values.GetEnumerator();
            return MoveNext(out contact);
        }

        contact = _contactEnumerator.Current;

        if (!IncludeDeleting && contact.Deleting)
            return MoveNext(out contact);

        return true;
    }
}

internal enum ContactStatus : byte
{
    NoContact = 0,
    StartTouching = 1,
    Touching = 2,
    EndTouching = 3,
}
