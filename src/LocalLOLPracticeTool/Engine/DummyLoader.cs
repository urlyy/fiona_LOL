using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using ReyEngine.Core.Assets;
using ReyEngine.Core.Decoding;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;
using ReyEngine.Formats.Animation;
using ReyEngine.Formats.Skeletons;
using ReyEngine.Formats.Meshes;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// Riot's own practice-tool target dummy, read out of Map11's WAD.
///
/// <para>This is the "原训练模式的资产" half of the stage: the dummy is a map asset, not a champion, and it ships with
/// its own mesh, skeleton and one idle clip that makes it bob. Reading it from Map11 rather than from a downloaded
/// model keeps it identical to what the game draws.</para>
/// </summary>
internal static class DummyLoader
{
    private const string Dir = "assets/characters/practicetool_targetdummy/skins/base/";

    // Map11 lane and nexus towers in world X/Z, also consumed by the minimap.
    internal static readonly Vector2[][] Towers =
    [
        [new(981,10441), new(1512,6699), new(1169,4287), new(5846,6396), new(5048,4812), new(3651,3696), new(10504,1029), new(6919,1483), new(4281,1253), new(1748,2270), new(2177,1807)],
        [new(4318,13875), new(7943,13411), new(10481,13650), new(8955,8510), new(9767,10113), new(11134,11207), new(13866,4505), new(13327,8226), new(13624,10573), new(12611,13084), new(13052,12612)]
    ];

    public static IEnumerable<PropInstanceData> LoadTowers(string game, HashDatabase hashes, IReadOnlyList<ReyEngine.Formats.MapGeo.MapAnimatedProp> placements)
    {
        var path = GameReferenceLibrary.FindMap11Wad(game);
        if (path == null) yield break;
        using var wad = WadArchive.Open(path,new WadPathResolver(hashes));
        byte[]? Read(string name) => AssetReader.TryRead(wad, name);
        for (int team = 0; team < Towers.Length; team++)
        {
            string stem = team == 0 ? "base/turret_base" : "skin02/turret_skin02";
            string prefix = "assets/characters/turret/skins/" + stem;
            if (Read(prefix + ".skn") is not { } bytes || Read(prefix + "_tx_cm.tex") is not { } tex) continue;
            var mesh = SkinnedMeshDecoder.Decode(bytes);
            var texture = TextureDecoder.Decode(tex);
            var parts = new List<PropSubmesh>();
            foreach (var sub in mesh.SubMeshes) parts.Add(new PropSubmesh(sub.StartIndex,sub.IndexCount,texture));
            var prop = new PropMesh(stem,mesh.Positions,mesh.Normals,mesh.Uvs,mesh.Indices,parts);
            foreach (var placement in placements)
            {
                // In base_srx the blue Skin0 and red Skin3 records reference base and skin02 meshes.
                if (placement.SkinName.Equals(team == 0 ? "Skin0" : "Skin3", StringComparison.OrdinalIgnoreCase))
                    yield return PropInstanceData.Place(prop, placement.Transform);
            }
        }
    }

    /// <summary>Loads the red (enemy) dummy. Null when the install has no Map11 or the mesh will not decode.</summary>
    public static PropMesh? Load(string? gameDirectory, HashDatabase hashes, Action<string> log, out Vector2 selection)
    {
        selection = default;
        string? wadPath = GameReferenceLibrary.FindMap11Wad(gameDirectory);
        if (wadPath is null) { log("dummy: Map11.wad.client is missing"); return null; }
        var resolver = new WadPathResolver(hashes);
        using var wad = WadArchive.Open(wadPath, resolver);

        byte[]? Read(string path)
        {
            ulong hash = HashAlgorithms.WadPath(path);
            return AssetReader.TryRead(wad, hash, path);
        }

        if (Read("data/characters/practicetool_targetdummy/practicetool_targetdummy.bin") is { } record &&
            ReyEngine.Formats.Characters.ChampionStatsReader.Read(record) is { } stats)
        {
            selection = new Vector2(stats.SelectionRadius, stats.SelectionHeight);
            log($"dummy selection: radius {selection.X}, height {selection.Y}");
        }
        byte[]? skn = Read(Dir + "practicetool_targetdummy.skn");
        if (skn is null) { log("dummy: practicetool_targetdummy.skn is not in Map11"); return null; }
        byte[]? skl = Read(Dir + "practicetool_targetdummy.skl");
        byte[]? tex = Read(Dir + "practicetool_targetdummy_red_tx_cm.tex");

        MeshAsset mesh;
        try { mesh = SkinnedMeshDecoder.Decode(skn); }
        catch (Exception ex) { log("dummy: the mesh would not decode: " + ex.Message); return null; }

        SkeletonAsset? skeleton = null;
        if (skl is not null) { try { skeleton = SkeletonDecoder.Decode(skl); } catch { } }

        AnimationClip? idle = null;
        if (Read(Dir + "animations/targetdummy_idle060.anm") is { } anm)
        {
            try { idle = AnimationDecoder.Decode(anm, "targetdummy_idle060"); } catch { }
        }

        TextureImage? diffuse = null;
        if (tex is not null) { try { diffuse = TextureDecoder.Decode(tex); } catch { } }

        var submeshes = new List<PropSubmesh>(mesh.SubMeshes.Count);
        foreach (var s in mesh.SubMeshes) submeshes.Add(new PropSubmesh(s.StartIndex, s.IndexCount, diffuse));

        log($"dummy: {mesh.VertexCount:n0} vert(s), {submeshes.Count} submesh(es), idle {(idle is null ? "none" : idle.Duration.ToString("0.00") + " s")}");
        return new PropMesh("practicetool_targetdummy_red", mesh.Positions, mesh.Normals, mesh.Uvs, mesh.Indices, submeshes)
        {
            SknMesh = mesh,
            Skeleton = skeleton,
            IdleClip = idle,
            SknBytes = skn,
        };
    }
}
