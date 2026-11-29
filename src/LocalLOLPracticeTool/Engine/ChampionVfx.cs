using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

using ReyEngine.Core.Assets;
using ReyEngine.Core.Decoding;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;
using ReyEngine.Formats.Animation;
using ReyEngine.Formats.Meshes;
using ReyEngine.Formats.Meta;
using ReyEngine.Formats.Shaders;
using ReyEngine.Formats.Skeletons;
using ReyEngine.Formats.Vfx;
using ReyEngine.Rendering.D3D11;
using ReyEngine.Rendering.Vfx;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// Fiora's own spell VFX, played live on the practice stage through Riot's particle shaders.
///
/// <para><b>Where the definitions come from.</b> Every <c>VfxSystemDefinitionData</c> in the skin closure
/// of <c>data/characters/fiora/skins/skin0.bin</c> - the bin itself plus every bin it LINKS (the
/// <c>fiora_multi_skins_*.bin</c> long-name bins hold the actual particle systems), walked with
/// <see cref="VfxSystemResolver"/>. Systems are keyed by the <c>particleName</c> the bin authors, which is
/// the name the spell scripts and the game's own component data use
/// (<c>Fiora_Base_Q_Slash_cas</c>, <c>Fiora_Base_R_Heal_Zone</c>, ...).</para>
///
/// <para><b>Where the sprites come from.</b> An emitter's texture fields are real WAD paths
/// (<c>assets/characters/fiora/skins/base/particles/*.tex</c>), so each reference is hashed with
/// <see cref="BinTexturePath.HashOfReference"/> and read straight out of <c>Fiora.wad.client</c>; a bare
/// file name (older data) falls back to a file-name index of this champion's own texture entries. Anything
/// that does not resolve logs once and is drawn as the shared soft-dot placeholder - a missing sprite can
/// never take the frame down.</para>
///
/// <para><b>Placement semantics.</b> <see cref="Spawn"/>'s matrix is a WORLD transform, exactly what
/// <see cref="VfxPlaybackItem.Transform"/> means: its translation is where the system stands, its rotation
/// is the system's own frame (cast direction, arbitrary-quad basis, emitter-position offsets). It is NOT
/// relative to the caster - a caller that wants "at the caster, facing the target" composes
/// <c>Matrix4x4.CreateRotationY(yaw) * Matrix4x4.CreateTranslation(casterPos)</c> itself. The same holds for
/// <see cref="Tick"/>'s camera position: it must be in the SAME space as the placements. This app's viewport
/// mirrors X (<c>PreviewSettings.MirrorX</c>), while the actor and the placements live in unmirrored world
/// space, so the camera has to be handed in mirrored as well: <c>(-cam.X, cam.Y, cam.Z)</c>.</para>
///
/// <para>Deliberately reuses the project's own playback stack rather than re-deriving one:
/// <see cref="VfxPlaybackSim.Create"/> builds the simulator (start delay, character semantics, emission
/// surfaces, placement tint), <see cref="VfxD3D11EmitterPipeline.Build"/> builds one pipeline per emitter,
/// and <see cref="ParticleQuadBuilder"/> packs the quads. What is NOT reused is
/// <see cref="D3D11ParticlePlayback"/>'s class: it owns one simulator and the renderer's single dynamic
/// vertex buffer, so two of them would overwrite each other's geometry every frame. This class packs every
/// live system into that one buffer in a single pass per frame instead.</para>
///
/// <para>Child particle systems (<c>childParticleSetDefinition</c>) are not spawned: the same limit
/// <see cref="D3D11ParticlePlayback"/> has, so the two hosts of the same stack agree. An emitter that is a
/// mesh primitive is supported (its .skn/.scb is decoded and drawn, skinning included).</para>
///
/// <para>Threading: everything - <see cref="Load"/>, <see cref="Spawn"/>, <see cref="Tick"/>,
/// <see cref="Clear"/> - belongs on the thread that owns the renderer, i.e. inside the render tick.</para>
/// </summary>
internal sealed class ChampionVfx : IDisposable
{
    /// <summary>The champion this component knows. One file, one champion: nothing here is generic, and a
    /// second champion is a second loader rather than a parameter that would pretend to be data-driven.</summary>
    private const string Champion = "Fiora";
    private const string ChampionWad = "Fiora.wad.client";

    /// <summary>The base skin's bin: the root of the VFX closure. It carries the <c>ResourceResolver</c>
    /// (74 spell-effect bindings) and links the multi-skin bins that actually hold the systems.</summary>
    private const string SkinBinPath = "data/characters/fiora/skins/skin0.bin";

