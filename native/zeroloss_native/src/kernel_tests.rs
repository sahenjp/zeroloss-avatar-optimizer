use super::*;
use std::ptr::{null, null_mut};

fn random(seed: &mut u64) -> u32 {
    *seed = seed.wrapping_mul(6364136223846793005).wrapping_add(1);
    (*seed >> 32) as u32
}

fn alpha_palette(a: u8, b: u8) -> [u8; 8] {
    let mut table = [a, b, 0, 0, 0, 0, 0, 255];
    let div = if a > b { 7 } else { 5 };
    for i in 1..div {
        table[i + 1] = (((div - i) * a as usize + i * b as usize) / div) as u8;
    }
    table
}

fn decode_565(v: u16) -> Pixel {
    let r = (v >> 11) as u8;
    let g = ((v >> 5) & 63) as u8;
    let b = (v & 31) as u8;
    [
        (r << 3) | (r >> 2),
        (g << 2) | (g >> 4),
        (b << 3) | (b >> 2),
        255,
    ]
}

fn decode_bc(block: &[u8]) -> [Pixel; 16] {
    let bc3 = block.len() == 16;
    let color = &block[block.len() - 8..];
    let a = u16::from_le_bytes([color[0], color[1]]);
    let b = u16::from_le_bytes([color[2], color[3]]);
    let mut palette = [decode_565(a), decode_565(b), [0, 0, 0, 255], [0; 4]];
    for c in 0..3 {
        let (x, y) = (u16::from(palette[0][c]), u16::from(palette[1][c]));
        if bc3 || a > b {
            palette[2][c] = ((2 * x + y) / 3) as u8;
            palette[3][c] = ((x + 2 * y) / 3) as u8;
            palette[3][3] = 255;
        } else {
            palette[2][c] = ((x + y) / 2) as u8;
        }
    }
    let alpha = alpha_palette(block[0], block[1]);
    let mut selectors = u64::from_le_bytes(block[..8].try_into().unwrap()) >> 16;
    std::array::from_fn(|i| {
        let mut p = palette[((color[4 + i / 4] >> (2 * (i % 4))) & 3) as usize];
        if bc3 {
            p[3] = alpha[(selectors & 7) as usize];
            selectors >>= 3;
        }
        p
    })
}

fn bc3_block(a: u8, b: u8, alpha: u64, c0: u16, c1: u16, indices: u32) -> [u8; 16] {
    let mut block = [0; 16];
    block[..2].copy_from_slice(&[a, b]);
    block[2..8].copy_from_slice(&alpha.to_le_bytes()[..6]);
    block[8..10].copy_from_slice(&c0.to_le_bytes());
    block[10..12].copy_from_slice(&c1.to_le_bytes());
    block[12..].copy_from_slice(&indices.to_le_bytes());
    block
}

fn assert_opaque(block: [u8; 16]) {
    let mut dst = [0; 8];
    assert_eq!(
        unsafe { zl_transcode_bc3_to_bc1_exact(block.as_ptr(), 1, dst.as_mut_ptr()) },
        1
    );
    assert_eq!(decode_bc(&block), decode_bc(&dst), "block {block:?}");
    match block[8..10].iter().rev().cmp(block[10..12].iter().rev()) {
        std::cmp::Ordering::Greater => assert_eq!(dst, block[8..]),
        std::cmp::Ordering::Equal => assert_eq!(dst[4..], [0; 4]),
        std::cmp::Ordering::Less => {
            assert_eq!(dst[..2], block[10..12]);
            assert_eq!(dst[2..4], block[8..10]);
            for i in 4..8 {
                assert_eq!(dst[i], block[i + 8] ^ 0x55);
            }
        }
    }
}

#[test]
fn bc3_all_alpha_endpoints_and_selectors() {
    let mut dst = [0; 8];
    for a in 0..=255 {
        for b in 0..=255 {
            for (i, alpha) in alpha_palette(a, b).into_iter().enumerate() {
                let block = bc3_block(a, b, 0x2492_4924_9249 * i as u64, 0xffff, 0, 0);
                let result =
                    unsafe { zl_transcode_bc3_to_bc1_exact(block.as_ptr(), 1, dst.as_mut_ptr()) };
                assert_eq!(result, i32::from(alpha == 255), "{a}, {b}, {i}");
            }
        }
    }
}

