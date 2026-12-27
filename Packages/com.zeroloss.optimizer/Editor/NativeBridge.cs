using System;
using System.Runtime.InteropServices;

namespace ZeroLoss.Editor
{
    internal static class NativeBridge
    {
        private const string DllName = "zeroloss_native";
        private static bool? _nativeAvailable;

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_classify_sparse_blendshapes(
            float[] deltasPosXyz,
            float[] deltasNrmXyz,
            uint vertCount,
            uint numKeys,
            float eps,
            [Out] byte[] outActiveMask
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_prune_unreachable_colliders(
            float[] pbSphere,
            float[] colSpheres,
            byte[] colMovableFlags,
            uint colCount,
            float safetyMargin,
            [Out] byte[] outKeepMask
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_is_uniform_rgba8(
            byte[] rgba,
            uint pixelCount,
            [Out] byte[] outRgba4
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_hash_bytes(
            byte[] data,
            uint byteLen,
            out ulong outHash
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_bytes_equal_exact(
            byte[] a,
            byte[] b,
            uint byteLen
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_find_non_border_bbox_rgba8(
            byte[] rgba,
            uint width,
            uint height,
            [Out] uint[] outBbox4,
            [Out] byte[] outBg4
        );

        internal static bool IsNativeAvailable()
        {
            if (_nativeAvailable.HasValue) return _nativeAvailable.Value;
            try
            {
                var d = new float[3];
                var m = new byte[1];
                var pb = new float[4];
                var col = new float[4];
                var keep = new byte[1];
                var px = new byte[4];
                var outPx = new byte[4];
                var bbox = new uint[4];
                _nativeAvailable =
                    zl_classify_sparse_blendshapes(d, null, 1, 1, 1e-6f, m) == 0 &&
                    zl_prune_unreachable_colliders(pb, col, null, 1, 0.0f, keep) == 0 &&
                    zl_is_uniform_rgba8(px, 1, outPx) == 1 &&
                    zl_hash_bytes(px, 4, out _) == 0 &&
                    zl_bytes_equal_exact(px, outPx, 4) == 1 &&
                    zl_find_non_border_bbox_rgba8(px, 1, 1, bbox, outPx) == 0;
            }
            catch (DllNotFoundException) { _nativeAvailable = false; }
            catch (EntryPointNotFoundException) { _nativeAvailable = false; }
            catch (BadImageFormatException) { _nativeAvailable = false; }
            return _nativeAvailable.Value;
        }

        internal static bool ClassifySparseBlendShapes(
            float[] deltasPosXyz,
            float[] deltasNrmXyz,
            int vertCount,
            int numKeys,
            float eps,
            byte[] outActiveMask)
        {
            if (deltasPosXyz == null || outActiveMask == null || vertCount <= 0 || numKeys <= 0)
                return false;
            if (float.IsNaN(eps) || float.IsInfinity(eps) || eps < 0f)
                return false;

            long expected = (long)vertCount * numKeys * 3L;
            if (deltasPosXyz.LongLength < expected || outActiveMask.Length < vertCount)
                return false;
            if (deltasNrmXyz != null && deltasNrmXyz.LongLength < expected)
                return false;

            if (IsNativeAvailable())
            {
                try
                {
                    return zl_classify_sparse_blendshapes(
                        deltasPosXyz, deltasNrmXyz, (uint)vertCount, (uint)numKeys, eps, outActiveMask) == 0;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }

            Array.Clear(outActiveMask, 0, vertCount);
            double epsSq = (double)eps * eps;
            for (int k = 0; k < numKeys; k++)
            {
                long baseIdx = (long)k * vertCount * 3L;
                for (int v = 0; v < vertCount; v++)
                {
                    if (outActiveMask[v] != 0) continue;
                    long idx = baseIdx + (long)v * 3L;
                    double dx = deltasPosXyz[idx];
                    double dy = deltasPosXyz[idx + 1];
                    double dz = deltasPosXyz[idx + 2];
                    if (!(dx * dx + dy * dy + dz * dz <= epsSq))
                    {
                        outActiveMask[v] = 1;
                        continue;
                    }
                    if (deltasNrmXyz != null)
                    {
                        double nx = deltasNrmXyz[idx];
                        double ny = deltasNrmXyz[idx + 1];
                        double nz = deltasNrmXyz[idx + 2];
                        if (!(nx * nx + ny * ny + nz * nz <= epsSq))
                            outActiveMask[v] = 1;
                    }
                }
            }
            return true;
        }

        internal static bool PruneUnreachableColliders(
            float[] pbSphere,
            float[] colSpheres,
            byte[] colMovableFlags,
            int colCount,
            float safetyMargin,
            byte[] outKeepMask)
        {
            if (pbSphere == null || pbSphere.Length < 4 || colSpheres == null || outKeepMask == null || colCount <= 0)
                return false;
            if (float.IsNaN(safetyMargin) || float.IsInfinity(safetyMargin) || safetyMargin < 0f)
                return false;
            if (colSpheres.LongLength < (long)colCount * 4L || outKeepMask.Length < colCount)
                return false;
            if (colMovableFlags != null && colMovableFlags.Length < colCount)
                return false;

            if (IsNativeAvailable())
            {
                try
                {
                    return zl_prune_unreachable_colliders(
                        pbSphere, colSpheres, colMovableFlags, (uint)colCount, safetyMargin, outKeepMask) == 0;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }

            double px = pbSphere[0], py = pbSphere[1], pz = pbSphere[2], pr = pbSphere[3];
            double margin = safetyMargin;
            for (int i = 0; i < colCount; i++)
            {
                if (colMovableFlags != null && colMovableFlags[i] != 0)
                {
                    outKeepMask[i] = 1;
                    continue;
                }
                int b = i * 4;
                double reach = pr + colSpheres[b + 3] + margin;
                if (double.IsNaN(reach) || double.IsInfinity(reach))
                {
                    outKeepMask[i] = 1;
                    continue;
                }
                if (reach < 0.0) reach = 0.0;
                double dx = colSpheres[b] - px;
                double dy = colSpheres[b + 1] - py;
                double dz = colSpheres[b + 2] - pz;
                double d2 = dx * dx + dy * dy + dz * dz;
                outKeepMask[i] = (byte)(!(d2 > reach * reach) ? 1 : 0);
            }
            return true;
        }

        internal static bool IsUniformRgba8(byte[] rgba, int pixelCount, byte[] outRgba4)
        {
            if (rgba == null || outRgba4 == null || pixelCount <= 0 || outRgba4.Length < 4)
                return false;
            if (rgba.LongLength < (long)pixelCount * 4L)
                return false;

            if (IsNativeAvailable())
            {
                try
                {
                    return zl_is_uniform_rgba8(rgba, (uint)pixelCount, outRgba4) == 1;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }

            byte r = rgba[0], g = rgba[1], b = rgba[2], a = rgba[3];
            int byteLen = pixelCount * 4;
            for (int i = 4; i < byteLen; i += 4)
            {
                if (rgba[i] != r || rgba[i + 1] != g || rgba[i + 2] != b || rgba[i + 3] != a)
                    return false;
            }
            outRgba4[0] = r; outRgba4[1] = g; outRgba4[2] = b; outRgba4[3] = a;
            return true;
        }

        internal static ulong HashBytes(byte[] data)
        {
            if (data == null || data.Length == 0) return 0UL;
            if (IsNativeAvailable())
            {
                try
                {
                    if (zl_hash_bytes(data, (uint)data.Length, out ulong h) == 0)
                        return h;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }
            ulong hash = 0xcbf29ce484222325UL;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= 0x100000001b3UL;
            }
            return hash;
        }

        internal static bool BytesEqualExact(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            if (a.Length == 0) return true;
            if (IsNativeAvailable())
            {
                try
                {
                    return zl_bytes_equal_exact(a, b, (uint)a.Length) == 1;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        internal static bool FindNonBorderBboxRgba8(
            byte[] rgba, int width, int height, out int minX, out int minY, out int maxX, out int maxY, byte[] outBg4)
        {
            minX = minY = maxX = maxY = 0;
            if (rgba == null || outBg4 == null || width <= 0 || height <= 0 || outBg4.Length < 4)
                return false;
            if (rgba.LongLength < (long)width * height * 4L)
                return false;

            if (IsNativeAvailable())
            {
                try
                {
                    var bbox = new uint[4];
                    int rc = zl_find_non_border_bbox_rgba8(rgba, (uint)width, (uint)height, bbox, outBg4);
                    if (rc == 1)
                    {
                        minX = (int)bbox[0]; minY = (int)bbox[1]; maxX = (int)bbox[2]; maxY = (int)bbox[3];
                        return true;
                    }
                    if (rc == 0) return false;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }

            byte r = rgba[0], g = rgba[1], b = rgba[2], a = rgba[3];
            outBg4[0] = r; outBg4[1] = g; outBg4[2] = b; outBg4[3] = a;
            int lx = width, ly = height, hx = 0, hy = 0;
            bool found = false;
            for (int y = 0; y < height; y++)
            {
                int row = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int i = row + x * 4;
                    if (rgba[i] != r || rgba[i + 1] != g || rgba[i + 2] != b || rgba[i + 3] != a)
                    {
                        found = true;
                        if (x < lx) lx = x;
                        if (x > hx) hx = x;
                        if (y < ly) ly = y;
                        if (y > hy) hy = y;
                    }
                }
            }
            if (!found) return false;
            minX = lx; minY = ly; maxX = hx; maxY = hy;
            return true;
        }
    }
}
