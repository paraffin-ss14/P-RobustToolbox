//! Read-only graph snapshots and the per-species part of SS14 LINDA.
use std::slice;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Node {
    x: f32,
    y: f32,
    end: u32,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct Edge {
    to: u32,
    cost: f32,
}

const LIMIT: usize = 4096;
const EDGES: usize = 65536;
const EXPANSIONS: usize = 512; // SS14 NodeLimit, independent of graph size

#[derive(Default)]
struct Scratch {
    prev: Vec<usize>,
    cost: Vec<f32>,
    heap: Vec<(f32, usize)>,
}

thread_local! {
    static WORK: std::cell::RefCell<Scratch> = Default::default();
}

// Same tie rule as the managed frontier: don't swap equal keys on insertion,
// and prefer the left child when both children have the same score.
fn push(heap: &mut Vec<(f32, usize)>, entry: (f32, usize)) {
    let mut i = heap.len();
    heap.push(entry);
    while i != 0 {
        let p = (i - 1) / 2;
        if heap[p].0 <= entry.0 {
            break;
        }
        heap.swap(i, p);
        i = p;
    }
}

fn pop(heap: &mut Vec<(f32, usize)>) -> usize {
    let node = heap.swap_remove(0).1;
    let mut i = 0;
    while i * 2 + 1 < heap.len() {
        let mut c = i * 2 + 1;
        if c + 1 < heap.len() && heap[c + 1].0 < heap[c].0 {
            c += 1;
        }
        if heap[i].0 <= heap[c].0 {
            break;
        }
        heap.swap(i, c);
        i = c;
    }
    node
}

#[cfg(test)]
fn astar(nodes: &[Node], edges: &[Edge], start: usize, goal: usize, output: &mut [u32]) -> i32 {
    search(nodes, edges, start, goal, [0.; 3], output)
}

// A boundary row is deliberately incomplete. Hand back to managed search if
// expanding that row would be necessary, without dropping any possible route.
const BOUNDARY: u32 = 1 << 31;
fn search(
    nodes: &[Node],
    edges: &[Edge],
    start: usize,
    goal: usize,
    target: [f32; 3],
    output: &mut [u32],
) -> i32 {
    if nodes.is_empty()
        || nodes.len() > LIMIT
        || edges.len() > EDGES
        || start >= nodes.len()
        || goal >= nodes.len()
        || output.len() < nodes.len()
    {
        return -1;
    }
    WORK.with_borrow_mut(|Scratch { prev, cost, heap }| {
        prev.clear();
        prev.resize(nodes.len(), usize::MAX);
        cost.clear();
        cost.resize(nodes.len(), f32::INFINITY);
        heap.clear();
        cost[start] = 0.0;
        push(heap, (0.0, start));
        for _ in 0..EXPANSIONS {
            if heap.is_empty() {
                return 0;
            }
            let current = pop(heap);
            let dx = nodes[current].x - target[0];
            let dy = nodes[current].y - target[1];
            if current == goal || (target[2] > 0. && (dx * dx + dy * dy).sqrt() <= target[2]) {
                let mut at = current;
                for k in 0..nodes.len() {
                    output[k] = at as u32;
                    if at == start {
                        output[..=k].reverse();
                        return (k + 1) as i32;
                    }
                    at = prev[at];
                    if at >= nodes.len() {
                        return -1;
                    }
                }
                return -1;
            }
            if nodes[current].end & BOUNDARY != 0 {
                return -1;
            }
            let first = if current == 0 {
                0
            } else {
                (nodes[current - 1].end & !BOUNDARY) as usize
            };
            let Some(row) = edges.get(first..nodes[current].end as usize) else {
                return -1;
            };
            for edge in row {
                let n = edge.to as usize;
                if n >= nodes.len() || !edge.cost.is_finite() || edge.cost <= 0.0 {
                    return -1;
                }
                let g = cost[current] + edge.cost;
                if g >= cost[n] {
                    continue;
                }
                let dx = (nodes[goal].x - nodes[n].x).abs();
                let dy = (nodes[goal].y - nodes[n].y).abs();
                let score = g + (dx + dy + (1.41_f32 - 2.0) * dx.min(dy)) * 1.001;
                if !score.is_finite() || heap.len() >= EDGES {
                    return -1;
                }
                cost[n] = g;
                prev[n] = current;
                push(heap, (score, n));
            }
        }
        -1
    })
}

/// # Safety
/// Caller owns aligned arrays for n nodes, m edges and n disjoint output indices.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn p_path_v2(
    nodes: *const Node,
    n: usize,
    edges: *const Edge,
    m: usize,
    start: u32,
    goal: u32,
    x: f32,
    y: f32,
    radius: f32,
    out: *mut u32,
) -> i32 {
    if n == 0
        || n > LIMIT
        || m == 0
        || m > EDGES
        || nodes.is_null()
        || !nodes.is_aligned()
        || edges.is_null()
        || !edges.is_aligned()
        || out.is_null()
        || !out.is_aligned()
    {
        return -1;
    }
    unsafe {
        search(
            slice::from_raw_parts(nodes, n),
            slice::from_raw_parts(edges, m),
            start as usize,
            goal as usize,
            [x, y, radius],
            slice::from_raw_parts_mut(out, n),
        )
    }
}

