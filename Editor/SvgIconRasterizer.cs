using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.VectorGraphics;
using UnityEngine;
using UnityEngine.Rendering;

namespace DelanordSquares.SvgIconExporter
{
    /// <summary>
    ///     Parses an SVG, applies fill/stroke/gradient overrides to it, and rasterizes
    ///     it to a Texture2D.
    /// </summary>
    /// <remarks>
    ///     Rendering deliberately avoids <see cref="VectorUtils.RenderSpriteToTexture2D"/>:
    ///     that helper renders via the legacy immediate-mode <c>Graphics.DrawMeshNow</c>
    ///     path, which URP silently no-ops (built-in-RP-only API). Driving the same mesh
    ///     through a <see cref="CommandBuffer"/> + <see cref="Graphics.ExecuteCommandBuffer"/>
    ///     instead works under any render pipeline.
    /// </remarks>
    public static class SvgIconRasterizer
    {
        public struct Options
        {
            public bool OverrideFill;
            public Color FillColor;
            public bool UseGradient;
            public Gradient Gradient;
            public float GradientAngle;
            public bool OverrideStroke;
            public Color StrokeColor;
            public float StrokeWidth;
            public bool SkipBackgroundTile;
            public float Padding;

            /// <summary>
            ///     Color substituted for "currentColor" fill/stroke values before parsing,
            ///     used only when <see cref="OverrideFill"/>/<see cref="OverrideStroke"/> are
            ///     off and the icon relies on it (i.e. has no fixed color of its own) - so it
            ///     should be whatever reads clearly against the caller's background (e.g. the
            ///     editor's current skin), not a fixed guess.
            /// </summary>
            public Color CurrentColorFallback;
        }

        private const int GradientStopCount = 8;
        private const float BackgroundTileTolerance = 0.02f; // fraction of scene size

        public static Texture2D Render(string svgText, Options options, int size)
        {
            // Iconify bodies use fill/stroke="currentColor" (CSS, resolved by the browser at
            // display time); Unity's SVGParser doesn't understand that keyword and logs an
            // error per occurrence. Substitute a concrete color - harmless when fill/stroke
            // are overridden below anyway, and otherwise the only sensible choice for a color
            // the SVG itself never actually specifies.
            svgText = svgText.Replace("currentColor", "#" + ColorUtility.ToHtmlStringRGB(options.CurrentColorFallback));

            var sceneInfo = SVGParser.ImportSVG(new StringReader(svgText), ViewportOptions.DontPreserve, 96f, 1f, 0, 0);
            var scene = sceneInfo.Scene;

            var shapes = CollectShapes(scene.Root);
            if (options.SkipBackgroundTile)
                RemoveBackgroundTile(shapes);

            ApplyOverrides(shapes.Select(s => s.Shape), options);

            var tessOptions = new VectorUtils.TessellationOptions
            {
                StepDistance = float.MaxValue,
                MaxCordDeviation = 0.5f,
                MaxTanAngleDeviation = 0.1f,
                SamplingStepSize = 0.01f
            };
            var geoms = VectorUtils.TessellateScene(scene, tessOptions);

            if (geoms.Count == 0 || geoms.All(g => g.Vertices.Length == 0))
                return MakeBlank(size);

            var allVerts = new List<Vector2>();
            foreach (var g in geoms) allVerts.AddRange(g.Vertices);
            var bounds = VectorUtils.Bounds(allVerts);

            // TextureAtlas.Texture throws a NullReferenceException when the scene has no
            // gradient fills at all (nothing for it to bake), so only build - and only
            // sample - the atlas when a gradient is actually in play.
            bool usesGradient = options.OverrideFill && options.UseGradient;
            Texture2D atlasTex = null;
            if (usesGradient)
                atlasTex = VectorUtils.GenerateAtlasAndFillUVs(geoms, 128).Texture;

            var mesh = new Mesh();
            VectorUtils.FillMesh(mesh, geoms, 1f, false);

            var tex = RenderMeshToTexture(mesh, atlasTex, usesGradient, bounds, options.Padding, size);
            UnityEngine.Object.DestroyImmediate(mesh);
            return tex;
        }

