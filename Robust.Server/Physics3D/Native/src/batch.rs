//! Pure functions over caller-owned snapshots. No ECS handles cross the ABI.
use std::slice;

#[repr(C)]
pub struct Point {
    world_x: f32,
    world_y: f32,
    local_x: f32,
    local_y: f32,
}

#[repr(C)]
#[derive(Default, Copy, Clone)]
pub struct Distances {
    squared: f32,
    chebyshev: f32,
}

fn rank(points: &[Point], eye: &Point, scale: f32, output: &mut [Distances]) {
    for (p, dest) in points.iter().zip(output) {
        let dx = eye.world_x - p.world_x;
        let dy = eye.world_y - p.world_y;
        let lx = (eye.local_x - p.local_x).abs();
        let ly = (eye.local_y - p.local_y).abs();
        dest.squared = dx * dx + dy * dy;
        dest.chebyshev = lx.max(ly) / scale;
    }
}

/// # Safety
/// Caller provides count aligned Points, a single eye, and a distinct output of count Distances.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn p_rank_v1(
    points: *const Point,
    count: usize,
    eye: *const Point,
    scale: f32,
    output: *mut Distances,
) -> i32 {
    if count == 0
        || count > 4096
        || points.is_null()
        || !points.is_aligned()
        || eye.is_null()
        || !eye.is_aligned()
        || output.is_null()
        || !output.is_aligned()
        || !scale.is_finite()
        || scale <= 0.0
    {
        return -1;
    }
    // SAFETY: the managed caller pins all three buffers and checks their sizes.
    unsafe {
        rank(
            slice::from_raw_parts(points, count),
            &*eye,
            scale,
            slice::from_raw_parts_mut(output, count),
        );
    }
    0
}

/// Compute both halves before applying any changes to the actual gas mixtures.
/// # Safety
/// Each pointer covers len aligned, initialized, non-overlapping f32 values.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn p_air_samples_v1(
    input: *const f32,
    kept: *mut f32,
    samples: *mut f32,
    len: usize,
    ratio: f32,
    min: f32,
) -> i32 {
    if !(1..=65536).contains(&len)
        || input.is_null()
        || kept.is_null()
        || samples.is_null()
        || !input.is_aligned()
        || !kept.is_aligned()
        || !samples.is_aligned()
        || !(0.0..=1.0).contains(&ratio)
        || !min.is_finite()
        || min < 0.0
    {
        return -1;
    }
    // SAFETY: the managed caller owns and pins these three independent arrays.
    let (a, b, c) = unsafe {
        (
            slice::from_raw_parts(input, len),
            slice::from_raw_parts_mut(kept, len),
            slice::from_raw_parts_mut(samples, len),
        )
    };
    for ((&moles, left), sample) in a.iter().zip(b).zip(c) {
        let removed = moles * ratio;
        let remainder = moles - removed;
        *left = if remainder >= min { remainder } else { 0.0 };
        *sample = if removed >= min { removed } else { 0.0 };
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn distances() {
        let a = Point {
            world_x: -3.,
            world_y: 4.,
            local_x: 8.,
            local_y: -1.,
        };
        let b = Point {
            world_x: 0.,
            world_y: 0.,
            local_x: 2.,
            local_y: 1.,
        };
        let mut out = Distances::default();
        unsafe {
            assert_eq!(p_rank_v1(&a, 1, &b, 2., &mut out), 0);
            assert_eq!(p_rank_v1(&a, 1, &b, 0., &mut out), -1);
        }
        assert_eq!((out.squared, out.chebyshev), (25., 3.));
    }
    #[test]
    fn samples() {
        let input = [10., 0.00001, f32::NAN, 0.];
        let mut left = [0.; 4];
        let mut out = [0.; 4];
        unsafe {
            assert_eq!(
                p_air_samples_v1(
                    input.as_ptr(),
                    left.as_mut_ptr(),
                    out.as_mut_ptr(),
                    4,
                    0.25,
                    0.001
                ),
                0
            );
        }
        assert_eq!(left, [7.5, 0., 0., 0.]);
        assert_eq!(out, [2.5, 0., 0., 0.]);
    }
}