/// # Safety
/// Caller owns three aligned, readable arrays of n floats and a separate output
/// array with 2*n+4 floats. No game objects or mutable gas arrays cross this ABI.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn p_share_v1(
    a: *const f32,
    b: *const f32,
    heat: *const f32,
    n: usize,
    divisor: i32,
    min: f32,
    flags: u32,
    out: *mut f32,
) -> i32 {
    if n == 0
        || n > 64
        || divisor < 1
        || !min.is_finite()
        || min < 0.0
        || flags > 7
        || [a, b, heat].iter().any(|p| p.is_null() || !p.is_aligned())
        || out.is_null()
        || !out.is_aligned()
    {
        return -1;
    }
    let (a, b, heat, dst) = unsafe {
        (
            slice::from_raw_parts(a, n),
            slice::from_raw_parts(b, n),
            slice::from_raw_parts(heat, n),
            slice::from_raw_parts_mut(out, 2 * n + 4),
        )
    };
    let (mut moved, mut abs, mut to_b, mut to_a) = (0.0, 0.0, 0.0, 0.0);
    for i in 0..n {
        let delta = (a[i] - b[i]) / divisor as f32;
        dst[i] = a[i];
        dst[i + n] = b[i];
        if !delta.is_finite() || !heat[i].is_finite() {
            return -1;
        }
        if delta.abs() < min {
            continue;
        }
        if flags & 1 == 0 {
            dst[i] -= delta;
        }
        if flags & 2 == 0 {
            dst[n + i] += delta;
        }
        if flags & 4 != 0 {
            if delta > 0.0 {
                to_b += delta * heat[i];
            } else {
                to_a -= delta * heat[i];
            }
        }
        moved += delta;
        abs += delta.abs();
    }
    dst[2 * n..].copy_from_slice(&[moved, abs, to_b, to_a]);
    0
}

