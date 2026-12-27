using System;
using System.Collections.Generic;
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

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_transcode_bc3_to_bc1_exact(
            byte[] srcBc3,
            uint blockCount,
            [Out] byte[] dstBc1
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_verify_mip_drop_rgba8(
            byte[] mipHiRgba8,
            uint wm,
            uint hm,
            byte[] mipLoRgba8,
            uint wk,
            uint hk,
            byte[] reachableMask,
            uint isSrgb,
            uint wrapU,
            uint wrapV,
            uint maxTol,
            out uint outMaxErr
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_find_reachable_sparse_bbox_rgba8(
            byte[] rgba8,
            uint w,
            uint h,
            byte[] reachableMask,
            byte bgR,
            byte bgG,
            byte bgB,
            byte bgA,
            uint tol,
            [Out] uint[] outBbox
        );

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int zl_pack_tile_masks_pot(
            uint[] maskDims,
            uint[] maskOffsets,
            byte[] tileMasks,
            uint n,
            uint tilePx,
            uint origW,
            uint origH,
            uint alignTiles,
            [Out] uint[] outXyTiles,
            [Out] uint[] outCanvasPx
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
                var bc3 = new byte[16];
                bc3[0] = bc3[1] = 255;
                _nativeAvailable =
                    zl_classify_sparse_blendshapes(d, null, 1, 1, 1e-6f, m) == 0 &&
                    zl_prune_unreachable_colliders(pb, col, null, 1, 0.0f, keep) == 0 &&
                    zl_is_uniform_rgba8(px, 1, outPx) == 1 &&
                    zl_hash_bytes(px, 4, out _) == 0 &&
                    zl_bytes_equal_exact(px, outPx, 4) == 1 &&
                    zl_find_non_border_bbox_rgba8(px, 1, 1, bbox, outPx) == 0 &&
                    zl_check_single_channel_r_rgba8(px2x2, 4) == 1 &&
                    zl_check_lossless_half_res_rgba8(px2x2, 2, 2, 0, 0, 0, half1x1) == 1 &&
                    zl_pack_rects_pot(testWh, 1, 128, 128, 4, 4, testOutXy, testOutWh) == 0 &&
                    zl_transcode_bc3_to_bc1_exact(bc3, 1, new byte[8]) == 1 &&
                    zl_verify_mip_drop_rgba8(px2x2, 2, 2, px2x2, 1, 1, null, 0, 0, 0, 0, out _) == 1 &&
                    zl_find_reachable_sparse_bbox_rgba8(px2x2, 2, 2, null, 0, 0, 0, 255, 0, bbox) == 0 &&
                    zl_pack_tile_masks_pot(
                        new uint[] { 1, 1 }, new uint[1], new byte[] { 1 }, 1, 16, 128, 128, 1, testOutXy, testOutWh) == 0;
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

            var candidates = new List<(int cw, int ch)>();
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

        /// <summary>Transcodes opaque BC3 blocks to BC1 without changing decoded texels.</summary>
        internal static bool TranscodeBc3ToBc1Exact(byte[] srcBc3, int blockCount, byte[] dstBc1)
        {
            if (srcBc3 == null || dstBc1 == null || blockCount <= 0
                || srcBc3.LongLength < blockCount * 16L || dstBc1.LongLength < blockCount * 8L)
                return false;

            if (IsNativeAvailable())
            {
                try
                {
                    return zl_transcode_bc3_to_bc1_exact(srcBc3, (uint)blockCount, dstBc1) == 1;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }
            return TranscodeBc3ToBc1Managed(srcBc3, blockCount, dstBc1);
        }

        internal static bool TranscodeBc3ToBc1Managed(byte[] src, int blockCount, byte[] dst)
        {
            for (int i = 0; i < blockCount; i++)
            {
                int s = i * 16, d = i * 8;
                if (!IsBc3BlockOpaque(src, s)) return false;
                int c0 = src[s + 8] | (src[s + 9] << 8);
                int c1 = src[s + 10] | (src[s + 11] << 8);
                if (c0 < c1)
                {
                    // BC1 selects 4-color mode only when c0 > c1; swapping endpoints flips index bit 0.
                    dst[d] = src[s + 10]; dst[d + 1] = src[s + 11];
                    dst[d + 2] = src[s + 8]; dst[d + 3] = src[s + 9];
                    for (int k = 4; k < 8; k++) dst[d + k] = (byte)(src[s + 8 + k] ^ 0x55);
                }
                else
                {
                    Buffer.BlockCopy(src, s + 8, dst, d, 8);
                    // BC1 index 3 is transparent black for equal endpoints.
                    if (c0 == c1) Array.Clear(dst, d + 4, 4);
                }
            }
            return true;
        }

        private static bool IsBc3BlockOpaque(byte[] src, int s)
        {
            int a0 = src[s], a1 = src[s + 1];
            ulong indices = 0;
            for (int k = 0; k < 6; k++) indices |= (ulong)src[s + 2 + k] << (8 * k);
            // With integer division, a blend reaches 255 only if both endpoints do.
            if (a0 > a1) return a0 == 255 && indices == 0;
            if (a1 < 255) return indices == (1UL << 48) - 1;
            for (int t = 0; t < 16; t++)
            {
                int idx = (int)(indices >> (3 * t)) & 7;
                if (idx == 1 || idx == 7) continue;
                if (idx == 6 || a0 != 255) return false;
            }
            return true;
        }

        /// <summary>Checks that bilinear sampling of `lo` reproduces reachable texels of `hi`.</summary>
        /// <param name="reachableMask">One byte per `hi` texel; null marks every texel reachable.</param>
        internal static bool VerifyMipDropExact(
            byte[] hi, int wm, int hm, byte[] lo, int wk, int hk, byte[] reachableMask,
            bool isSrgb, bool repeatU, bool repeatV, uint maxTol, out uint maxErr)
        {
            maxErr = uint.MaxValue;
            if (hi == null || lo == null || wk <= 0 || hk <= 0 || wm < wk || hm < hk
                || hi.LongLength < (long)wm * hm * 4L || lo.LongLength < (long)wk * hk * 4L
                || (reachableMask != null && reachableMask.LongLength < (long)wm * hm))
                return false;

            if (IsNativeAvailable())
            {
                try
                {
                    return zl_verify_mip_drop_rgba8(
                        hi, (uint)wm, (uint)hm, lo, (uint)wk, (uint)hk, reachableMask,
                        isSrgb ? 1u : 0u, repeatU ? 1u : 0u, repeatV ? 1u : 0u, maxTol, out maxErr) == 1;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }
            return VerifyMipDropManaged(hi, wm, hm, lo, wk, hk, reachableMask, isSrgb, repeatU, repeatV, maxTol, out maxErr);
        }

        internal static bool VerifyMipDropManaged(
            byte[] hi, int wm, int hm, byte[] lo, int wk, int hk, byte[] mask,
            bool isSrgb, bool repeatU, bool repeatV, uint maxTol, out uint maxErr)
        {
            int worst = 0;
            for (int y = 0; y < hm; y++)
            {
                TexelMath.BilinearAxis((y + 0.5) / hm * hk - 0.5, hk, repeatV, out int y0, out int y1, out double fy);
                for (int x = 0; x < wm; x++)
                {
                    int i = y * wm + x;
                    if (mask != null && mask[i] == 0) continue;
                    TexelMath.BilinearAxis((x + 0.5) / wm * wk - 0.5, wk, repeatU, out int x0, out int x1, out double fx);
                    for (int c = 0; c < 4; c++)
                    {
                        bool gamma = isSrgb && c != 3;
                        double v = TexelMath.Bilinear(lo, wk, x0, x1, fx, y0, y1, fy, c, gamma);
                        worst = Math.Max(worst, Math.Abs(hi[i * 4 + c] - TexelMath.ToByte(v, gamma)));
                    }
                }
            }
            maxErr = (uint)worst;
            return maxErr <= maxTol;
        }

        /// <summary>Finds inclusive bounds of reachable texels outside the background.</summary>
        /// <returns>1 when found, 0 when all reachable texels are background, -1 when invalid.</returns>
        internal static int FindReachableSparseBbox(
            byte[] rgba, int w, int h, byte[] reachableMask, byte bgR, byte bgG, byte bgB, byte bgA, uint tol, uint[] outBbox)
        {
            if (rgba == null || outBbox == null || outBbox.Length < 4 || w <= 0 || h <= 0
                || rgba.LongLength < (long)w * h * 4L
                || (reachableMask != null && reachableMask.LongLength < (long)w * h))
                return -1;

            if (IsNativeAvailable())
            {
                try
                {
                    int rc = zl_find_reachable_sparse_bbox_rgba8(
                        rgba, (uint)w, (uint)h, reachableMask, bgR, bgG, bgB, bgA, tol, outBbox);
                    return rc < 0 ? -1 : rc;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }
            return FindReachableSparseBboxManaged(rgba, w, h, reachableMask, bgR, bgG, bgB, bgA, tol, outBbox);
        }

        internal static int FindReachableSparseBboxManaged(
            byte[] rgba, int w, int h, byte[] mask, byte bgR, byte bgG, byte bgB, byte bgA, uint tol, uint[] outBbox)
        {
            if (tol >= 255) return 0;
            int minX = w, minY = h, maxX = 0, maxY = 0;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int t = y * w + x;
                    if (mask != null && mask[t] == 0) continue;
                    int i = t * 4;
                    if (Math.Abs(rgba[i] - bgR) <= tol && Math.Abs(rgba[i + 1] - bgG) <= tol
                        && Math.Abs(rgba[i + 2] - bgB) <= tol && Math.Abs(rgba[i + 3] - bgA) <= tol)
                        continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    maxY = y;
                }
            }
            if (minX == w) return 0;
            outBbox[0] = (uint)minX; outBbox[1] = (uint)minY; outBbox[2] = (uint)maxX; outBbox[3] = (uint)maxY;
            return 1;
        }

        internal sealed class TileMask
        {
            internal readonly int W, H, Count;
            internal readonly byte[] Tiles;
            internal readonly List<(int row, int word, ulong bits)> Words = new List<(int, int, ulong)>();

            internal TileMask(int w, int h, byte[] tiles)
            {
                W = w; H = h; Tiles = tiles;
                for (int y = 0; y < h; y++)
                {
                    for (int x0 = 0; x0 < w; x0 += 64)
                    {
                        ulong bits = 0;
                        for (int b = 0; b < 64 && x0 + b < w; b++)
                            if (tiles[y * w + x0 + b] != 0) { bits |= 1UL << b; Count++; }
                        if (bits != 0) Words.Add((y, x0 / 64, bits));
                    }
                }
            }

            internal bool SameShape(TileMask o)
            {
                if (W != o.W || H != o.H || Count != o.Count || Words.Count != o.Words.Count) return false;
                for (int i = 0; i < Words.Count; i++)
                    if (Words[i] != o.Words[i]) return false;
                return true;
            }
        }

        private const double MaxNativeTileSearch = 2e7;
        private const long MaxManagedTileTests = 2000000;

        /// <summary>Packs translated tile masks into the smallest fitting POT canvas.</summary>
        internal static bool PackTileMasksPot(
            IReadOnlyList<TileMask> masks, int tilePx, int origW, int origH, int alignTiles,
            out int[] outX, out int[] outY, out int newW, out int newH)
        {
            outX = null; outY = null; newW = 0; newH = 0;
            int align = Math.Max(1, alignTiles);
            var candidates = TileCanvasCandidates(masks, tilePx, origW, origH);
            if (candidates.Count == 0) return false;

            // The native kernel backtracks without a budget, so call it only when exhaustion is cheap.
            if (TileSearchBound(masks, candidates, tilePx, align) <= MaxNativeTileSearch && IsNativeAvailable())
            {
                try
                {
                    int n = masks.Count;
                    var dims = new uint[n * 2];
                    var offsets = new uint[n];
                    int total = 0;
                    for (int i = 0; i < n; i++)
                    {
                        dims[i * 2] = (uint)masks[i].W;
                        dims[i * 2 + 1] = (uint)masks[i].H;
                        offsets[i] = (uint)total;
                        total = checked(total + masks[i].W * masks[i].H);
                    }
                    var flat = new byte[total];
                    for (int i = 0; i < n; i++)
                        Buffer.BlockCopy(masks[i].Tiles, 0, flat, (int)offsets[i], masks[i].W * masks[i].H);
                    var xy = new uint[n * 2];
                    var canvas = new uint[2];
                    if (zl_pack_tile_masks_pot(
                            dims, offsets, flat, (uint)n, (uint)tilePx, (uint)origW, (uint)origH, (uint)align, xy, canvas) != 0)
                        return false;
                    outX = new int[n];
                    outY = new int[n];
                    for (int i = 0; i < n; i++) { outX[i] = (int)xy[i * 2]; outY[i] = (int)xy[i * 2 + 1]; }
                    newW = (int)canvas[0];
                    newH = (int)canvas[1];
                    return true;
                }
                catch (DllNotFoundException) { _nativeAvailable = false; }
                catch (EntryPointNotFoundException) { _nativeAvailable = false; }
                catch (BadImageFormatException) { _nativeAvailable = false; }
            }
            return PackTileMasksManaged(masks, candidates, tilePx, align, out outX, out outY, out newW, out newH);
        }

        internal static List<(int w, int h)> TileCanvasCandidates(IReadOnlyList<TileMask> masks, int tilePx, int origW, int origH)
        {
            var candidates = new List<(int w, int h)>();
            if (masks == null || masks.Count == 0 || tilePx <= 0 || origW <= 0 || origH <= 0) return candidates;
            int minW = 0, minH = 0;
            long occupied = 0;
            foreach (var m in masks)
            {
                if (m == null || m.W <= 0 || m.H <= 0) return candidates;
                minW = Math.Max(minW, m.W);
                minH = Math.Max(minH, m.H);
                occupied += m.Count;
            }
            for (int w = 64; w <= 8192; w <<= 1)
                for (int h = 64; h <= 8192; h <<= 1)
                    if (w % tilePx == 0 && h % tilePx == 0 && w / tilePx >= minW && h / tilePx >= minH
                        && (long)w * h < (long)origW * origH && (long)(w / tilePx) * (h / tilePx) >= occupied)
                        candidates.Add((w, h));
            candidates.Sort((a, b) =>
            {
                int cmp = ((long)a.w * a.h).CompareTo((long)b.w * b.h);
                if (cmp == 0) cmp = Math.Abs(a.w - a.h).CompareTo(Math.Abs(b.w - b.h));
                return cmp != 0 ? cmp : a.w.CompareTo(b.w);
            });
            return candidates;
        }

        private static double TileSearchBound(
            IReadOnlyList<TileMask> masks, List<(int w, int h)> candidates, int tilePx, int align)
        {
            double sum = 0;
            foreach (var (w, h) in candidates)
            {
                double nodes = 1;
                foreach (var m in masks)
                    nodes *= (double)((w / tilePx - m.W) / align + 1) * ((h / tilePx - m.H) / align + 1);
                sum += nodes;
            }
            return sum;
        }

        internal static bool PackTileMasksManaged(
            IReadOnlyList<TileMask> masks, List<(int w, int h)> candidates, int tilePx, int align,
            out int[] outX, out int[] outY, out int newW, out int newH)
        {
            outX = null; outY = null; newW = 0; newH = 0;
            var order = new int[masks.Count];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            Array.Sort(order, (a, b) =>
            {
                int cmp = masks[b].Count.CompareTo(masks[a].Count);
                if (cmp == 0) cmp = masks[b].H.CompareTo(masks[a].H);
                if (cmp == 0) cmp = masks[b].W.CompareTo(masks[a].W);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
            foreach (var (w, h) in candidates)
            {
                if (!SearchTilePlacement(masks, order, w / tilePx, h / tilePx, align, out var xs, out var ys)) continue;
                outX = xs; outY = ys; newW = w; newH = h;
                return true;
            }
            return false;
        }

        private static bool SearchTilePlacement(
            IReadOnlyList<TileMask> masks, int[] order, int width, int height, int align, out int[] xs, out int[] ys)
        {
            int n = order.Length;
            xs = new int[n];
            ys = new int[n];

            // Solid masks each cover a distinct point of a lattice spaced by the minimum extents.
            int cols = (width + align - 1) / align, rows = (height + align - 1) / align;
            int minCols = cols, minRows = rows, solids = 0;
            foreach (int id in order)
            {
                var m = masks[id];
                if (m.Count != m.W * m.H) continue;
                solids++;
                minCols = Math.Min(minCols, (m.W + align - 1) / align);
                minRows = Math.Min(minRows, (m.H + align - 1) / align);
                if (solids > (cols / minCols) * (rows / minRows)) return false;
            }

            int stride = (width + 63) / 64 + 1;
            var grid = new ulong[stride * height];
            var next = new long[n];
            // Always allow one full first-fit descent before giving up on backtracking.
            long budget = Math.Max(MaxManagedTileTests, 2L * n * cols * rows);
            int depth = 0;
            while (depth < n)
            {
                var mask = masks[order[depth]];
                int nx = (width - mask.W) / align + 1, ny = (height - mask.H) / align + 1;
                bool placed = false;
                while (next[depth] < (long)nx * ny)
                {
                    if (--budget < 0) return false;
                    long p = next[depth]++;
                    int x = (int)(p % nx) * align, y = (int)(p / nx) * align;
                    if (!TryStampTiles(grid, stride, mask, x, y)) continue;
                    xs[order[depth]] = x;
                    ys[order[depth]] = y;
                    depth++;
                    // Identical masks are interchangeable, so only ordered placements are searched.
                    if (depth < n)
                        next[depth] = mask.Count != 0 && mask.SameShape(masks[order[depth]]) ? p + 1 : 0;
                    placed = true;
                    break;
                }
                if (placed) continue;
                if (--depth < 0) return false;
                int prev = order[depth];
                ToggleTiles(grid, stride, masks[prev], xs[prev], ys[prev]);
            }
            return true;
        }

        private static bool TryStampTiles(ulong[] grid, int stride, TileMask mask, int x, int y)
        {
            int shift = x & 63, origin = y * stride + x / 64;
            foreach (var (row, word, bits) in mask.Words)
            {
                int i = origin + row * stride + word;
                if ((grid[i] & (bits << shift)) != 0) return false;
                if (shift != 0 && (grid[i + 1] & (bits >> (64 - shift))) != 0) return false;
            }
            ToggleTiles(grid, stride, mask, x, y);
            return true;
        }

        private static void ToggleTiles(ulong[] grid, int stride, TileMask mask, int x, int y)
        {
            int shift = x & 63, origin = y * stride + x / 64;
            foreach (var (row, word, bits) in mask.Words)
            {
                int i = origin + row * stride + word;
                grid[i] ^= bits << shift;
                if (shift != 0) grid[i + 1] ^= bits >> (64 - shift);
            }
        }
    }

    /// <summary>Block footprint of a texture format; uncompressed formats use 1x1 blocks.</summary>
    internal readonly struct BlockLayout
    {
        internal readonly int W, H, Bytes;
        internal BlockLayout(int w, int h, int bytes) { W = w; H = h; Bytes = bytes; }
    }

    /// <summary>Translation-only copy between mip-0 texel rectangles.</summary>
    internal readonly struct BlockRegion
    {
        internal readonly int SrcX, SrcY, DstX, DstY, W, H;
        internal BlockRegion(int srcX, int srcY, int dstX, int dstY, int w, int h)
        {
            SrcX = srcX; SrcY = srcY; DstX = dstX; DstY = dstY; W = w; H = h;
        }
    }

    internal enum TexelAddress { Clamp, Repeat, Discard }

    /// <summary>Engine-independent texel and block arithmetic.</summary>
    internal static class TexelMath
    {
        private static readonly double[] SrgbToLinear = BuildSrgbToLinear();

        private static double[] BuildSrgbToLinear()
        {
            var t = new double[256];
            for (int i = 0; i < 256; i++)
            {
                double x = i / 255.0;
                t[i] = x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
            }
            return t;
        }

        private static double ToByteScale(double v, bool gamma)
        {
            if (!gamma) return v;
            return 255.0 * (v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1.0 / 2.4) - 0.055);
        }

        internal static int ToByte(double v, bool gamma)
            => (int)Math.Max(0.0, Math.Min(255.0, Math.Round(ToByteScale(v, gamma), MidpointRounding.AwayFromZero)));

        internal static int MipDim(int size, int mip) => Math.Max(1, size >> mip);

        internal static int BlocksAcross(int texels, int block) => (texels + block - 1) / block;

        internal static int MipBytes(BlockLayout l, int w, int h, int mip)
            => checked(BlocksAcross(MipDim(w, mip), l.W) * BlocksAcross(MipDim(h, mip), l.H) * l.Bytes);

        internal static int ChainBytes(BlockLayout l, int w, int h, int mipCount)
        {
            int total = 0;
            for (int m = 0; m < mipCount; m++) total = checked(total + MipBytes(l, w, h, m));
            return total;
        }

        internal static int FullMipCount(int w, int h)
        {
            int n = 1;
            for (int s = Math.Max(w, h); s > 1; s >>= 1) n++;
            return n;
        }

        internal static void BilinearAxis(double t, int size, bool repeat, out int i0, out int i1, out double frac)
        {
            double f = Math.Floor(t);
            i0 = Address((int)f, size, repeat);
            i1 = Address((int)f + 1, size, repeat);
            frac = t - f;
        }

        private static int Address(int i, int size, bool repeat)
        {
            if (repeat) { int r = i % size; return r < 0 ? r + size : r; }
            return Math.Max(0, Math.Min(size - 1, i));
        }

        internal static double Bilinear(
            byte[] img, int w, int x0, int x1, double fx, int y0, int y1, double fy, int c, bool gamma)
        {
            byte b00 = img[(y0 * w + x0) * 4 + c], b10 = img[(y0 * w + x1) * 4 + c];
            byte b01 = img[(y1 * w + x0) * 4 + c], b11 = img[(y1 * w + x1) * 4 + c];
            double v00 = gamma ? SrgbToLinear[b00] : b00, v10 = gamma ? SrgbToLinear[b10] : b10;
            double v01 = gamma ? SrgbToLinear[b01] : b01, v11 = gamma ? SrgbToLinear[b11] : b11;
            double top = v00 + (v10 - v00) * fx, bottom = v01 + (v11 - v01) * fx;
            return top + (bottom - top) * fy;
        }

        /// <summary>Returns the last mip at which regions still move whole blocks, or -1.</summary>
        internal static int PreservedMip(
            IReadOnlyList<BlockRegion> regions, BlockLayout l, int srcW, int srcH, int dstW, int dstH, int mipCount)
        {
            int best = -1;
            for (int m = 0; m < mipCount; m++)
            {
                int px = 1 << m;
                if (srcW % px != 0 || srcH % px != 0 || dstW % px != 0 || dstH % px != 0) return best;
                foreach (var r in regions)
                    if (!AxisAligned(r.SrcX, r.DstX, r.W, dstW, l.W, m) || !AxisAligned(r.SrcY, r.DstY, r.H, dstH, l.H, m))
                        return best;
                best = m;
            }
            return best;
        }

        private static bool AxisAligned(int src, int dst, int len, int dstSize, int block, int mip)
        {
            int step = block << mip;
            if (src % step != 0 || dst % step != 0 || (len >> mip) < block) return false;
            // A trailing partial block is safe only where its extra texels fall outside the destination.
            return len % step == 0 || (dst + len == dstSize && len % (1 << mip) == 0);
        }

        internal static void CopyBlocks(
            byte[] src, int srcOffset, int srcMipW, int srcMipH, byte[] dst, int dstOffset, int dstMipW,
            BlockRegion r, int mip, BlockLayout l)
        {
            int srcStride = BlocksAcross(srcMipW, l.W), dstStride = BlocksAcross(dstMipW, l.W);
            int sx = (r.SrcX >> mip) / l.W, sy = (r.SrcY >> mip) / l.H;
            int dx = (r.DstX >> mip) / l.W, dy = (r.DstY >> mip) / l.H;
            int cols = BlocksAcross(r.W >> mip, l.W), rows = BlocksAcross(r.H >> mip, l.H);
            if (sx + cols > srcStride || sy + rows > BlocksAcross(srcMipH, l.H) || dx + cols > dstStride)
                throw new ArgumentOutOfRangeException(nameof(r));
            for (int y = 0; y < rows; y++)
                Buffer.BlockCopy(
                    src, srcOffset + ((sy + y) * srcStride + sx) * l.Bytes,
                    dst, dstOffset + ((dy + y) * dstStride + dx) * l.Bytes, cols * l.Bytes);
        }

        /// <summary>Maps each cell to its region index or -1; null when regions overlap.</summary>
        internal static int[] BuildOwnerGrid(
            IReadOnlyList<BlockRegion> regions, int cellW, int cellH, int gridW, int gridH)
        {
            var owner = new int[gridW * gridH];
            for (int i = 0; i < owner.Length; i++) owner[i] = -1;
            for (int ri = 0; ri < regions.Count; ri++)
            {
                var r = regions[ri];
                int x1 = BlocksAcross(r.DstX + r.W, cellW), y1 = BlocksAcross(r.DstY + r.H, cellH);
                if (r.DstX < 0 || r.DstY < 0 || x1 > gridW || y1 > gridH) return null;
                for (int y = r.DstY / cellH; y < y1; y++)
                    for (int x = r.DstX / cellW; x < x1; x++)
                    {
                        if (owner[y * gridW + x] >= 0) return null;
                        owner[y * gridW + x] = ri;
                    }
            }
            return owner;
        }

        /// <summary>Gives empty cells to the nearest region; returns those touching one.</summary>
        internal static List<int> FloodOwners(int[] owner, int gridW, int gridH)
        {
            var frontier = new List<int>();
            for (int i = 0; i < owner.Length; i++) if (owner[i] >= 0) frontier.Add(i);
            List<int> firstRing = null;
            while (frontier.Count > 0)
            {
                var next = new List<int>();
                foreach (int i in frontier)
                {
                    int cx = i % gridW, cy = i / gridW;
                    for (int y = Math.Max(0, cy - 1); y <= Math.Min(gridH - 1, cy + 1); y++)
                        for (int x = Math.Max(0, cx - 1); x <= Math.Min(gridW - 1, cx + 1); x++)
                        {
                            int j = y * gridW + x;
                            if (owner[j] >= 0) continue;
                            owner[j] = owner[i];
                            next.Add(j);
                        }
                }
                if (firstRing == null) firstRing = next;
                frontier = next;
            }
            return firstRing ?? new List<int>();
        }

        /// <summary>Resamples one destination mip from the same source mip, region by region.</summary>
        internal static byte[] ComposeMip(
            byte[] srcMip, int srcMipW, int srcMipH, int srcW, int srcH, int dstMipW, int dstMipH, int dstW, int dstH,
            IReadOnlyList<BlockRegion> regions, int[] owner, int cellW, int cellH, int gridW, bool srgb)
        {
            var dst = new byte[dstMipW * dstMipH * 4];
            for (int y = 0; y < dstMipH; y++)
            {
                double cy = (y + 0.5) * dstH / dstMipH;
                for (int x = 0; x < dstMipW; x++)
                {
                    double cx = (x + 0.5) * dstW / dstMipW;
                    var r = regions[owner[(int)cy / cellH * gridW + (int)cx / cellW]];
                    BilinearAxis((cx - r.DstX + r.SrcX) * srcMipW / srcW - 0.5, srcMipW, false, out int x0, out int x1, out double fx);
                    BilinearAxis((cy - r.DstY + r.SrcY) * srcMipH / srcH - 0.5, srcMipH, false, out int y0, out int y1, out double fy);
                    int o = (y * dstMipW + x) * 4;
                    for (int c = 0; c < 4; c++)
                    {
                        bool gamma = srgb && c != 3;
                        dst[o + c] = (byte)ToByte(Bilinear(srcMip, srcMipW, x0, x1, fx, y0, y1, fy, c, gamma), gamma);
                    }
                }
            }
            return dst;
        }

        /// <summary>Marks every texel UV triangles can reach; false on non-finite UVs.</summary>
        /// <remarks>Texel position is `uv * k + o`; `dilate` widens triangles by that many texels.</remarks>
        internal static bool RasterizeReachable(
            float[] triUvs, int w, int h, double ku, double kv, double ou, double ov, double dilateU, double dilateV,
            TexelAddress addrU, TexelAddress addrV, byte[] mask)
        {
            double ru = dilateU + 0.5, rv = dilateV + 0.5;
            for (int i = 0; i + 5 < triUvs.Length; i += 6)
            {
                double ax = triUvs[i] * ku + ou, ay = triUvs[i + 1] * kv + ov;
                double bx = triUvs[i + 2] * ku + ou, by = triUvs[i + 3] * kv + ov;
                double cx = triUvs[i + 4] * ku + ou, cy = triUvs[i + 5] * kv + ov;
                double sum = ax + ay + bx + by + cx + cy;
                if (double.IsNaN(sum) || double.IsInfinity(sum)) return false;

                double loX = Math.Min(ax, Math.Min(bx, cx)) - ru, hiX = Math.Max(ax, Math.Max(bx, cx)) + ru;
                double loY = Math.Min(ay, Math.Min(by, cy)) - rv, hiY = Math.Max(ay, Math.Max(by, cy)) + rv;
                if (hiX - loX > 8.0 * w + 64 || hiY - loY > 8.0 * h + 64 || Math.Abs(loX) > 1e8 || Math.Abs(loY) > 1e8)
                {
                    for (int k = 0; k < mask.Length; k++) mask[k] = 1;
                    return true;
                }

                double sign = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax) < 0 ? -1 : 1;
                Edge(ax, ay, bx, by, sign, ru, rv, out double n0x, out double n0y, out double d0);
                Edge(bx, by, cx, cy, sign, ru, rv, out double n1x, out double n1y, out double d1);
                Edge(cx, cy, ax, ay, sign, ru, rv, out double n2x, out double n2y, out double d2);

                int x0 = (int)Math.Ceiling(loX - 0.5), x1 = (int)Math.Floor(hiX - 0.5);
                int y0 = (int)Math.Ceiling(loY - 0.5), y1 = (int)Math.Floor(hiY - 0.5);
                for (int y = y0; y <= y1; y++)
                {
                    int ty = Resolve(y, h, addrV);
                    if (ty < 0) continue;
                    double py = y + 0.5;
                    for (int x = x0; x <= x1; x++)
                    {
                        double px = x + 0.5;
                        if (n0x * px + n0y * py < d0 || n1x * px + n1y * py < d1 || n2x * px + n2y * py < d2) continue;
                        int tx = Resolve(x, w, addrU);
                        if (tx >= 0) mask[ty * w + tx] = 1;
                    }
                }
            }
            return true;
        }

        private static void Edge(
            double ax, double ay, double bx, double by, double sign, double ru, double rv,
            out double nx, out double ny, out double limit)
        {
            nx = -(by - ay) * sign;
            ny = (bx - ax) * sign;
            double slack = ru * Math.Abs(nx) + rv * Math.Abs(ny);
            limit = nx * ax + ny * ay - slack - 1e-9 * (1.0 + slack);
        }

        private static int Resolve(int i, int size, TexelAddress mode)
        {
            if (i >= 0 && i < size) return i;
            return mode == TexelAddress.Discard ? -1 : Address(i, size, mode == TexelAddress.Repeat);
        }

        /// <summary>Compares mips where the low mip's slope changes, which texel centers miss.</summary>
        internal static bool MipKinksMatch(
            byte[] hi, int wm, int hm, byte[] lo, int wk, int hk, byte[] mask, bool srgb, bool repeatU, bool repeatV)
        {
            int rx = wm / wk, ry = hm / hk;
            for (int cy = 0; cy < hk; cy++)
            {
                double ty = (cy + 0.5) * ry;
                for (int x = 0; x < wm; x++)
                    if (!SamplesMatch(hi, wm, hm, lo, wk, hk, mask, srgb, repeatU, repeatV, x + 0.5, ty)) return false;
                for (int cx = 0; cx < wk; cx++)
                    if (!SamplesMatch(hi, wm, hm, lo, wk, hk, mask, srgb, repeatU, repeatV, (cx + 0.5) * rx, ty)) return false;
            }
            for (int y = 0; y < hm; y++)
                for (int cx = 0; cx < wk; cx++)
                    if (!SamplesMatch(hi, wm, hm, lo, wk, hk, mask, srgb, repeatU, repeatV, (cx + 0.5) * rx, y + 0.5)) return false;
            return true;
        }

        private static bool SamplesMatch(
            byte[] hi, int wm, int hm, byte[] lo, int wk, int hk, byte[] mask, bool srgb, bool repeatU, bool repeatV,
            double tx, double ty)
        {
            BilinearAxis(tx - 0.5, wm, repeatU, out int hx0, out int hx1, out double hfx);
            BilinearAxis(ty - 0.5, hm, repeatV, out int hy0, out int hy1, out double hfy);
            if (mask != null && mask[hy0 * wm + hx0] == 0 && mask[hy0 * wm + hx1] == 0
                && mask[hy1 * wm + hx0] == 0 && mask[hy1 * wm + hx1] == 0)
                return true;
            BilinearAxis(tx * wk / wm - 0.5, wk, repeatU, out int lx0, out int lx1, out double lfx);
            BilinearAxis(ty * hk / hm - 0.5, hk, repeatV, out int ly0, out int ly1, out double lfy);
            for (int c = 0; c < 4; c++)
            {
                bool gamma = srgb && c != 3;
                double a = ToByteScale(Bilinear(hi, wm, hx0, hx1, hfx, hy0, hy1, hfy, c, gamma), gamma);
                double b = ToByteScale(Bilinear(lo, wk, lx0, lx1, lfx, ly0, ly1, lfy, c, gamma), gamma);
                if (Math.Abs(a - b) > 0.5 + 1e-6) return false;
            }
            return true;
        }

        /// <summary>Checks that Repeat and Clamp blend identical texels across an axis seam.</summary>
        internal static bool SeamMatches(byte[] rgba, int w, int h, bool axisU)
        {
            int n = axisU ? h : w;
            for (int i = 0; i < n; i++)
            {
                int a = (axisU ? i * w : i) * 4, b = (axisU ? i * w + w - 1 : (h - 1) * w + i) * 4;
                for (int c = 0; c < 4; c++) if (rgba[a + c] != rgba[b + c]) return false;
            }
            return true;
        }

        /// <summary>Checks the window's outer texels, only on the axes that are actually cropped.</summary>
        internal static bool PerimeterEquals(
            byte[] rgba, int w, int x0, int y0, int rw, int rh, byte[] bg, bool croppedU, bool croppedV)
        {
            bool Is(int x, int y)
            {
                int i = (y * w + x) * 4;
                return rgba[i] == bg[0] && rgba[i + 1] == bg[1] && rgba[i + 2] == bg[2] && rgba[i + 3] == bg[3];
            }
            for (int x = x0; croppedV && x < x0 + rw; x++) if (!Is(x, y0) || !Is(x, y0 + rh - 1)) return false;
            for (int y = y0; croppedU && y < y0 + rh; y++) if (!Is(x0, y) || !Is(x0 + rw - 1, y)) return false;
            return true;
        }

        internal static bool TryGetMaskBounds(byte[] mask, int w, int h, uint[] bbox)
        {
            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    if (mask[y * w + x] == 0) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    maxY = y;
                }
            if (maxX < 0) return false;
            bbox[0] = (uint)minX; bbox[1] = (uint)minY; bbox[2] = (uint)maxX; bbox[3] = (uint)maxY;
            return true;
        }

        internal static byte[] DominantColor(byte[] rgba, byte[] mask)
        {
            var counts = new Dictionary<uint, int>();
            uint best = 0;
            int bestCount = 0;
            for (int i = 0; i < mask.Length; i++)
            {
                if (mask[i] == 0) continue;
                int o = i * 4;
                uint key = (uint)(rgba[o] | (rgba[o + 1] << 8) | (rgba[o + 2] << 16) | (rgba[o + 3] << 24));
                counts.TryGetValue(key, out int n);
                counts[key] = ++n;
                if (n > bestCount) { bestCount = n; best = key; }
            }
            return bestCount == 0 ? null : new[] { (byte)best, (byte)(best >> 8), (byte)(best >> 16), (byte)(best >> 24) };
        }
    }
}
