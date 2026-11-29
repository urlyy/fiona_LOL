using System;
using System.Numerics;
using Avalonia;
using Avalonia.Media;
using LocalLOLPracticeTool.Engine;
using SkiaSharp;

namespace LocalLOLPracticeTool.Views;

internal static class TargetOutline
{
    // Rasterize the posed triangles into a region so overlapping limbs and internal mesh
    // edges produce one silhouette. The HUD strokes only the boundary of that region.
    public static Geometry? Project(PropInstanceData instance, float[] vertices, Matrix4x4 viewProjection, Size viewport)
    {
        if (viewport.Width < 1 || viewport.Height < 1) return null;
        var transform = instance.Transform * Matrix4x4.CreateScale(-1, 1, 1) * viewProjection;
        var points = new SKPoint[vertices.Length / 3];
        for (int index = 0; index < points.Length; index++)
        {
            int at = index * 3;
            var clip = Vector4.Transform(new Vector4(vertices[at], vertices[at + 1], vertices[at + 2], 1), transform);
            if (clip.W <= 0.001f) return null;
            points[index] = new SKPoint((clip.X / clip.W + 1) * (float)viewport.Width / 2,
                (1 - clip.Y / clip.W) * (float)viewport.Height / 2);
        }

        using var triangles = new SKPath();
        var indices = instance.Mesh.Indices;
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            var a = points[indices[i]];
            var b = points[indices[i + 1]];
            var c = points[indices[i + 2]];
            if ((b.X - a.X) * (c.Y - a.Y) < (c.X - a.X) * (b.Y - a.Y)) (b, c) = (c, b);
            triangles.MoveTo(a);
            triangles.LineTo(b);
            triangles.LineTo(c);
            triangles.Close();
        }
        using var bounds = new SKRegion(new SKRectI(0, 0, (int)Math.Ceiling(viewport.Width), (int)Math.Ceiling(viewport.Height)));
        using var mask = new SKRegion();
        if (!mask.SetPath(triangles, bounds)) return null;
        using var edge = mask.GetBoundaryPath();
        return edge.IsEmpty ? null : Geometry.Parse(edge.ToSvgPathData());
    }
}
