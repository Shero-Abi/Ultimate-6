//! One creation of a host pipeline name at a time (`LARP_U6_PSO_SINGLE_FLIGHT`).
//!
//! A host pipeline's name ([`super::name`]) is a hash of all its host
//! description holds: the root signature, the translated shaders' code and
//! the graphics state. Title shaders that differ only where the
//! translation does not look translate to the same code, so pipelines of
//! different title shaders can have one name. The queue keeps two workers
//! off one title shader at a time (`super::super::make` `pop_unconflicted`,
//! by the title's stage keys); it cannot see that two title shaders become
//! one host pipeline. Logs of first runs of a build (the driver's own
//! shader cache cold) show it: about 80 creations of a name that another
//! worker was creating at that very moment, up to six at once, each 100 to
//! 480 ms in the driver, every pair overlapping in time.
//!
//! [`Flights::enter`]: the first creation of a name leads; one that finds
//! the name being created waits until the leader is done (at most
//! [`WAIT_MOST`]), then creates its own pipeline as before: with the blob
//! the leader left (the writer's queue is read like the disk), from the
//! driver's cache the leader filled. Each caller still gets a pipeline of
//! its own from the same description, made by the same call; only one of
//! them pays for the driver's compile, and the others no longer run the
//! same compile side by side with it.
//!
//! A leader holds nothing but its entry while the driver works, and lets it
//! go on every way out (drop, panic included); a waiter holds nothing
//! while it waits, and stops waiting after [`WAIT_MOST`] either way: no
//! wait can close a cycle, and none outlasts the bound.
//!
//! `LARP_U6_PSO_SINGLE_FLIGHT`: unset, `0` or `off` as before; `count`
//! counts the creations that would wait, waits for none; `1`, `on` or
//! `true` waits. The counts go into the line that ends the warm-up
//! (`super::super::make`).

use std::collections::BTreeMap;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::time::{Duration, Instant};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Mode {
    Off,
    Count,
    On,
}

pub(crate) fn parse_mode(value: Option<&str>) -> Mode {
    match value.map(str::trim) {
        Some(v) if v.eq_ignore_ascii_case("count") => Mode::Count,
        Some(v) if v == "1" || v.eq_ignore_ascii_case("on") || v.eq_ignore_ascii_case("true") || v.eq_ignore_ascii_case("yes") => {
            Mode::On
        }
        _ => Mode::Off,
    }
}

pub(crate) fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = parse_mode(std::env::var("LARP_U6_PSO_SINGLE_FLIGHT").ok().as_deref());
        tracing::info!(
            ?mode,
            "pipelines: one creation of a host pipeline name at a time, the others after it (LARP_U6_PSO_SINGLE_FLIGHT, default off)"
        );
        mode
    })
}

/// The longest a creation waits for another of its name; after it, it is
/// made side by side as before.
pub(crate) const WAIT_MOST: Duration = Duration::from_secs(10);

/// One name being created: done once its leader lets it go.
#[derive(Default)]
struct Flight {
    done: Mutex<bool>,
    landed: Condvar,
}

/// The names being created now.
pub(crate) struct Flights {
    now: Mutex<BTreeMap<String, Arc<Flight>>>,
}

/// What [`Flights::enter`] found.
pub(crate) enum Entered<'a> {
    /// No other creation of the name: this one leads until the guard is
    /// dropped.
    Lead(Lead<'a>),
    /// Another creation of the name was under way: waited this long for it
    /// (nothing when not asked to wait), and whether the bound ran out
    /// first.
    Behind { waited: Duration, timed_out: bool },
}

/// A leader's hold on its name; lets the name go, and wakes those waiting
/// for it, when dropped.
pub(crate) struct Lead<'a> {
    flights: &'a Flights,
    name: String,
    flight: Arc<Flight>,
}

impl Drop for Lead<'_> {
    fn drop(&mut self) {
        {
            let mut now = self.flights.now.lock().unwrap_or_else(|e| e.into_inner());
            if now.get(&self.name).is_some_and(|f| Arc::ptr_eq(f, &self.flight)) {
                now.remove(&self.name);
            }
        }
        *self.flight.done.lock().unwrap_or_else(|e| e.into_inner()) = true;
        self.flight.landed.notify_all();
    }
}

