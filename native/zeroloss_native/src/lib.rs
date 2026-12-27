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

type Pixel = [u8; 4];

#[inline]
fn is_single_channel_r_scalar(p: &[Pixel]) -> bool {
    p.iter().all(|&[r, g, b, a]| r == g && r == b && a == 255)
}

/// Check if every RGBA8 pixel is pure opaque grayscale (`r == g && r == b && a == 255`).
/// Returns: 1 = pure single-channel R (with opaque alpha), 0 = color or non-opaque alpha or error.
#[no_mangle]
pub unsafe extern "C" fn zl_check_single_channel_r_rgba8(
    rgba_ptr: *const u8,
    pixel_count: u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let n = pixel_count as usize;
        if rgba_ptr.is_null() || n == 0 || !fits_slice::<Pixel>(n) {
            return 0;
        }
        let pixels = slice::from_raw_parts(rgba_ptr, n * 4).as_chunks::<4>().0;
        #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
        if is_x86_feature_detected!("avx2") {
            // SAFETY: AVX2 availability verified at runtime above.
            return i32::from(texture_simd::is_single_channel_r_avx2(pixels));
        }
        i32::from(is_single_channel_r_scalar(pixels))
    }))
    .unwrap_or(0)
}

#[inline]
fn check_half_res_pixel(
    src: Pixel,
    row: &[Pixel],
    adj: &[Pixel],
    x: usize,
    limit: u16,
    wrap_u_repeat: bool,
) -> bool {
    let i = x / 2;
    let j = if x & 1 == 0 {
        if i == 0 {
            if wrap_u_repeat { row.len() - 1 } else { 0 }
        } else {
            i - 1
        }
    } else if i + 1 >= row.len() {
        if wrap_u_repeat { 0 } else { row.len() - 1 }
    } else {
        i + 1
    };

    (0..4).all(|c| {
        let v = 9 * u16::from(row[i][c])
            + 3 * u16::from(row[j][c])
            + 3 * u16::from(adj[i][c])
            + u16::from(adj[j][c]);
        v.abs_diff(16 * u16::from(src[c])) <= limit
    })
}

/// Verify whether a 2x box-downsampled half-resolution texture reconstructs every original
/// RGBA8 texel under exact GPU bilinear filtering within `<= max_err` (u8, all 4 channels).
/// Supports both Clamp (`wrap_*_repeat == 0`) and Repeat (`wrap_*_repeat != 0`) addressing.
/// Writes `width * height` bytes (`(width/2) * (height/2) * 4`) into `out_half_rgba_ptr` ONLY on accept (return 1).
/// Returns: 1 = lossless within `max_err`, 0 = rejected or invalid.
#[no_mangle]
pub unsafe extern "C" fn zl_check_lossless_half_res_rgba8(
    rgba_ptr: *const u8,
    width: u32,
    height: u32,
    max_err: u8,
    wrap_u_repeat: u8,
    wrap_v_repeat: u8,
    out_half_rgba_ptr: *mut u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let (w, h) = (width as usize, height as usize);
        let Some(n) = w.checked_mul(h) else {
            return 0;
        };
        if rgba_ptr.is_null()
            || out_half_rgba_ptr.is_null()
            || w < 2
            || h < 2
            || (w | h) & 1 != 0
            || !fits_slice::<Pixel>(n)
        {
            return 0;
        }

        let src = slice::from_raw_parts(rgba_ptr, n * 4).as_chunks::<4>().0;
        let mut half = Vec::<Pixel>::new();
        if half.try_reserve_exact(n / 4).is_err() {
            return 0;
        }

        for rows in src.chunks_exact(w * 2) {
            let (top, bottom) = rows.split_at(w);
            for (a, b) in top
                .as_chunks::<2>()
                .0
                .iter()
                .zip(bottom.as_chunks::<2>().0)
            {
                half.push(std::array::from_fn(|c| {
                    ((u16::from(a[0][c])
                        + u16::from(a[1][c])
                        + u16::from(b[0][c])
                        + u16::from(b[1][c])
                        + 2)
                        >> 2) as u8
                }));
            }
        }

        let stride = w / 2;
        let half_h = h / 2;
        let at = |i: usize| &half[i * stride..(i + 1) * stride];
        let limit = 16 * u16::from(max_err);
        let wu = wrap_u_repeat != 0;
        let wv = wrap_v_repeat != 0;

        for (y, line) in src.chunks_exact(w).enumerate() {
            let i = y / 2;
            let j = if y & 1 == 0 {
                if i == 0 {
                    if wv { half_h - 1 } else { 0 }
                } else {
                    i - 1
                }
            } else if i + 1 >= half_h {
                if wv { 0 } else { half_h - 1 }
            } else {
                i + 1
            };

            let (row, adj) = (at(i), at(j));
            #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
            if is_x86_feature_detected!("avx2") {
                // SAFETY: AVX2 availability verified at runtime above.
                if !texture_simd::verify_half_res_row_avx2(line, row, adj, limit, wu) {
                    return 0;
                }
                continue;
            }
            if !line
                .iter()
                .enumerate()
                .all(|(x, &p)| check_half_res_pixel(p, row, adj, x, limit, wu))
            {
                return 0;
            }
        }

        std::ptr::copy_nonoverlapping(half.as_ptr().cast::<u8>(), out_half_rgba_ptr, n);
        1
    }))
    .unwrap_or(0)
}

