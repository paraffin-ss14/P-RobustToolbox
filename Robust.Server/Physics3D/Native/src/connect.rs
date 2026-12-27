//! Deterministic breadth-first fracture traversal in packed deck sections.
//! The caller owns the scratch copy of the tiles, neighbour links and queue.
use super::{N, SIDE};

const MAX_SECTIONS: usize = 4096;
const NONE: i32 = -1;

// Negative entries mark a new piece. A one's complement keeps slot zero encodable.
fn pieces(tiles: &mut [u8], edges: &[[i32; 6]], queue: &mut [i32]) -> Option<usize> {
    let mut end = 0;
    for seed in 0..tiles.len() {
        if tiles[seed] == 0 {
            continue;
        }
        let mut head = end;
        *queue.get_mut(end)? = !(seed as i32);
        end += 1;
        // The high bit marks a cell as queued. Keep its material until it is processed.
        tiles[seed] |= 128;
        while head < end {
            let item = queue[head];
            let index = if item < 0 { !item } else { item } as usize;
            let source = tiles[index] & 127;
            tiles[index] = 0;
            head += 1;
            let local = index % N;
            let links = edges[index / N];
            let mut visit = |target: usize, wall_only: bool| -> Option<()> {
                let t = tiles[target];
                if t == 0 || t >= 128 || (wall_only && t != 2) {
                    return Some(());
                }
                tiles[target] |= 128;
                *queue.get_mut(end)? = target as i32;
                end += 1;
                Some(())
            };
            // Same order as the managed solver, including cross-section seams.
            for (dir, inside, delta) in [
                (0, !local.is_multiple_of(SIDE), -1),
                (1, local % SIDE < SIDE - 1, 1),
                (2, local >= SIDE, -(SIDE as isize)),
                (3, local < N - SIDE, SIDE as isize),
            ] {
                if inside {
                    visit(index.wrapping_add_signed(delta), false)?;
                } else if links[dir] != NONE {
                    let across = local.wrapping_add_signed(-delta * (SIDE as isize - 1));
                    visit(links[dir] as usize * N + across, false)?;
                }
            }
            if source == 2 && links[4] != NONE {
                visit(links[4] as usize * N + local, false)?;
            }
            if links[5] != NONE {
                visit(links[5] as usize * N + local, true)?;
            }
        }
    }
    Some(end)
}

/// Find connected pieces of a sparse hull. Returns the number of occupied cells.
/// # Safety
/// Caller provides non-overlapping live buffers for sections*256 mutable bytes,
/// sections*6 aligned i32 links and capacity writable, initialized i32 entries.
/// The tile buffer is scratch and may be consumed even on error.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn p_deck_pieces_v1(
    tiles: *mut u8,
    sections: usize,
    edges: *const [i32; 6],
    queue: *mut i32,
    capacity: usize,
) -> i32 {
    if !(1..=MAX_SECTIONS).contains(&sections)
        || capacity > sections * N
        || tiles.is_null()
        || edges.is_null()
        || queue.is_null()
        || !edges.is_aligned()
        || !queue.is_aligned()
    {
        return -1;
    }
    std::panic::catch_unwind(|| {
        // SAFETY: the caller guarantees the buffer extents and their disjointness.
        let (input, links, output) = unsafe {
            (
                std::slice::from_raw_parts_mut(tiles, sections * N),
                std::slice::from_raw_parts(edges, sections),
                std::slice::from_raw_parts_mut(queue, capacity),
            )
        };
        if links
            .iter()
            .flatten()
            .any(|&v| v < NONE || v >= sections as i32)
            || input.iter().any(|&v| v > 2)
        {
            return -2;
        }
        pieces(input, links, output).map_or(-2, |n| n as i32)
    })
    .unwrap_or(-3)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn wall_connects_up_and_floor_does_not() {
        let mut tiles = [0; 2 * N];
        tiles[0] = 1;
        tiles[1] = 2;
        tiles[N] = 1;
        tiles[N + 1] = 1;
        tiles[15] = 1;
        tiles[N + 15] = 1;
        let mut links = [[NONE; 6]; 2];
        links[0][4] = 1;
        links[1][5] = 0;
        let mut out = [0; 6];
        assert_eq!(pieces(&mut tiles, &links, &mut out), Some(6));
        assert_eq!(out, [!0, 1, 257, 256, !15, !271]);
    }
    #[test]
    fn seam_and_bad_links() {
        let mut tiles = [0u8; 2 * N];
        tiles[15] = 1;
        tiles[N] = 1;
        let mut links = [[NONE; 6]; 2];
        links[0][1] = 2;
        let mut output = [0; 2];
        unsafe {
            assert_eq!(
                p_deck_pieces_v1(
                    tiles.as_mut_ptr(),
                    2,
                    links.as_ptr(),
                    output.as_mut_ptr(),
                    2
                ),
                -2
            );
            links[0][1] = 1;
            links[1][0] = 0;
            let mut copy = tiles;
            assert_eq!(
                p_deck_pieces_v1(copy.as_mut_ptr(), 2, links.as_ptr(), output.as_mut_ptr(), 1),
                -2
            );
            assert_eq!(
                p_deck_pieces_v1(
                    tiles.as_mut_ptr(),
                    2,
                    links.as_ptr(),
                    output.as_mut_ptr(),
                    2
                ),
                2
            );
            assert_eq!(output, [!15, 256]);
        }
    }
}