impl Flights {
    pub(crate) const fn new() -> Flights {
        Flights { now: Mutex::new(BTreeMap::new()) }
    }

    /// A creation of `name`: leads if no other is under way; otherwise,
    /// with `wait`, waits for that one at most `most`.
    pub(crate) fn enter(&self, name: &str, wait: bool, most: Duration) -> Entered<'_> {
        let ahead = {
            let mut now = self.now.lock().unwrap_or_else(|e| e.into_inner());
            match now.get(name).cloned() {
                Some(flight) => flight,
                None => {
                    let flight = Arc::new(Flight::default());
                    now.insert(name.to_owned(), flight.clone());
                    return Entered::Lead(Lead { flights: self, name: name.to_owned(), flight });
                }
            }
        };
        if !wait {
            return Entered::Behind { waited: Duration::ZERO, timed_out: false };
        }
        let began = Instant::now();
        let done = ahead.done.lock().unwrap_or_else(|e| e.into_inner());
        let (done, _) = ahead.landed.wait_timeout_while(done, most, |done| !*done).unwrap_or_else(|e| e.into_inner());
        Entered::Behind { waited: began.elapsed(), timed_out: !*done }
    }

    /// How many names are being created now (tests).
    #[cfg(test)]
    fn len(&self) -> usize {
        self.now.lock().unwrap_or_else(|e| e.into_inner()).len()
    }
}

static LED: AtomicU64 = AtomicU64::new(0);
static BEHIND: AtomicU64 = AtomicU64::new(0);
static WAITED_US: AtomicU64 = AtomicU64::new(0);
static TIMED_OUT: AtomicU64 = AtomicU64::new(0);

/// The process's names being created ([`enter`]).
static FLIGHTS: Flights = Flights::new();

/// A creation of host pipeline `name` by the mode ([`mode`]): the leader's
/// guard (hold it over the creation), or nothing (off, or behind another,
/// after waiting for it when the mode says so). Counted.
pub(crate) fn enter(name: &str) -> Option<Lead<'static>> {
    let mode = mode();
    if mode == Mode::Off {
        return None;
    }
    match FLIGHTS.enter(name, mode == Mode::On, WAIT_MOST) {
        Entered::Lead(lead) => {
            LED.fetch_add(1, Relaxed);
            Some(lead)
        }
        Entered::Behind { waited, timed_out } => {
            BEHIND.fetch_add(1, Relaxed);
            WAITED_US.fetch_add(waited.as_micros() as u64, Relaxed);
            TIMED_OUT.fetch_add(u64::from(timed_out), Relaxed);
            None
        }
    }
}

