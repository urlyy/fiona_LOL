using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using ReyEngine.Core.Assets;
using ReyEngine.Core.Decoding;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;
using ReyEngine.Formats.Animation;
using ReyEngine.Formats.Materials;
using ReyEngine.Formats.Shaders;
using ReyEngine.Formats.Skeletons;
using ReyEngine.Rendering.D3D11;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The character on the stage: 心宜's model over the original Fiora skeleton, clips and sword.
///
/// <para>Everything that makes the character is an override — the mesh and its texture come from the project folder
/// beside the program, while the skeleton, the idle clip, the sword and every material binding come from the game
/// WAD. That split is the whole design: a different character is a different project folder, not different code.</para>
///
/// <para>Forked loader from ReyEngine (MIT): <c>Dx11CharacterScene.Prepare</c> resolves the skin bin's materials
/// against Riot's own compiled shaders and binds the textures, which is far more than "draw the mesh".</para>
/// </summary>
internal sealed class ChampionStage
{
    public required string Name { get; init; }
    public required PreparedCharacterScene Scene { get; init; }
    public required SkeletonAsset Skeleton { get; init; }
    public required AnimationClip? Idle { get; init; }
    public bool TuckIdleHand { get; init; }

    /// <summary>Riot's own ability data for Q/W/E/R: cooldown, mana, cast time and range, out of the champion bin.</summary>
    public required IReadOnlyList<ReyEngine.Formats.Characters.AbilitySlot> Abilities { get; init; }

    /// <summary>Every clip this build asks for, by the name the actor uses: idle, run, attack1, spell1..4.</summary>
    public required IReadOnlyDictionary<string, AnimationClip> Clips { get; init; }

    public AnimationClip? Clip(string name) => Clips.TryGetValue(name, out var clip) ? clip : Idle;
    public required int Materials { get; init; }

    /// <summary>Kept alive with the stage: it owns the game WAD the shader defaults come from.</summary>
    public ShaderPermutationIndex? PermutationIndex { get; init; }

    /// <summary>The install's cooked shader cache, shared with anything else that needs Riot shaders (the dummy).</summary>
    public ShaderCacheReader? Cache { get; init; }

    /// <summary>Where the character's assets live: the skin's mesh is overridden, everything else is the game's.</summary>
    private const string SknPath = "assets/characters/fiora/skins/base/fiora.skn";
    private const string SklPath = "assets/characters/fiora/skins/base/fiora.skl";
    private const string SkinBinPath = "data/characters/fiora/skins/skin0.bin";
    private const string AnimDir = "assets/characters/fiora/skins/base/animations/";

    /// <summary>The champion record: the client-side ability data, including cooldowns and mana costs.</summary>
    private const string ChampionBinPath = "data/characters/fiora/fiora.bin";

    /// <summary>The clip set a practice session drives — the names on the left are what the game logic asks for.</summary>
    private static readonly (string Name, string File)[] ClipFiles =
    [
        ("idle", "fiora_idle1.anm"),
        ("idle3", "fiora_idle3.anm"),
        ("run", "fiora_runwalk.anm"),
        ("runfast", "fiora_run.anm"),
        ("attack2", "fiora_attack2.anm"),
        ("spell2_in", "fiora_spell2_in.anm"),
        ("attack1", "fiora_attack1.anm"),
        ("spell1", "fiora_spell1.anm"),
        ("spell2", "fiora_spell2.anm"),
    ];

    /// <summary>The shader a skin material without one of its own falls back to, the same default the editor uses.</summary>
    private const string FallbackShader = "shaders/skinnedmesh/diffuse_alpha";