#[test]
fn bc3_reference_decoders_match_400000_random_and_edge_blocks() {
    let mut seed = 0x8765_4321;
    for i in 0..400_000 {
        let c0 = random(&mut seed) as u16;
        let c1 = if i % 3 == 0 {
            c0
        } else {
            random(&mut seed) as u16
        };
        let idx = random(&mut seed);
        let a = (random(&mut seed) % 255) as u8;
        let (a0, a1, alpha) = match i % 4 {
            0 => (255, a, 0),
            1 => (a / 2, a, u64::MAX),
            2 => (
                a,
                255,
                (0..16).fold(0, |v, _| {
                    (v << 3) | if random(&mut seed) % 2 == 0 { 1 } else { 7 }
                }),
            ),
            _ => (
                255,
                255,
                (0..16).fold(0, |v, _| (v << 3) | (random(&mut seed) % 6) as u64),
            ),
        };
        assert_opaque(bc3_block(a0, a1, alpha, c0, c1, idx));
    }
    for (a, b, alpha) in [
        (255, 254, 0),
        (0, 0, u64::MAX),
        (254, 255, 0x2492_4924_9249),
        (255, 255, 0),
    ] {
        for c0 in [0, 1, 255, 256, 0xffff] {
            for c1 in [0, 1, 255, 256, 0xffff] {
                for idx in [0, 0x5555_5555, 0xaaaa_aaaa, 0xffff_ffff, 0xe4e4_e4e4] {
                    assert_opaque(bc3_block(a, b, alpha, c0, c1, idx));
                }
            }
        }
    }
}

#[test]
fn bc3_rejects_one_translucent_texel_and_stops() {
    let good = bc3_block(255, 0, 0, 1, 2, 0);
    for i in 0..16 {
        for bad in [
            bc3_block(255, 254, 1 << (3 * i), 0, 1, 0),
            bc3_block(254, 255, !(7 << (3 * i)), 0, 1, 0),
        ] {
            assert_eq!(decode_bc(&bad)[i][3], 254);
            let src = [good, bad, good];
            let mut dst = [42; 24];
            assert_eq!(
                unsafe { zl_transcode_bc3_to_bc1_exact(src.as_ptr().cast(), 3, dst.as_mut_ptr()) },
                0
            );
            assert_eq!(decode_bc(&dst[..8]), decode_bc(&good));
            assert_eq!(dst[8..], [42; 16]);
        }
    }
    let mut src = [good, good, good];
    assert_eq!(
        unsafe { zl_transcode_bc3_to_bc1_exact(src.as_ptr().cast(), 3, src.as_mut_ptr().cast()) },
        1
    );
    for b in src.as_flattened()[..24].chunks_exact(8) {
        assert_eq!(decode_bc(b), decode_bc(&good));
    }
}

fn mip(
    hi: &[Pixel],
    w: u32,
    lo: &[Pixel],
    k: u32,
    mask: Option<&[u8]>,
    flags: [u32; 3],
    tol: u32,
) -> (i32, u32) {
    let mut err = u32::MAX;
    assert!(mask.is_none_or(|m| m.len() == hi.len()));
    let rc = unsafe {
        zl_verify_mip_drop_rgba8(
            hi.as_ptr().cast(),
            w,
            hi.len() as u32 / w,
            lo.as_ptr().cast(),
            k,
            lo.len() as u32 / k,
            mask.map_or(null(), |m| m.as_ptr()),
            flags[0],
            flags[1],
            flags[2],
            tol,
            &mut err,
        )
    };
    (rc, err)
}

#[test]
fn mip_solids_and_bilinear_steps() {
    for c in 0..=255 {
        let p = [c, 255 - c, c / 2, c];
        for srgb in [0, 1] {
            assert_eq!(mip(&[p; 35], 7, &[p; 6], 3, None, [srgb, 1, 0], 0), (1, 0));
        }
    }
    let lo = [0, 64, 128, 192].map(|v| [v; 4]);
    let hi = [
        0, 16, 48, 64, 32, 48, 80, 96, 96, 112, 144, 160, 128, 144, 176, 192,
    ]
    .map(|v| [v; 4]);
    assert_eq!(mip(&hi, 4, &lo, 2, None, [0; 3], 0), (1, 0));
    assert_eq!(
        mip(
            &[[0; 4], [128; 4], [255; 4]],
            3,
            &[[0; 4], [255; 4]],
            2,
            None,
            [0; 3],
            0
        ),
        (1, 0)
    );
}

#[test]
fn mip_srgb_filters_rgb_only() {
    let lo = [[0; 4], [255; 4]];
    let gamma = [0, 64, 191, 255].map(|v| [v; 4]);
    let linear = [[0; 4], [137, 137, 137, 64], [225, 225, 225, 191], [255; 4]];
    assert_eq!(mip(&gamma, 4, &lo, 2, None, [0; 3], 0), (1, 0));
    assert_eq!(mip(&gamma, 4, &lo, 2, None, [1, 0, 0], 72), (0, 73));
    assert_eq!(mip(&linear, 4, &lo, 2, None, [1, 0, 0], 0), (1, 0));
}