/// The counts since the start: creations that led, that found their name
/// under way, the ms they waited in all, and the waits the bound ended.
pub(crate) fn counts() -> (u64, u64, u64, u64) {
    (LED.load(Relaxed), BEHIND.load(Relaxed), WAITED_US.load(Relaxed) / 1000, TIMED_OUT.load(Relaxed))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicBool, AtomicUsize};

    #[test]
    fn mode_is_off_unless_asked() {
        assert_eq!(parse_mode(None), Mode::Off);
        assert_eq!(parse_mode(Some("0")), Mode::Off);
        assert_eq!(parse_mode(Some("off")), Mode::Off);
        assert_eq!(parse_mode(Some(" Count ")), Mode::Count);
        assert_eq!(parse_mode(Some("1")), Mode::On);
        assert_eq!(parse_mode(Some("true")), Mode::On);
    }

    #[test]
    fn the_first_leads_the_next_is_behind_until_it_is_done() {
        let flights = Flights::new();
        let Entered::Lead(lead) = flights.enter("a", false, WAIT_MOST) else { panic!("the first leads") };
        assert!(matches!(flights.enter("a", false, WAIT_MOST), Entered::Behind { timed_out: false, .. }));
        assert!(matches!(flights.enter("b", false, WAIT_MOST), Entered::Lead(_)), "another name is apart");
        assert_eq!(flights.len(), 1, "a dropped lead lets its name go");
        drop(lead);
        assert_eq!(flights.len(), 0);
        assert!(matches!(flights.enter("a", false, WAIT_MOST), Entered::Lead(_)), "a name done leads again");
    }

    /// One that waits returns only after the leader is done, and what the
    /// leader did before letting go is seen.
    #[test]
    fn a_waiter_comes_after_the_leader() {
        let flights = Flights::new();
        let made = AtomicBool::new(false);
        std::thread::scope(|s| {
            let Entered::Lead(lead) = flights.enter("k", true, WAIT_MOST) else { panic!("the first leads") };
            let waiter = s.spawn(|| match flights.enter("k", true, WAIT_MOST) {
                Entered::Behind { waited, timed_out } => {
                    assert!(!timed_out);
                    assert!(made.load(Relaxed), "the leader's work is done first");
                    waited
                }
                Entered::Lead(_) => panic!("the name was under way"),
            });
            std::thread::sleep(Duration::from_millis(60));
            made.store(true, Relaxed);
            drop(lead);
            assert!(waiter.join().unwrap() >= Duration::from_millis(30));
        });
    }

    #[test]
    fn a_wait_ends_at_the_bound() {
        let flights = Flights::new();
        let Entered::Lead(_lead) = flights.enter("k", true, WAIT_MOST) else { panic!("the first leads") };
        let began = Instant::now();
        match flights.enter("k", true, Duration::from_millis(30)) {
            Entered::Behind { timed_out, waited } => {
                assert!(timed_out);
                assert!(waited >= Duration::from_millis(25) && began.elapsed() < Duration::from_secs(5));
            }
            Entered::Lead(_) => panic!("the name was under way"),
        }
    }

    /// A leader that panics lets its name go and wakes those waiting.
    #[test]
    fn a_leader_that_panics_lets_go() {
        let flights = Flights::new();
        std::thread::scope(|s| {
            let leader = s.spawn(|| {
                let _lead = match flights.enter("p", true, WAIT_MOST) {
                    Entered::Lead(lead) => lead,
                    Entered::Behind { .. } => panic!("the first leads"),
                };
                std::thread::sleep(Duration::from_millis(40));
                panic!("the driver's compiler fell over");
            });
            std::thread::sleep(Duration::from_millis(10));
            match flights.enter("p", true, WAIT_MOST) {
                Entered::Behind { timed_out, .. } => assert!(!timed_out),
                Entered::Lead(_) => {} // (the leader had not begun yet)
            }
            assert!(leader.join().is_err());
        });
        assert_eq!(flights.len(), 0);
    }

    /// Many threads, few names: at no moment do two lead one name; every
    /// creation is made (led, or behind and then made); nothing is left.
    #[test]
    fn never_two_leaders_of_a_name() {
        let flights = Flights::new();
        let leading: [AtomicUsize; 3] = [const { AtomicUsize::new(0) }; 3];
        let most = AtomicUsize::new(0);
        let made = AtomicUsize::new(0);
        std::thread::scope(|s| {
            for t in 0..12 {
                let (flights, leading, most, made) = (&flights, &leading, &most, &made);
                s.spawn(move || {
                    for i in 0..200 {
                        let n = (t + i) % 3;
                        let name = ["x", "y", "z"][n];
                        match flights.enter(name, true, WAIT_MOST) {
                            Entered::Lead(lead) => {
                                let now = leading[n].fetch_add(1, Relaxed) + 1;
                                most.fetch_max(now, Relaxed);
                                std::thread::yield_now();
                                leading[n].fetch_sub(1, Relaxed);
                                drop(lead);
                            }
                            Entered::Behind { timed_out, .. } => assert!(!timed_out),
                        }
                        made.fetch_add(1, Relaxed);
                    }
                });
            }
        });
        assert_eq!(most.load(Relaxed), 1);
        assert_eq!(made.load(Relaxed), 12 * 200);
        assert_eq!(flights.len(), 0);
    }
}
