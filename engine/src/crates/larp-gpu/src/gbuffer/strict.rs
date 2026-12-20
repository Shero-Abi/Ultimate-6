//! Strict uses RR's render clock. A previous frame can bridge recording
//! order only after two consecutive frames with the same host textures.
use std::sync::{Arc, Mutex, Weak};

use super::{KEPT, Pass, This, pairs};
use crate::{
    resource::{self, HostTexture},
    rrhit,
};

struct Entry<T> {
    pass: Pass,
    generation: u64,
    stable: u32,
    copies: [Weak<T>; 5],
}

static HISTORY: Mutex<Vec<Entry<HostTexture>>> = Mutex::new(Vec::new());

pub(super) fn clear() {
    HISTORY.lock().unwrap_or_else(|e| e.into_inner()).clear();
}

// One table lock per snapshot. Weak references prevent address reuse
// from masquerading as continuity without keeping GPU allocations alive.
fn snapshot(pass: Pass) -> Option<[Weak<HostTexture>; 5]> {
    let live = resource::lock_texture_table();
    let get = |address: usize| {
        if !live.contains(&address) {
            return None;
        }
        resource::host_copy_made(address as This).map(|copy| Arc::downgrade(&copy))
    };
    let [a, b, c] = pass.slots;
    Some([
        get(a)?,
        get(b)?,
        get(c)?,
        get(pass.vectors)?,
        get(pass.depth)?,
    ])
}

fn same<T>(a: &[Weak<T>; 5], b: &[Weak<T>; 5]) -> bool {
    a.iter().zip(b).all(|(x, y)| Weak::ptr_eq(x, y))
}

fn update<T>(all: &mut Vec<Entry<T>>, mut new: Entry<T>) {
    let p = new.pass;
    if let Some(old) = all
        .iter_mut()
        .find(|e| e.pass.size == p.size && e.pass.vectors == p.vectors && e.pass.depth == p.depth)
    {
        if old.generation == new.generation
            && old.pass.slots == p.slots
            && old.pass.albedo_srgb == p.albedo_srgb
            && same(&old.copies, &new.copies)
        {
            new.stable = match p.frame.checked_sub(old.pass.frame) {
                Some(0) => old.stable,
                Some(1) => old.stable.saturating_add(1),
                _ => 1,
            };
        }
        *old = new;
        return;
    }
    if all.len() >= KEPT
        && let Some((at, _)) = all.iter().enumerate().min_by_key(|(_, e)| e.pass.frame)
    {
        all.swap_remove(at);
    }
    all.push(new);
}

pub(super) fn record(mut pass: Pass) {
    let generation = rrhit::generation();
    pass.frame = rrhit::frame();
    if pass.frame == 0 || pass.vectors == 0 || pass.depth == 0 {
        return;
    }
    // A pass can resume many times. Only successful captures count.
    {
        let all = HISTORY.lock().unwrap_or_else(|e| e.into_inner());
        if all.iter().any(|e| {
            e.generation == generation
                && e.pass == pass
                && e.copies.iter().all(|w| w.strong_count() != 0)
        }) {
            return;
        }
    }
    let Some(copies) = snapshot(pass) else { return };
    let mut all = HISTORY.lock().unwrap_or_else(|e| e.into_inner());
    if generation == rrhit::generation() && pass.frame == rrhit::frame() {
        update(
            &mut all,
            Entry {
                pass,
                generation,
                stable: 1,
                copies,
            },
        );
    }
}

fn best<T>(
    all: &[Entry<T>],
    frame: u64,
    generation: u64,
    render: [u32; 2],
    dispatch: (usize, usize),
    va: Option<usize>,
    da: Option<usize>,
) -> Option<&Entry<T>> {
    all.iter()
        .filter(|e| {
            let p = e.pass;
            frame != 0
                && e.generation == generation
                && (p.frame == frame || (e.stable >= 2 && frame.checked_sub(p.frame) == Some(1)))
                && p.size[0] >= render[0]
                && p.size[1] >= render[1]
                && pairs((p.vectors, p.depth), dispatch, va, da)
        })
        .min_by_key(|e| {
            (
                e.pass.frame != frame,
                u64::from(e.pass.size[0]) * u64::from(e.pass.size[1]),
            )
        })
}