#[test]
fn mip_mask_true_max_error_and_inclusive_tolerance() {
    let mut hi = [[0; 4]; 6];
    hi[0][2] = 4;
    hi[2][0] = 255;
    hi[5][3] = 77;
    let mask = [1, 0, 0, 0, 0, 128];
    let check = |m, t| mip(&hi, 3, &[[0; 4]], 1, m, [0; 3], t);
    assert_eq!(check(None, 0), (0, 255));
    assert_eq!(check(Some(&mask), 1), (0, 77));
    assert_eq!(check(Some(&mask), 77), (1, 77));
    assert_eq!(check(Some(&[0; 6]), 0), (1, 0));
    assert_eq!(
        unsafe {
            zl_verify_mip_drop_rgba8(
                hi.as_ptr().cast(),
                3,
                2,
                hi.as_ptr().cast(),
                1,
                1,
                null(),
                0,
                0,
                0,
                255,
                null_mut(),
            )
        },
        1
    );
}

#[test]
fn mip_wrap_axes_are_independent() {
    let lo = [[0; 4], [200; 4]];
    let clamp = [0, 50, 150, 200].map(|v| [v; 4]);
    let repeat = [50, 50, 150, 150].map(|v| [v; 4]);
    for (w, k, wrap, other) in [(4, 2, [0, 2, 0], [0, 0, 1]), (1, 1, [0, 0, 3], [0, 1, 0])] {
        assert_eq!(mip(&clamp, w, &lo, k, None, other, 0), (1, 0));
        assert_eq!(mip(&clamp, w, &lo, k, None, wrap, 0), (0, 50));
        assert_eq!(mip(&repeat, w, &lo, k, None, wrap, 0), (1, 0));
    }
}

#[test]
fn sparse_bbox_mask_tolerance_and_empty_output() {
    let bg = [1, 128, 254, 30];
    let mut pixels = [bg; 19 * 5];
    let mut mask = [255; 19 * 5];
    mask[0] = 0;
    pixels[0][0] = 255;
    pixels[19 + 8][2] -= 9;
    pixels[2 * 19 + 1][1] += 10;
    pixels[3 * 19 + 17][3] -= 10;
    pixels[4 * 19 + 3][0] += 9;
    let check = |mask, tol| {
        let mut bounds = [99; 4];
        let code = unsafe {
            zl_find_reachable_sparse_bbox_rgba8(
                pixels.as_ptr().cast(),
                19,
                5,
                mask,
                bg[0],
                bg[1],
                bg[2],
                bg[3],
                tol,
                bounds.as_mut_ptr(),
            )
        };
        (code, bounds)
    };
    assert_eq!(check(mask.as_ptr(), 9), (1, [1, 2, 17, 3]));
    assert_eq!(check(null(), 9), (1, [0, 0, 17, 3]));
    assert_eq!(check(mask.as_ptr(), 10), (0, [99; 4]));
    assert_eq!(check(null(), u32::MAX), (0, [99; 4]));
    assert_eq!(check([0; 19 * 5].as_ptr(), 0), (0, [99; 4]));
}

#[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
#[test]
fn sparse_bbox_avx2_scalar_parity() {
    if !is_x86_feature_detected!("avx2") {
        return;
    }
    let mut seed = 77;
    let check = |row: &[Pixel], mask: Option<&[u8]>, bg, tol| {
        let expected = sparse_row_scalar(row, mask, bg, tol);
        let actual = unsafe { texture_simd::sparse_row_avx2(row, mask, bg, tol) };
        assert_eq!(actual, expected, "width {}, tol {tol}", row.len());
    };
    for width in 1..=65 {
        let bg = random(&mut seed).to_ne_bytes();
        let mut pixels = vec![bg; width + 1];
        let row = &mut pixels[1..];
        let mask: Vec<u8> = (0..width)
            .map(|_| (random(&mut seed) as u8) & 0x81)
            .collect();
        for x in 0..width {
            for channel in 0..4 {
                row[x][channel] ^= 128;
                check(row, None, bg, 127);
                check(row, Some(&mask), bg, 127);
                check(row, None, bg, 128);
                row[x] = bg;
            }
        }
        for p in row.iter_mut() {
            *p = random(&mut seed).to_ne_bytes();
        }
        for tol in 0..=255 {
            check(row, None, bg, tol);
            check(row, Some(&mask), bg, tol);
        }
    }
}

