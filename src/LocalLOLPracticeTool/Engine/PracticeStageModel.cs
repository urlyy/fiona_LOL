using System;
using ReyEngine.Core.Assets;
using ReyEngine.Core.Hashing;
using ReyEngine.Rendering.D3D11;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The practice stage: Summoner's Rift decoded and ready for the renderer.
///
/// <para>Loads the map straight out of the League install (read only) through the forked <see cref="ArenaLoader"/>:
/// map geo, materials, lightmaps and the navgrid. Nothing about a champion lives here — the character is a separate
/// layer on top of the same stage.</para>
/// </summary>
internal sealed class PracticeStageModel
{
    public required ArenaScene Scene { get; init; }
    public required BackdropScene Backdrop { get; init; }
    public required BackdropFrame Frame { get; init; }

    /// <summary>Loads Map11. Returns null when the install has no Map11, which is reported through <paramref name="log"/>.</summary>
    public static PracticeStageModel? Load(string? gameDirectory, HashDatabase hashes, Action<string> log)
    {
        string? wadPath = GameReferenceLibrary.FindMap11Wad(gameDirectory);
        if (wadPath is null) { log("Map11.wad.client is not in this League install"); return null; }
        log("map: " + wadPath);
        var resolver = new WadPathResolver(hashes);
        var scene = ArenaLoader.Load(
            wadPath,
            resolver,
            hash => hashes.TryGetBinName(hash, out string name) ? name : null,
            hash => hashes.TryGetPath(hash, out string path) ? path : null,
            log);

        var background = scene.Background;
        var lighting = BackdropLighting.Resolve(
            compositeModel: background.SubmeshLightmap is not null,
            brightness: BackdropLighting.NeutralBrightness,
            vertexLight: 0f,
            sun: null,
            useMapSun: false);

        return new PracticeStageModel
        {
            Scene = scene,
            Backdrop = BackdropBuilder.Build(background),
            Frame = BackdropBuilder.Frame(background, lighting, background.Lights),
        };
    }
}
