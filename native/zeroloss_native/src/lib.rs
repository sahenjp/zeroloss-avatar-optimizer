//! SIMD-accelerated zero-trade-off VRChat optimizer native core.
//!
//! Exposed via C ABI (`extern "C"`) for Unity P/Invoke (ALCOM / NDMF package).
//! All algorithms are strictly lossless (0.0 pixel error, 0.0 motion error) and
//! wrapped in `catch_unwind` so no Rust panic can cross the FFI boundary.

#![allow(clippy::missing_safety_doc)]

use std::mem::size_of;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::slice;

#[inline]
fn fits_slice<T>(count: usize) -> bool {
    count
        .checked_mul(size_of::<T>())
        .is_some_and(|bytes| bytes <= isize::MAX as usize)
}

/// Compare two byte buffers for exact equality using AVX2 when available,
/// falling back cleanly to scalar comparison on non-AVX2 CPUs.
#[inline]
pub fn bytes_equal_exact(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
    {
        if is_x86_feature_detected!("avx2") {
            // SAFETY: AVX2 availability is verified at runtime above.
            return unsafe { bytes_equal_avx2(a, b) };
        }
    }
    bytes_equal_scalar(a, b)
}

#[inline]
fn bytes_equal_scalar(a: &[u8], b: &[u8]) -> bool {
    a == b
}

#[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
#[target_feature(enable = "avx2")]
unsafe fn bytes_equal_avx2(a: &[u8], b: &[u8]) -> bool {
    #[cfg(target_arch = "x86")]
    use std::arch::x86::*;
    #[cfg(target_arch = "x86_64")]
    use std::arch::x86_64::*;

    let len = a.len();
    let mut i = 0usize;
    let pa = a.as_ptr();
    let pb = b.as_ptr();

    while i + 32 <= len {
        let va = _mm256_loadu_si256(pa.add(i) as *const __m256i);
        let vb = _mm256_loadu_si256(pb.add(i) as *const __m256i);
        let cmp = _mm256_cmpeq_epi8(va, vb);
        if _mm256_movemask_epi8(cmp) != -1 {
            return false;
        }
        i += 32;
    }
    a[i..] == b[i..]
}

#[inline]
fn fnv1a_hash(data: &[u8]) -> u64 {
    let mut h: u64 = 0xcbf29ce484222325;
    for &b in data {
        h ^= b as u64;
        h = h.wrapping_mul(0x100000001b3);
    }
    h
}