    /// <summary>Where a champion's mesh, skeleton and clips live for a given skin: the base skin keeps the plain folder
    /// and file names, numbered skins carry the number in both.</summary>
    private static (string Skn, string Skl, string Bin, string AnimDir) PathsFor(string folder, int skin)
    {
        if (skin <= 0)
            return ($"assets/characters/{folder}/skins/base/{folder}.skn",
                    $"assets/characters/{folder}/skins/base/{folder}.skl",
                    $"data/characters/{folder}/skins/skin0.bin",
                    $"assets/characters/{folder}/skins/base/animations/");
        string numbered = $"skin{skin:00}";
        return ($"assets/characters/{folder}/skins/{numbered}/{folder}_{numbered}.skn",
                $"assets/characters/{folder}/skins/{numbered}/{folder}_{numbered}.skl",
                $"data/characters/{folder}/skins/skin{skin}.bin",
                $"assets/characters/{folder}/skins/{numbered}/animations/");
    }
    public static ChampionStage? Load(string? gameDirectory, string? overrideRoot, HashDatabase hashes, Action<string> log,
        string championFolder = "fiora", int skinNumber = 0)
    {
        string? final = GameReferenceLibrary.FindFinalDirectory(gameDirectory);
        if (final is null) { log("no DATA/FINAL, so no champion"); return null; }
        string wadPath = Path.Combine(final, "Champions", championFolder + ".wad.client");
        if (!File.Exists(wadPath)) { log("Fiora.wad.client is missing"); return null; }

        var resolver = new WadPathResolver(hashes);
        using var wad = WadArchive.Open(wadPath, resolver);

        byte[]? ReadWad(string path)
        {
            ulong hash = HashAlgorithms.WadPath(path);
            if (!wad.TryGetEntry(hash, out var entry)) return null;
            return AssetReader.Read(wad, entry);
        }

        // The override project wins: its folder is mounted at the project root, so a file's game path is its path here.
        byte[]? ReadAsset(string path)
        {
            if (overrideRoot is { Length: > 0 })
            {
                string over = Path.Combine(overrideRoot, championFolder, path.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(over)) { log("override: " + path); return File.ReadAllBytes(over); }
            }
            return ReadWad(path);
        }

        byte[]? ReadByHash(ulong hash)
        {
            string? known = hashes.TryGetPath(hash, out string path) ? path : null;
            if (overrideRoot is { Length: > 0 } && known is { Length: > 0 })
            {
                string over = Path.Combine(overrideRoot, championFolder, known.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(over)) return File.ReadAllBytes(over);
            }
            return AssetReader.TryRead(wad, hash, known ?? "");
        }

        var paths = PathsFor(championFolder, skinNumber);
        byte[]? skn = ReadAsset(paths.Skn);
        byte[]? skl = ReadAsset(paths.Skl);
        if (skn is null) { log("the skin mesh is missing: " + paths.Skn); return null; }
        if (skl is null) { log("the skeleton is missing: " + paths.Skl); return null; }

        var skeleton = SkeletonDecoder.Decode(skl);
        // the clips the training ground drives: idle, run, one swing, and the four spells
        var clips = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, file) in ClipFiles)
        {
            if (ReadAsset(paths.AnimDir + file) is not { } bytes) { log($"clip {name}: {file} is missing"); continue; }
            try { clips[name] = AnimationDecoder.Decode(bytes, file); }
            catch (Exception ex) { log($"clip {name}: {ex.Message}"); }
        }
        AnimationClip? idle = clips.GetValueOrDefault("idle");

        // ---- the ability numbers, which the CLIENT does carry (damage it does not)
        var abilities = new List<ReyEngine.Formats.Characters.AbilitySlot>();
        if (ReadAsset($"data/characters/{championFolder}/{championFolder}.bin") is { } record)
        {
            try
            {
                abilities.AddRange(ReyEngine.Formats.Characters.ChampionSpellData.Read(record, "Fiora"));
                log($"abilities: {string.Join(", ", abilities.Take(6).Select(a => $"{a.Slot} cd={a.Cooldown:0.#} mana={a.Mana:0}"))}");
            }
            catch (Exception ex) { log("abilities: " + ex.Message); }
        }

        ShaderCacheReader? cache = ShaderCacheReader.Open(final, resolver, out string? cacheError);
        if (cache is null) { log("no shader cache: " + cacheError); return null; }

        byte[]? bin = ReadAsset(paths.Bin);
        // M622: the permutation index supplies the shader PARAMETER DEFAULTS. Without it every parameter the
        // material leaves unauthored is zero, and zero is a value the shader multiplies by - a black character.
        var permutationIndex = new ShaderPermutationIndex(final);
        var prepared = Dx11CharacterScene.Prepare(
            skn,
            bin,
            cache,
            perms: permutationIndex,
            readAsset: ReadByHash,
            resolveBinName: hash => hashes.TryGetBinName(hash, out string name) ? name : null,
            resolveWadPath: hash => hashes.TryGetPath(hash, out string p) ? p : null,
            fallbackShader: FallbackShader);
        if (prepared is null) { log("the character scene would not prepare"); return null; }

        log($"character: {skeleton.Bones.Count} bone(s), idle {(idle is null ? "none" : idle.Duration.ToString("0.00") + " s")}, {prepared.Failures.Count} material failure(s)");
        foreach (string failure in prepared.Failures) log("  material: " + failure);

        return new ChampionStage
        {
            Name = "Fiora",
            Scene = prepared,
            Skeleton = skeleton,
            Idle = idle,
            // The fit belongs to these two Xinyi meshes (original and repaired bow).
            // Another skin can use the very same Fiora rig without needing this offset.
            TuckIdleHand = skinNumber == 0 && championFolder.Equals("fiora", StringComparison.OrdinalIgnoreCase)
                && Convert.ToHexString(SHA256.HashData(skn)) is
                    "B4D580071FCA6E24974A097629F09C964E687D29D1842F9098B85320C4C5DF70" or
                    "037FA546EABC7AA6313466414883342097F071757C26BDE4477FD885B60C190E",
            Clips = clips,
            Abilities = abilities,
            Materials = prepared.Slices.Count,
            PermutationIndex = permutationIndex,
            Cache = cache,
        };
    }

    /// <summary>Uploads the character into the renderer and returns the materials that follow its pose.</summary>
    public int Commit(ShaderPreviewRenderer renderer, string gameVersion)
        => Dx11CharacterScene.Commit(renderer, Scene, gameVersion);

    /// <summary>The GPU skinning palette at a moment in the idle clip.</summary>
    public Matrix4x4[] Pose(float seconds) => BonePalette.Build(Skeleton, Idle, seconds);
}
