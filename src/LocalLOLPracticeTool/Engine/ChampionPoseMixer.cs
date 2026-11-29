using System;
using System.Collections.Generic;
using System.Numerics;
using ReyEngine.Formats.Animation;
using ReyEngine.Formats.Skeletons;
using JointPose = (System.Numerics.Quaternion Rotation, System.Numerics.Vector3 Translation, System.Numerics.Vector3 Scale);

namespace LocalLOLPracticeTool.Engine;

/// <summary>Blend joint-local poses before composing their hierarchy, including when
/// another order interrupts a blend. The sword and its hand inherit the same parent pose.</summary>
internal sealed class ChampionPoseMixer
{
    private readonly SkeletonIndex _index;
    private readonly Dictionary<uint, JointPose> _sample = new();
    private readonly JointPose[] _displayed, _source;
    private readonly Matrix4x4[] _globals, _palette;
    private readonly bool[] _done;
    private bool _hasPose;
    private readonly int _leftElbow = -1, _leftHand = -1, _pelvis = -1;

    public ChampionPoseMixer(SkeletonAsset skeleton, bool tuckIdleHand = false)
    {
        _index = SkeletonIndex.For(skeleton);
        if (tuckIdleHand)
        {
            _leftElbow = Array.FindIndex(_index.ById, j => j?.Name == "L_Elbow");
            _leftHand = Array.FindIndex(_index.ById, j => j?.Name == "L_Hand");
            _pelvis = Array.FindIndex(_index.ById, j => j?.Name == "Pelvis");
        }
        int count = _index.MaxId + 1;
        _displayed = new JointPose[count];
        _source = new JointPose[count];
        _globals = new Matrix4x4[count];
        _done = new bool[count];
        _palette = BonePalette.Bind(_index.PaletteLength);
    }

    public void BeginTransition() => _displayed.CopyTo(_source, 0);

    public Matrix4x4[] Sample(AnimationClip? clip, float time, float blend, bool resting = false, float elbowBlend = 1f)
    {
        _sample.Clear();
        clip?.Evaluate(time, _sample, _index.BindLocal);
        foreach (var joint in _index.Skeleton.Joints)
        {
            _displayed[joint.Id] = _sample.TryGetValue(joint.AnimHash, out var trs) ? trs :
                _index.BindLocal(joint.AnimHash) ?? (Quaternion.Identity, Vector3.Zero, Vector3.One);
        }
        if (resting && _leftElbow >= 0 && _leftHand >= 0 && _pelvis >= 0)
            TuckRestingHand();
        if (_hasPose && (blend < 1f || (_leftElbow >= 0 && elbowBlend < 1f)))
        {
            foreach (var joint in _index.Skeleton.Joints)
            {
                float amount = joint.Id == _leftElbow ? Math.Min(blend, elbowBlend) : blend;
                if (amount >= 1f) continue;
                var from = _source[joint.Id];
                var to = _displayed[joint.Id];
                _displayed[joint.Id] = (Quaternion.Slerp(from.Rotation, to.Rotation, amount),
                    Vector3.Lerp(from.Translation, to.Translation, amount), Vector3.Lerp(from.Scale, to.Scale, amount));
            }
        }
        Array.Clear(_done);
        var influences = _index.Skeleton.Influences;
        for (int i = 0; i < _palette.Length; i++)
        {
            int id = influences.Count > 0 ? influences[i] : i;
            if ((uint)id < (uint)_globals.Length && _index.ById[id] is { } joint)
                _palette[i] = joint.InverseBindTransform * Global(id);
        }
        _hasPose = true;
        return _palette;
    }

    private void TuckRestingHand()
    {
        Array.Clear(_done);
        Vector3 elbow = Global(_leftElbow).Translation;
        Vector3 wrist = Global(_leftHand).Translation;
        Vector3 relative = wrist - Global(_pelvis).Translation;
        // In this idle the wrist crosses the waist behind the bow. Idle3 turns
        // the torso and brings the wrist clear, so let the authored pose take over.
        float weight = Math.Clamp((relative.X + 4f) / 8f, 0f, 1f)
            * Math.Clamp((-relative.Z - 6f) / 4f, 0f, 1f);
        if (weight <= 0f) return;
        int parent = _index.ById[_leftElbow]!.ParentId;
        if (!Matrix4x4.Invert(Global(parent), out var inverseParent)) return;
        Vector3 forearm = wrist - elbow;
        Vector3 target = forearm + new Vector3(-11f, 1.5f, 0f) * weight;
        Vector3 a = Vector3.TransformNormal(forearm, inverseParent);
        Vector3 b = Vector3.TransformNormal(target, inverseParent);
        if (a.LengthSquared() < 1e-6f || b.LengthSquared() < 1e-6f) return;
        a = Vector3.Normalize(a);
        b = Vector3.Normalize(b);
        var turn = new Quaternion(Vector3.Cross(a, b), 1f + Vector3.Dot(a, b));
        if (turn.LengthSquared() < 1e-6f) return;
        var pose = _displayed[_leftElbow];
        _displayed[_leftElbow] = (Quaternion.Normalize(Quaternion.Concatenate(pose.Rotation, turn)),
            pose.Translation, pose.Scale);
    }

    private Matrix4x4 Global(int id)
    {
        if (_done[id]) return _globals[id];
        var pose = _displayed[id];
        var matrix = SkeletonPose.Compose(pose.Translation, pose.Rotation, pose.Scale);
        int parent = _index.ById[id]!.ParentId;
        if ((uint)parent < (uint)_globals.Length && _index.ById[parent] is not null)
            matrix *= Global(parent);
        _done[id] = true;
        return _globals[id] = matrix;
    }
}