    /// <summary>How many linked bins the closure walk may follow. Riot's own closure is one level deep; the
    /// guard is only here so a cyclic dependency cannot spin forever.</summary>
    private const int ClosureBinLimit = 64;

    /// <summary>Same ceiling <see cref="D3D11ParticlePlayback"/> uses, because it is the same shared dynamic
    /// buffer: quads past this are not drawn, and that is a frame-rate guard rather than a Riot rule.</summary>
    private const int MaxQuads = 20000;

    /// <summary>A bound on live systems, so holding down a spell key cannot accumulate materials without
    /// limit. The oldest one is retired first - the same thing the eye expects from a spawn cap.</summary>
    private const int MaxActive = 32;

    /// <summary>How long a system that has stopped emitting is kept alive for its last particles. Past the
    /// simulator's own natural duration plus this, and with nothing left to draw, it is retired.</summary>
    private const float RetireGraceSeconds = 1.5f;

    private readonly WadArchive _wad;
    /// <summary>Fallback for the shared sprites a champion WAD does not carry itself (Riot keeps most
    /// <c>assets/shared/particles</c> art in Global.wad.client). Null only when the data folder is unreadable.</summary>
    private readonly GameContent? _content;
    private readonly ShaderPreviewRenderer _renderer;
    private readonly ShaderCacheReader _cache;
    private readonly Action<string> _log;

    /// <summary>System name -> definition. Case-insensitive because the callers spell the spell names by
    /// hand, and a name that is not in here is logged rather than thrown.</summary>
    private readonly Dictionary<string, VfxSystemDefinition> _systems;

    /// <summary>Every .tex entry of <c>Fiora.wad.client</c>, by bare file name - the fallback for a
    /// definition that stores a name rather than a path.</summary>
    private readonly Dictionary<string, WadAssetEntry> _texturesByFileName;

    /// <summary>Decoded sprites by normalised reference, failures included (null), so a missing file costs
    /// one WAD read and one log line for the lifetime of the component.</summary>
    private readonly Dictionary<string, TextureImage?> _images = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<Active> _active = new();

    /// <summary>The live materials, kept only so <see cref="Clear"/> can retract exactly ours and leave the
    /// character, the map and the props alone.</summary>
    private readonly HashSet<PreviewMaterial> _materials = new();

    private VfxD3D11EmitterPipeline.Tocs? _tocs;
    private bool _tocsUnavailable;

    /// <summary>The frame's packed geometry, grown to the largest frame seen and reused.</summary>
    private PreviewVertex[] _verts = Array.Empty<PreviewVertex>();
    private uint[] _indices = Array.Empty<uint>();

    private bool _disposed;

    /// <summary>Every system name the load found, sorted - what a caller can log or offer.</summary>
    public IReadOnlyList<string> Systems { get; }

