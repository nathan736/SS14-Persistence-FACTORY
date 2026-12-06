using Content.Shared.StationTeleporter.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Server.StationTeleporter.Systems;

/// <summary>
/// Preloads the area around a teleporter's destination for players standing near it, so that stepping through the
/// portal doesn't force the server to send the whole destination area in a single tick.
/// </summary>
/// <remarks>
/// Each linked teleporter has a large non-blocking "preloadFixture" (see station_teleporter.yml / gateway.yml).
/// While a player is inside that zone, an invisible camera entity with its own eye is spawned at the destination and
/// only that player's session is subscribed to it (the same mechanism the admin camera uses). Every player gets their
/// own camera, so each one's view range depends only on how close they themselves are to the teleporter.
/// Collision events give an immediate response; a once-per-second reconcile in <see cref="UpdatePreload"/> cleans up
/// everything the events can miss (unlink, power loss, disconnect, deleted entities, relinks).
/// </remarks>
public sealed partial class StationTeleporterSystem
{
    [Dependency] private ViewSubscriberSystem _viewSubscriber = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedEyeSystem _eye = default!;

    /// <summary>Fixture id of the proximity zone. Must match the prototypes.</summary>
    private const string PreloadFixture = "preloadFixture";

    private static readonly EntProtoId PreloadCameraProto = "TeleporterPreloadCamera";

    /// <summary>Radius of the proximity zone in tiles. Must match the circle radius in the prototypes.</summary>
    private const float PreloadZoneRadius = 12f;

    /// <summary>
    /// PVS scale of a player's camera when they are at the edge of the zone. 1 is the normal view range, the engine
    /// clamps anything below 0.1.
    /// </summary>
    private const float PreloadMinScale = 0.2f;

    /// <summary>PVS scale of a player's camera when they are right at the teleporter.</summary>
    private const float PreloadMaxScale = 1f;

    /// <summary>How often each camera's range is recalculated.</summary>
    private static readonly TimeSpan PreloadScaleInterval = TimeSpan.FromMilliseconds(250);

    private TimeSpan _nextPreloadScaleTime = TimeSpan.Zero;

    /// <summary>
    /// (source teleporter, player entity) -> the session, the destination teleporter and the player's own camera.
    /// </summary>
    private readonly Dictionary<(EntityUid Source, EntityUid Player), (ICommonSession Session, EntityUid Destination, EntityUid Camera)> _preload = new();

    // Scratch collections reused by the reconcile pass to avoid per-second allocations.
    private readonly HashSet<(EntityUid, EntityUid)> _preloadSeen = new();
    private readonly List<(EntityUid Source, EntityUid Player)> _preloadStale = new();
    private readonly HashSet<EntityUid> _preloadContacts = new();

    [SubscribeLocalEvent]
    private void OnPreloadStartCollide(Entity<StationTeleporterComponent> ent, ref StartCollideEvent args)
    {
        if (args.OurFixtureId != PreloadFixture)
            return;

        if (!TryGetPreloadDestination(ent.Owner, out var destination))
            return;

        StartPreload(ent.Owner, args.OtherEntity, destination);
    }

    [SubscribeLocalEvent]
    private void OnPreloadEndCollide(Entity<StationTeleporterComponent> ent, ref EndCollideEvent args)
    {
        if (args.OurFixtureId != PreloadFixture)
            return;

        StopPreload((ent.Owner, args.OtherEntity));
    }

    private bool TryGetPreloadDestination(EntityUid source, out EntityUid destination)
    {
        if (Link.GetLink(source, out var link) && Pid.TryResolveId(link.Value, out var linked))
        {
            destination = linked.Owner;
            return true;
        }

        destination = default;
        return false;
    }

    private void StartPreload(EntityUid source, EntityUid player, EntityUid destination)
    {
        // Only real players need their view preloaded.
        if (!TryComp<ActorComponent>(player, out var actor))
            return;

        var key = (source, player);
        if (_preload.TryGetValue(key, out var existing))
        {
            if (existing.Session == actor.PlayerSession && existing.Destination == destination)
                return;

            // Relinked to a different destination, or the player reconnected on a new session.
            StopPreload(key);
        }

        // A camera that belongs to this player alone, attached to the destination teleporter so it follows its grid.
        // It starts at the range for the player's current distance, so the first view it builds is already small.
        var camera = SpawnAttachedTo(PreloadCameraProto, Transform(destination).Coordinates);
        _eye.SetPvsScale(new Entity<EyeComponent?>(camera, null), PreloadScaleFor(source, player));

        _preload[key] = (actor.PlayerSession, destination, camera);
        _viewSubscriber.AddViewSubscriber(camera, actor.PlayerSession);
    }