/// Extract a dihedral-transformed RGBA8 patch from an image buffer (row 0 = top).
/// Applies horizontal flip first (if `flip_x`), then rotates 90 deg CCW `rot_k` times.
/// Caller must validate `rect.x0 + rect.w <= img_w` and `rect.y0 + rect.h <= img_h`.
fn extract_transformed_patch(
    img: &[u8],
    img_w: usize,
    rect: ZlIslandRect,
    rot_k: u8,
    flip_x: bool,
) -> (usize, usize, Vec<u8>) {
    let (x0, y0, pw, ph) = (rect.x0 as usize, rect.y0 as usize, rect.w as usize, rect.h as usize);
    let (out_w, out_h) = if rot_k % 2 == 1 { (ph, pw) } else { (pw, ph) };
    let mut out = vec![0u8; out_w * out_h * 4];

    for dy in 0..ph {
        let sy = y0 + dy;
        for dx in 0..pw {
            let sx = x0 + if flip_x { pw - 1 - dx } else { dx };
            let (tx, ty) = match rot_k % 4 {
                0 => (dx, dy),
                1 => (dy, pw - 1 - dx),
                2 => (pw - 1 - dx, ph - 1 - dy),
                _ => (ph - 1 - dy, dx),
            };
            let src_idx = (sy * img_w + sx) * 4;
            let dst_idx = (ty * out_w + tx) * 4;
            out[dst_idx..dst_idx + 4].copy_from_slice(&img[src_idx..src_idx + 4]);
        }
    }
    (out_w, out_h, out)
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct ZlIslandRect {
    pub x0: u32,
    pub y0: u32,
    pub w: u32,
    pub h: u32,
}

/// Maps a source island to its canonical island (flip_x first, then rot_k * 90deg CCW,
/// row 0 at top). `packed_x`/`packed_y` is the content origin in the output atlas.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct ZlIslandMapping {
    pub canonical_idx: u32,
    pub rot_k: u8,
    pub flip_x: u8,
    pub packed_x: u32,
    pub packed_y: u32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct ZlPackResult {
    pub new_w: u32,
    pub new_h: u32,
    pub canonical_count: u32,
    pub deduped_count: u32,
}

fn next_pow2(n: u32, min_val: u32) -> Option<u32> {
    n.max(min_val).checked_next_power_of_two()
}

fn align_up(v: u32, align: u32) -> Option<u32> {
    if align == 0 {
        return None;
    }
    v.checked_add(align - 1).map(|x| (x / align) * align)
}

type PackLayout = (u32, u32, Vec<(u32, u32)>);

/// Shelf packer that requires `pad` only *between* islands (never at the trailing canvas edge),
/// preventing 1024x1024 islands from bloating into 2048x2048.
fn shelf_pack_aligned(rects: &[(u32, u32)], align: u32, pad: u32) -> Option<PackLayout> {
    if rects.is_empty() {
        return None;
    }
    let mut order: Vec<usize> = (0..rects.len()).collect();
    order.sort_by(|&a, &b| rects[b].1.cmp(&rects[a].1).then(rects[b].0.cmp(&rects[a].0)));

    let total_area: u64 = rects
        .iter()
        .try_fold(0u64, |acc, &(w, h)| acc.checked_add((w as u64).checked_mul(h as u64)?))?;
    let max_w = rects.iter().map(|&(w, _)| align_up(w, align).unwrap_or(u32::MAX)).max().unwrap_or(64);
    let max_h = rects.iter().map(|&(_, h)| align_up(h, align).unwrap_or(u32::MAX)).max().unwrap_or(64);

    let mut candidates = Vec::new();
    let mut cw = next_pow2(max_w, 64)?;
    while cw <= 8192 {
        let mut ch = next_pow2(max_h, 64)?;
        while ch <= 8192 {
            if (cw as u64) * (ch as u64) >= total_area {
                candidates.push((cw, ch));
            }
            ch = match ch.checked_mul(2) {
                Some(v) => v,
                None => break,
            };
        }
        cw = match cw.checked_mul(2) {
            Some(v) => v,
            None => break,
        };
    }
    candidates.sort_by_key(|&(w, h)| ((w as u64) * (h as u64), w.abs_diff(h)));

    for (cw, ch) in candidates {
        let mut pos = vec![(0u32, 0u32); rects.len()];
        let (mut x, mut y, mut shelf_h) = (0u32, 0u32, 0u32);
        let mut ok = true;
        for &idx in &order {
            let (rw, rh) = rects[idx];
            let fit_w = align_up(rw, align)?;
            let fit_h = align_up(rh, align)?;
            let adv_w = align_up(rw.checked_add(pad)?, align)?;
            let adv_h = align_up(rh.checked_add(pad)?, align)?;

            if x.saturating_add(fit_w) > cw {
                x = 0;
                y = align_up(y.checked_add(shelf_h)?, align)?;
                shelf_h = 0;
            }
            if y.saturating_add(fit_h) > ch || x.saturating_add(fit_w) > cw {
                ok = false;
                break;
            }
            pos[idx] = (x, y);
            x = x.saturating_add(adv_w);
            shelf_h = shelf_h.max(adv_h);
        }
        if ok {
            return Some((cw, ch, pos));
        }
    }
    None
}

/// 8-way dihedral exact-pixel UV island deduplication + 4x4 BC7-aligned repacking.
/// Returns: 0 = packed smaller, 1 = no VRAM gain (canvas not smaller), -1 = invalid input, -2 = pack fail, -3 = panic.
#[no_mangle]
pub unsafe extern "C" fn zl_dedup_and_pack_uv_islands(
    rgba_ptr: *const u8,
    img_w: u32,
    img_h: u32,
    islands_ptr: *const ZlIslandRect,
    island_count: u32,
    out_mappings_ptr: *mut ZlIslandMapping,
    out_result_ptr: *mut ZlPackResult,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if rgba_ptr.is_null()
            || islands_ptr.is_null()
            || out_mappings_ptr.is_null()
            || out_result_ptr.is_null()
            || img_w == 0
            || img_h == 0
            || island_count == 0
        {
            return -1;
        }

        let Some(img_len) = (img_w as usize)
            .checked_mul(img_h as usize)
            .and_then(|px| px.checked_mul(4))
        else {
            return -1;
        };
        if !fits_slice::<u8>(img_len)
            || !fits_slice::<ZlIslandRect>(island_count as usize)
            || !fits_slice::<ZlIslandMapping>(island_count as usize)
        {
            return -1;
        }

        let img = slice::from_raw_parts(rgba_ptr, img_len);
        let islands = slice::from_raw_parts(islands_ptr, island_count as usize);
        let out_mappings = slice::from_raw_parts_mut(out_mappings_ptr, island_count as usize);

        for isl in islands {
            if isl.w == 0 || isl.h == 0 {
                return -1;
            }
            let Some(x1) = isl.x0.checked_add(isl.w) else { return -1 };
            let Some(y1) = isl.y0.checked_add(isl.h) else { return -1 };
            if x1 > img_w || y1 > img_h {
                return -1;
            }
        }

        struct Canonical {
            w: u32,
            h: u32,
            hash: u64,
            data: Vec<u8>,
        }

        let mut canonicals: Vec<Canonical> = Vec::new();
        let mut raw_map: Vec<(usize, u8, bool)> = Vec::with_capacity(islands.len());
        let mut deduped = 0u32;

        for &isl in islands {
            let (id_w, id_h, id_patch) = extract_transformed_patch(img, img_w as usize, isl, 0, false);
            let id_hash = fnv1a_hash(&id_patch);
            let mut matched: Option<(usize, u8, bool)> = None;

            // Fast path: check identity (rot_k=0, flip_x=false) first.
            for (ci, can) in canonicals.iter().enumerate() {
                if can.w as usize == id_w
                    && can.h as usize == id_h
                    && can.hash == id_hash
                    && bytes_equal_exact(&can.data, &id_patch)
                {
                    matched = Some((ci, 0, false));
                    break;
                }
            }

            // Remaining 7 dihedral transforms, only when a canonical matches the transformed dimensions.
            if matched.is_none() && !canonicals.is_empty() {
                'search: for flip_x in [false, true] {
                    for rot_k in 0..4u8 {
                        if !flip_x && rot_k == 0 {
                            continue;
                        }
                        let (tw, th) = if rot_k % 2 == 1 {
                            (isl.h as usize, isl.w as usize)
                        } else {
                            (isl.w as usize, isl.h as usize)
                        };
                        if !canonicals.iter().any(|c| c.w as usize == tw && c.h as usize == th) {
                            continue;
                        }
                        let (_, _, patch) = extract_transformed_patch(img, img_w as usize, isl, rot_k, flip_x);
                        let h = fnv1a_hash(&patch);
                        for (ci, can) in canonicals.iter().enumerate() {
                            if can.w as usize == tw
                                && can.h as usize == th
                                && can.hash == h
                                && bytes_equal_exact(&can.data, &patch)
                            {
                                matched = Some((ci, rot_k, flip_x));
                                break 'search;
                            }
                        }
                    }
                }
            }

            if let Some(m) = matched {
                raw_map.push(m);
                deduped += 1;
            } else {
                let ci = canonicals.len();
                canonicals.push(Canonical {
                    w: id_w as u32,
                    h: id_h as u32,
                    hash: id_hash,
                    data: id_patch,
                });
                raw_map.push((ci, 0, false));
            }
        }

        let rects: Vec<(u32, u32)> = canonicals.iter().map(|c| (c.w, c.h)).collect();
        let Some((new_w, new_h, positions)) = shelf_pack_aligned(&rects, 4, 4) else {
            return -2;
        };

        for (i, &(ci, rot_k, flip_x)) in raw_map.iter().enumerate() {
            let (px, py) = positions[ci];
            out_mappings[i] = ZlIslandMapping {
                canonical_idx: ci as u32,
                rot_k,
                flip_x: u8::from(flip_x),
                packed_x: px,
                packed_y: py,
            };
        }

        *out_result_ptr = ZlPackResult {
            new_w,
            new_h,
            canonical_count: canonicals.len() as u32,
            deduped_count: deduped,
        };

        if (new_w as u64) * (new_h as u64) >= (img_w as u64) * (img_h as u64) {
            1
        } else {
            0
        }
    }))
    .unwrap_or(-3)
}