    private ChampionVfx(WadArchive wad, GameContent? content, ShaderPreviewRenderer renderer, ShaderCacheReader cache,
        Action<string> log, Dictionary<string, VfxSystemDefinition> systems, Dictionary<string, WadAssetEntry> texturesByFileName)
    {
        _wad = wad;
        _content = content;
        _renderer = renderer;
        _cache = cache;
        _log = log;
        _systems = systems;
        _texturesByFileName = texturesByFileName;
        Systems = systems.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // ------------------------------------------------------------------ load

    /// <summary>
    /// Opens <c>Fiora.wad.client</c> under <paramref name="gameDirectory"/> and reads the base skin's whole
    /// VFX closure. Null (with a line in <paramref name="log"/>) when the install has no Fiora WAD, no
    /// <c>skin0.bin</c> or no system at all - never an exception.
    /// </summary>
    public static ChampionVfx? Load(string? gameDirectory, HashDatabase hashes,
        ShaderPreviewRenderer renderer, ShaderCacheReader cache, Action<string> log, GameContent? content = null)
    {
        Action<string> say = log ?? (_ => { });
        if (hashes is null || renderer is null || cache is null)
        {
            say("vfx: Load needs a hash database, a renderer and a shader cache");
            return null;
        }

        WadArchive? wad = null;
        try
        {
            string? final = GameReferenceLibrary.FindFinalDirectory(gameDirectory);
            if (final is null)
            {
                say($"vfx: no DATA/FINAL under '{gameDirectory ?? "(no game directory)"}'");
                return null;
            }

            string wadPath = Path.Combine(final, "Champions", ChampionWad);
            if (!File.Exists(wadPath))
            {
                say("vfx: " + wadPath + " is missing");
                return null;
            }

            wad = WadArchive.Open(wadPath, new WadPathResolver(hashes));
            say($"vfx: {wad.Name} - {wad.Entries.Count} chunk(s), {wad.ResolvedCount} named");

            ulong skinHash = HashAlgorithms.WadPath(SkinBinPath);
            if (!wad.TryGetEntry(skinHash, out _))
            {
                say("vfx: " + SkinBinPath + " is not in " + ChampionWad);
                wad.Dispose();
                return null;
            }

            var systems = new Dictionary<uint, VfxSystemDefinition>();
            var visited = new HashSet<ulong> { skinHash };
            var queue = new Queue<ulong>();
            queue.Enqueue(skinHash);
            int bins = 0;

            while (queue.Count > 0 && bins < ClosureBinLimit)
            {
                ulong hash = queue.Dequeue();
                bins++;
                // the short name is for the log; the read must be recorded under the chunk's real path
                string? knownPath = hashes.TryGetPath(hash, out string resolved) ? resolved : null;
                string binName = knownPath is null ? $"0x{hash:x16}" : ShortName(knownPath);

                byte[] bytes;
                try { bytes = AssetReader.TryRead(wad, hash, knownPath ?? "")!; }
                catch (Exception ex)
                {
                    say($"vfx: {binName} unreadable: {ex.Message}");
                    continue;
                }

                int before = systems.Count;
                try
                {
                    foreach (var (key, system) in VfxSystemResolver.ExtractAll(bytes)) systems.TryAdd(key, system);
                }
                catch (Exception ex) { say($"vfx: {binName}: {ex.Message}"); }

                // M86: the systems live in bins the skin bin LINKS, so the whole chain is followed and
                // merged first-wins - the base skin's own definitions win over another skin's.
                try
                {
                    foreach (string dependency in VfxSystemResolver.ExtractDependencies(bytes))
                    {
                        string dep = NormalizePathVariable(dependency);
                        if (dep.Length == 0) continue;
                        ulong depHash = HashAlgorithms.WadPath(dep);
                        if (visited.Add(depHash) && wad.TryGetEntry(depHash, out _)) queue.Enqueue(depHash);
                    }
                }
                catch (Exception ex) { say($"vfx: {binName} dependencies: {ex.Message}"); }

                say($"vfx: {binName} - {systems.Count - before} new system(s), {systems.Count} total");
            }

            // particleName is what the spell scripts, the clip events and the game's component data all use.
            var byName = new Dictionary<string, VfxSystemDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (VfxSystemDefinition system in systems.Values)
            {
                if (string.IsNullOrWhiteSpace(system.Name)) continue;
                byName.TryAdd(system.Name.Trim(), system);
            }

            // The click-to-move indicator's system definition is not in any shipped WAD: Riot keeps that one in
            // the .scb the client compiles, so this program carries an equivalent definition of its own.
            if (EmbeddedSystems.Read() is { Length: > 0 } cursorBin)
                foreach (var (_, system) in VfxSystemResolver.ExtractAll(cursorBin))
                    byName[system.Name] = system;

            if (byName.Count == 0)
            {
                say("vfx: no VfxSystemDefinitionData in Fiora's skin0 closure");
                wad.Dispose();
                return null;
            }

            // A fallback index for definitions that name a file instead of a path. Built from the WAD's own
            // chunk table, so it needs no extra read and cannot disagree with what is actually installed.
            var texturesByFileName = new Dictionary<string, WadAssetEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (WadAssetEntry entry in wad.Entries)
            {
                if (!entry.IsResolved) continue;
                string path = entry.Path.Replace('\\', '/').ToLowerInvariant();
                if (!path.StartsWith("assets/characters/fiora/", StringComparison.Ordinal)) continue;
                if (!path.EndsWith(".tex", StringComparison.Ordinal)) continue;
                if (entry.DisplayName is { Length: > 0 } file) texturesByFileName.TryAdd(file, entry);
            }

            say($"vfx: {byName.Count} playable system(s) from {bins} bin(s), "
                + $"{texturesByFileName.Count} sprite file(s) indexed");
            return new ChampionVfx(wad, content, renderer, cache, say, byName, texturesByFileName);
        }
        catch (Exception ex)
        {
            say("vfx: " + ex.Message);
            wad?.Dispose();
            return null;
        }
    }

    // ------------------------------------------------------------------ spawn

    /// <summary>
    /// Plays <paramref name="systemName"/> at <paramref name="placement"/>, which is a WORLD transform (see
    /// the class remarks). <paramref name="startDelay"/> holds the whole system - emission, not just its
    /// first particle - for that many seconds, which is how a hit effect is timed off a cast frame.
    ///
    /// Returns false, with a log line, when the name is not in this build's data, when the transforms are
    /// not finite, or when no emitter of it produced a usable pipeline. Never throws.
    /// </summary>
    public bool Spawn(string systemName, Matrix4x4 placement, float startDelay = 0f, bool held = false, float boundObjectSize = 0)
    {
        if (_disposed) return false;
        if (string.IsNullOrWhiteSpace(systemName))
        {
            _log("vfx: Spawn with an empty system name");
            return false;
        }
        if (!float.IsFinite(placement.M41) || !float.IsFinite(placement.M42) || !float.IsFinite(placement.M43))
        {
            _log($"vfx: '{systemName}' was given a non-finite placement");
            return false;
        }
        if (!_systems.TryGetValue(systemName.Trim(), out VfxSystemDefinition? system))
        {
            _log($"vfx: '{systemName}' is not in Fiora's data ({_systems.Count} system(s) loaded)");
            return false;
        }

        try { return Play(system, placement, startDelay, held, boundObjectSize); }
        catch (Exception ex)
        {
            _log($"vfx: '{system.Name}' could not be played: {ex.Message}");
            return false;
        }
    }

    public void SetAttachmentTransform(string name, Matrix4x4 transform)
    {
        foreach (var active in _active)
        {
            if (!active.Item.System.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            active.Origin = transform.Translation;
            active.Sim.SetWorldTransform(transform);
        }
    }

    public void Stop(string name)
    {
        for (int i = _active.Count - 1; i >= 0; i--)
            if (_active[i].Item.System.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) Retire(i);
    }

    private bool Play(VfxSystemDefinition system, Matrix4x4 placement, float startDelay, bool held, float boundObjectSize)
    {
        VfxD3D11EmitterPipeline.Tocs? tocs = Tocs();
        if (tocs is null) return false;

        // One sprite per AUTHORED emitter, aligned to the definition's own list - the shape every
        // VfxPlaybackItem per-emitter list has. Decoded up front (and cached), so playback does no WAD read.
        var textures = new TextureImage?[system.Emitters.Count];
        var colorGradients = new TextureImage?[textures.Length];
        for (int i = 0; i < textures.Length; i++)
        {
            if (system.Emitters[i].TexturePath is { Length: > 0 } path) textures[i] = Image(path);
            if (system.Emitters[i].ParticleColorTexturePath is { Length: > 0 } gradient)
                colorGradients[i] = Image(gradient);
        }

        var item = new VfxPlaybackItem(system, placement, textures, EmitterColorTextures: colorGradients)
        {
            // M880/M881: the champion semantics this project's ability playback already uses - a single
            // particle bursts once instead of re-arming, and orientation follows Riot's own rules.
            EmitSingleOnce = true,
            CharacterSemantics = true,
            BoundObjectSize = system.Extras?.OverrideScaleCap is > 0f and var cap ? MathF.Min(boundObjectSize, cap) : boundObjectSize,
            StartDelay = MathF.Max(0f, startDelay),
        };

        VfxParticleSimulator? sim;
        try { sim = VfxPlaybackSim.Create(item); }
        catch (Exception ex)
        {
            _log($"vfx: '{system.Name}' would not simulate: {ex.Message}");
            return false;
        }
        if (sim is null)
        {
            _log($"vfx: '{system.Name}' authors no emitters");
            return false;
        }

        VfxPlaybackSim.ApplySimulationAssets(sim, item);

        var slices = new List<Slice>();
        int skipped = 0;
        // M709: the simulator's own emitter list, ordered by the authored draw order. Index and definition
        // stay in step by construction (SetSystem drops non-visual emitters, so the two lists differ).
        foreach (int index in Enumerable.Range(0, sim.Emitters.Count)
                     .OrderBy(i => VfxDrawOrder.KeyFor(sim.Emitters[i].Def)))
        {
            VfxEmitterDefinition emitter = sim.Emitters[index].Def;
            int geometryId = -1;
            try
            {
                VfxMeshAnimation? animation = null;
                if (emitter.IsMeshPrimitive)
                {
                    // M707: an untextured mesh primitive would be a door-sized card - draw nothing instead,
                    // exactly as the project's other hosts decide it.
                    if (SpriteFor("TEXTURE", emitter) is not { } meshSprite || VfxPlaybackSim.IsStandIn(meshSprite.Key))
                    {
                        skipped++;
                        continue;
                    }
                    if (DecodeMesh(emitter) is not { } decoded)
                    {
                        skipped++;
                        continue;
                    }
                    geometryId = _renderer.CreateMeshGeometry(decoded.Positions, decoded.Uvs,
                        decoded.Indices is { Length: > 0 } ? decoded.Indices : null);
                    if (geometryId < 0)
                    {
                        skipped++;
                        continue;
                    }
                    animation = decoded.Animation;
                }

                var log = new StringBuilder();
                PreviewMaterial? material = VfxD3D11EmitterPipeline.Build(
                    _renderer, _cache, tocs, emitter, sampler => SpriteFor(sampler, emitter), log);
                if (material is null)
                {
                    skipped++;
                    _log($"vfx: '{system.Name}' emitter '{emitter.Name}': no pipeline");
                    if (geometryId >= 0) _renderer.ReleaseMeshGeometry(geometryId);
                    continue;
                }

                if (geometryId >= 0)
                {
                    material.MeshGeometryId = geometryId;
                    material.UsesDynamicMesh = false;
                }

                _renderer.AddMaterial(material);
                _materials.Add(material);
                slices.Add(new Slice
                {
                    Material = material,
                    EmitterIndex = index,
                    Name = emitter.Name,
                    GeometryId = geometryId,
                    Animation = animation,
                });
            }
            catch (Exception ex)
            {
                skipped++;
                _log($"vfx: '{system.Name}' emitter '{emitter.Name}': {ex.Message}");
                if (geometryId >= 0) _renderer.ReleaseMeshGeometry(geometryId);
            }
        }

        if (slices.Count == 0)
        {
            _log($"vfx: '{system.Name}' produced no drawable emitter ({skipped} skipped)");
            return false;
        }

        // Grow-only, so a later spawn cannot shrink the buffer another system is still using this frame.
        _renderer.SetDynamicMesh(MaxQuads * 4, MaxQuads * 6);

        _active.Add(new Active { Item = item, Sim = sim, Slices = slices, Origin = placement.Translation, Held = held });
        while (_active.Count > MaxActive) Retire(Math.Max(0, _active.FindIndex(a => !a.Held)));

        _log($"vfx: '{system.Name}' at ({placement.M41:0.#}, {placement.M42:0.#}, {placement.M43:0.#})"
            + $" - {slices.Count} slice(s) of {sim.Emitters.Count} visual emitter(s)"
            + (skipped > 0 ? $", {skipped} skipped" : ""));
        return true;
    }

    // ------------------------------------------------------------------ frame

    /// <summary>
    /// Advances every live system by <paramref name="seconds"/> and repacks the renderer's shared dynamic
    /// vertex buffer for this frame. <paramref name="cameraPosition"/> is in the placements' own space (see
    /// the class remarks); it only builds the billboard basis, so a camera at the effect's own origin is
    /// handled rather than producing a degenerate quad.
    /// </summary>
    public void Tick(float seconds, Vector3 cameraPosition)
    {
        if (_disposed) return;

        // A stalled frame must not fast-forward a system past its own burst. The practice window already
        // clamps to 0.1 s; this is the component's own guard for a caller that does not.
        float dt = float.IsFinite(seconds) ? Math.Clamp(seconds, 0f, 0.25f) : 0f;
        if (dt > 0f) Advance(dt);

        if (_active.Count == 0) return;
        Pack(cameraPosition);
    }

    private void Advance(float dt)
    {
        for (int i = _active.Count - 1; i >= 0; i--)
        {
            Active active = _active[i];
            active.Age += dt;

            bool failed = false;
            try { active.Sim.Update(dt); }
            catch (Exception ex)
            {
                _log($"vfx: '{active.Item.System.Name}' simulation failed: {ex.Message}");
                failed = true;
            }

            if (failed) { Retire(i); continue; }
            if (active.Held) continue;

            // NaturalDuration is the editor's measure of one pass (start delay, emission window, last
            // particle's tail, capped at 30 s). Once it is spent the system stops emitting and its live
            // particles run out their linger; the materials go when there is nothing left to draw.
            float life = MathF.Max(1f, active.Sim.NaturalDuration);
            if (!active.Stopping && active.Age >= life)
            {
                active.Sim.Stop();
                active.Stopping = true;
            }
            if ((active.Stopping && active.Age >= life + RetireGraceSeconds && active.Sim.LiveParticleCount == 0)
                || active.Age > life + 5f)
            {
                Retire(i);
            }
        }
    }

    private void Pack(Vector3 cameraPosition)
    {
        int totalQuads = 0;
        foreach (Active active in _active)
        {
            foreach (Slice slice in active.Slices)
            {
                if (slice.IsMesh || (uint)slice.EmitterIndex >= (uint)active.Sim.Emitters.Count) continue;
                totalQuads += active.Sim.Emitters[slice.EmitterIndex].InstanceCount;
            }
        }
        totalQuads = Math.Min(totalQuads, MaxQuads);

        if (_verts.Length == 0 || _verts.Length < totalQuads * 4)
        {
            _verts = new PreviewVertex[Math.Max(totalQuads * 4, 256)];
            _indices = new uint[Math.Max(totalQuads * 6, 384)];
        }

        int vertexCursor = 0, indexCursor = 0;
        foreach (Active active in _active)
        {
            // One basis per system, from the camera to where the system stands. The renderer's quads are
            // camera-facing because quad_vs only projects (ParticleQuadBuilder.Basis' remarks).
            var (right, up, normal) = ParticleQuadBuilder.Basis(cameraPosition - active.Origin, Vector3.UnitY);

            foreach (Slice slice in active.Slices)
            {
                if ((uint)slice.EmitterIndex >= (uint)active.Sim.Emitters.Count)
                {
                    slice.Material.Visible = false;
                    continue;
                }
                VfxParticleSimulator.EmitterState emitter = active.Sim.Emitters[slice.EmitterIndex];

                if (slice.IsMesh)
                {
                    // M283: a mesh primitive draws its own geometry and takes none of the quad packing.
                    PreviewMaterial material = slice.Material;
                    material.Visible = emitter.InstanceCount > 0;
                    material.MeshInstances = emitter.Instances;
                    material.MeshInstanceCount = emitter.InstanceCount;
                    material.MeshRight = emitter.PlacementRight;
                    material.MeshUp = emitter.PlacementUp;
                    material.MeshForward = emitter.PlacementForward;
                    material.MeshUvOffset = emitter.Def.UvScrollRate * emitter.EmitterAge;
                    material.MeshUvOffsetMult = emitter.Def.TextureMultUvScrollRate * emitter.EmitterAge;
                    Vector2 texDiv = emitter.Def.TexDiv;
                    material.MeshTexDiv = new Vector2(texDiv.X > 0 ? texDiv.X : 1f, texDiv.Y > 0 ? texDiv.Y : 1f);
                    Vector2 texDivMult = emitter.Def.TextureMultTexDiv;
                    material.MeshTexDivMult = new Vector2(
                        texDivMult.X > 0 ? texDivMult.X : 1f, texDivMult.Y > 0 ? texDivMult.Y : 1f);

                    if (slice.Animation is { } animation && animation.Clip.Duration > 1e-3f)
                    {
                        float time = emitter.EmitterAge % animation.Clip.Duration;
                        var frame = SkinnedMeshAnimator.Skin(
                            animation.Mesh, animation.Skeleton, animation.Clip, time);
                        _renderer.UpdateMeshGeometryPositions(slice.GeometryId, frame.Positions);
                    }
                    continue;
                }

                int start = indexCursor;
                // M238: each emitter's own orientation mode; arbitraryQuad needs the PLACEMENT frame the
                // simulator computed when the system was placed. M862: a projected decal lands on the floor.
                var orientation = new ParticleQuadBuilder.QuadOrientation(
                    emitter.Def.IsArbitraryQuad, emitter.Def.IsDirectionOriented,
                    emitter.PlacementRight, emitter.PlacementUp, emitter.PlacementForward, emitter.Def.IsRay,
                    emitter.Def.IsPlanarProjection, ParticleQuadBuilder.GroundDecalLift, emitter.CharacterSemantics,
                    ScaleIsHalfExtent: emitter.Def.IsArbitraryQuad);

                int drawn = ParticleQuadBuilder.Append(emitter.Instances, emitter.InstanceCount,
                    _verts, ref vertexCursor, _indices, ref indexCursor, right, up, normal, orientation,
                    ParticleQuadBuilder.UvLayers.For(emitter.Def, emitter.EmitterAge));

                slice.Quads = drawn;
                slice.Material.StartIndex = start;
                slice.Material.IndexCount = indexCursor - start;
                slice.Material.Visible = drawn > 0;
            }
        }

        _renderer.UpdateDynamicMesh(_verts, vertexCursor, _indices, indexCursor);
    }

    // ------------------------------------------------------------------ teardown

    /// <summary>Stops everything: our materials leave the draw list (the character, map and props stay),
    /// mesh geometries are released, and no system survives into the next reset.</summary>
    public void Clear()
    {
        while (_active.Count > 0) Retire(_active.Count - 1);
    }

    private void Retire(int index)
    {
        if ((uint)index >= (uint)_active.Count) return;
        Active active = _active[index];
        _active.RemoveAt(index);

        var materials = new HashSet<PreviewMaterial>();
        foreach (Slice slice in active.Slices)
        {
            materials.Add(slice.Material);
            if (slice.IsMesh)
            {
                try { _renderer.ReleaseMeshGeometry(slice.GeometryId); } catch { /* already gone */ }
            }
        }
        _materials.ExceptWith(materials);
        if (materials.Count == 0) return;
        try { _renderer.RemoveMaterials(m => materials.Contains(m)); }
        catch { /* a renderer that is already torn down owns nothing to remove */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
        _images.Clear();
        try { _wad.Dispose(); } catch { /* nothing left to release */ }
    }

    // ------------------------------------------------------------------ assets

    /// <summary>True once per component lifetime at most: the particle shader pair is looked up lazily, so a
    /// component that is never asked to play anything never touches the cache.</summary>
    private VfxD3D11EmitterPipeline.Tocs? Tocs()
    {
        if (_tocs is not null) return _tocs;
        if (_tocsUnavailable) return null;
        _tocs = VfxD3D11EmitterPipeline.ReadTocs(_cache, out string? error);
        if (_tocs is not null) return _tocs;
        _tocsUnavailable = true;
        _log("vfx: " + (error ?? "particlesystem/quad_vs+quad_ps is not in the shader cache")
            + " - no spell effect can be drawn");
        return null;
    }

    /// <summary>The sprite seam for one texture stage, resolved from the emitter's own authored reference.
    /// Null means "this emitter authors no such stage"; an article that authors one but does not resolve
    /// still gets a Sprite whose Open returns null, which binds the shared soft dot - never a hard card.</summary>
    private VfxD3D11EmitterPipeline.Sprite? SpriteFor(string sampler, VfxEmitterDefinition emitter)
    {
        string? path = sampler switch
        {
            "TEXTURE" => emitter.TexturePath,
            "TEXTUREMULT" => emitter.TextureMultPath,
            "sAlphaErosionTexture" => emitter.AlphaErosion?.MapPath,
            "sPalettesTexture" => emitter.Palette?.TexturePath,
            "DISTORTION" => emitter.Distortion?.NormalMapTexturePath,
            _ => null,
        };

        // M707: an emitter that names NO texture has not failed - the engine reads the absent field as a
        // transparent texel, so it draws nothing. Distinct from a texture that could not be found.
        if (string.IsNullOrEmpty(path))
            return sampler == "TEXTURE" ? VfxD3D11EmitterPipeline.Sprite.Unnamed : null;

        string key = NormalizePathVariable(path);
        return new VfxD3D11EmitterPipeline.Sprite(key, () => Image(key));
    }

    /// <summary>Read and decode one sprite, once per reference. A missing or undecodable file is cached as
    /// null too, and logged once, so a system that plays repeatedly does not repeat the failure.</summary>
    private TextureImage? Image(string path)
    {
        string key = NormalizePathVariable(path);
        if (_images.TryGetValue(key, out TextureImage? known)) return known;

        TextureImage? image = null;
        byte[]? bytes = ReadAsset(key);
        if (bytes is { Length: > 0 })
        {
            try { image = TextureDecoder.TryDecodeTopMip(bytes) ?? TextureDecoder.Decode(bytes); }
            catch (Exception ex) { _log($"vfx: {key} could not be decoded: {ex.Message}"); }
        }
        else
        {
            _log($"vfx: sprite not in {ChampionWad}: {key}");
        }

        _images[key] = image;
        return image;
    }

    /// <summary>Read a chunk of the champion WAD by the reference a definition stores: a real path, the
    /// <c>0x…</c> form of an unnamed chunk, or a bare file name.</summary>
    private byte[]? ReadAsset(string reference)
    {
        string key = NormalizePathVariable(reference);
        if (key.Length == 0) return null;

        ulong hash = BinTexturePath.HashOfReference(key);
        if (hash != 0 && _wad.TryGetEntry(hash, out WadAssetEntry entry))
        {
            try { return AssetReader.Read(_wad, entry); }
            catch (Exception ex)
            {
                _log($"vfx: {key}: {ex.Message}");
                return null;
            }
        }

        // Older data stores just the file name; the index was built over this champion's own .tex chunks.
        if (!key.Contains('/') && _texturesByFileName.TryGetValue(key, out WadAssetEntry? byName))
        {
            try { return AssetReader.Read(_wad, byName); } catch { return null; }
        }

        // Shared art the champion WAD does not carry: Riot keeps most particle sprites in Global.wad.client.
        if (_content is not null && key.StartsWith("assets/", StringComparison.Ordinal) && !key.Contains("..", StringComparison.Ordinal))
            return _content.ReadAny(key);
        return null;
    }

    /// <summary>
    /// Every asset the loaded definitions can ask for, resolved once so that (a) a missing file shows up at load
    /// time rather than mid-fight, and (b) the content packer records all of them for the shippable WADs -
    /// sprites are otherwise only read when a spell is cast, so a plain run would pack an incomplete set.
    /// </summary>
    public IReadOnlyList<string> WarmReferences()
    {
        var missing = new List<string>();
        void Take(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string key = NormalizePathVariable(path);
            if (key.Length == 0 || _images.ContainsKey(key)) return;
            if (Image(key) is null) missing.Add(key);
        }

        foreach (VfxSystemDefinition system in _systems.Values)
            foreach (VfxEmitterDefinition emitter in system.Emitters)
            {
                Take(emitter.TexturePath);
                Take(emitter.TextureMultPath);
                Take(emitter.ParticleColorTexturePath);
                Take(emitter.Distortion?.NormalMapTexturePath);
                Take(emitter.AlphaErosion?.MapPath);
                Take(emitter.Palette?.TexturePath);
                foreach (string? mesh in new[] { emitter.MeshPath, emitter.MeshSkeletonPath, emitter.MeshAnimationPath })
                {
                    if (string.IsNullOrWhiteSpace(mesh)) continue;
                    if (ReadAsset(mesh) is null) missing.Add(NormalizePathVariable(mesh));
                }
            }
        return missing;
    }

    /// <summary>M283: read and decode a mesh emitter's .skn/.scb, with its skeleton and clip when it has
    /// them. Same shape the project's other particle hosts use, so the three agree about what draws.</summary>
    private StaticMeshData? DecodeMesh(VfxEmitterDefinition emitter)
    {
        if (string.IsNullOrEmpty(emitter.MeshPath)) return null;

        byte[]? bytes = ReadAsset(emitter.MeshPath);
        if (bytes is null)
        {
            _log($"vfx: mesh not in {ChampionWad}: {emitter.MeshPath}");
            return null;
        }

        if (!emitter.MeshPath.EndsWith(".skn", StringComparison.OrdinalIgnoreCase))
        {
            try { return StaticObjectDecoder.Decode(bytes, emitter.MeshPath); }
            catch (Exception ex)
            {
                _log($"vfx: mesh decode failed ({emitter.MeshPath}): {ex.Message}");
                return null;
            }
        }

        try
        {
            MeshAsset mesh = SkinnedMeshDecoder.Decode(bytes);
            VfxMeshAnimation? animation = null;
            if (mesh.CanSkin && emitter.MeshSkeletonPath is { } skeletonPath && emitter.MeshAnimationPath is { } clipPath)
            {
                try
                {
                    byte[]? skeletonBytes = ReadAsset(skeletonPath);
                    byte[]? clipBytes = ReadAsset(clipPath);
                    if (skeletonBytes is not null && clipBytes is not null)
                    {
                        animation = new VfxMeshAnimation(mesh, SkeletonDecoder.Decode(skeletonBytes),
                            AnimationDecoder.Decode(clipBytes, Path.GetFileName(clipPath)));
                    }
                }
                catch { /* bind pose fallback, exactly as the project's other resolvers do */ }
            }

            return new StaticMeshData(mesh.Positions, mesh.Uvs, mesh.Indices, Path.GetFileName(emitter.MeshPath))
            {
                Animation = animation,
                Colors = mesh.Colors,
            };
        }
        catch (Exception ex)
        {
            _log($"vfx: .skn decode failed ({emitter.MeshPath}): {ex.Message}");
            return null;
        }
    }

    private static string NormalizePathVariable(string? path) =>
        (path ?? "").Replace('\\', '/').Trim().ToLowerInvariant();

    private static string ShortName(string path)
    {
        string name = Path.GetFileName(path.Replace('\\', '/'));
        return name.Length <= 72 ? name : name[..69] + "...";
    }

    // ------------------------------------------------------------------ types

    /// <summary>One playing system: its simulator, its materials, and how long it has been running.</summary>
    private sealed class Active
    {
        public required VfxPlaybackItem Item { get; init; }
        public required VfxParticleSimulator Sim { get; init; }
        public required List<Slice> Slices { get; init; }
        public Vector3 Origin;
        public float Age;
        public bool Stopping;
        public bool Held;
    }

    /// <summary>One emitter's draw: its material and the simulator emitter index it reads each frame.
    /// <see cref="GeometryId"/> is &gt;= 0 for a mesh primitive and the slice then draws no quads.</summary>
    private sealed class Slice
    {
        public required PreviewMaterial Material { get; init; }
        public required int EmitterIndex { get; init; }
        public required string Name { get; init; }
        public int GeometryId { get; init; } = -1;
        public VfxMeshAnimation? Animation { get; init; }
        public bool IsMesh => GeometryId >= 0;
        public int Quads;
    }
}