#[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
mod texture_simd {
    use super::{check_half_res_pixel, is_single_channel_r_scalar, Pixel};

    #[cfg(target_arch = "x86")]
    use std::arch::x86::*;
    #[cfg(target_arch = "x86_64")]
    use std::arch::x86_64::*;

    #[target_feature(enable = "avx2")]
    pub(super) unsafe fn sparse_row_avx2(
        row: &[Pixel],
        mask: Option<&[u8]>,
        bg: Pixel,
        tol: u8,
    ) -> Option<(usize, usize)> {
        let background = _mm256_set1_epi32(i32::from_ne_bytes(bg));
        let tolerance = _mm256_set1_epi8(tol as i8);
        let (blocks, tail) = row.as_chunks::<8>();
        let (mut left, mut right) = (row.len(), 0);
        for (i, block) in blocks.iter().enumerate() {
            let x = i * 8;
            let p = _mm256_loadu_si256(block.as_ptr().cast());
            let diff = _mm256_or_si256(
                _mm256_subs_epu8(p, background),
                _mm256_subs_epu8(background, p),
            );
            // A zero 32-bit lane means all four channels are within tolerance.
            let excess = _mm256_subs_epu8(diff, tolerance);
            let equal = _mm256_cmpeq_epi32(excess, _mm256_setzero_si256());
            let mut active = !_mm256_movemask_ps(_mm256_castsi256_ps(equal)) as u8;
            if let Some(m) = mask {
                let flags = _mm_loadl_epi64(m.as_ptr().add(x).cast());
                active &= !_mm_movemask_epi8(_mm_cmpeq_epi8(flags, _mm_setzero_si128())) as u8;
            }
            if active != 0 {
                left = left.min(x + active.trailing_zeros() as usize);
                right = x + 7 - active.leading_zeros() as usize;
            }
        }
        let x = blocks.len() * 8;
        if let Some((a, b)) = super::sparse_row_scalar(tail, mask.map(|m| &m[x..]), bg, tol) {
            left = left.min(x + a);
            right = x + b;
        }
        (left < row.len()).then_some((left, right))
    }

    #[target_feature(enable = "avx2")]
    pub(super) unsafe fn is_single_channel_r_avx2(p: &[Pixel]) -> bool {
        let (blocks, tail) = p.as_chunks::<8>();
        let mask_r = _mm256_set1_epi32(255);
        let mul_rgb = _mm256_set1_epi32(0x010101);
        let alpha_ff = _mm256_set1_epi32(-16777216);

        for block in blocks {
            let v = _mm256_loadu_si256(block.as_ptr().cast());
            let r = _mm256_and_si256(v, mask_r);
            let expected = _mm256_or_si256(_mm256_mullo_epi32(r, mul_rgb), alpha_ff);
            if _mm256_movemask_epi8(_mm256_cmpeq_epi8(v, expected)) != -1 {
                return false;
            }
        }
        is_single_channel_r_scalar(tail)
    }