/// Classify vertices that have non-zero BlendShape position OR normal delta (> eps).
/// NaN deltas are conservatively treated as dynamic (1) so motion/shading is never lost.
#[no_mangle]
pub unsafe extern "C" fn zl_classify_sparse_blendshapes(
    deltas_pos_xyz_ptr: *const f32,
    deltas_nrm_xyz_ptr: *const f32,
    vert_count: u32,
    num_keys: u32,
    eps: f32,
    out_active_mask_ptr: *mut u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if deltas_pos_xyz_ptr.is_null()
            || out_active_mask_ptr.is_null()
            || vert_count == 0
            || num_keys == 0
            || !eps.is_finite()
            || eps < 0.0
        {
            return -1;
        }
        let v_cnt = vert_count as usize;
        let k_cnt = num_keys as usize;
        let Some(total_floats) = v_cnt.checked_mul(k_cnt).and_then(|n| n.checked_mul(3)) else {
            return -1;
        };
        if !fits_slice::<f32>(total_floats) || !fits_slice::<u8>(v_cnt) {
            return -1;
        }

        let dpos = slice::from_raw_parts(deltas_pos_xyz_ptr, total_floats);
        let dnrm = if deltas_nrm_xyz_ptr.is_null() {
            None
        } else {
            Some(slice::from_raw_parts(deltas_nrm_xyz_ptr, total_floats))
        };
        let mask = slice::from_raw_parts_mut(out_active_mask_ptr, v_cnt);
        mask.fill(0);

        let eps_sq = (eps as f64) * (eps as f64);
        for k in 0..k_cnt {
            let base = k * v_cnt * 3;
            for (v, slot) in mask.iter_mut().enumerate().take(v_cnt) {
                if *slot != 0 {
                    continue;
                }
                let idx = base + v * 3;
                let dx = dpos[idx] as f64;
                let dy = dpos[idx + 1] as f64;
                let dz = dpos[idx + 2] as f64;
                let d2 = dx * dx + dy * dy + dz * dz;
                if d2.is_nan() || d2 > eps_sq {
                    *slot = 1;
                    continue;
                }
                if let Some(nrm) = dnrm {
                    let nx = nrm[idx] as f64;
                    let ny = nrm[idx + 1] as f64;
                    let nz = nrm[idx + 2] as f64;
                    let n2 = nx * nx + ny * ny + nz * nz;
                    if n2.is_nan() || n2 > eps_sq {
                        *slot = 1;
                    }
                }
            }
        }
        0
    }))
    .unwrap_or(-3)
}

