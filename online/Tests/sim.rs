//! Independent IPC client. It contains no title assets, loader or GPU code.
#[path = "../../apps/larp/src/online.rs"]
mod online;
use online::{Bridge, Pose, World};
use std::{cell::Cell, io, time::Duration};

#[derive(Default)]
struct Sim {
    origin: Cell<Option<Pose>>,
    x: Cell<f32>,
    direction: f32,
    seen: bool,
}

impl World for Sim {
    fn begin(&mut self, id: u32, spawn: Pose) -> io::Result<()> {
        assert_eq!(spawn.xyz, [10.0, 12.0, 3.0]);
        self.origin.set(Some(spawn));
        self.direction = if id == 1 { 1.0 } else { -1.0 };
        println!("begin {id}");
        Ok(())
    }
    fn local(&self) -> io::Result<Pose> {
        let mut p = self.origin.get().unwrap();
        self.x.set(self.x.get() + self.direction * 0.25);
        p.xyz[0] += self.x.get();
        p.seated = self.direction > 0.0;
        Ok(p)
    }
    fn spawn(&mut self, id: u32, _: Pose) -> io::Result<()> {
        println!("spawn {id}");
        Ok(())
    }
    fn update(&mut self, id: u32, p: Pose) -> io::Result<()> {
        if !self.seen
            && (p.xyz[0] - 10.0) * self.direction < -0.25
            && ((p.xyz[0] - 10.0) * 4.0).fract().abs() > 0.01
        {
            assert_eq!(p.seated, self.direction < 0.0);
            self.seen = true;
            println!("interpolated {id}");
        }
        Ok(())
    }
    fn remove(&mut self, id: u32) {
        println!("remove {id}");
    }
    fn end(&mut self) {
        println!("end");
    }
}
fn main() -> io::Result<()> {
    assert!(online::check_start().is_err());
    let mut bridge = Bridge::connect(std::env::var("U6_RP_PIPE").unwrap(), Sim::default())?;
    while bridge.tick().is_ok() {
        std::thread::sleep(Duration::from_millis(8));
    }
    Ok(())
}