pub(super) fn select(
    render: [u32; 2],
    dispatch: (usize, usize),
    va: Option<usize>,
    da: Option<usize>,
) -> Result<Pass, &'static str> {
    let generation = rrhit::generation();
    let frame = rrhit::frame();
    let (pass, expected) = {
        let all = HISTORY.lock().unwrap_or_else(|e| e.into_inner());
        let e = best(&all, frame, generation, render, dispatch, va, da)
            .ok_or("no current or stable previous G-buffer for this dispatch")?;
        (e.pass, e.copies.clone())
    };
    if !snapshot(pass).is_some_and(|now| same(&expected, &now))
        || generation != rrhit::generation()
        || frame != rrhit::frame()
    {
        return Err("G-buffer textures or render frame changed");
    }
    Ok(pass)
}

#[cfg(test)]
mod tests {
    use super::*;
    const SIZE: [u32; 2] = [1488, 832];

    fn entry(texture: &Arc<()>, frame: u64, generation: u64) -> Entry<()> {
        Entry {
            pass: Pass {
                slots: [1, 2, 3],
                albedo_srgb: true,
                size: SIZE,
                frame,
                vectors: 4,
                depth: 5,
            },
            generation,
            stable: 1,
            copies: std::array::from_fn(|_| Arc::downgrade(texture)),
        }
    }

    fn accepts(all: &[Entry<()>], frame: u64, generation: u64) -> bool {
        best(all, frame, generation, SIZE, (4, 5), None, None).is_some()
    }

    #[test]
    fn only_a_consecutive_run_bridges_one_frame() {
        let t = Arc::new(());
        let mut all = Vec::new();
        update(&mut all, entry(&t, 10, 1));
        update(&mut all, entry(&t, 10, 1));
        assert!(accepts(&all, 10, 1));
        assert!(!accepts(&all, 11, 1));
        update(&mut all, entry(&t, 11, 1));
        assert!(accepts(&all, 12, 1));
        assert!(!accepts(&all, 13, 1));
        assert!(!accepts(&all, 10, 1));
        assert!(!accepts(&all, 11, 2));
        update(&mut all, entry(&t, 12, 2));
        assert!(!accepts(&all, 13, 2));
        update(&mut all, entry(&t, 14, 2));
        assert!(!accepts(&all, 15, 2));
    }

    #[test]
    fn replacing_any_host_copy_at_the_same_address_breaks_continuity() {
        let a = Arc::new(());
        let b = Arc::new(());
        for slot in 0..5 {
            let mut all = vec![entry(&a, 4, 1)];
            let mut next = entry(&a, 5, 1);
            next.copies[slot] = Arc::downgrade(&b);
            assert!(!same(&all[0].copies, &next.copies));
            update(&mut all, next);
            assert!(!accepts(&all, 6, 1));
        }
    }

    #[test]
    fn aliases_match_both_resources_and_current_beats_smaller_previous() {
        let a = Arc::new(());
        let mut all = vec![entry(&a, 3, 1)];
        update(&mut all, entry(&a, 4, 1));
        let mut large = entry(&a, 5, 1);
        large.pass.size = [2560, 1440];
        update(&mut all, large);
        let pick =
            |depth| best(&all, 5, 1, SIZE, (6, 7), Some(4), Some(depth)).map(|e| e.pass.frame);
        assert_eq!(pick(5), Some(5));
        assert_eq!(pick(8), None);
        assert!(best(&all, 5, 1, [2561, 1440], (4, 5), None, None).is_none());
    }
}