        private static Texture2D MakeBlank(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var pixels = new Color32[size * size];
            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D RenderMeshToTexture(Mesh mesh, Texture2D atlasTex, bool useGradientShader, Rect bounds, float padding, int size)
        {
            float maxDim = Mathf.Max(bounds.width, bounds.height, 0.001f);
            float half = maxDim * (1f + padding * 2f) * 0.5f;
            Vector2 center = bounds.center;

            var rt = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var prevActive = RenderTexture.active;
            try
            {
                var shaderName = useGradientShader ? "Unlit/VectorGradient" : "Unlit/Vector";
                var mat = new Material(Shader.Find(shaderName));
                if (useGradientShader) mat.mainTexture = atlasTex;
                var cb = new CommandBuffer { name = "SvgIconExporter.Rasterize" };
                cb.SetRenderTarget(rt);
                cb.ClearRenderTarget(true, true, new Color(0, 0, 0, 0));
                // SVG space is Y-down; flip top/bottom here (rather than the mesh) so the
                // rasterized result comes out right-side up.
                var proj = Matrix4x4.Ortho(center.x - half, center.x + half, center.y + half, center.y - half, -1, 1);
                cb.SetViewProjectionMatrices(Matrix4x4.identity, proj);
                cb.DrawMesh(mesh, Matrix4x4.identity, mat, 0, 0);
                Graphics.ExecuteCommandBuffer(cb);

                RenderTexture.active = rt;
                var outTex = new Texture2D(size, size, TextureFormat.RGBA32, false);
                outTex.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                outTex.Apply();

                cb.Dispose();
                UnityEngine.Object.DestroyImmediate(mat);
                return outTex;
            }
            finally
            {
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        // ------------------------------------------------------------ shape graph

        private readonly struct ShapeRef
        {
            public readonly Shape Shape;
            public readonly SceneNode Owner;
            public ShapeRef(Shape shape, SceneNode owner) { Shape = shape; Owner = owner; }
        }

        private static List<ShapeRef> CollectShapes(SceneNode root)
        {
            var result = new List<ShapeRef>();
            void Walk(SceneNode node)
            {
                if (node.Shapes != null)
                    foreach (var s in node.Shapes)
                        result.Add(new ShapeRef(s, node));
                if (node.Children != null)
                    foreach (var c in node.Children)
                        Walk(c);
            }
            Walk(root);
            return result;
        }

        private static Rect ShapeBounds(Shape shape)
        {
            Rect? bounds = null;
            if (shape.Contours != null)
            {
                foreach (var contour in shape.Contours)
                {
                    if (contour.Segments == null || contour.Segments.Length == 0) continue;
                    var r = VectorUtils.Bounds(contour.Segments);
                    bounds = bounds.HasValue ? Union(bounds.Value, r) : r;
                }
            }
            return bounds ?? new Rect();
        }

        private static Rect Union(Rect a, Rect b)
        {
            float xMin = Mathf.Min(a.xMin, b.xMin), yMin = Mathf.Min(a.yMin, b.yMin);
            float xMax = Mathf.Max(a.xMax, b.xMax), yMax = Mathf.Max(a.yMax, b.yMax);
            return Rect.MinMaxRect(xMin, yMin, xMax, yMax);
        }

        // Some icon sets ship a full-canvas background shape behind the icon silhouette.
        // Detect and drop any shape whose own bounds match the whole scene's bounds so
        // only the actual icon renders (never drop down to zero shapes, though).
        private static void RemoveBackgroundTile(List<ShapeRef> shapes)
        {
            if (shapes.Count <= 1) return;

            Rect sceneBounds = shapes.Select(s => ShapeBounds(s.Shape)).Aggregate(Union);
            float tol = Mathf.Max(sceneBounds.width, sceneBounds.height) * BackgroundTileTolerance;

            var toRemove = shapes.Where(s =>
            {
                var b = ShapeBounds(s.Shape);
                return Mathf.Abs(b.xMin - sceneBounds.xMin) < tol && Mathf.Abs(b.yMin - sceneBounds.yMin) < tol &&
                       Mathf.Abs(b.xMax - sceneBounds.xMax) < tol && Mathf.Abs(b.yMax - sceneBounds.yMax) < tol;
            }).ToList();

            if (toRemove.Count == 0 || toRemove.Count == shapes.Count) return;

            foreach (var s in toRemove)
            {
                s.Owner.Shapes.Remove(s.Shape);
                shapes.Remove(s);
            }
        }

        // ------------------------------------------------------------ overrides

        private static void ApplyOverrides(IEnumerable<Shape> shapes, Options options)
        {
            Matrix2D fillTransform = AngleTransform(options.GradientAngle);
            GradientStop[] stops = options.UseGradient ? SampleGradient(options.Gradient) : null;

            foreach (var shape in shapes)
            {
                if (options.OverrideFill)
                {
                    if (options.UseGradient)
                    {
                        shape.Fill = new GradientFill { Type = GradientFillType.Linear, Stops = stops };
                        shape.FillTransform = fillTransform;
                    }
                    else
                    {
                        shape.Fill = new SolidFill { Color = options.FillColor };
                    }
                }

                if (options.OverrideStroke)
                {
                    var props = shape.PathProps;
                    props.Stroke = options.StrokeWidth > 0f
                        ? new Stroke { Color = options.StrokeColor, HalfThickness = options.StrokeWidth * 0.5f }
                        : null;
                    shape.PathProps = props;
                }
            }
        }

        private static GradientStop[] SampleGradient(Gradient gradient)
        {
            var stops = new GradientStop[GradientStopCount];
            for (int i = 0; i < GradientStopCount; i++)
            {
                float t = i / (float)(GradientStopCount - 1);
                stops[i] = new GradientStop { Color = gradient.Evaluate(t), StopPercentage = t };
            }
            return stops;
        }

        // Rotates the gradient's default left-to-right axis around the *center* of its
        // (auto-normalized, per-shape) 0..1 gradient space. Verified empirically in-editor:
        // identity = left(0%)->right(100%); +90 deg = top->bottom; matrix composition is
        // manual because Matrix2D exposes no multiply operator/method.
        private static Matrix2D AngleTransform(float angleDegrees)
        {
            var rot = Matrix2D.RotateRH(angleDegrees * Mathf.Deg2Rad);
            var toCenter = Matrix2D.Translate(new Vector2(-0.5f, -0.5f));
            var fromCenter = Matrix2D.Translate(new Vector2(0.5f, 0.5f));
            return Compose(fromCenter, Compose(rot, toCenter));
        }

        private static Matrix2D Compose(Matrix2D a, Matrix2D b)
        {
            var m = new Matrix2D
            {
                m00 = a.m00 * b.m00 + a.m01 * b.m10,
                m01 = a.m00 * b.m01 + a.m01 * b.m11,
                m02 = a.m00 * b.m02 + a.m01 * b.m12 + a.m02,
                m10 = a.m10 * b.m00 + a.m11 * b.m10,
                m11 = a.m10 * b.m01 + a.m11 * b.m11,
                m12 = a.m10 * b.m02 + a.m11 * b.m12 + a.m12
            };
            return m;
        }
    }
}