/// Prune static-sphere PhysBone-to-Collider pairs outside max reach.
/// `col_movable_flags_ptr` (optional): if `flags[i] != 0`, collider `i` is ALWAYS kept.
/// NaN inputs are conservatively kept (`1`).
#[no_mangle]
pub unsafe extern "C" fn zl_prune_unreachable_colliders(
    pb_sphere_ptr: *const f32,
    col_spheres_ptr: *const f32,
    col_movable_flags_ptr: *const u8,
    col_count: u32,
    safety_margin: f32,
    out_keep_mask_ptr: *mut u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if pb_sphere_ptr.is_null()
            || col_spheres_ptr.is_null()
            || out_keep_mask_ptr.is_null()
            || col_count == 0
            || !safety_margin.is_finite()
            || safety_margin < 0.0
        {
            return -1;
        }
        let Some(col_floats) = (col_count as usize).checked_mul(4) else {
            return -1;
        };
        if !fits_slice::<f32>(col_floats) || !fits_slice::<u8>(col_count as usize) {
            return -1;
        }

        let pb = slice::from_raw_parts(pb_sphere_ptr, 4);
        let cols = slice::from_raw_parts(col_spheres_ptr, col_floats);
        let movable = if col_movable_flags_ptr.is_null() {
            None
        } else {
            Some(slice::from_raw_parts(col_movable_flags_ptr, col_count as usize))
        };
        let out = slice::from_raw_parts_mut(out_keep_mask_ptr, col_count as usize);

        let (px, py, pz, pr) = (pb[0] as f64, pb[1] as f64, pb[2] as f64, pb[3] as f64);
        let margin = safety_margin as f64;
        for i in 0..col_count as usize {
            if let Some(m) = movable {
                if m[i] != 0 {
                    out[i] = 1;
                    continue;
                }
            }
            let base = i * 4;
            let dx = cols[base] as f64 - px;
            let dy = cols[base + 1] as f64 - py;
            let dz = cols[base + 2] as f64 - pz;
            let reach = pr + cols[base + 3] as f64 + margin;
            if !reach.is_finite() {
                out[i] = 1;
                continue;
            }
            let clamped = reach.max(0.0);
            let d2 = dx * dx + dy * dy + dz * dz;
            out[i] = u8::from(d2.is_nan() || d2 <= clamped * clamped);
        }
        0
    }))
    .unwrap_or(-3)
}