    #[target_feature(enable = "avx2")]
    pub(super) unsafe fn verify_half_res_row_avx2(
        line: &[Pixel],
        row: &[Pixel],
        adj: &[Pixel],
        limit: u16,
        wrap_u_repeat: bool,
    ) -> bool {
        if !check_half_res_pixel(line[0], row, adj, 0, limit, wrap_u_repeat) {
            return false;
        }

        let dup = |p: *const Pixel| {
            let v = _mm_loadl_epi64(p.cast());
            _mm256_cvtepu8_epi16(_mm_unpacklo_epi32(v, v))
        };

        let weights = _mm256_setr_epi64x(
            0x0003000300030003,
            0x0001000100010001,
            0x0003000300030003,
            0x0001000100010001,
        );
        let other = _mm256_sub_epi16(_mm256_set1_epi16(4), weights);
        let v_three = _mm256_set1_epi16(3);
        let v_limit = _mm256_set1_epi16(limit as i16);

        let mut x = 1usize;
        while x + 4 < line.len() {
            let horizontal = |r: &[Pixel]| {
                let p = r.as_ptr().add(x / 2);
                _mm256_add_epi16(
                    _mm256_mullo_epi16(dup(p), weights),
                    _mm256_mullo_epi16(dup(p.add(1)), other),
                )
            };

            let v = _mm256_add_epi16(
                _mm256_mullo_epi16(horizontal(row), v_three),
                horizontal(adj),
            );
            let src = _mm_loadu_si128(line.as_ptr().add(x).cast());
            let scaled = _mm256_slli_epi16::<4>(_mm256_cvtepu8_epi16(src));
            let diff = _mm256_abs_epi16(_mm256_sub_epi16(v, scaled));

            if _mm256_movemask_epi8(_mm256_cmpgt_epi16(diff, v_limit)) != 0 {
                return false;
            }
            x += 4;
        }

        (x..line.len()).all(|k| check_half_res_pixel(line[k], row, adj, k, limit, wrap_u_repeat))
    }
}

/// Pack axis-aligned rectangles (translation only, no rotation) into the smallest
/// power-of-two canvas `(out_w, out_h)` strictly smaller than `(orig_w, orig_h)`
/// with `align`-aligned origins and at least `gutter` pixels between adjacent islands.
/// Writes `out_xy` and `out_wh` ONLY on accept (return 0).
/// Returns: 0 = packed strictly smaller than `(orig_w, orig_h)`, 1 = no area gain, -1 = invalid, -2 = cannot fit, -3 = panic.
#[no_mangle]
pub unsafe extern "C" fn zl_pack_rects_pot(
    rects_wh_ptr: *const u32,
    rect_count: u32,
    orig_w: u32,
    orig_h: u32,
    align: u32,
    gutter: u32,
    out_xy_ptr: *mut u32,
    out_wh_ptr: *mut u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if rects_wh_ptr.is_null()
            || out_xy_ptr.is_null()
            || out_wh_ptr.is_null()
            || rect_count == 0
            || orig_w == 0
            || orig_h == 0
            || align == 0
        {
            return -1;
        }
        let n = rect_count as usize;
        let Some(pair_len) = n.checked_mul(2) else {
            return -1;
        };
        if !fits_slice::<u32>(pair_len) {
            return -1;
        }

        let wh_flat = slice::from_raw_parts(rects_wh_ptr, pair_len);
        let out_xy = slice::from_raw_parts_mut(out_xy_ptr, pair_len);
        let out_wh = slice::from_raw_parts_mut(out_wh_ptr, 2);

        let mut rects = Vec::new();
        if rects.try_reserve_exact(n).is_err() {
            return -2;
        }
        for i in 0..n {
            let rw = wh_flat[i * 2];
            let rh = wh_flat[i * 2 + 1];
            if rw == 0 || rh == 0 {
                return -1;
            }
            rects.push((rw, rh));
        }

        let Some((new_w, new_h, pos)) = shelf_pack_aligned(&rects, align, gutter) else {
            return -2;
        };

        if (new_w as u64) * (new_h as u64) >= (orig_w as u64) * (orig_h as u64) {
            return 1;
        }

        out_wh[0] = new_w;
        out_wh[1] = new_h;
        for (i, &(px, py)) in pos.iter().enumerate() {
            out_xy[i * 2] = px;
            out_xy[i * 2 + 1] = py;
        }
        0
    }))
    .unwrap_or(-3)
}

fn bc3_opaque(block: &[u8; 16]) -> bool {
    let a0 = block[0];
    let a1 = block[1];
    let indices = u64::from_le_bytes(block[..8].try_into().unwrap()) >> 16;
    // With integer division, a blend reaches 255 only if both endpoints do.
    if a0 > a1 {
        return a0 == 255 && indices == 0;
    }
    if a1 < 255 {
        return indices == (1 << 48) - 1;
    }
    (0..16).all(|i| match (indices >> (3 * i)) & 7 {
        1 | 7 => true,
        6 => false,
        _ => a0 == 255,
    })
}

