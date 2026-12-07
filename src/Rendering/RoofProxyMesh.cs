using System;
using UnityEngine;

namespace TSDynamicFoV.Rendering
{
    internal static class RoofProxyMesh
    {
        internal const int ProxyIndexCount = 36;

        // Verified Taleweaver families with local Z up. Accessories, holes and
        // non-planar sections keep their authored occluder.
        public static bool IsCandidate(string name)
        {
            string n = name.ToLowerInvariant();
            return (n.StartsWith("new_mesh_thatchedroof_") || n.StartsWith("mesh_thatchedroof_flat_") ||
                    n.StartsWith("mesh_roof01_") || n.StartsWith("mesh_tavern_roof_flat_")) &&
                   !n.Contains("chimney") && !n.Contains("window") && !n.Contains("corner") &&
                   !n.Contains("chicken") && !n.Contains("weaving");
        }

        public static Mesh Build(Mesh mesh)
        {
            if (mesh == null || !mesh.isReadable || mesh.subMeshCount != 1 ||
                mesh.GetTopology(0) != MeshTopology.Triangles || mesh.GetIndexStart(0) != 0 ||
                mesh.GetBaseVertex(0) != 0 || mesh.GetIndexCount(0) < ProxyIndexCount)
                return null;

            Bounds b = mesh.bounds;
            if (Mathf.Min(b.size.x, b.size.y) < 0.55f) return null;
            Vector3[] points = mesh.vertices;
            int[] indices = mesh.triangles;
            var top = new float[25];
            var bottom = new float[25];
            Vector3 upperPlane = Vector3.zero, lowerPlane = Vector3.zero;
            for (int i = 0; i < 25; ++i)
            {
                int x = i % 5 - 2, y = i / 5 - 2;
                Vector2 sample = new Vector2(b.center.x + x * b.size.x * 0.17f, b.center.y + y * b.size.y * 0.17f);
                float high = float.NegativeInfinity, low = float.PositiveInfinity;
                for (int t = 0; t < indices.Length; t += 3)
                {
                    Vector3 a = points[indices[t]], ab = points[indices[t + 1]] - a, ac = points[indices[t + 2]] - a;
                    float det = ab.x * ac.y - ac.x * ab.y;
                    if (Mathf.Abs(det) < 1e-8f) continue;
                    Vector2 d = sample - (Vector2)a;
                    float u = (d.x * ac.y - d.y * ac.x) / det;
                    float v = (ab.x * d.y - ab.y * d.x) / det;
                    if (u < -0.0001f || v < -0.0001f || u + v > 1.0001f) continue;
                    float height = a.z + u * ab.z + v * ac.z;
                    high = Mathf.Max(high, height);
                    low = Mathf.Min(low, height);
                }
                if (float.IsInfinity(high)) return null;
                top[i] = high;
                bottom[i] = low;
                // Least-squares coefficients on the symmetric 5 x 5 grid.
                var weights = new Vector3(x / 50f, y / 50f, 1f / 25f);
                upperPlane += weights * high;
                lowerPlane += weights * low;
            }

            bool thatch = mesh.name.StartsWith("new_mesh_ThatchedRoof_", StringComparison.OrdinalIgnoreCase);
            float inset = 0.025f;
            for (int i = 0; i < 25; ++i)
            {
                var p = new Vector3(i % 5 - 2, i / 5 - 2, 1);
                float residual = Vector3.Dot(p, upperPlane) - top[i];
                if (Mathf.Abs(residual) > 0.22f || (!thatch && Mathf.Abs(Vector3.Dot(p, lowerPlane) - bottom[i]) > 0.25f))
                    return null;
                inset = Mathf.Max(inset, residual + 0.015f);
            }

            var vertices = new Vector3[8];
            for (int i = 0; i < 4; ++i)
            {
                float x = i == 1 || i == 2 ? 0.5f : -0.5f;
                float y = i >= 2 ? 0.5f : -0.5f;
                var p = new Vector3(x / 0.17f, y / 0.17f, 1);
                float high = Mathf.Clamp(Vector3.Dot(p, upperPlane) - inset, b.min.z + 0.025f, b.max.z);
                float low = Mathf.Clamp(Vector3.Dot(p, lowerPlane) + 0.015f, b.min.z, high - 0.02f);
                if (thatch) low = Mathf.Max(low, high - 0.26f);
                vertices[i] = new Vector3(b.center.x + x * b.size.x, b.center.y + y * b.size.y, high);
                vertices[i + 4] = new Vector3(vertices[i].x, vertices[i].y, low);
            }
            // TaleSpire's indirect draw arguments use the visual mesh's index
            // count. Trailing zero-area triangles keep this buffer compatible.
            int[] faces = { 0,1,2, 0,2,3, 4,6,5, 4,7,6, 0,4,5, 0,5,1,
                            1,5,6, 1,6,2, 2,6,7, 2,7,3, 3,7,4, 3,4,0 };
            var padded = new int[indices.Length];
            Array.Copy(faces, padded, faces.Length);
            var proxy = new Mesh { name = mesh.name + "_FoV", hideFlags = HideFlags.HideAndDontSave };
            proxy.vertices = vertices;
            proxy.triangles = padded;
            proxy.RecalculateBounds();
            proxy.UploadMeshData(true);
            return proxy;
        }
    }
}