/// Check if every 4-byte RGBA pixel in `rgba_ptr` (`pixel_count * 4` bytes) is 100% identical.
/// Uses AVX2 32-byte vector comparison when available, falling back to scalar on other CPUs.
/// Returns: 1 = all pixels identical (writes RGBA to `out_rgba4`), 0 = non-uniform, -1 = invalid, -3 = panic.
#[no_mangle]
pub unsafe extern "C" fn zl_is_uniform_rgba8(
    rgba_ptr: *const u8,
    pixel_count: u32,
    out_rgba4_ptr: *mut u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if rgba_ptr.is_null() || out_rgba4_ptr.is_null() || pixel_count == 0 {
            return -1;
        }
        let Some(byte_len) = (pixel_count as usize).checked_mul(4) else {
            return -1;
        };
        if !fits_slice::<u8>(byte_len) {
            return -1;
        }
        let data = slice::from_raw_parts(rgba_ptr, byte_len);
        let first = [data[0], data[1], data[2], data[3]];
        let uniform = is_uniform_rgba8_slice(data, first);
        if uniform {
            let out = slice::from_raw_parts_mut(out_rgba4_ptr, 4);
            out.copy_from_slice(&first);
            1
        } else {
            0
        }
    }))
    .unwrap_or(-3)
}

#[inline]
fn is_uniform_rgba8_slice(data: &[u8], first: [u8; 4]) -> bool {
    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
    {
        if is_x86_feature_detected!("avx2") {
            // SAFETY: AVX2 availability verified at runtime above.
            return unsafe { is_uniform_rgba8_avx2(data, first) };
        }
    }
    is_uniform_rgba8_scalar(data, first)
}

#[inline]
fn is_uniform_rgba8_scalar(data: &[u8], first: [u8; 4]) -> bool {
    data.as_chunks::<4>().0.iter().all(|&px| px == first)
}

#[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
#[target_feature(enable = "avx2")]
unsafe fn is_uniform_rgba8_avx2(data: &[u8], first: [u8; 4]) -> bool {
    #[cfg(target_arch = "x86")]
    use std::arch::x86::*;
    #[cfg(target_arch = "x86_64")]
    use std::arch::x86_64::*;

    let pat_u32 = u32::from_ne_bytes(first) as i32;
    let vpat = _mm256_set1_epi32(pat_u32);
    let len = data.len();
    let ptr = data.as_ptr();
    let mut i = 0usize;
    while i + 32 <= len {
        let v = _mm256_loadu_si256(ptr.add(i) as *const __m256i);
        let cmp = _mm256_cmpeq_epi8(v, vpat);
        if _mm256_movemask_epi8(cmp) != -1 {
            return false;
        }
        i += 32;
    }
    is_uniform_rgba8_scalar(&data[i..], first)
}

/// Compute FNV-1a 64-bit hash of a raw byte buffer for O(1) duplicate texture bucketing.
#[no_mangle]
pub unsafe extern "C" fn zl_hash_bytes(ptr: *const u8, byte_len: u32, out_hash_ptr: *mut u64) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if ptr.is_null() || out_hash_ptr.is_null() || byte_len == 0 {
            return -1;
        }
        let len = byte_len as usize;
        if !fits_slice::<u8>(len) {
            return -1;
        }
        let data = slice::from_raw_parts(ptr, len);
        *out_hash_ptr = fnv1a_hash(data);
        0
    }))
    .unwrap_or(-3)
}