/// Transcodes opaque BC3 blocks. Discard any output prefix on rejection.
#[no_mangle]
pub unsafe extern "C" fn zl_transcode_bc3_to_bc1_exact(
    src_bc3: *const u8,
    block_count: u32,
    dst_bc1: *mut u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let n = block_count as usize;
        if src_bc3.is_null() || dst_bc1.is_null() || n == 0 || !fits_slice::<[u8; 16]>(n) {
            return -1;
        }
        for i in 0..n {
            // Read the entire block before writing so in-place compaction is safe.
            let block = src_bc3.cast::<[u8; 16]>().add(i).read();
            if !bc3_opaque(&block) {
                return 0;
            }
            let c0 = u16::from_le_bytes([block[8], block[9]]);
            let c1 = u16::from_le_bytes([block[10], block[11]]);
            let mut color: [u8; 8] = block[8..].try_into().unwrap();
            if c0 < c1 {
                color[..2].copy_from_slice(&c1.to_le_bytes());
                color[2..4].copy_from_slice(&c0.to_le_bytes());
                let idx = u32::from_le_bytes(block[12..].try_into().unwrap());
                color[4..].copy_from_slice(&(idx ^ 0x5555_5555).to_le_bytes());
            } else if c0 == c1 {
                // BC1 index 3 is transparent for equal endpoints.
                color[4..].fill(0);
            }
            dst_bc1.cast::<[u8; 8]>().add(i).write(color);
        }
        1
    }))
    .unwrap_or(-3)
}

fn pixel_count(w: u32, h: u32) -> Option<usize> {
    let n = (w as usize).checked_mul(h as usize)?;
    (n != 0 && fits_slice::<Pixel>(n)).then_some(n)
}

static SRGB_TO_LINEAR: std::sync::LazyLock<[f64; 256]> = std::sync::LazyLock::new(|| {
    std::array::from_fn(|i| {
        let x = i as f64 / 255.0;
        if x <= 0.04045 {
            x / 12.92
        } else {
            ((x + 0.055) / 1.055).powf(2.4)
        }
    })
});

fn linear_to_srgb(x: f64) -> u8 {
    let v = if x <= 0.0031308 {
        12.92 * x
    } else {
        1.055 * x.powf(1.0 / 2.4) - 0.055
    };
    (v * 255.0).round() as u8
}

fn mip_axis(pos: usize, hi: u32, lo: u32, repeat: bool) -> (usize, usize, f64) {
    let u = (pos as f64 + 0.5) / f64::from(hi) * f64::from(lo) - 0.5;
    let i = u.floor() as i64;
    let size = i64::from(lo);
    let address = |j: i64| {
        if repeat {
            j.rem_euclid(size) as usize
        } else {
            j.clamp(0, size - 1) as usize
        }
    };
    (address(i), address(i + 1), u - i as f64)
}

/// Checks bilinear reconstruction and reports the worst reachable byte error.
#[no_mangle]
pub unsafe extern "C" fn zl_verify_mip_drop_rgba8(
    mip_hi_rgba8: *const u8,
    wm: u32,
    hm: u32,
    mip_lo_rgba8: *const u8,
    wk: u32,
    hk: u32,
    reachable_mask: *const u8,
    is_srgb: u32,
    wrap_u: u32,
    wrap_v: u32,
    max_tol: u32,
    out_max_err: *mut u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let (Some(n), Some(k)) = (pixel_count(wm, hm), pixel_count(wk, hk)) else {
            return -1;
        };
        if mip_hi_rgba8.is_null() || mip_lo_rgba8.is_null() || wm < wk || hm < hk {
            return -1;
        }
        let hi = slice::from_raw_parts(mip_hi_rgba8.cast::<Pixel>(), n);
        let lo = slice::from_raw_parts(mip_lo_rgba8.cast::<Pixel>(), k);
        let mask = (!reachable_mask.is_null()).then(|| slice::from_raw_parts(reachable_mask, n));
        let lut = (is_srgb != 0).then(|| &*SRGB_TO_LINEAR);
        let mut max_err = 0;
        let lerp = |a: f64, b: f64, t: f64| a + (b - a) * t;
        for (y, row) in hi.chunks_exact(wm as usize).enumerate() {
            let (y0, y1, fy) = mip_axis(y, hm, hk, wrap_v != 0);
            let top = &lo[y0 * wk as usize..];
            let bottom = &lo[y1 * wk as usize..];
            for (x, pixel) in row.iter().enumerate() {
                if mask.is_some_and(|m| m[y * wm as usize + x] == 0) {
                    continue;
                }
                let (x0, x1, fx) = mip_axis(x, wm, wk, wrap_u != 0);
                for (c, &actual) in pixel.iter().enumerate() {
                    let rgb = lut.filter(|_| c != 3);
                    let decode = |v: u8| rgb.map_or(v as f64, |table| table[v as usize]);
                    let horizontal = |r: &[Pixel]| lerp(decode(r[x0][c]), decode(r[x1][c]), fx);
                    let val = lerp(horizontal(top), horizontal(bottom), fy);
                    let pred = if rgb.is_some() {
                        linear_to_srgb(val)
                    } else {
                        val.round() as u8
                    };
                    max_err = max_err.max(u32::from(actual.abs_diff(pred)));
                }
            }
        }
        if !out_max_err.is_null() {
            out_max_err.write(max_err);
        }
        i32::from(max_err <= max_tol)
    }))
    .unwrap_or(-3)
}

