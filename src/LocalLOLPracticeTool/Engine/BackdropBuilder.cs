using System;
using System.Collections.Generic;
using System.Numerics;
using ReyEngine.Core.Decoding;
using ReyEngine.Formats.Lighting;
using ReyEngine.Rendering;
using ReyEngine.Rendering.D3D11;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// Turns a decoded map into what the D3D11 renderer draws.
///
/// <para>Forked from ReyEngine (MIT) so this program owns its own drawing code: the editor builds the same scene out of
/// the same data, but nothing here references the editor assembly.</para>
/// </summary>
internal static class BackdropBuilder
{
    /// <summary>The map as the backdrop pass's per-submesh layers: slot 0 diffuse, slot 1 the height/height-scale mask,
    /// slots 2..4 the terrain layers, slot 6 the baked lightmap, plus the material flags the loader derived.</summary>
    public static BackdropScene Build(MapPreviewBackground background)
    {
        var mesh = background.Mesh;
        var materials = background.SubmeshMaterials;

        static TextureImage? At(IReadOnlyList<TextureImage?>? list, int i)
            => list is not null && i < list.Count ? list[i] : null;

        var submeshes = new List<BackdropSubmesh>(mesh.SubMeshes.Count);
        for (int i = 0; i < mesh.SubMeshes.Count; i++)
        {
            var s = mesh.SubMeshes[i];
            var mat = materials is not null && i < materials.Count ? materials[i] : ViewportMeshRenderer.SubmeshMaterial.Default;
            submeshes.Add(new BackdropSubmesh(
                s.StartIndex,
                s.IndexCount,
                Base: At(background.SubmeshTextures, i),
                Mask: At(background.SubmeshMask, i) ?? At(background.SubmeshBlend, i),
                Color1: At(background.SubmeshColor1, i),
                Color2: At(background.SubmeshColor2, i),
                Color3: At(background.SubmeshColor3, i),
                Lightmap: At(background.SubmeshLightmap, i),
                CompositeGround: mat.CompositeGround,
                AlphaMode: mat.AlphaMode,
                AlphaCutoff: mat.AlphaCutoff,
                ClampUv: mat.ClampU || mat.ClampV));
        }
        return new BackdropScene(mesh, submeshes);
    }

    /// <summary>Placement and lighting for one frame: the map sits at the origin and keeps its own point lights.</summary>
    public static BackdropFrame Frame(MapPreviewBackground background, BackdropLighting lighting, IReadOnlyList<PointLight>? lights)
        => new(
            Visible: true,
            World: Matrix4x4.Identity,
            DirectionToSun: lighting.DirectionToSun,
            SunColor: lighting.SunColor,
            SkyColor: lighting.SkyColor,
            CompositeModel: lighting.CompositeModel,
            VertexBakedScale: lighting.CompositeModel ? 0f : lighting.VertexBakedScale,
            Lights: lights,
            LightsEnabled: true,
            LightIntensity: 1f);
}