fn pack<const N: usize>(
    dims: [[u32; 2]; N],
    offsets: [u32; N],
    data: &[u8],
    tile: u32,
    original: [u32; 2],
    align: u32,
) -> (i32, [[u32; 2]; N], [u32; 2]) {
    let mut xy = [[u32::MAX; 2]; N];
    let mut canvas = [u32::MAX; 2];
    for ([w, h], off) in dims.into_iter().zip(offsets) {
        assert!(off as usize + w as usize * h as usize <= data.len());
    }
    let code = unsafe {
        zl_pack_tile_masks_pot(
            dims.as_ptr().cast(),
            offsets.as_ptr(),
            data.as_ptr(),
            N as u32,
            tile,
            original[0],
            original[1],
            align,
            xy.as_mut_ptr().cast(),
            canvas.as_mut_ptr(),
        )
    };
    (code, xy, canvas)
}

#[test]
fn tile_pack_nests_two_l_shapes() {
    let data = [1, 0, 0, 1, 0, 0, 1, 1, 1, 0, 2, 2, 2, 0, 0, 2, 0, 0, 2];
    let (code, xy, canvas) = pack([[3, 3]; 2], [0, 10], &data, 16, [128, 64], 0);
    assert_eq!((code, canvas), (0, [64, 64]));
    assert!(2 * 3 * 3 > (canvas[0] / 16) * (canvas[1] / 16));
    let mut used = [false; 16];
    for ([x, y], offset) in xy.into_iter().zip([0, 10]) {
        assert!(x + 3 <= 4 && y + 3 <= 4);
        for i in 0..9 {
            if data[offset + i] != 0 {
                let pos = (y as usize + i / 3) * 4 + x as usize + i % 3;
                assert!(!used[pos]);
                used[pos] = true;
            }
        }
    }
    assert_eq!(used.iter().filter(|&&v| v).count(), 10);
    assert_eq!(pack([[3, 3]; 2], [0, 10], &data, 16, [128, 64], 2).0, 1);
}

#[test]
fn tile_pack_crosses_word_boundaries_and_preserves_input_order() {
    let mut data = vec![1; 128 * 64];
    data[65..65 * 64].fill(0);
    let result = pack([[65, 64], [63, 64]], [0, 65 * 64], &data, 1, [256, 64], 1);
    assert_eq!(result, (0, [[63, 0], [0, 0]], [128, 64]));
    assert_eq!(
        pack([[65, 64], [63, 64]], [0, 65 * 64], &data, 1, [256, 64], 64).0,
        1
    );
    let mut grid = vec![0; 128 * 64];
    grid[127] = 1;
    grid[0..63].fill(1);
    let wide = TileMask::new(128, 64, &grid);
    let strip = TileMask::new(65, 1, &[1; 65]);
    assert_eq!(
        pack_tiles(&[(0, wide), (1, strip)], 128, 64, 1),
        Some(vec![[0, 0], [0, 1]])
    );
}

#[test]
fn tile_pack_strict_area_limits_empty_masks_and_alignment() {
    let fail = (1, [[u32::MAX; 2]], [u32::MAX; 2]);
    assert_eq!(pack([[1, 1]], [0], &[1], 16, [64, 64], 1), fail);
    assert_eq!(pack([[1, 1]], [0], &[1], 3, [512, 512], 1), fail);
    assert_eq!(
        pack([[1, 1]], [0], &[1], 8192, [9000, 9000], 1),
        (0, [[0, 0]], [8192, 8192])
    );
    assert_eq!(pack([[2, 1]], [0], &[1; 2], 8192, [u32::MAX; 2], 1), fail);
    assert_eq!(
        pack([[1, 1]; 2], [0, 0], &[0], 64, [128, 64], 1),
        (0, [[0, 0]; 2], [64, 64])
    );
    assert_eq!(
        pack([[1, 1]; 2], [0, 0], &[1], 16, [128, 64], 3),
        (0, [[0, 0], [3, 0]], [64, 64])
    );
    assert_eq!(
        pack([[1, 1]; 2], [0, 0], &[1], 16, [128, 64], u32::MAX).0,
        1
    );
}

