using System;
using System.Collections.Generic;
using System.Numerics;
using ReyEngine.Formats.Animation;
using ReyEngine.Formats.MapGeo;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The champion as a unit that walks, stops and swings — the piece the editor's preview harness deliberately does not
/// have ("no collision, no cooldowns, no damage").
///
/// <para>Movement is A* over the map's own navgrid, one waypoint at a time, at the champion's move speed; the facing
/// follows the direction of travel; the animation is picked by what the unit is doing and advanced on the same clock
/// the renderer uses. Everything here is authored-space (the renderer mirrors X when it draws).</para>
/// </summary>
internal sealed class PracticeActor
{
    private readonly Queue<Vector3> _waypoints = new();

    public Vector3 Position { get; private set; }
    public float Yaw { get; private set; }
    public float MoveSpeed { get; set; } = 345f;
    public float AttackRange { get; set; } = 175f;
    public float AttackSpeed { get; set; } = 0.7f;

    /// <summary>The clip being played and how far into it, in seconds.</summary>
    public string Clip { get; private set; } = "idle";
    public float ClipTime { get; private set; }
    public int SwingSequence { get; private set; }

    public Vector3? AttackTarget { get; private set; }

    /// <summary>The unit to swing at once the walk that closes the distance is over. Kept apart from
    /// <see cref="AttackTarget"/> because <see cref="MoveTo"/> clears that one — the order used to be lost the
    /// moment the champion started walking, so an attack from out of range never landed.</summary>
    private Vector3? _attackAfterMove;
    public bool IsMoving => _waypoints.Count > 0;
    public int WaypointsLeft => _waypoints.Count;

    /// <summary>A cast or a swing owns the animation until its clip ends; movement waits for it.</summary>
    private float _busyUntil;
    private string _busyClip = "";

    private Vector3 _lungeEnd;
    private float _lungeSpeed;
    private Action? _lungeLanded;
    public bool IsLunging => _lungeLanded is not null;

    public void Place(Vector3 position, float yaw)
    {
        _lungeLanded = null;
        _riposte = null;
        Position = position;
        Yaw = yaw;
        _attackCooldown = 0;
        _attackAfterMove = null;
        _busyClip = "";
        ClipTime = 0f;
        _waypoints.Clear();
        AttackTarget = null;
        SetClip("idle");
    }

    /// <summary>Walks to a point along the navgrid. Returns the number of legs; 0 when there is no route.</summary>
    public int MoveTo(NavGrid? nav, Vector3 target)
    {
        CancelSwing();
        _waypoints.Clear();
        AttackTarget = null;
        _attackAfterMove = null;
        if (nav is null) { _waypoints.Enqueue(target); return 1; }

        var start = IsLunging ? _lungeEnd : Position;
        var path = NavGridPath.FindPath(nav, start, target);
        if (path.Count == 0)
        {
            if (_busyClip.Length == 0) SetClip("idle");
            return 0;
        }
        for (int i = 1; i < path.Count; i++) _waypoints.Enqueue(path[i]);
        if (_waypoints.Count == 0) _waypoints.Enqueue(path[0]);
        return _waypoints.Count;
    }

    /// <summary>Attacks a unit: walks into range first when it is out of reach.</summary>
    public bool Attack(NavGrid? nav, Vector3 target)
    {
        if (_attackAfterMove == target && (IsSwing || IsMoving))
            return Flat(Position, target) <= AttackRange;
        AttackTarget = target;
        if (Flat(Position, target) > AttackRange)
        {
            // stop just short of the target, not on top of it
            var direction = Vector3.Normalize(new Vector3(target.X - Position.X, 0f, target.Z - Position.Z));
            var stop = target - direction * (AttackRange * 0.85f);
            if (nav is not null) stop = NavGridPath.SnapToWalkable(nav, stop);
            MoveTo(nav, stop);
            _attackAfterMove = target;
            return false;
        }
        _waypoints.Clear();
        _attackAfterMove = target;
        if (_busyClip.Length == 0) BeginSwing();
        return true;
    }

    public void Lunge(NavGrid? nav, Vector3 aim, float range, float fullRangeDuration, Action landed)
    {
        Stop();
        _lungeEnd = Position;
        _lungeSpeed = range / MathF.Max(0.01f, fullRangeDuration);
        _lungeLanded = landed;
        var offset = new Vector3(aim.X - Position.X, 0, aim.Z - Position.Z);
        float distance = offset.Length();
        if (distance < 1f) return;
        var direction = offset / distance;
        Yaw = MathF.Atan2(direction.X, direction.Z);
        distance = MathF.Min(range, distance);
        for (int i = 1; i <= 16; i++)
        {
            var next = Position + direction * (distance * i / 16f);
            if (nav is not null && !NavGridPath.HasLineOfWalk(nav, _lungeEnd, next)) break;
            _lungeEnd = next;
        }
    }

    private void AdvanceLunge(float dt, NavGrid? nav)
    {
        if (_lungeLanded is not { } landed) return;
        var remaining = new Vector3(_lungeEnd.X - Position.X, 0, _lungeEnd.Z - Position.Z);
        float distance = remaining.Length();
        float step = _lungeSpeed * dt;
        bool arrived = distance <= step;
        if (arrived) Position = _lungeEnd;
        else Position += remaining * (step / distance);
        if (nav is not null) Position = Position with { Y = NavGridPath.GroundHeight(nav, Position) };
        if (!arrived) return;
        _lungeLanded = null;
        landed();
    }

