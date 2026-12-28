//! Server-only greedy rectangle cover. The caller retains all memory.
//! Order is row-major, maximum width first, then maximum height.
mod batch;
mod connect;
mod hull;
mod simulation;
const SIDE: usize = 16;
const N: usize = SIDE * SIDE;

#[cfg(target_arch = "x86_64")]
#[inline]
fn row_masks(row: &[u8; SIDE]) -> Option<(u16, u16)> {
    use core::arch::x86_64::*;
    // SAFETY: SSE2 is baseline on x86-64. The array contains exactly 16 valid
    // bytes. The unaligned load does not require the array to be SIMD-aligned.
    unsafe {
        let v = _mm_loadu_si128(row.as_ptr().cast());
        let mask = |c| _mm_movemask_epi8(_mm_cmpeq_epi8(v, _mm_set1_epi8(c))) as u16;
        let floor = mask(1);
        let wall = mask(2);
        ((mask(0) | floor | wall) == u16::MAX).then_some((floor, wall))
    }
}

#[cfg(not(target_arch = "x86_64"))]
fn row_masks(row: &[u8; SIDE]) -> Option<(u16, u16)> {
    let (mut floor, mut wall) = (0, 0);
    for (x, t) in row.iter().enumerate() {
        match t {
            0 => (),
            1 => floor |= 1 << x,
            2 => wall |= 1 << x,
            _ => return None,
        }
    }
    Some((floor, wall))
}

fn merge(tiles: &[u8; N], out: &mut [u16; N]) -> Option<usize> {
    let mut floors = [0u16; SIDE];
    let mut walls = [0u16; SIDE];
    for (y, row) in tiles.as_chunks::<SIDE>().0.iter().enumerate() {
        (floors[y], walls[y]) = row_masks(row)?;
    }
    let mut count = 0;
    for y in 0..SIDE {
        while floors[y] | walls[y] != 0 {
            let x = (floors[y] | walls[y]).trailing_zeros();
            let rows = if floors[y] & (1 << x) != 0 {
                &mut floors
            } else {
                &mut walls
            };
            let width = (rows[y] >> x).trailing_ones();
            let mask = (u16::MAX >> (16 - width)) << x;
            let mut height = 0;
            for r in &mut rows[y..] {
                if *r & mask != mask {
                    break;
                }
                *r &= !mask;
                height += 1u16;
            }
            // x, y, width-1, height-1 occupy 4 bits each. C# looks up
            // the material at the top-left tile and calculates mass/centre.
            out[count] =
                x as u16 | ((y as u16) << 4) | (((width - 1) as u16) << 8) | ((height - 1) << 12);
            count += 1;
        }
    }
    Some(count)
}

/// Merge one fixed 16x16 section. Nonnegative result is the rectangle count.
/// -1: invalid buffers, -2: unknown tile value, -3: panic before copying.
/// # Safety
/// Caller provides a readable 256-byte array and a separate writable, aligned
/// array of at least 256 u16s for the duration of this synchronous call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn p_deck_merge16_v1(
    tiles: *const u8,
    len: usize,
    output: *mut u16,
    capacity: usize,
) -> i32 {
    if len != N || capacity < N || tiles.is_null() || output.is_null() || !output.is_aligned() {
        return -1;
    }
    std::panic::catch_unwind(|| {
        let mut scratch = [0u16; N];
        // SAFETY: exact extent guaranteed by the caller and checked above.
        let input = unsafe { &*tiles.cast::<[u8; N]>() };
        match merge(input, &mut scratch) {
            None => -2,
            Some(n) => {
                // SAFETY: one rectangle consumes at least one tile. n <= N.
                unsafe {
                    std::ptr::copy_nonoverlapping(scratch.as_ptr(), output, n);
                }
                n as i32
            }
        }
    })
    .unwrap_or(-3)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn shapes() {
        let mut out = [0u16; N];
        assert_eq!(merge(&[0; N], &mut out), Some(0));
        assert_eq!(merge(&[1; N], &mut out), Some(1));
        assert_eq!(out[0], 0xff00);
        let tiles = std::array::from_fn(|i| 1 + ((i % 16 + i / 16) % 2) as u8);
        assert_eq!(merge(&tiles, &mut out), Some(N));
        for (i, &item) in out.iter().enumerate() {
            assert_eq!(item as usize, i);
        }
    }
    #[test]
    fn invalid_inputs_do_not_write() {
        let mut out = [11u16; N];
        let bad = [3u8; N];
        unsafe {
            assert_eq!(
                p_deck_merge16_v1(std::ptr::null(), N, out.as_mut_ptr(), N),
                -1
            );
            assert_eq!(
                p_deck_merge16_v1(bad.as_ptr(), N - 1, out.as_mut_ptr(), N),
                -1
            );
            assert_eq!(
                p_deck_merge16_v1(bad.as_ptr(), N, out.as_mut_ptr(), N - 1),
                -1
            );
            assert_eq!(
                p_deck_merge16_v1(bad.as_ptr(), N, std::ptr::null_mut(), N),
                -1
            );
            assert_eq!(p_deck_merge16_v1(bad.as_ptr(), N, out.as_mut_ptr(), N), -2);
        }
        assert_eq!(out, [11; N]);
    }
    #[test]
    fn greedy_order() {
        let mut tiles = [0; N];
        tiles[0..3].copy_from_slice(&[1, 1, 2]);
        tiles[16..19].copy_from_slice(&[1, 2, 2]);
        let mut out = [0; N];
        assert_eq!(merge(&tiles, &mut out), Some(4));
        assert_eq!(&out[..4], &[0x0100, 0x1002, 0x0010, 0x0011]);
    }
}