/// # Safety
/// Caller provides rows of 2*n input floats, one divisor per row, n heat
/// coefficients and disjoint output storage for rows of 2*n+4 floats.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn p_share_batch_v1(
    input: *const f32,
    heat: *const f32,
    divisors: *const i32,
    n: usize,
    count: usize,
    min: f32,
    output: *mut f32,
) -> i32 {
    if n == 0
        || n > 64
        || count == 0
        || count > 256
        || input.is_null()
        || !input.is_aligned()
        || divisors.is_null()
        || !divisors.is_aligned()
        || output.is_null()
        || !output.is_aligned()
    {
        return -1;
    }
    for i in 0..count {
        unsafe {
            let a = input.add(2 * n * i);
            // Calculate both mutable results. C# commits only writable sides.
            if p_share_v1(
                a,
                a.add(n),
                heat,
                n,
                *divisors.add(i),
                min,
                4,
                output.add((2 * n + 4) * i),
            ) != 0
            {
                return -1;
            }
        }
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn large_sparse_snapshot_and_budget() {
        let nodes: Vec<_> = (0..4096)
            .map(|i| Node {
                x: i as f32,
                y: 0.,
                end: (i + 1).min(4095),
            })
            .collect();
        let edges: Vec<_> = (1..4096).map(|to| Edge { to, cost: 1. }).collect();
        let mut path = vec![0; 4096];
        assert_eq!(astar(&nodes, &edges, 3900, 4095, &mut path), 196);
        assert_eq!(path[195], 4095);
        assert_eq!(astar(&nodes, &edges, 0, 4095, &mut path), -1);
    }
    #[test]
    fn independent_pairs_different_divisors() {
        let mut dst = [0.; 12];
        unsafe {
            assert_eq!(
                p_share_batch_v1(
                    [10., 0., 0., 8.].as_ptr(),
                    [3.].as_ptr(),
                    [2, 4].as_ptr(),
                    1,
                    2,
                    0.,
                    dst.as_mut_ptr()
                ),
                0
            );
            assert_eq!(dst, [5., 5., 5., 5., 15., 0., 2., 6., -2., 2., 0., 6.]);
            assert_eq!(
                p_share_batch_v1(
                    [0.].as_ptr(),
                    [0.].as_ptr(),
                    [1].as_ptr(),
                    1,
                    257,
                    0.,
                    dst.as_mut_ptr()
                ),
                -1
            );
        }
    }
    #[test]
    fn cheaper_detour_and_directed_dead_end() {
        let ns = [
            Node {
                x: 0.,
                y: 0.,
                end: 2,
            },
            Node {
                x: 1.,
                y: 0.,
                end: 3,
            },
            Node {
                x: 2.,
                y: 0.,
                end: 3,
            },
        ];
        let es = [
            Edge { to: 2, cost: 8. },
            Edge { to: 1, cost: 1. },
            Edge { to: 2, cost: 1. },
        ];
        let mut out = [0; 3];
        assert_eq!(astar(&ns, &es, 0, 2, &mut out), 3);
        assert_eq!(out, [0, 1, 2]);
        assert_eq!(astar(&ns, &es, 2, 0, &mut out), 0);
        assert_eq!(astar(&ns, &es, 2, 2, &mut out), 1);
        assert_eq!(astar(&ns, &es[..1], 0, 2, &mut out), -1);
        assert_eq!(astar(&ns, &es, 0, 3, &mut out), -1);
    }
    #[test]
    fn radius_stops_before_boundary() {
        let ns = [
            Node {
                x: 0.,
                y: 0.,
                end: 1,
            },
            Node {
                x: 1.,
                y: 0.,
                end: BOUNDARY | 1,
            },
            Node {
                x: 2.,
                y: 0.,
                end: 1,
            },
        ];
        let es = [Edge { to: 1, cost: 1. }];
        let mut out = [0; 3];
        assert_eq!(search(&ns, &es, 0, 2, [2., 0., 1.], &mut out), 2);
        assert_eq!(astar(&ns, &es, 0, 2, &mut out), -1);
    }

    #[test]
    fn signed_flux_heat_and_reservoir() {
        let a = [12., 0., 0.00001];
        let b = [0., 8., 0.];
        let h = [2., 4., 1.];
        let mut o = [0.; 10];
        for flags in 0..8 {
            assert_eq!(
                unsafe {
                    p_share_v1(
                        a.as_ptr(),
                        b.as_ptr(),
                        h.as_ptr(),
                        3,
                        4,
                        0.001,
                        flags,
                        o.as_mut_ptr(),
                    )
                },
                0
            );
            assert_eq!(
                &o[..3],
                if flags & 1 == 0 {
                    &[9., 2., 0.00001]
                } else {
                    &a
                }
            );
            assert_eq!(&o[3..6], if flags & 2 == 0 { &[3., 6., 0.] } else { &b });
            assert_eq!(&o[6..8], &[1., 5.]);
            assert_eq!(&o[8..], if flags & 4 != 0 { &[6., 8.] } else { &[0., 0.] });
        }
    }
}