    public float SampleTime(AnimationClip? clip) =>
        IsParrying && clip is not null ? Math.Min(ClipTime, Math.Max(0, clip.Duration - 0.001f)) :
        IsSwing && clip is not null ? ClipTime * clip.Duration / _busyUntil : ClipTime;

    public void Stop()
    {
        CancelSwing();
        _waypoints.Clear();
        AttackTarget = null;
        _attackAfterMove = null;
        if (_busyClip.Length == 0) SetClip("idle");
    }

    public const float ParryDuration = 0.75f;
    private Action? _riposte;
    public bool IsParrying => _busyClip == "spell2_in";

    public void BeginParry(Vector2 direction, Action release)
    {
        if (direction.LengthSquared() > 0) Yaw = MathF.Atan2(direction.X, direction.Y);
        _riposte = release;
        PlayOneShot("spell2_in", ParryDuration);
    }

    public void PlayOneShot(string clip, float duration)
    {
        ClipTime = 0f;
        _busyClip = clip;
        _busyUntil = duration;
        SetClip(clip);
    }

    /// <summary>Advances the unit. <paramref name="dt"/> is seconds; the caller uses the same value for the renderer.</summary>
    public void Update(float dt, NavGrid? nav, Func<string, AnimationClip?> clipOf)
    {
        AdvanceLunge(dt, nav);
        _attackCooldown = MathF.Max(0, _attackCooldown - dt);
        // a clip that owns the animation runs to its end before anything else moves
        if (_busyClip.Length > 0)
        {
            ClipTime += dt;
            if (IsSwing && !_swingLanded && ClipTime >= _busyUntil * (0.2f / 1.45f))
            {
                _swingLanded = true;
                SwingLanded?.Invoke();
            }
            var busyClip = clipOf(_busyClip);
            float length = IsSwing || IsParrying ? _busyUntil : busyClip?.Duration ?? _busyUntil;
            if (ClipTime >= length)
            {
                if (IsParrying)
                {
                    var elapsed = ClipTime - length;
                    PlayOneShot("spell2", clipOf("spell2")?.Duration ?? 0);
                    ClipTime = elapsed;
                    var riposte = _riposte;
                    _riposte = null;
                    riposte?.Invoke();
                    return;
                }
                _busyClip = "";
                ClipTime = 0f;
                SetClip(IsMoving ? RunClip : "idle");
            }
            else return;
            // a held attack order keeps swinging at the unit until something else is ordered
            if (_attackAfterMove is { } held && Flat(Position, held) <= AttackRange) { BeginSwing(); return; }
        }

        if (AttackTarget is { } target && Flat(Position, target) <= AttackRange)
        {
            BeginSwing();
            return;
        }

        if (_attackAfterMove is { } pending)
        {
            if (Flat(Position, pending) <= AttackRange) { BeginSwing(); return; }
            if (_waypoints.Count == 0) _attackAfterMove = null;   // the walk ended out of reach: drop the order
        }

        if (_waypoints.Count > 0)
        {
            var next = _waypoints.Peek();
            var delta = new Vector3(next.X - Position.X, 0f, next.Z - Position.Z);
            float distance = delta.Length();
            float step = MoveSpeed * dt;
            if (distance <= step || distance < 1f)
            {
                Position = next;
                _waypoints.Dequeue();
            }
            else
            {
                var direction = delta / distance;
                Position += direction * step;
                Yaw = MathF.Atan2(direction.X, direction.Z);
            }
            if (nav is not null) Position = new Vector3(Position.X, NavGridPath.GroundHeight(nav, Position), Position.Z);
            SetClip(RunClip);
            ClipTime += dt;
            return;
        }

        if (Clip is not ("idle" or "idle3")) SetClip("idle");
        ClipTime += dt;
        if (clipOf(Clip) is { Duration: > 0 } idle && ClipTime >= idle.Duration)
        {
            float remainder = ClipTime % idle.Duration;
            SetClip(Random.Shared.Next(10) < 7 ? "idle" : "idle3");
            ClipTime = remainder;
        }
    }

    /// <summary>Raised when a swing actually lands (part-way into the attack clip), so the rules layer can deal damage.</summary>
    public Action? SwingLanded { get; set; }

    private bool IsSwing => _busyClip is "attack1" or "attack2";
    private bool _useSecondSwing;
    private bool _swingLanded;
    private float _attackCooldown;

    private void CancelSwing()
    {
        if (!IsSwing) return;
        if (!_swingLanded) _attackCooldown = 0;
        _busyClip = "";
        SetClip("idle");
    }

    public Action? SwingStarted { get; set; }

    private void BeginSwing()
    {
        if (_attackCooldown > 0) return;
        _waypoints.Clear();
        if (_attackAfterMove is { } target) Yaw = MathF.Atan2(target.X - Position.X, target.Z - Position.Z);
        ClipTime = 0f;
        _swingLanded = false;
        _busyClip = _useSecondSwing ? "attack2" : "attack1";
        _useSecondSwing = !_useSecondSwing;
        _busyUntil = 1f / MathF.Max(0.1f, AttackSpeed);
        _attackCooldown = _busyUntil;
        SetClip(_busyClip);
        SwingSequence++;
        SwingStarted?.Invoke();
        AttackTarget = null;
    }

    private string RunClip => MoveSpeed < 380f ? "run" : "runfast";

    private void SetClip(string name)
    {
        if (Clip == name) return;
        Clip = name;
        if (name is "idle" or "idle3" or "run" or "runfast") ClipTime = 0f;
    }

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));
}