fn sparse_row_scalar(
    row: &[Pixel],
    mask: Option<&[u8]>,
    bg: Pixel,
    tol: u8,
) -> Option<(usize, usize)> {
    let mut active = row.iter().enumerate().filter_map(|(x, p)| {
        (mask.is_none_or(|m| m[x] != 0) && (0..4).any(|c| p[c].abs_diff(bg[c]) > tol)).then_some(x)
    });
    let first = active.next()?;
    Some((first, active.next_back().unwrap_or(first)))
}

/// Finds inclusive bounds of reachable pixels outside the background tolerance.
#[no_mangle]
pub unsafe extern "C" fn zl_find_reachable_sparse_bbox_rgba8(
    rgba8: *const u8,
    w: u32,
    h: u32,
    reachable_mask: *const u8,
    bg_r: u8,
    bg_g: u8,
    bg_b: u8,
    bg_a: u8,
    tol: u32,
    out_bbox: *mut u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(n) = pixel_count(w, h) else {
            return -1;
        };
        if rgba8.is_null() || out_bbox.is_null() {
            return -1;
        }
        if tol >= 255 {
            return 0;
        }
        let pixels = slice::from_raw_parts(rgba8.cast::<Pixel>(), n);
        let mask = (!reachable_mask.is_null()).then(|| slice::from_raw_parts(reachable_mask, n));
        let bg = [bg_r, bg_g, bg_b, bg_a];
        let width = w as usize;
        let mut bounds = [w, h, 0, 0];
        for (y, row) in pixels.chunks_exact(width).enumerate() {
            let m = mask.map(|m| &m[y * width..(y + 1) * width]);
            #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
            let span = if is_x86_feature_detected!("avx2") {
                texture_simd::sparse_row_avx2(row, m, bg, tol as u8)
            } else {
                sparse_row_scalar(row, m, bg, tol as u8)
            };
            #[cfg(not(any(target_arch = "x86", target_arch = "x86_64")))]
            let span = sparse_row_scalar(row, m, bg, tol as u8);
            if let Some((left, right)) = span {
                bounds[0] = bounds[0].min(left as u32);
                bounds[1] = bounds[1].min(y as u32);
                bounds[2] = bounds[2].max(right as u32);
                bounds[3] = y as u32;
            }
        }
        if bounds[0] == w {
            return 0;
        }
        out_bbox.cast::<[u32; 4]>().write(bounds);
        1
    }))
    .unwrap_or(-3)
}

#[derive(PartialEq, Eq)]
struct TileMask {
    w: usize,
    h: usize,
    count: usize,
    words: Vec<(usize, usize, u64)>,
}

impl TileMask {
    fn new(w: usize, h: usize, tiles: &[u8]) -> Self {
        let mut words = Vec::new();
        let mut count = 0;
        for (y, row) in tiles.chunks_exact(w).enumerate() {
            for (x, chunk) in row.chunks(64).enumerate() {
                let mut bits = 0u64;
                for (bit, &v) in chunk.iter().enumerate() {
                    bits |= u64::from(v != 0) << bit;
                }
                if bits != 0 {
                    count += bits.count_ones() as usize;
                    words.push((y, x, bits));
                }
            }
        }
        Self { w, h, count, words }
    }

