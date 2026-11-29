using System;
using System.Numerics;

namespace LocalLOLPracticeTool.Engine;

/// <summary>The ordinary FioraWMissile. Its SpellObject specifies fixed speed, width,
/// CastOnHit and DestroyOnMovementComplete. The W targeter displays a 750-unit segment.</summary>
internal sealed class RiposteMissile(Vector3 origin, Vector2 direction)
{
    public const float Range = 750f;
    public const float Width = 70f;
    public const float Speed = 3200f;

    private float _distance;
    private bool _hit;
    public bool Finished => _distance >= Range;
    public Matrix4x4 Transform => Matrix4x4.CreateRotationY(MathF.Atan2(direction.X, direction.Y)) *
        Matrix4x4.CreateTranslation(origin + new Vector3(direction.X * _distance, 100f, direction.Y * _distance));

    public bool Advance(float dt, Vector3 target)
    {
        float previous = _distance;
        _distance = MathF.Min(Range, _distance + Speed * dt);
        var offset = new Vector2(target.X - origin.X, target.Z - origin.Z);
        float along = Vector2.Dot(offset, direction);
        if (_hit || along < previous || along > _distance ||
            (offset - along * direction).LengthSquared() > Width * Width) return false;
        _hit = true;
        return true;
    }
}
