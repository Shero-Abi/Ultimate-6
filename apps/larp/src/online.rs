//! U6B1. Only a verified title adapter may implement World in the game.
//! Pipe I/O runs on a worker; entity ownership stays on the script thread.
use std::collections::BTreeMap;
use std::fs::OpenOptions;
use std::io::{self, Read, Write};
use std::sync::mpsc::{self, Receiver, SyncSender, TryRecvError};
use std::time::{Duration, Instant};

pub fn check_start() -> io::Result<()> {
    if std::env::var_os("U6_RP_PIPE").is_some() {
        return Err(io::Error::other(
            "RP unavailable: no verified title entity adapter",
        ));
    }
    Ok(())
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Pose {
    pub xyz: [f32; 3],
    pub yaw: f32,
    pub seated: bool,
}

impl Pose {
    fn checked(self) -> io::Result<Self> {
        if self.xyz[0].abs() <= 50000.0
            && self.xyz[1].abs() <= 50000.0
            && self.xyz[2].abs() <= 5000.0
            && self.yaw.abs() <= std::f32::consts::TAU
        {
            Ok(self)
        } else {
            Err(io::Error::other("invalid pose"))
        }
    }

    fn interpolate(self, to: Self, t: f32) -> Self {
        let delta = to.yaw - self.yaw;
        let angle = self.yaw + delta.sin().atan2(delta.cos()) * t;
        Self {
            xyz: std::array::from_fn(|i| self.xyz[i] + t * (to.xyz[i] - self.xyz[i])),
            yaw: angle.sin().atan2(angle.cos()),
            seated: to.seated,
        }
    }

    fn read(input: &mut impl Read) -> io::Result<Self> {
        let mut data = [0; 17];
        input.read_exact(&mut data)?;
        let value = |i: usize| f32::from_le_bytes(data[i..i + 4].try_into().unwrap());
        if data[16] > 1 {
            return Err(io::Error::other("invalid seat"));
        }
        Self {
            xyz: [value(0), value(4), value(8)],
            yaw: value(12),
            seated: data[16] == 1,
        }
        .checked()
    }

    fn write(self, output: &mut impl Write) -> io::Result<()> {
        self.checked()?;
        let mut data = [0; 17];
        for (i, v) in self.xyz.into_iter().chain([self.yaw]).enumerate() {
            data[i * 4..i * 4 + 4].copy_from_slice(&v.to_le_bytes());
        }
        data[16] = self.seated.into();
        output.write_all(&data)
    }
}

/// Called solely on a title-authorized script tick. IDs are server IDs,
/// never handles supplied over the wire. Remove only entities we created.
pub trait World {
    fn begin(&mut self, id: u32, spawn: Pose) -> io::Result<()>;
    fn local(&self) -> io::Result<Pose>;
    fn spawn(&mut self, id: u32, at: Pose) -> io::Result<()>;
    fn update(&mut self, id: u32, at: Pose) -> io::Result<()>;
    fn remove(&mut self, id: u32);
    fn end(&mut self);
}

type Snapshot = BTreeMap<u32, Pose>;
enum Event {
    Begin(u32, Pose),
    Players(Snapshot),
}

fn number(input: &mut impl Read) -> io::Result<u32> {
    let mut bytes = [0; 4];
    input.read_exact(&mut bytes)?;
    Ok(u32::from_le_bytes(bytes))
}

fn exchange(
    name: String,
    events: SyncSender<io::Result<Event>>,
    samples: Receiver<Pose>,
) -> io::Result<()> {
    let mut pipe = OpenOptions::new()
        .read(true)
        .write(true)
        .open(format!(r"\\.\pipe\{name}"))?;
    pipe.write_all(b"U6B1")?;
    let me = number(&mut pipe)?;
    if me == 0 {
        return Err(io::Error::other("invalid id"));
    }
    let closed = || io::Error::other("session closed");
    events
        .send(Ok(Event::Begin(me, Pose::read(&mut pipe)?)))
        .map_err(|_| closed())?;
    loop {
        let count = number(&mut pipe)?;
        if count > 31 {
            return Err(io::Error::other("too many replicas"));
        }
        let mut peers = Snapshot::new();
        for _ in 0..count {
            let id = number(&mut pipe)?;
            if id == 0 || id == me || peers.insert(id, Pose::read(&mut pipe)?).is_some() {
                return Err(io::Error::other("invalid replica"));
            }
        }
        events
            .send(Ok(Event::Players(peers)))
            .map_err(|_| closed())?;
        samples
            .recv_timeout(Duration::from_secs(3))
            .map_err(|_| closed())?
            .write(&mut pipe)?;
    }
}

struct Motion {
    from: Pose,
    to: Pose,
    start: Instant,
}
impl Motion {
    fn at(&self, now: Instant) -> Pose {
        self.from.interpolate(
            self.to,
            (now.duration_since(self.start).as_secs_f32() / 0.05).min(1.0),
        )
    }
}

pub struct Bridge<W: World> {
    world: W,
    events: Receiver<io::Result<Event>>,
    samples: SyncSender<Pose>,
    remote: BTreeMap<u32, Motion>,
    started: bool,
    last: Instant,
}

impl<W: World> Bridge<W> {
    pub fn connect(name: String, world: W) -> io::Result<Self> {
        if name.len() != 38
            || !name.starts_with("u6-rp-")
            || !name[6..].bytes().all(|b| b.is_ascii_hexdigit())
        {
            return Err(io::Error::other("invalid session pipe"));
        }
        let (tx, events) = mpsc::sync_channel(2);
        let (samples, rx) = mpsc::sync_channel(1);
        std::thread::Builder::new()
            .name("u6-rp".into())
            .spawn(move || {
                if let Err(e) = exchange(name, tx.clone(), rx) {
                    let _ = tx.try_send(Err(e));
                }
            })?;
        Ok(Self {
            world,
            events,
            samples,
            remote: BTreeMap::new(),
            started: false,
            last: Instant::now(),
        })
    }

    /// On error the caller must drop this session on the same thread.
    pub fn tick(&mut self) -> io::Result<()> {
        let now = Instant::now();
        if now.duration_since(self.last) > Duration::from_secs(5) {
            return Err(io::Error::other("RP timeout"));
        }
        loop {
            let event = match self.events.try_recv() {
                Ok(next) => next?,
                Err(TryRecvError::Empty) => break,
                Err(TryRecvError::Disconnected) => return Err(io::Error::other("RP disconnected")),
            };
            self.last = now;
            match event {
                Event::Begin(id, spawn) => {
                    self.started = true;
                    self.world.begin(id, spawn)?;
                }
                Event::Players(peers) => {
                    self.remote.retain(|id, _| {
                        if peers.contains_key(id) {
                            true
                        } else {
                            self.world.remove(*id);
                            false
                        }
                    });
                    for (id, to) in peers {
                        let from = if let Some(motion) = self.remote.get(&id) {
                            motion.at(now)
                        } else {
                            self.world.spawn(id, to)?;
                            to
                        };
                        self.remote.insert(
                            id,
                            Motion {
                                from,
                                to,
                                start: now,
                            },
                        );
                    }
                    self.samples
                        .try_send(self.world.local()?)
                        .map_err(|_| io::Error::other("RP backpressure"))?;
                }
            }
        }
        for (&id, motion) in &self.remote {
            self.world.update(id, motion.at(now))?;
        }
        Ok(())
    }
}

impl<W: World> Drop for Bridge<W> {
    fn drop(&mut self) {
        for &id in self.remote.keys() {
            self.world.remove(id);
        }
        if self.started {
            self.world.end();
        }
    }
}