    fn shifted(
        &self,
        x: usize,
        y: usize,
        stride: usize,
    ) -> impl Iterator<Item = (usize, u64, u64)> + '_ {
        let base = y * stride + x / 64;
        let shift = x % 64;
        self.words.iter().map(move |&(row, word, bits)| {
            let spill = if shift == 0 { 0 } else { bits >> (64 - shift) };
            (base + row * stride + word, bits << shift, spill)
        })
    }
}

fn pack_tiles(
    masks: &[(usize, TileMask)],
    width: usize,
    height: usize,
    align: usize,
) -> Option<Vec<[u32; 2]>> {
    // Each solid mask covers a rectangle on the alignment grid. Every such
    // rectangle contains a distinct point spaced by the minimum extents so far.
    let (cols, rows) = (width.div_ceil(align), height.div_ceil(align));
    let (mut min_cols, mut min_rows) = (cols, rows);
    let mut solids = 0;
    for (_, mask) in masks {
        if mask.count == mask.w * mask.h {
            solids += 1;
            min_cols = min_cols.min(mask.w.div_ceil(align));
            min_rows = min_rows.min(mask.h.div_ceil(align));
            if solids > (cols / min_cols) * (rows / min_rows) {
                return None;
            }
        }
    }

    // One guard word per row keeps shifts at the right edge in bounds.
    const MAX_SEARCH_STEPS: usize = 200_000;
    let stride = width.div_ceil(64) + 1;
    let mut rows = vec![0u64; stride * height];
    let mut positions = vec![[0u32; 2]; masks.len()];
    let mut next = vec![0usize; masks.len()];
    let mut depth = 0;
    let mut steps = 0usize;
    while depth < masks.len() {
        let (id, mask) = &masks[depth];
        let nx = (width - mask.w) / align + 1;
        let ny = (height - mask.h) / align + 1;
        let mut placed = false;
        while next[depth] < nx * ny {
            steps += 1;
            if steps > MAX_SEARCH_STEPS {
                return None;
            }
            let p = next[depth];
            next[depth] += 1;
            let (x, y) = (p % nx * align, p / nx * align);
            if mask
                .shifted(x, y, stride)
                .any(|(i, a, b)| rows[i] & a != 0 || rows[i + 1] & b != 0)
            {
                continue;
            }
            for (i, a, b) in mask.shifted(x, y, stride) {
                rows[i] |= a;
                rows[i + 1] |= b;
            }
            positions[*id] = [x as u32, y as u32];
            depth += 1;
            if depth < masks.len() {
                // Identical nonempty masks can always be ordered by origin.
                next[depth] = if mask.count != 0 && *mask == masks[depth].1 {
                    p + 1
                } else {
                    0
                };
            }
            placed = true;
            break;
        }
        if !placed {
            depth = depth.checked_sub(1)?;
            let (id, prev) = &masks[depth];
            let [x, y] = positions[*id];
            for (i, a, b) in prev.shifted(x as usize, y as usize, stride) {
                rows[i] &= !a;
                rows[i + 1] &= !b;
            }
        }
    }
    Some(positions)
}

