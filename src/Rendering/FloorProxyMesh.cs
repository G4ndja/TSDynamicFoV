using System.Collections.Generic;
using UnityEngine;

namespace TSDynamicFoV.Rendering
{
    internal static class FloorProxyMesh
    {
        private const int ProbeGrid = 7;
        private const float MaximumRelief = 0.18f;
        private const float SurfaceInset = 0.080f;

        public static Mesh Build(Mesh mesh, int submesh, int up, float scale)
        {
            if (mesh == null || !mesh.isReadable || (uint)submesh >= mesh.subMeshCount ||
                mesh.GetTopology(submesh) != MeshTopology.Triangles)
                return null;

            int axis = Mathf.Abs(up) - 1;
            int u = (axis + 1) % 3;
            int v = (axis + 2) % 3;
            int sign = up > 0 ? 1 : -1;
            Bounds bounds = mesh.bounds;
            float thickness = bounds.size[axis] * scale;
            if (Mathf.Min(bounds.size[u], bounds.size[v]) * scale < 0.45f || thickness > 0.85f ||
                bounds.size[axis] > 0.78f * Mathf.Min(bounds.size[u], bounds.size[v]))
                return null;

            var vertices = new List<Vector3>(mesh.vertexCount);
            mesh.GetVertices(vertices);
            int[] indices = mesh.GetIndices(submesh);
            var surface = new float[ProbeGrid * ProbeGrid];
            for (int i = 0; i < surface.Length; ++i)
                surface[i] = float.NegativeInfinity;
            float highest = float.NegativeInfinity;
            float lowest = float.PositiveInfinity;
            Vector3 min = bounds.min;
            Vector3 size = bounds.size;
            // Probe the upper envelope, including near the tile edges. A stair, rim or wall
            // above the deck is structural; its height range rules out the floor proxy.
            Vector2 step = new Vector2(size[u], size[v]) / ProbeGrid;
            Vector2 origin = new Vector2(min[u], min[v]) + step * 0.5f;
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                Vector3 a = vertices[indices[i]];
                Vector3 b = vertices[indices[i + 1]];
                Vector3 c = vertices[indices[i + 2]];
                highest = Mathf.Max(highest, Mathf.Max(sign * a[axis], Mathf.Max(sign * b[axis], sign * c[axis])));
                lowest = Mathf.Min(lowest, Mathf.Min(sign * a[axis], Mathf.Min(sign * b[axis], sign * c[axis])));
                Vector2 ab = new Vector2(b[u] - a[u], b[v] - a[v]);
                Vector2 ac = new Vector2(c[u] - a[u], c[v] - a[v]);
                float det = ab.x * ac.y - ab.y * ac.x;
                if (Mathf.Abs(det) < 1e-9f)
                    continue;

                int startX = Mathf.Max(0, Mathf.CeilToInt((Mathf.Min(a[u], Mathf.Min(b[u], c[u])) - origin.x) / step.x - 1e-4f));
                int startY = Mathf.Max(0, Mathf.CeilToInt((Mathf.Min(a[v], Mathf.Min(b[v], c[v])) - origin.y) / step.y - 1e-4f));
                int endX = Mathf.Min(ProbeGrid - 1, Mathf.FloorToInt((Mathf.Max(a[u], Mathf.Max(b[u], c[u])) - origin.x) / step.x + 1e-4f));
                int endY = Mathf.Min(ProbeGrid - 1, Mathf.FloorToInt((Mathf.Max(a[v], Mathf.Max(b[v], c[v])) - origin.y) / step.y + 1e-4f));
                for (int y = startY; y <= endY; ++y)
                {
                    for (int x = startX; x <= endX; ++x)
                    {
                        var d = origin + new Vector2(x * step.x - a[u], y * step.y - a[v]);
                        float s = (d.x * ac.y - d.y * ac.x) / det;
                        float t = (ab.x * d.y - ab.y * d.x) / det;
                        if (s < -1e-4f || t < -1e-4f || s + t > 1.0001f)
                            continue;

                        int probe = y * ProbeGrid + x;
                        float height = sign * (a[axis] + s * (b[axis] - a[axis]) + t * (c[axis] - a[axis]));
                        surface[probe] = Mathf.Max(surface[probe], height);
                    }
                }
            }

            int supported = 0;
            float deck = highest;
            foreach (float height in surface)
            {
                if (float.IsNegativeInfinity(height))
                    continue;
                deck = Mathf.Min(deck, height);
                ++supported;
            }
            if (supported < 16 || (highest - deck) * scale > MaximumRelief)
                return null;

            // Preserve the horizontal outline, gaps, and underside. A thin deck translates
            // down rather than becoming thicker when its decorative surface is removed.
            float cap = deck - SurfaceInset / scale;
            float underside = Mathf.Min(lowest, cap - Mathf.Min((highest - lowest) * 0.2f, 0.015f / scale));
            float shift = underside - lowest;
            return BuildMesh(mesh, vertices, indices, axis, sign, cap, shift);
        }

        private static Mesh BuildMesh(Mesh mesh, List<Vector3> vertices, int[] indices,
            int axis, int sign, float cap, float shift)
        {
            var changed = new bool[vertices.Count];
            foreach (int i in indices)
            {
                if (changed[i])
                    continue;
                changed[i] = true;
                Vector3 point = vertices[i];
                point[axis] = sign * Mathf.Min(sign * point[axis] + shift, cap);
                vertices[i] = point;
            }
            var proxy = Object.Instantiate(mesh);
            proxy.name = mesh.name + "_FoVFloor";
            proxy.hideFlags = HideFlags.HideAndDontSave;
            proxy.SetVertices(vertices);
            proxy.RecalculateBounds();
            proxy.UploadMeshData(true);
            return proxy;
        }
    }
}
