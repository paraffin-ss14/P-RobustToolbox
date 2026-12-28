//! Conservative broad phase for a batch of swept deck section bounds.
//! Rows are in the same order as the managed narrow phase.
#[repr(C)]
pub struct Sweep {
    min_x: f32,
    min_y: f32,
    max_x: f32,
    max_y: f32,
    deck: i32,
}

fn filter(a: &[Sweep], b: &[Sweep], out: &mut [u8]) {
    for (x, row) in a.iter().zip(out.chunks_exact_mut(b.len())) {
        for (y, slot) in b.iter().zip(row) {
            *slot = u8::from(
                x.deck == y.deck
                    && x.min_x <= y.max_x
                    && y.min_x <= x.max_x
                    && x.min_y <= y.max_y
                    && y.min_y <= x.max_y,
            );
        }
    }
}

/// # Safety
/// The caller owns two readable aligned input arrays and a separate writable
/// output of exactly capacity bytes for this synchronous call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn p_hull_pairs_v1(
    a: *const Sweep,
    m: usize,
    b: *const Sweep,
    n: usize,
    out: *mut u8,
    capacity: usize,
) -> i32 {
    if m == 0
        || n == 0
        || capacity > 262144
        || m.checked_mul(n) != Some(capacity)
        || a.is_null()
        || !a.is_aligned()
        || b.is_null()
        || !b.is_aligned()
        || out.is_null()
    {
        return -1;
    }
    // SAFETY: checked extents and alignment. The caller guarantees disjoint output.
    unsafe {
        filter(
            std::slice::from_raw_parts(a, m),
            std::slice::from_raw_parts(b, n),
            std::slice::from_raw_parts_mut(out, capacity),
        );
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    fn bounds(x: f32, deck: i32) -> Sweep {
        Sweep {
            min_x: x,
            min_y: -1.0,
            max_x: x + 1.0,
            max_y: 1.0,
            deck,
        }
    }
    #[test]
    fn touching_and_separate_decks() {
        let a = [bounds(-1.0, 1), bounds(0.0, 2)];
        let b = [bounds(0.0, 1), bounds(0.0, 2), bounds(2.0, 1)];
        let mut out = [9; 6];
        filter(&a, &b, &mut out);
        assert_eq!(out, [1, 0, 0, 0, 1, 0]);
        // SAFETY: both invalid lengths are rejected before creating any slices.
        unsafe {
            assert_eq!(
                p_hull_pairs_v1(a.as_ptr(), 2, b.as_ptr(), 3, out.as_mut_ptr(), 5),
                -1
            );
            assert_eq!(
                p_hull_pairs_v1(a.as_ptr(), usize::MAX, b.as_ptr(), 3, out.as_mut_ptr(), 6),
                -1
            );
        }
    }
}