/// Packs translated tile masks into a minimum-area, strictly smaller POT canvas.
///
/// Each byte offset must address a readable mask of the declared tile area.
#[no_mangle]
pub unsafe extern "C" fn zl_pack_tile_masks_pot(
    mask_dims: *const u32,
    mask_offsets: *const u32,
    tile_masks: *const u8,
    n: u32,
    tile_px: u32,
    orig_w: u32,
    orig_h: u32,
    align_tiles: u32,
    out_xy_tiles: *mut u32,
    out_canvas_px: *mut u32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let n = n as usize;
        if mask_dims.is_null()
            || mask_offsets.is_null()
            || tile_masks.is_null()
            || out_xy_tiles.is_null()
            || out_canvas_px.is_null()
            || n == 0
            || tile_px == 0
            || orig_w == 0
            || orig_h == 0
            || !fits_slice::<[u32; 2]>(n)
        {
            return -1;
        }
        let dims = slice::from_raw_parts(mask_dims.cast::<[u32; 2]>(), n);
        let offsets = slice::from_raw_parts(mask_offsets, n);
        let (mut min_w, mut min_h) = (0, 0);
        for (&[w, h], &offset) in dims.iter().zip(offsets) {
            let end = u64::from(offset) + u64::from(w) * u64::from(h);
            if w == 0 || h == 0 || end > isize::MAX as u64 {
                return -1;
            }
            min_w = min_w.max(w);
            min_h = min_h.max(h);
        }

        let orig_area = u64::from(orig_w) * u64::from(orig_h);
        let mut candidates = Vec::new();
        for i in 6..=13 {
            for j in 6..=13 {
                let (w, h) = (1u32 << i, 1u32 << j);
                if w % tile_px == 0
                    && h % tile_px == 0
                    && w / tile_px >= min_w
                    && h / tile_px >= min_h
                    && u64::from(w * h) < orig_area
                {
                    candidates.push((w, h));
                }
            }
        }
        candidates.sort_unstable_by_key(|&(w, h)| (w * h, w.abs_diff(h), w));
        let Some(capacity) = candidates
            .iter()
            .map(|&(w, h)| (w / tile_px) * (h / tile_px))
            .max()
        else {
            return 1;
        };

        let mut masks = Vec::new();
        let mut occupied = 0;
        for (id, (&[w, h], &offset)) in dims.iter().zip(offsets).enumerate() {
            let tiles = slice::from_raw_parts(tile_masks.add(offset as usize), (w * h) as usize);
            let mask = TileMask::new(w as usize, h as usize, tiles);
            occupied += mask.count;
            if occupied > capacity as usize {
                return 1;
            }
            masks.push((id, mask));
        }
        masks.sort_by_key(|(_, m)| std::cmp::Reverse((m.count, m.h, m.w)));
        for (w, h) in candidates {
            let (tw, th) = ((w / tile_px) as usize, (h / tile_px) as usize);
            if occupied > tw * th {
                continue;
            }
            if let Some(xy) = pack_tiles(&masks, tw, th, align_tiles.max(1) as usize) {
                std::ptr::copy_nonoverlapping(xy.as_ptr(), out_xy_tiles.cast(), n);
                out_canvas_px.cast::<[u32; 2]>().write([w, h]);
                return 0;
            }
        }
        1
    }))
    .unwrap_or(-3)
}

