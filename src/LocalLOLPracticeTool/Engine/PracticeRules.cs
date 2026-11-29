using System;
using System.Collections.Generic;
using System.Numerics;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The training ground's rules: health, mana, cooldowns and damage.
///
/// <para><b>What is real and what is not.</b> Mana costs, cast ranges and cast times are Riot's own numbers,
/// read out of the champion record bin (<see cref="ReyEngine.Formats.Characters.ChampionSpellData"/>). Damage is NOT
/// in the client: Riot computes it on the server, and the client only carries the tooltip strings. The numbers below
/// are the published rank-5 values expressed as AD/AP ratios, so the training ground hits for the right ballpark while
/// staying honest about being an approximation — every one of them is marked.</para>
/// </summary>
internal sealed class PracticeRules
{
    /// <summary>One thing that happened to the dummy, for the HUD's floating numbers and for the log.</summary>
    public readonly record struct DamageEvent(float Amount, Vector3 At, float Time, string Source);

    // ---- the champion: level 18 Fiora, no items (base stats only) --------------------------------------
    public const int Level = 18;
    public float MaxHealth { get; } = 2450f;
    public float Health { get; private set; }
    public float MaxMana { get; } = 1040f;
    public float Mana { get; private set; }
    public float AttackDamage => 125f;
    public float AttackSpeed { get; } = 1.0f;
    public float MoveSpeed { get; } = 345f;
    public float HealthRegenPerSecond { get; } = 8.5f;
    public float ManaRegenPerSecond { get; } = 11f;

    /// <summary>What each slot costs and when it comes back. Filled from the champion bin when it loaded.</summary>
    public sealed record Slot(string Key, float Mana, float CastTime, float Range)
    {
        public float Cooldown => 1f;
    }

    public IReadOnlyList<Slot> Slots => _slots;
    private readonly Slot[] _slots =
    [
        // Fiora's published rank-5 costs, used until the champion bin supplies the authored ones
        new Slot("Q", 45f, 0.25f, 400f),
        new Slot("W", 50f, 0.75f, 0f),
        new Slot("E", 40f, 0f, 0f),
        new Slot("R", 100f, 0.25f, 500f),
    ];

    private readonly float[] _cooldownLeft = new float[4];

    // ---- the dummy: the practice tool's own, unkillable by design -------------------------------------
    /// <summary>The practice panel's "infinite mana" switch: mana is refilled to the maximum every tick.</summary>
    public bool InfiniteMana { get; set; }

    /// <summary>The practice panel's "no cooldowns" switch: every cooldown is cleared as soon as it starts.</summary>
    public bool NoCooldowns { get; set; }

    public const float DummyMaxHealth = 10000f;
    public float DummyHealth { get; private set; } = DummyMaxHealth;
    public bool DummyInvulnerable { get; set; }
    public float DummyRegenPerSecond { get; } = 0f;

    private readonly List<DamageEvent> _events = new();
    public IReadOnlyList<DamageEvent> Events => _events;
    public float TotalDamage { get; private set; }
    public int HitCount { get; private set; }

    public PracticeRules()
    {
        Health = MaxHealth;
        Mana = MaxMana;
    }

    /// <summary>Replaces a slot's authored numbers when the champion bin had them.</summary>
    public void SetSlot(int index, float mana, float castTime, float range)
    {
        if (index < 0 || index >= _slots.Length) return;
        _slots[index] = new Slot(_slots[index].Key,
            mana >= 0f ? mana : _slots[index].Mana,
            castTime >= 0f ? castTime : _slots[index].CastTime,
            range > 0f ? range : _slots[index].Range);
    }

    public float CooldownLeft(int slot) => slot is >= 0 and < 4 ? _cooldownLeft[slot] : 0f;
    public float ManaCost(int slot) => slot is >= 0 and < 4 ? _slots[slot].Mana : 0f;
    public bool IsReady(int slot) => CooldownLeft(slot) <= 0f && Mana >= ManaCost(slot);

    /// <summary>Spends the mana and starts the cooldown. False when the slot was not ready (nothing is spent).</summary>
    public bool Cast(int slot)
    {
        if (!IsReady(slot)) return false;
        Mana -= _slots[slot].Mana;
        _cooldownLeft[slot] = _slots[slot].Cooldown;
        return true;
    }

    /// <summary>Resets every cooldown — the practice tool's "no cooldowns" button and its reset.</summary>
    public void ResetCooldowns()
    {
        Array.Clear(_cooldownLeft);
        Mana = MaxMana;
    }

    public void ResetDummy()
    {
        DummyHealth = DummyMaxHealth;
        TotalDamage = 0f;
        HitCount = 0;
        _events.Clear();
        EndMark();
        EndHealing();
        _empowerUntil = 0;
    }