    private void StopPreload((EntityUid Source, EntityUid Player) key)
    {
        if (!_preload.Remove(key, out var entry))
            return;

        // Deleting the camera also drops the session's subscription to it.
        if (!TerminatingOrDeleted(entry.Camera))
            QueueDel(entry.Camera);
    }

    /// <summary>
    /// The camera range wanted for one player: small at the edge of the zone, growing as they get closer to the
    /// teleporter, so the destination fills in gradually while they walk up to it.
    /// </summary>
    private float PreloadScaleFor(EntityUid source, EntityUid player)
    {
        var distance = (_xforms.GetWorldPosition(player) - _xforms.GetWorldPosition(source)).Length();
        var closeness = 1f - Math.Clamp(distance / PreloadZoneRadius, 0f, 1f);
        return PreloadMinScale + (PreloadMaxScale - PreloadMinScale) * closeness;
    }

    /// <summary>
    /// Updates the range of every player's camera from that player's own distance to the teleporter.
    /// </summary>
    private void UpdatePreloadScales()
    {
        if (_preload.Count == 0 || _time.CurTime < _nextPreloadScaleTime)
            return;

        _nextPreloadScaleTime = _time.CurTime + PreloadScaleInterval;

        foreach (var ((source, player), entry) in _preload)
        {
            if (TerminatingOrDeleted(source) || TerminatingOrDeleted(player) || TerminatingOrDeleted(entry.Camera))
                continue;

            _eye.SetPvsScale(new Entity<EyeComponent?>(entry.Camera, null), PreloadScaleFor(source, player));
        }
    }

    /// <summary>
    /// Deletes cameras that were saved with a grid while a player was subscribed. Nobody is subscribed right after a
    /// load, so every camera found then is stale.
    /// </summary>
    private void ClearStalePreloadCameras()
    {
        var query = EntityQueryEnumerator<PreloadCameraComponent>();
        while (query.MoveNext(out var uid, out _))
        {
            QueueDel(uid);
        }
    }

    /// <summary>
    /// Reconciles subscriptions against who is actually inside a linked teleporter's zone right now.
    /// Called from <see cref="Update"/> on the existing one second interval.
    /// </summary>
    private void UpdatePreload()
    {
        _preloadSeen.Clear();

        // Only linked teleporters matter. A player who was already standing in the zone when the link formed
        // never raised StartCollide for it, so pick those up here.
        var query = EntityQueryEnumerator<StationTeleporterComponent, PhysicsComponent>();
        while (query.MoveNext(out var uid, out _, out var physics))
        {
            if (!Link.GetLink(uid, out _))
                continue;

            _preloadContacts.Clear();
            _physics.GetContactingEntities((uid, physics), _preloadContacts);
            if (_preloadContacts.Count == 0)
                continue;

            // Resolved once per teleporter, not once per contact.
            if (!TryGetPreloadDestination(uid, out var destination))
                continue;

            foreach (var other in _preloadContacts)
            {
                if (!HasComp<ActorComponent>(other))
                    continue;

                _preloadSeen.Add((uid, other));
                StartPreload(uid, other, destination);
            }
        }

        if (_preload.Count == 0)
            return;

        // Anything we are subscribed for but did not just see is stale: the player left, disconnected or was
        // deleted, or the teleporter lost its link, lost power or was deleted.
        _preloadStale.Clear();
        foreach (var key in _preload.Keys)
        {
            if (!_preloadSeen.Contains(key))
                _preloadStale.Add(key);
        }

        foreach (var key in _preloadStale)
        {
            StopPreload(key);
        }
    }
}

/// <summary>
/// Marks the invisible per-player cameras spawned by <see cref="StationTeleporterSystem"/> for destination preloading.
/// </summary>
[RegisterComponent]
public sealed partial class PreloadCameraComponent : Component;