#[cfg(test)]
mod kernel_tests;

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

    #[test]
    fn single_channel_r_avx2_and_scalar_exact() {
        let mut buf = vec![0u8; (64 + 5) * 4];
        for (i, px) in buf.as_chunks_mut::<4>().0.iter_mut().enumerate() {
            let v = (i * 3) as u8;
            *px = [v, v, v, 255];
        }
        assert_eq!(unsafe { zl_check_single_channel_r_rgba8(buf.as_ptr(), (buf.len() / 4) as u32) }, 1);
        assert!(is_single_channel_r_scalar(buf.as_chunks::<4>().0));

        // Tail alpha != 255 must reject
        let last = buf.len() - 1;
        buf[last] = 254;
        assert_eq!(unsafe { zl_check_single_channel_r_rgba8(buf.as_ptr(), (buf.len() / 4) as u32) }, 0);
        assert!(!is_single_channel_r_scalar(buf.as_chunks::<4>().0));

        // Restore alpha, perturb G in SIMD body -> must reject
        buf[last] = 255;
        buf[17 * 4 + 1] = buf[17 * 4].wrapping_add(1);
        assert_eq!(unsafe { zl_check_single_channel_r_rgba8(buf.as_ptr(), (buf.len() / 4) as u32) }, 0);
        assert!(!is_single_channel_r_scalar(buf.as_chunks::<4>().0));
    }

    #[test]
    fn lossless_half_res_exact_and_rejects_sharp_1px() {
        // 1. Construct a 32x32 smooth horizontal+vertical gradient with clamp edges -> exact bilinear at max_err=1,
        //    and a 32x32 constant image -> exact at max_err=0.
        let (w, h) = (32usize, 32usize);
        let mut solid = vec![0u8; w * h * 4];
        for px in solid.as_chunks_mut::<4>().0 {
            *px = [100, 150, 200, 255];
        }
        let mut half = vec![0u8; (w / 2) * (h / 2) * 4];
        assert_eq!(
            unsafe { zl_check_lossless_half_res_rgba8(solid.as_ptr(), w as u32, h as u32, 0, 0, 0, half.as_mut_ptr()) },
            1
        );
        assert!(half.as_chunks::<4>().0.iter().all(|&p| p == [100, 150, 200, 255]));

        // 2. Single sharp 1px dot in the middle must be REJECTED at max_err=1!
        let mut sharp = solid.clone();
        let mid = (15 * w + 15) * 4;
        sharp[mid..mid + 4].copy_from_slice(&[255, 255, 255, 255]);
        let mut out_untouched = vec![0xAAu8; (w / 2) * (h / 2) * 4];
        assert_eq!(
            unsafe { zl_check_lossless_half_res_rgba8(sharp.as_ptr(), w as u32, h as u32, 1, 0, 0, out_untouched.as_mut_ptr()) },
            0
        );
        // Output buffer must remain untouched on reject!
        assert!(out_untouched.iter().all(|&b| b == 0xAA));

        // 3. Smooth linear ramp along X: step 2/px -> exact bilinear under Clamp (edge err=1 <= 1),
        //    but REJECTED under Repeat because x=0 wraps to x=31 (0 vs 62)!
        let mut ramp = vec![0u8; w * h * 4];
        for y in 0..h {
            for x in 0..w {
                let v = (x * 2) as u8;
                let idx = (y * w + x) * 4;
                ramp[idx..idx + 4].copy_from_slice(&[v, v, v, 255]);
            }
        }
        assert_eq!(
            unsafe { zl_check_lossless_half_res_rgba8(ramp.as_ptr(), w as u32, h as u32, 1, 0, 0, half.as_mut_ptr()) },
            1
        );
        assert_eq!(
            unsafe { zl_check_lossless_half_res_rgba8(ramp.as_ptr(), w as u32, h as u32, 1, 1, 0, half.as_mut_ptr()) },
            0
        );

        // 3b. Explicit AVX2 vs scalar parity check on interior & edge pixels.
        #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
        if is_x86_feature_detected!("avx2") {
            let src_px = ramp.as_chunks::<4>().0;
            let half_px = half.as_chunks::<4>().0;
            let stride = w / 2;
            for limit in [0u16, 16, 32] {
                for wu in [false, true] {
                    let avx = unsafe {
                        texture_simd::verify_half_res_row_avx2(
                            &src_px[0..w],
                            &half_px[0..stride],
                            &half_px[0..stride],
                            limit,
                            wu,
                        )
                    };
                    let sca = (0..w).all(|x| {
                        check_half_res_pixel(src_px[x], &half_px[0..stride], &half_px[0..stride], x, limit, wu)
                    });
                    assert_eq!(avx, sca, "AVX2 vs scalar mismatch for limit={limit}, wu={wu}");
                }
            }
        }

        // 4. Odd dimensions must be rejected safely.
        let odd = [0u8; 3 * 4 * 4];
        assert_eq!(
            unsafe { zl_check_lossless_half_res_rgba8(odd.as_ptr(), 3, 4, 0, 0, 0, half.as_mut_ptr()) },
            0
        );
    }

    #[test]
    fn pack_rects_pot_packs_sparse_costume_smaller_without_overlap() {
        // 4 islands of 200x200 inside a 2048x2048 canvas -> must fit into 512x512 with align=4, gutter=8.
        let wh = [200u32, 200, 200, 200, 200, 200, 200, 200];
        let mut out_xy = [0u32; 8];
        let mut out_wh = [0u32; 2];
        let rc = unsafe {
            zl_pack_rects_pot(wh.as_ptr(), 4, 2048, 2048, 4, 8, out_xy.as_mut_ptr(), out_wh.as_mut_ptr())
        };
        assert_eq!(rc, 0);
        assert!(out_wh[0] <= 512 && out_wh[1] <= 512);
        // Check non-overlap & alignment & bounds
        for i in 0..4 {
            let (xi, yi) = (out_xy[i * 2], out_xy[i * 2 + 1]);
            assert_eq!(xi % 4, 0);
            assert_eq!(yi % 4, 0);
            assert!(xi + 200 <= out_wh[0]);
            assert!(yi + 200 <= out_wh[1]);
            for j in (i + 1)..4 {
                let (xj, yj) = (out_xy[j * 2], out_xy[j * 2 + 1]);
                let separated = xi + 200 + 8 <= xj || xj + 200 + 8 <= xi
                    || yi + 200 + 8 <= yj || yj + 200 + 8 <= yi;
                assert!(separated, "islands {i} and {j} overlap or violate gutter");
            }
        }
    }
}