/// Compare two byte buffers of identical length using AVX2 SIMD.
/// Returns: 1 = exact match, 0 = different, -1 = invalid, -3 = panic.
#[no_mangle]
pub unsafe extern "C" fn zl_bytes_equal_exact(a_ptr: *const u8, b_ptr: *const u8, byte_len: u32) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if a_ptr.is_null() || b_ptr.is_null() || byte_len == 0 {
            return -1;
        }
        let len = byte_len as usize;
        if !fits_slice::<u8>(len) {
            return -1;
        }
        let a = slice::from_raw_parts(a_ptr, len);
        let b = slice::from_raw_parts(b_ptr, len);
        i32::from(bytes_equal_exact(a, b))
    }))
    .unwrap_or(-3)
}

/// Find tight bounding box `[min_x, min_y, max_x, max_y]` (inclusive) of all RGBA8 pixels
/// that differ from the top-left corner pixel (`out_bg4`).
/// Returns: 1 = non-empty bbox found, 0 = all pixels equal bg (uniform), -1 = invalid, -3 = panic.
#[no_mangle]
pub unsafe extern "C" fn zl_find_non_border_bbox_rgba8(
    rgba_ptr: *const u8,
    width: u32,
    height: u32,
    out_bbox4_ptr: *mut u32,
    out_bg4_ptr: *mut u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if rgba_ptr.is_null()
            || out_bbox4_ptr.is_null()
            || out_bg4_ptr.is_null()
            || width == 0
            || height == 0
        {
            return -1;
        }
        let Some(byte_len) = (width as usize)
            .checked_mul(height as usize)
            .and_then(|px| px.checked_mul(4))
        else {
            return -1;
        };
        if !fits_slice::<u8>(byte_len) {
            return -1;
        }

        let data = slice::from_raw_parts(rgba_ptr, byte_len);
        let bg = [data[0], data[1], data[2], data[3]];
        let w = width as usize;
        let h = height as usize;

        let mut min_x = w;
        let mut min_y = h;
        let mut max_x = 0usize;
        let mut max_y = 0usize;
        let mut found = false;

        for y in 0..h {
            let row = &data[y * w * 4..(y + 1) * w * 4];
            if is_uniform_rgba8_slice(row, bg) {
                continue;
            }
            for (x, &px) in row.as_chunks::<4>().0.iter().enumerate() {
                if px != bg {
                    found = true;
                    if x < min_x {
                        min_x = x;
                    }
                    if x > max_x {
                        max_x = x;
                    }
                    if y < min_y {
                        min_y = y;
                    }
                    if y > max_y {
                        max_y = y;
                    }
                }
            }
        }

        let out_bg = slice::from_raw_parts_mut(out_bg4_ptr, 4);
        out_bg.copy_from_slice(&bg);
        if !found {
            return 0;
        }
        let out_bbox = slice::from_raw_parts_mut(out_bbox4_ptr, 4);
        out_bbox[0] = min_x as u32;
        out_bbox[1] = min_y as u32;
        out_bbox[2] = max_x as u32;
        out_bbox[3] = max_y as u32;
        1
    }))
    .unwrap_or(-3)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn avx2_and_scalar_match() {
        let a = vec![42u8; 1024 + 13];
        let mut b = a.clone();
        assert!(bytes_equal_exact(&a, &b));
        assert!(bytes_equal_scalar(&a, &b));
        b[1030] = 99;
        assert!(!bytes_equal_exact(&a, &b));
        assert!(!bytes_equal_scalar(&a, &b));
    }

    #[test]
    fn nan_is_conservatively_preserved() {
        let dpos = [f32::NAN, 0.0, 0.0, 0.0, 0.0, 0.0];
        let mut mask = [0u8; 2];
        assert_eq!(
            unsafe { zl_classify_sparse_blendshapes(dpos.as_ptr(), std::ptr::null(), 2, 1, 1e-6, mask.as_mut_ptr()) },
            0
        );
        assert_eq!(mask, [1, 0]);

        let pb = [f32::NAN, 0.0, 0.0, 0.2];
        let cols = [0.0f32, 10.0, 0.0, 0.1];
        let mut keep = [0u8; 1];
        assert_eq!(
            unsafe { zl_prune_unreachable_colliders(pb.as_ptr(), cols.as_ptr(), std::ptr::null(), 1, 0.05, keep.as_mut_ptr()) },
            0
        );
        assert_eq!(keep, [1]);

        // NaN collider radius must ALSO be conservatively kept (1), matching C# fallback.
        let pb2 = [0.0f32, 0.0, 0.0, 0.2];
        let cols2 = [0.0f32, 10.0, 0.0, f32::NAN];
        let mut keep2 = [0u8; 1];
        assert_eq!(
            unsafe { zl_prune_unreachable_colliders(pb2.as_ptr(), cols2.as_ptr(), std::ptr::null(), 1, 0.05, keep2.as_mut_ptr()) },
            0
        );
        assert_eq!(keep2, [1]);
    }

    #[test]
    fn single_1024_island_does_not_bloat_to_2048() {
        let (w, h, pos) = shelf_pack_aligned(&[(1024, 1024)], 4, 4).unwrap();
        assert_eq!((w, h), (1024, 1024));
        assert_eq!(pos, vec![(0, 0)]);
    }

    #[test]
    fn ffi_rejects_out_of_bounds_without_panic() {
        let img = vec![0u8; 16 * 16 * 4];
        let bad = [ZlIslandRect { x0: 10, y0: 0, w: 10, h: 4 }];
        let mut mappings = [ZlIslandMapping::default(); 1];
        let mut res = ZlPackResult::default();
        let rc = unsafe {
            zl_dedup_and_pack_uv_islands(
                img.as_ptr(),
                16,
                16,
                bad.as_ptr(),
                1,
                mappings.as_mut_ptr(),
                &mut res,
            )
        };
        assert_eq!(rc, -1);
    }

    #[test]
    fn dedup_rot90_and_mirror_exact() {
        let (w, h) = (64usize, 64usize);
        let mut img = vec![0u8; w * h * 4];
        for y in 0..16 {
            for x in 0..16 {
                let c = [(x * 16) as u8, (y * 16) as u8, ((x + y) * 8) as u8, 255];
                let i0 = (y * w + x) * 4;
                img[i0..i0 + 4].copy_from_slice(&c);
                let mx = 15 - x;
                let i1 = (y * w + (32 + mx)) * 4;
                img[i1..i1 + 4].copy_from_slice(&c);
            }
        }
        let islands = [
            ZlIslandRect { x0: 0, y0: 0, w: 16, h: 16 },
            ZlIslandRect { x0: 32, y0: 0, w: 16, h: 16 },
        ];
        let mut mappings = [ZlIslandMapping::default(); 2];
        let mut res = ZlPackResult::default();
        let rc = unsafe {
            zl_dedup_and_pack_uv_islands(
                img.as_ptr(),
                w as u32,
                h as u32,
                islands.as_ptr(),
                2,
                mappings.as_mut_ptr(),
                &mut res,
            )
        };
        // 64x64 -> 64x64 returns 1 (no gain) while still reporting deduped=1
        assert_eq!(rc, 1);
        assert_eq!(res.canonical_count, 1);
        assert_eq!(res.deduped_count, 1);
        assert_eq!(mappings[1].canonical_idx, 0);
        assert_eq!(mappings[1].flip_x, 1);
    }

    #[test]
    fn sparse_blendshapes_respects_normal_deltas() {
        let dpos = [0.0f32; 9];
        let dnrm = [0.0f32, 0.0, 0.0, 0.0, 0.05, 0.0, 0.0, 0.0, 0.0];
        let mut mask = [0u8; 3];
        assert_eq!(
            unsafe { zl_classify_sparse_blendshapes(dpos.as_ptr(), dnrm.as_ptr(), 3, 1, 1e-6, mask.as_mut_ptr()) },
            0
        );
        assert_eq!(mask, [0, 1, 0]);
    }

    #[test]
    fn non_square_all_8_dihedral_transforms_distinct() {
        // 5x3 asymmetric patch: all 8 dihedral transforms must produce distinct outputs.
        let (w, h) = (16usize, 16usize);
        let mut img = vec![0u8; w * h * 4];
        for y in 0..3 {
            for x in 0..5 {
                let idx = ((2 + y) * w + (3 + x)) * 4;
                img[idx..idx + 4].copy_from_slice(&[(x * 40 + 10) as u8, (y * 70 + 20) as u8, (x + y * 5) as u8, 255]);
            }
        }
        let rect = ZlIslandRect { x0: 3, y0: 2, w: 5, h: 3 };
        let mut seen = Vec::new();
        for flip_x in [false, true] {
            for rot_k in 0..4u8 {
                let (tw, th, patch) = extract_transformed_patch(&img, w, rect, rot_k, flip_x);
                assert_eq!((tw, th), if rot_k % 2 == 1 { (3, 5) } else { (5, 3) });
                assert!(!seen.contains(&patch), "duplicate dihedral transform for flip_x={flip_x}, rot_k={rot_k}");
                seen.push(patch);
            }
        }
        assert_eq!(seen.len(), 8);
    }

    #[test]
    fn uniform_rgba8_avx2_and_scalar_exact() {
        let mut buf = vec![0u8; 4096 * 4 + 12];
        for px in buf.as_chunks_mut::<4>().0 {
            *px = [12, 34, 56, 255];
        }
        let mut out = [0u8; 4];
        assert_eq!(
            unsafe { zl_is_uniform_rgba8(buf.as_ptr(), (buf.len() / 4) as u32, out.as_mut_ptr()) },
            1
        );
        assert_eq!(out, [12, 34, 56, 255]);
        assert!(is_uniform_rgba8_scalar(&buf, [12, 34, 56, 255]));

        // Flip a single byte near the tail -> must detect non-uniform!
        let last = buf.len() - 2;
        buf[last] = 57;
        assert_eq!(
            unsafe { zl_is_uniform_rgba8(buf.as_ptr(), (buf.len() / 4) as u32, out.as_mut_ptr()) },
            0
        );
        assert!(!is_uniform_rgba8_scalar(&buf, [12, 34, 56, 255]));
    }

    #[test]
    fn hash_and_bytes_equal_ffi() {
        let a = vec![77u8; 2048 + 7];
        let mut b = a.clone();
        let (mut ha, mut hb) = (0u64, 0u64);
        assert_eq!(unsafe { zl_hash_bytes(a.as_ptr(), a.len() as u32, &mut ha) }, 0);
        assert_eq!(unsafe { zl_hash_bytes(b.as_ptr(), b.len() as u32, &mut hb) }, 0);
        assert_eq!(ha, hb);
        assert_eq!(unsafe { zl_bytes_equal_exact(a.as_ptr(), b.as_ptr(), a.len() as u32) }, 1);
        b[1999] = 78;
        assert_eq!(unsafe { zl_bytes_equal_exact(a.as_ptr(), b.as_ptr(), a.len() as u32) }, 0);
    }

    #[test]
    fn find_non_border_bbox_exact() {
        let (w, h) = (64usize, 64usize);
        let mut img = vec![0u8; w * h * 4];
        for px in img.as_chunks_mut::<4>().0 {
            *px = [0, 0, 0, 255];
        }
        let mut bbox = [0u32; 4];
        let mut bg = [0u8; 4];
        // Uniform -> returns 0
        assert_eq!(
            unsafe { zl_find_non_border_bbox_rgba8(img.as_ptr(), w as u32, h as u32, bbox.as_mut_ptr(), bg.as_mut_ptr()) },
            0
        );
        // Paint sparse eye region [12..25, 30..41]
        for y in 30..=41 {
            for x in 12..=25 {
                let idx = (y * w + x) * 4;
                img[idx..idx + 4].copy_from_slice(&[200, 150, 255, 255]);
            }
        }
        assert_eq!(
            unsafe { zl_find_non_border_bbox_rgba8(img.as_ptr(), w as u32, h as u32, bbox.as_mut_ptr(), bg.as_mut_ptr()) },
            1
        );
        assert_eq!(bg, [0, 0, 0, 255]);
        assert_eq!(bbox, [12, 30, 25, 41]);
    }
}
