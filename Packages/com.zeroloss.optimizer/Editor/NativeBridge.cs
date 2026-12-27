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

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_check_single_channel_r_rgba8(
            byte[] rgba,
            uint pixelCount
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_check_lossless_half_res_rgba8(
            byte[] rgba,
            uint width,
            uint height,
            byte maxErr,
            byte wrapURepeat,
            byte wrapVRepeat,
            [Out] byte[] outHalfRgba
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_pack_rects_pot(
            uint[] rectsWh,
            uint rectCount,
            uint origW,
            uint origH,
            uint align,
            uint gutter,
            [Out] uint[] outXy,
            [Out] uint[] outWh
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
                var px2x2 = new byte[] { 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255 };
                var half1x1 = new byte[4];
                var testWh = new uint[] { 16, 16 };
                var testOutXy = new uint[2];
                var testOutWh = new uint[2];
                _nativeAvailable =
                    zl_classify_sparse_blendshapes(d, null, 1, 1, 1e-6f, m) == 0 &&
                    zl_prune_unreachable_colliders(pb, col, null, 1, 0.0f, keep) == 0 &&
                    zl_is_uniform_rgba8(px, 1, outPx) == 1 &&
                    zl_hash_bytes(px, 4, out _) == 0 &&
                    zl_bytes_equal_exact(px, outPx, 4) == 1 &&
                    zl_find_non_border_bbox_rgba8(px, 1, 1, bbox, outPx) == 0 &&
                    zl_check_single_channel_r_rgba8(px2x2, 4) == 1 &&
                    zl_check_lossless_half_res_rgba8(px2x2, 2, 2, 0, 0, 0, half1x1) == 1 &&
                    zl_pack_rects_pot(testWh, 1, 128, 128, 4, 4, testOutXy, testOutWh) == 0;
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

        internal static bool IsSingleChannelRRgba8(byte[] rgba, int pixelCount)
        {
            if (rgba == null || pixelCount <= 0 || rgba.LongLength < (long)pixelCount * 4L)
                return false;

            if (IsNativeAvailable())
            {
                try
                {
                    return zl_check_single_channel_r_rgba8(rgba, (uint)pixelCount) == 1;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }

            long byteLen = (long)pixelCount * 4L;
            if (byteLen > int.MaxValue) return false;
            for (int i = 0; i < (int)byteLen; i += 4)
            {
                byte r = rgba[i];
                if (rgba[i + 1] != r || rgba[i + 2] != r || rgba[i + 3] != 255)
                    return false;
            }
            return true;
        }

        internal static bool TryLosslessHalfResRgba8(
            byte[] rgba, int width, int height, byte maxErr, bool wrapURepeat, bool wrapVRepeat, out byte[] halfRgba)
        {
            halfRgba = null;
            if (rgba == null || width < 2 || height < 2 || ((width | height) & 1) != 0)
                return false;
            long srcBytes = (long)width * height * 4L;
            if (srcBytes > int.MaxValue || rgba.LongLength < srcBytes)
                return false;

            int hw = width / 2;
            int hh = height / 2;
            var candidate = new byte[hw * hh * 4];

            if (IsNativeAvailable())
            {
                try
                {
                    if (zl_check_lossless_half_res_rgba8(
                            rgba, (uint)width, (uint)height, maxErr,
                            (byte)(wrapURepeat ? 1 : 0), (byte)(wrapVRepeat ? 1 : 0), candidate) == 1)
                    {
                        halfRgba = candidate;
                        return true;
                    }
                    return false;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }

            for (int hy = 0; hy < hh; hy++)
            {
                int y0 = hy * 2;
                int y1 = y0 + 1;
                for (int hx = 0; hx < hw; hx++)
                {
                    int x0 = hx * 2;
                    int x1 = x0 + 1;
                    int i00 = (y0 * width + x0) * 4;
                    int i10 = (y0 * width + x1) * 4;
                    int i01 = (y1 * width + x0) * 4;
                    int i11 = (y1 * width + x1) * 4;
                    int o = (hy * hw + hx) * 4;
                    for (int c = 0; c < 4; c++)
                    {
                        candidate[o + c] = (byte)((rgba[i00 + c] + rgba[i10 + c] + rgba[i01 + c] + rgba[i11 + c] + 2) >> 2);
                    }
                }
            }

            int limit = 16 * maxErr;
            for (int y = 0; y < height; y++)
            {
                int iy = y >> 1;
                int jy;
                if ((y & 1) == 0) jy = iy == 0 ? (wrapVRepeat ? hh - 1 : 0) : iy - 1;
                else jy = iy + 1 >= hh ? (wrapVRepeat ? 0 : hh - 1) : iy + 1;

                int rowBase = iy * hw;
                int adjBase = jy * hw;
                int srcRow = y * width;
                for (int x = 0; x < width; x++)
                {
                    int ix = x >> 1;
                    int jx;
                    if ((x & 1) == 0) jx = ix == 0 ? (wrapURepeat ? hw - 1 : 0) : ix - 1;
                    else jx = ix + 1 >= hw ? (wrapURepeat ? 0 : hw - 1) : ix + 1;

                    int p00 = (rowBase + ix) * 4;
                    int p10 = (rowBase + jx) * 4;
                    int p01 = (adjBase + ix) * 4;
                    int p11 = (adjBase + jx) * 4;
                    int s = (srcRow + x) * 4;
                    for (int c = 0; c < 4; c++)
                    {
                        int v = 9 * candidate[p00 + c] + 3 * candidate[p10 + c] + 3 * candidate[p01 + c] + candidate[p11 + c];
                        int diff = v - (rgba[s + c] << 4);
                        if (diff < 0) diff = -diff;
                        if (diff > limit) return false;
                    }
                }
            }

            halfRgba = candidate;
            return true;
        }

        private static int AlignUp(int v, int align) => ((v + align - 1) / align) * align;

        private static int NextPow2(int n, int minVal)
        {
            int p = Math.Max(minVal, 1);
            while (p < n && p < 8192) p <<= 1;
            return p;
        }

        /// <summary>
        /// Packs axis-aligned rectangles into the smallest POT canvas strictly smaller than (origW, origH).
        /// Uses Rust native packer with identical managed C# shelf-pack fallback.
        /// </summary>
        internal static bool TryPackRectsPot(
            int[] widths, int[] heights, int origW, int origH, int align, int gutter,
            out int[] outX, out int[] outY, out int newW, out int newH)
        {
            outX = null; outY = null; newW = 0; newH = 0;
            if (widths == null || heights == null || widths.Length == 0 || widths.Length != heights.Length
                || origW <= 0 || origH <= 0 || align <= 0 || gutter < 0)
                return false;

            int n = widths.Length;
            var whFlat = new uint[n * 2];
            for (int i = 0; i < n; i++)
            {
                if (widths[i] <= 0 || heights[i] <= 0) return false;
                whFlat[i * 2] = (uint)widths[i];
                whFlat[i * 2 + 1] = (uint)heights[i];
            }

            if (IsNativeAvailable())
            {
                try
                {
                    var xy = new uint[n * 2];
                    var wh = new uint[2];
                    int rc = zl_pack_rects_pot(whFlat, (uint)n, (uint)origW, (uint)origH, (uint)align, (uint)gutter, xy, wh);
                    if (rc == 0)
                    {
                        outX = new int[n];
                        outY = new int[n];
                        for (int i = 0; i < n; i++) { outX[i] = (int)xy[i * 2]; outY[i] = (int)xy[i * 2 + 1]; }
                        newW = (int)wh[0];
                        newH = (int)wh[1];
                        return true;
                    }
                    return false;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }

            // Managed C# fallback matching Rust shelf_pack_aligned
            var order = new int[n];
            long totalArea = 0;
            int maxW = 64, maxH = 64;
            for (int i = 0; i < n; i++)
            {
                order[i] = i;
                totalArea += (long)widths[i] * heights[i];
                maxW = Math.Max(maxW, AlignUp(widths[i], align));
                maxH = Math.Max(maxH, AlignUp(heights[i], align));
            }
            Array.Sort(order, (a, b) =>
            {
                int cmp = heights[b].CompareTo(heights[a]);
                return cmp != 0 ? cmp : widths[b].CompareTo(widths[a]);
            });

            var candidates = new System.Collections.Generic.List<(int cw, int ch)>();
            for (int cw = NextPow2(maxW, 64); cw <= 8192; cw <<= 1)
                for (int ch = NextPow2(maxH, 64); ch <= 8192; ch <<= 1)
                    if ((long)cw * ch >= totalArea && (long)cw * ch < (long)origW * origH)
                        candidates.Add((cw, ch));
            candidates.Sort((a, b) =>
            {
                int cmp = ((long)a.cw * a.ch).CompareTo((long)b.cw * b.ch);
                return cmp != 0 ? cmp : Math.Abs(a.cw - a.ch).CompareTo(Math.Abs(b.cw - b.ch));
            });

            foreach (var (cw, ch) in candidates)
            {
                var px = new int[n];
                var py = new int[n];
                int x = 0, y = 0, shelfH = 0;
                bool ok = true;
                for (int oi = 0; oi < n; oi++)
                {
                    int idx = order[oi];
                    long fitW = AlignUp(widths[idx], align);
                    long fitH = AlignUp(heights[idx], align);
                    long advW = ((long)widths[idx] + gutter + align - 1) / align * align;
                    long advH = ((long)heights[idx] + gutter + align - 1) / align * align;
                    if (x + fitW > cw)
                    {
                        x = 0;
                        y = (int)(((long)y + shelfH + align - 1) / align * align);
                        shelfH = 0;
                    }
                    if (y + fitH > ch || x + fitW > cw) { ok = false; break; }
                    px[idx] = x;
                    py[idx] = y;
                    x = (int)Math.Min(int.MaxValue, (long)x + advW);
                    shelfH = (int)Math.Max(shelfH, Math.Min(int.MaxValue, advH));
                }
                if (ok)
                {
                    outX = px; outY = py; newW = cw; newH = ch;
                    return true;
                }
            }
            return false;
        }
    }
}