#[test]
fn tile_pack_matches_brute_force_for_all_three_2x2_masks() {
    let positions = |mask: u16| {
        let bits = (mask & 3) | ((mask & 12) << 1);
        [bits, bits << 1, bits << 3, bits << 4]
    };
    let make_mask = |id, mask: u16| {
        let data: [u8; 4] = std::array::from_fn(|i| ((mask >> i) & 1) as u8);
        (id, TileMask::new(2, 2, &data))
    };
    for a in 0..16 {
        for b in 0..16 {
            for c in 0..16 {
                let fits = positions(a).iter().any(|&x| {
                    positions(b)
                        .iter()
                        .any(|&y| x & y == 0 && positions(c).iter().any(|&z| (x | y) & z == 0))
                });
                let masks = [make_mask(0, a), make_mask(1, b), make_mask(2, c)];
                let result = pack_tiles(&masks, 3, 3, 1);
                assert_eq!(result.is_some(), fits, "{a} {b} {c}");
                if let Some(xy) = result {
                    let mut used = 0;
                    for (mask, [x, y]) in [a, b, c].into_iter().zip(xy) {
                        let bits = positions(mask)[(x + y * 2) as usize];
                        assert_eq!(used & bits, 0);
                        used |= bits;
                    }
                }
            }
        }
    }
}

#[test]
fn kernels_reject_invalid_arguments() {
    let data = [0u8; 16];
    let p = data.as_ptr();
    let mut dst = [0; 8];
    let mut bbox = [0; 4];
    let out = bbox.as_mut_ptr();
    let mut xy = [0; 2];
    let dims = [1u32; 2];
    unsafe {
        assert_eq!(
            zl_transcode_bc3_to_bc1_exact(null(), 1, dst.as_mut_ptr()),
            -1
        );
        assert_eq!(zl_transcode_bc3_to_bc1_exact(p, 1, null_mut()), -1);
        assert_eq!(zl_transcode_bc3_to_bc1_exact(p, 0, dst.as_mut_ptr()), -1);
        for (src, w, h, lo, k, l) in [
            (null(), 1, 1, p, 1, 1),
            (p, 1, 1, null(), 1, 1),
            (p, 0, 1, p, 1, 1),
            (p, 1, 0, p, 1, 1),
            (p, 1, 1, p, 0, 1),
            (p, 1, 1, p, 1, 0),
            (p, 1, 1, p, 2, 1),
            (p, 1, 1, p, 1, 2),
            (p, u32::MAX, u32::MAX, p, 1, 1),
        ] {
            assert_eq!(
                zl_verify_mip_drop_rgba8(src, w, h, lo, k, l, null(), 0, 0, 0, 0, out),
                -1
            );
        }
        for (src, w, h, dest) in [
            (null(), 1, 1, out),
            (p, 1, 1, null_mut()),
            (p, 0, 1, out),
            (p, 1, 0, out),
            (p, u32::MAX, u32::MAX, out),
        ] {
            assert_eq!(
                zl_find_reachable_sparse_bbox_rgba8(src, w, h, null(), 0, 0, 0, 0, 0, dest),
                -1
            );
        }
        let d = dims.as_ptr();
        let pos = xy.as_mut_ptr();
        let offsets = [0u32];
        let off = offsets.as_ptr();
        for (dim, offset, tiles, n, tile, w, h, coords, canvas) in [
            (null(), off, p, 1, 1, 128, 128, pos, out),
            (d, null(), p, 1, 1, 128, 128, pos, out),
            (d, off, null(), 1, 1, 128, 128, pos, out),
            (d, off, p, 0, 1, 128, 128, pos, out),
            (d, off, p, 1, 0, 128, 128, pos, out),
            (d, off, p, 1, 1, 0, 128, pos, out),
            (d, off, p, 1, 1, 128, 0, pos, out),
            (d, off, p, 1, 1, 128, 128, null_mut(), out),
            (d, off, p, 1, 1, 128, 128, pos, null_mut()),
        ] {
            assert_eq!(
                zl_pack_tile_masks_pot(dim, offset, tiles, n, tile, w, h, 1, coords, canvas),
                -1
            );
        }
    }
    assert_eq!(pack([[0, 1]], [0], &[], 1, [128; 2], 1).0, -1);
    assert_eq!(pack([[1, 0]], [0], &[], 1, [128; 2], 1).0, -1);
}

#[test]
fn tile_pack_respects_solid_capacity_on_alignment_grid() {
    let fit = pack([[3, 3]; 16], [0; 16], &[1; 9], 4, [128, 64], 4);
    assert_eq!((fit.0, fit.2), (0, [64, 64]));
    assert_eq!(pack([[3, 3]; 17], [0; 17], &[1; 9], 4, [128, 64], 4).0, 1);
    assert_eq!(pack([[3, 3]; 26], [0; 26], &[1; 9], 4, [128, 64], 1).0, 1);
}