    /// <summary>Advances timers and regeneration. <paramref name="now"/> is the run clock, for event stamps.</summary>
    public void Update(float dt, float now, Vector3? actorPosition = null)
    {
        for (int i = 0; i < _cooldownLeft.Length; i++)
            if (_cooldownLeft[i] > 0f) _cooldownLeft[i] = MathF.Max(0f, _cooldownLeft[i] - dt);

        Health = MathF.Min(MaxHealth, Health + HealthRegenPerSecond * dt);
        if (_markUntil > 0 && now >= _markUntil)
        {
            for (int side = 1; side <= 8; side <<= 1)
                if ((_vitals & side) == 0) VitalExpired?.Invoke(VitalName(side));
            EndMark();
        }
        if (_healUntil > 0)
        {
            float elapsed = Math.Clamp(_healUntil - (now - dt), 0, dt);
            if (actorPosition is { } p && Vector2.DistanceSquared(new(p.X, p.Z), new(_healAt.X, _healAt.Z)) <= 600f * 600f)
            {
                Health = MathF.Min(MaxHealth, Health + 130f * elapsed);
                if (elapsed > 0 && now >= _nextHealPulse)
                {
                    _nextHealPulse = now + 1;
                    HealPulse?.Invoke(p);
                }
            }
            if (now >= _healUntil) EndHealing();
        }
        if (InfiniteMana) Mana = MaxMana;
        else Mana = MathF.Min(MaxMana, Mana + ManaRegenPerSecond * dt);
        if (NoCooldowns) Array.Clear(_cooldownLeft);
        if (DummyRegenPerSecond > 0f) DummyHealth = MathF.Min(DummyMaxHealth, DummyHealth + DummyRegenPerSecond * dt);

        // floating numbers live a second and a half in the HUD
        _events.RemoveAll(e => now - e.Time > 1.5f);
    }

    /// <summary>A basic attack lands: AD, no crit in the practice tool's default state.</summary>
    private int _empoweredAttacks;
    public bool HasEmpoweredAttack(float now) => _empoweredAttacks > 0 && now < _empowerUntil;
    private float _empowerUntil, _markUntil;
    private int _vitals;
    private float _healUntil;
    private float _nextHealPulse;
    private Vector3 _healAt;
    public event Action? MarkStarted, MarkEnded, HealingStarted, HealingEnded;
    public event Action<string>? VitalBroken, VitalExpired;
    public event Action<Vector3>? HealPulse;

    private void EndMark()
    {
        if (_markUntil > 0) MarkEnded?.Invoke();
        _markUntil = 0;
        _vitals = 0;
    }

    private void EndHealing()
    {
        if (_healUntil > 0) HealingEnded?.Invoke();
        _healUntil = 0;
    }

    // Authored Basic emitter offsets: NW=(+415,0,0), SE=(-415,0,0),
    // NE=(0,0,+415), SW=(0,0,-415).
    private static string VitalName(int side) => side switch { 1 => "NW", 2 => "SE", 4 => "NE", _ => "SW" };

    public void ApplyBasicAttack(Vector3 at, Vector3 attacker, float now)
    {
        float damage = AttackDamage;
        if (now < _empowerUntil && _empoweredAttacks > 0 && --_empoweredAttacks == 0)
            damage *= 2f;
        Deal(damage, at, now, "AA");
        StrikeVital(attacker - at, at, now);
    }

    private void StrikeVital(Vector3 offset, Vector3 at, float now)
    {
        if (now >= _markUntil || (offset.X == 0 && offset.Z == 0)) return;
        int side = MathF.Abs(offset.X) > MathF.Abs(offset.Z)
            ? (offset.X > 0 ? 1 : 2) : (offset.Z > 0 ? 4 : 8);
        if ((_vitals & side) == 0)
        {
            _vitals |= side;
            Deal(0.03f * DummyMaxHealth, at, now, "R");
            VitalBroken?.Invoke(VitalName(side));
        }
        if (_vitals == 15 || DummyHealth == 0)
        {
            int broken = BitOperations.PopCount((uint)_vitals);
            EndMark();
            EndHealing();
            _healAt = at;
            // Rank 3 values from FioraR: 5s full duration, +1s per additional vital.
            _healUntil = now + 1 + broken;
            _nextHealPulse = now;
            HealingStarted?.Invoke();
        }
    }

    /// <summary>
    /// A spell lands. These are the published rank-5 values as ratios — Riot's real formula is server-side:
    /// Q 2 x (0.95 AD + 25), W is a parry (no damage), E adds 40 + 0.25 AD to the next two attacks, R's four vitals
    /// are 4 x 3% max health each.
    /// </summary>
    public void ApplySpell(int slot, Vector3 at, Vector3 attacker, bool hit, float now)
    {
        switch (slot)
        {
            case 0 when hit:
                Deal(0.95f * AttackDamage + 25f, at, now, "Q");
                StrikeVital(attacker - at, at, now);
                break;
            case 1 when hit:
                Deal(250f, at, now, "W");
                StrikeVital(attacker - at, at, now);
                break;
            case 2: _empoweredAttacks = 2; _empowerUntil = now + 4f; break;
            case 3:
                EndMark();
                _markUntil = now + 8f;
                MarkStarted?.Invoke();
                break;
        }
    }

    private void Deal(float amount, Vector3 at, float now, string source)
    {
        if (amount <= 0f) return;
        if (!DummyInvulnerable)
        {
            float before = DummyHealth;
            DummyHealth = MathF.Max(0f, DummyHealth - amount);
            amount = before - DummyHealth;
        }
        TotalDamage += amount;
        HitCount++;
        _events.Add(new DamageEvent(amount, at, now, source));
    }
}
