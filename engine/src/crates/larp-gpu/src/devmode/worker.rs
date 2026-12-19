//! The `u6-dev` worker: commands (`command.txt`), the hot reload's checks and
//! pipeline creation, the reports and the F3 panel. One thread; it is the
//! only writer of `super::hot::REGISTRY` and of every file in the folder.

use super::hot::{self, ALTERNATIVE, Alt, Facts, ORIGINAL};
use super::report::{self, HotLine, esc};
use super::{Dev, write_atomic};
use larp_shader::emit::validator::Validator;
use std::collections::VecDeque;
use std::fmt::Write as _;
use std::io::Write as _;
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::Ordering::*;
use windows::core::Interface;

const TICK: std::time::Duration = std::time::Duration::from_millis(100);
const HISTORY_LIMIT: u64 = 8 << 20;
const COMMAND_LIMIT: u64 = 64 << 10;

/// A command line: `<seq> <verb> [arguments]`.
#[derive(Debug, PartialEq, Eq)]
pub(super) struct Command {
    pub(super) seq: u64,
    pub(super) verb: String,
    pub(super) args: String,
}

/// The complete lines of `text` with a sequence number above `last`, in order.
pub(super) fn commands(text: &str, last: u64) -> Vec<Command> {
    let complete = text.rfind('\n').map_or("", |at| &text[..at]);
    let mut out = Vec::new();
    let mut high = last;
    for line in complete.lines() {
        let line = line.trim();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let (seq, rest) = line.split_once(char::is_whitespace).unwrap_or((line, ""));
        let Ok(seq) = seq.parse::<u64>() else {
            continue;
        };
        if seq <= high {
            continue;
        }
        high = seq;
        let rest = rest.trim();
        let (verb, args) = rest.split_once(char::is_whitespace).unwrap_or((rest, ""));
        out.push(Command {
            seq,
            verb: verb.to_ascii_lowercase(),
            args: args.trim().to_owned(),
        });
    }
    out
}

/// A file named in a command: inside the folder, by a relative path or an
/// absolute one under it, with no `..`.
pub(super) fn inside(dir: &Path, arg: &str) -> Result<PathBuf, String> {
    let arg = arg.trim().trim_matches('"');
    if arg.is_empty() {
        return Err("no file named".into());
    }
    let path = Path::new(arg);
    if path.components().any(|c| matches!(c, Component::ParentDir)) {
        return Err("a path with .. is not accepted".into());
    }
    let joined = if path.is_absolute() {
        if !path.starts_with(dir) {
            return Err("an absolute path outside LARP_U6_DEV_DIR".into());
        }
        path.to_owned()
    } else {
        if path
            .components()
            .any(|c| matches!(c, Component::Prefix(_) | Component::RootDir))
        {
            return Err("a rooted path outside LARP_U6_DEV_DIR".into());
        }
        dir.join(path)
    };
    Ok(joined)
}

fn read_limited(path: &Path, max: u64) -> Result<Vec<u8>, String> {
    use std::io::Read;
    let mut data = Vec::new();
    std::fs::File::open(path)
        .and_then(|f| f.take(max + 1).read_to_end(&mut data))
        .map_err(|e| format!("{}: {e}", path.display()))?;
    if data.len() as u64 > max {
        return Err(format!("{} is larger than {max} bytes", path.display()));
    }
    Ok(data)
}

fn blake3_hex(bytes: &[u8]) -> String {
    blake3::hash(bytes).to_hex().to_string()
}

/// The alternative loaded last.
struct Loaded {
    file: String,
    /// Validated and signed by `dxil.dll`.
    bytes: Vec<u8>,
    facts: Facts,
    blake3: String,
    identical: bool,
    generation: u64,
}

/// The original exported for the target.
struct Original {
    blake3: String,
    facts: Facts,
    origin: &'static str,
}

struct Done {
    seq: u64,
    verb: String,
    ok: bool,
    message: String,
}

struct Worker<'a> {
    dev: &'a Dev,
    validator: Option<Validator>,
    validator_path: Option<String>,
    last_seq: u64,
    done: VecDeque<Done>,
    target: Option<String>,
    original: Option<Original>,
    loaded: Option<Loaded>,
    generation: u64,
    building: bool,
    error: String,
    marks: Vec<String>,
    report_seq: u64,
    history: VecDeque<(Option<f64>, Option<f64>)>,
    latest: Option<report::Window>,
    status_written: (String, std::time::Instant),
    overlay: (u8, std::time::Instant, bool),
}

pub(super) fn run(dev: &Dev) {
    let mut w = Worker {
        dev,
        validator: None,
        validator_path: None,
        last_seq: 0,
        done: VecDeque::new(),
        target: None,
        original: None,
        loaded: None,
        generation: 0,
        building: false,
        error: String::new(),
        marks: Vec::new(),
        report_seq: 0,
        history: VecDeque::new(),
        latest: None,
        status_written: (String::new(), std::time::Instant::now()),
        overlay: (0, std::time::Instant::now(), false),
    };
    let path = Validator::default_path();
    match Validator::load(path.as_deref()) {
        Ok(v) => {
            w.validator = Some(v);
            w.validator_path =
                Some(path.map_or_else(|| "dxil.dll".into(), |p| p.display().to_string()));
        }
        Err(e) => tracing::warn!(
            "developer mode: dxil.dll unavailable, every alternative is refused: {e}"
        ),
    }
    // Commands of an earlier session never run.
    let command = dev.dir.join("command.txt");
    if command.exists() {
        let _ = std::fs::rename(&command, dev.dir.join("command.prev.txt"));
    }
    let session = super::session_json(
        &dev.dir,
        &dev.token,
        dev.started_ms,
        true,
        "",
        w.validator_path.as_deref(),
    );
    if let Err(e) = write_atomic(&dev.dir.join("session.json"), &session) {
        tracing::warn!("developer mode: session.json not written: {e}");
    }
    loop {
        w.poll_commands();
        w.merge_pending();
        if let Some(window) = report::take() {
            w.write_report(window);
        }
        w.write_status(false);
        w.refresh_overlay();
        std::thread::sleep(TICK);
    }
}

impl Worker<'_> {
    fn poll_commands(&mut self) {
        let path = self.dev.dir.join("command.txt");
        let Ok(bytes) = read_limited(&path, COMMAND_LIMIT) else {
            return;
        };
        let text = String::from_utf8_lossy(&bytes);
        for c in commands(&text, self.last_seq) {
            self.last_seq = c.seq;
            let result = self.run_command(&c);
            let (ok, message) = match result {
                Ok(m) => (true, m),
                Err(m) => {
                    self.error = m.clone();
                    (false, m)
                }
            };
            tracing::info!(seq = c.seq, verb = %c.verb, ok, "developer mode: {message}");
            self.done.push_back(Done {
                seq: c.seq,
                verb: c.verb,
                ok,
                message,
            });
            while self.done.len() > 32 {
                self.done.pop_front();
            }
            self.write_status(true);
        }
    }

    fn run_command(&mut self, c: &Command) -> Result<String, String> {
        match c.verb.as_str() {
            "target" => {
                let hash = c.args.trim();
                let number = hot::hash_number(hash)
                    .ok_or("target wants the program's 16 lower-case hex digits")?;
                self.disarm();
                self.target = Some(hash.to_owned());
                hot::arm(Some(number));
                Ok(format!(
                    "armed {hash}: its pipelines are taken in at their next bind"
                ))
            }
            "load" => self.load(&c.args),
            "alt" => {
                if !super::ALT_READY.load(Acquire) {
                    return Err("no alternative ready (load one first)".into());
                }
                hot::request(ALTERNATIVE);
                Ok("alternative requested, bound from the next present".into())
            }
            "orig" => {
                hot::request(ORIGINAL);
                Ok("original requested, bound from the next present".into())
            }
            "toggle" => {
                if super::toggle_hot() {
                    Ok(format!("{} requested", mode_name(hot::requested())))
                } else {
                    Err("no alternative ready (load one first)".into())
                }
            }
            "unload" => {
                self.unload();
                Ok("original bound again, alternative released".into())
            }
            "mark" => {
                let text: String = c
                    .args
                    .chars()
                    .filter(|c| !c.is_control())
                    .take(64)
                    .collect();
                if text.is_empty() {
                    return Err("mark wants a text".into());
                }
                self.marks.push(text.clone());
                Ok(format!("mark {text} goes with the next report"))
            }
            "overlay" => {
                let v = match c.args.trim() {
                    "off" => 0,
                    "summary" => 1,
                    "detail" => 2,
                    _ => return Err("overlay off|summary|detail".into()),
                };
                super::OVERLAY.store(v, Release);
                Ok(format!("overlay {}", c.args.trim()))
            }
            "keys" => {
                let v = match c.args.trim() {
                    "on" => true,
                    "off" => false,
                    _ => return Err("keys on|off".into()),
                };
                super::KEYS.store(v, Release);
                Ok(format!("keys {}", c.args.trim()))
            }
            other => Err(format!("unknown command {other:?}")),
        }
    }

    fn disarm(&mut self) {
        super::ALT_READY.store(false, Release);
        hot::arm(None);
        self.target = None;
        self.original = None;
        self.loaded = None;
        self.error.clear();
    }

    fn unload(&mut self) {
        super::ALT_READY.store(false, Release);
        hot::release_to_original(crate::frame::current());
        // The lists that set an alternative hold it until they are reset.
        let mut registry = hot::REGISTRY.write().unwrap_or_else(|e| e.into_inner());
        for t in registry.iter_mut() {
            t.alt = None;
        }
        drop(registry);
        self.loaded = None;
    }

    /// Takes in the pipelines the bind path saw, exports the original at the
    /// first, and makes the loaded alternative for each new one.
    fn merge_pending(&mut self) {
        let fresh: Vec<hot::Target> =
            std::mem::take(&mut *hot::PENDING.lock().unwrap_or_else(|e| e.into_inner()));
        if fresh.is_empty() || self.target.is_none() {
            return;
        }
        let mut added = Vec::new();
        for mut t in fresh {
            let known = hot::REGISTRY
                .read()
                .unwrap_or_else(|e| e.into_inner())
                .iter()
                .any(|r| r.pso.as_raw() == t.pso.as_raw());
            if known {
                continue;
            }
            if self.original.is_none() {
                match self.export(&t) {
                    Ok(original) => self.original = Some(original),
                    Err(e) => {
                        self.error = format!("original not exported: {e}");
                        continue;
                    }
                }
            }
            if let Some(loaded) = &self.loaded {
                match make_alt(&t, loaded) {
                    Ok(alt) => t.alt = Some(alt),
                    Err(e) => {
                        self.error = format!("a newly bound pipeline keeps its original: {e}")
                    }
                }
            }
            added.push(t);
        }
        if !added.is_empty() {
            hot::REGISTRY
                .write()
                .unwrap_or_else(|e| e.into_inner())
                .extend(added);
            self.write_status(true);
        }
    }

    fn export(&self, t: &hot::Target) -> Result<Original, String> {
        let hash = self.target.as_deref().ok_or("no target")?;
        let translated = t.translated().ok_or("the pipeline has no translation")?;
        let bytes = t.original_bytes().ok_or("its bytes cannot be recovered")?;
        let facts = hot::facts(&bytes)?;
        let origin = if t.specialized.is_some() {
            "specialized translation"
        } else if translated.replaced {
            "shader replacement"
        } else {
            "translation"
        };
        let dir = self.dev.dir.join("hot").join(hash);
        std::fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
        let tmp = dir.join("original.dxil.tmp");
        std::fs::write(&tmp, &bytes).map_err(|e| e.to_string())?;
        std::fs::rename(&tmp, dir.join("original.dxil")).map_err(|e| e.to_string())?;
        let blake3 = blake3_hex(&bytes);
        let bindings: Vec<String> = facts
            .bindings
            .iter()
            .map(|b| {
                format!(
                    "{{ \"type\": {}, \"space\": {}, \"lower\": {}, \"upper\": {}, \"text\": {} }}",
                    b.kind,
                    b.space,
                    b.lower,
                    b.upper,
                    esc(&b.to_string())
                )
            })
            .collect();
        let json = format!(
            "{{\n  \"schema\": \"u6-dev/1\",\n  \"program\": {},\n  \"pipeline\": {},\n  \"origin\": \"{origin}\",\n  \"bytes\": {},\n  \
             \"blake3\": \"{blake3}\",\n  \"shader_model\": \"{}.{}\",\n  \"numthreads\": {},\n  \"wave\": [{}, {}],\n  \"bindings\": [{}]\n}}\n",
            esc(hash),
            esc(&t.name),
            bytes.len(),
            facts.model.0,
            facts.model.1,
            facts
                .threads
                .map_or("null".into(), |n| format!("[{}, {}, {}]", n[0], n[1], n[2])),
            facts.wave.0,
            facts.wave.1,
            bindings.join(", "),
        );
        write_atomic(&dir.join("original.json"), &json).map_err(|e| e.to_string())?;
        Ok(Original {
            blake3,
            facts,
            origin,
        })
    }

    fn load(&mut self, arg: &str) -> Result<String, String> {
        let target = self
            .target
            .clone()
            .ok_or("no target (send target <hash> first)")?;
        let count = hot::REGISTRY
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .len();
        if count == 0 {
            return Err(format!(
                "{target} has not been bound yet: play until it runs"
            ));
        }
        let path = inside(&self.dev.dir, arg)?;
        let root = self.dev.dir.canonicalize().map_err(|e| e.to_string())?;
        let real = path
            .canonicalize()
            .map_err(|e| format!("{}: {e}", path.display()))?;
        if !real.starts_with(&root) {
            return Err("the file resolves outside LARP_U6_DEV_DIR".into());
        }
        let raw = read_limited(&real, hot::MAX_BYTES)?;
        let facts = hot::facts(&raw)?;
        let validator = self
            .validator
            .as_mut()
            .ok_or("dxil.dll unavailable: no alternative is accepted unvalidated")?;
        let mut signed = raw.clone();
        validator
            .validate(&mut signed)
            .map_err(|e| format!("dxil.dll refused it: {e}"))?;
        if let Some(original) = &self.original {
            hot::compatible(&original.facts, &facts)?;
        }
        self.building = true;
        self.write_status(true);
        let generation = self.generation + 1;
        let identical = hot::REGISTRY
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .iter()
            .any(|t| {
                t.original_bytes()
                    .as_deref()
                    .is_some_and(|o| o == &raw[..] || o == &signed[..])
            });
        let loaded = Loaded {
            file: arg.trim().to_owned(),
            identical,
            blake3: blake3_hex(&signed),
            bytes: signed,
            facts,
            generation,
        };
        // Every pipeline taken in gets its alternative, or none does.
        let made: Result<Vec<(usize, Alt)>, String> = {
            let registry = hot::REGISTRY.read().unwrap_or_else(|e| e.into_inner());
            registry
                .iter()
                .map(|t| make_alt(t, &loaded).map(|alt| (t.pso.as_raw() as usize, alt)))
                .collect()
        };
        self.building = false;
        let made = made?;
        let mut registry = hot::REGISTRY.write().unwrap_or_else(|e| e.into_inner());
        for (raw, alt) in made {
            if let Some(t) = registry.iter_mut().find(|t| t.pso.as_raw() as usize == raw) {
                t.alt = Some(alt);
            }
        }
        drop(registry);
        self.generation = generation;
        self.error.clear();
        self.loaded = Some(loaded);
        super::ALT_READY.store(true, Release);
        Ok(format!(
            "generation {generation} made for {count} pipeline(s){}; {}",
            if identical {
                ", bit-identical to the original (A/A control)"
            } else {
                ""
            },
            if hot::requested() == ALTERNATIVE {
                "bound now"
            } else {
                "not bound until alt/F4"
            }
        ))
    }

    fn state(&self, registry: &[hot::Target]) -> &'static str {
        if self.building {
            "building"
        } else if self.target.is_none() {
            "idle"
        } else if registry.is_empty() {
            "armed"
        } else if self.loaded.is_none() {
            "bound"
        } else if hot::effective() == ALTERNATIVE {
            "active"
        } else {
            "ready"
        }
    }

    fn status_json(&self) -> String {
        let registry = hot::REGISTRY.read().unwrap_or_else(|e| e.into_inner());
        let mut s = String::with_capacity(4096);
        let loaded = self.loaded.as_ref();
        let _ = write!(
            s,
            "{{\n  \"schema\": \"u6-dev/1\",\n  \"token\": {},\n  \"last_seq\": {},\n  \"state\": \"{}\",\n  \"target\": {},\n  \
             \"requested\": \"{}\",\n  \"effective\": \"{}\",\n  \"effective_since_frame\": {},\n  \"frame\": {},\n  \"generation\": {},\n  \
             \"alt_file\": {},\n  \"alt_blake3\": {},\n  \"identical_to_original\": {},\n  \"original_blake3\": {},\n  \"original_origin\": {},\n  \
             \"validator\": {},\n  \"busy_binds\": {},\n  \"f4_ignored\": {},\n  \"overlay\": \"{}\",\n  \"keys\": {},\n  \"targets\": [",
            esc(&self.dev.token),
            self.last_seq,
            self.state(&registry),
            self.target.as_deref().map_or("null".into(), esc),
            mode_name(hot::requested()),
            mode_name(hot::effective()),
            hot::since(),
            crate::frame::current(),
            loaded.map_or(0, |l| l.generation),
            loaded.map_or("null".into(), |l| esc(&l.file)),
            loaded.map_or("null".into(), |l| esc(&l.blake3)),
            loaded.is_some_and(|l| l.identical),
            self.original
                .as_ref()
                .map_or("null".into(), |o| esc(&o.blake3)),
            self.original
                .as_ref()
                .map_or("null".into(), |o| esc(o.origin)),
            self.validator_path.as_deref().map_or("null".into(), esc),
            hot::BUSY.load(Relaxed),
            super::F4_IGNORED.load(Relaxed),
            ["off", "summary", "detail"][usize::from(super::OVERLAY.load(Relaxed).min(2))],
            super::KEYS.load(Relaxed),
        );
        for (i, t) in registry.iter().enumerate() {
            let _ = write!(
                s,
                "{}\n    {{ \"pipeline\": {}, \"original_binds\": {}, \"alt_binds\": {}, \"last_bind_frame\": {}, \"alt_pso\": {}, \"alt_generation\": {} }}",
                if i == 0 { "" } else { "," },
                esc(&t.name),
                t.counters.original.load(Relaxed),
                t.counters.alternative.load(Relaxed),
                t.counters.last_frame.load(Relaxed),
                t.alt.is_some(),
                t.alt.as_ref().map_or(0, |a| a.generation),
            );
        }
        drop(registry);
        s.push_str("\n  ],\n  \"refused\": [");
        for (i, (r, name)) in hot::REFUSED.iter().zip(hot::REFUSAL_NAMES).enumerate() {
            let _ = write!(
                s,
                "{}\n    {{ \"reason\": {}, \"count\": {} }}",
                if i == 0 { "" } else { "," },
                esc(name),
                r.load(Relaxed)
            );
        }
        let _ = write!(
            s,
            "\n  ],\n  \"error\": {},\n  \"commands\": [",
            esc(&self.error)
        );
        for (i, d) in self.done.iter().enumerate() {
            let _ = write!(
                s,
                "{}\n    {{ \"seq\": {}, \"verb\": {}, \"ok\": {}, \"message\": {} }}",
                if i == 0 { "" } else { "," },
                d.seq,
                esc(&d.verb),
                d.ok,
                esc(&d.message)
            );
        }
        s.push_str("\n  ]\n}\n");
        s
    }

    /// Writes the status when it changed apart from its counters, or a second passed.
    fn write_status(&mut self, now: bool) {
        let text = self.status_json();
        let key: String = text
            .lines()
            .filter(|l| {
                !l.contains("binds\"") && !l.contains("\"frame\"") && !l.contains("last_bind")
            })
            .collect();
        if !now && key == self.status_written.0 && self.status_written.1.elapsed().as_secs() < 1 {
            return;
        }
        if write_atomic(&self.dev.dir.join("hot").join("status.json"), &text).is_ok() {
            self.status_written = (key, std::time::Instant::now());
        }
    }

    fn hot_line(&self) -> (String, &'static str) {
        let registry = hot::REGISTRY.read().unwrap_or_else(|e| e.into_inner());
        (
            self.state(&registry).to_owned(),
            mode_name(hot::effective()),
        )
    }

    fn write_report(&mut self, window: report::Window) {
        self.report_seq += 1;
        let (state, effective) = self.hot_line();
        let generation = self.loaded.as_ref().map_or(0, |l| l.generation);
        let hot = HotLine {
            state: &state,
            target: self.target.as_deref(),
            effective,
            generation,
        };
        let marks = std::mem::take(&mut self.marks);
        let json = window.json(self.report_seq, &marks, &hot);
        if let Err(e) = write_atomic(&self.dev.dir.join("report.json"), &json) {
            tracing::warn!("developer mode: report.json not written: {e}");
        }
        let line = window.history_line(self.report_seq, &marks, &hot);
        let history = self.dev.dir.join("history.jsonl");
        if std::fs::metadata(&history).is_ok_and(|m| m.len() > HISTORY_LIMIT) {
            let _ = std::fs::rename(&history, self.dev.dir.join("history.1.jsonl"));
        }
        if let Ok(mut f) = std::fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(&history)
        {
            let _ = f.write_all(line.as_bytes());
        }
        self.history
            .push_back((window.queues[0].map(|q| q.0), window.queues[1].map(|q| q.0)));
        while self.history.len() > 40 {
            self.history.pop_front();
        }
        self.latest = Some(window);
        self.overlay.2 = true;
        self.write_status(true);
    }

    fn refresh_overlay(&mut self) {
        let size = super::OVERLAY.load(Acquire);
        if size == 0 {
            if self.overlay.0 != 0 {
                crate::overlay::hide_dev();
                self.overlay.0 = 0;
            }
            return;
        }
        if size == self.overlay.0 && !self.overlay.2 && self.overlay.1.elapsed().as_millis() < 500 {
            return;
        }
        let registry = hot::REGISTRY.read().unwrap_or_else(|e| e.into_inner());
        let hot = super::panel::Hot {
            state: self.state(&registry),
            target: self.target.clone(),
            requested: mode_name(hot::requested()),
            effective: mode_name(hot::effective()),
            generation: self.loaded.as_ref().map_or(0, |l| l.generation),
            pipelines: registry.len(),
            alt_binds: registry
                .iter()
                .map(|t| t.counters.alternative.load(Relaxed))
                .sum(),
            original_binds: registry
                .iter()
                .map(|t| t.counters.original.load(Relaxed))
                .sum(),
            error: self.error.clone(),
            last: self
                .done
                .back()
                .map(|d| format!("#{} {}: {}", d.seq, d.verb, d.message)),
        };
        drop(registry);
        let panel = super::panel::build(size == 2, self.latest.as_ref(), &self.history, &hot);
        crate::overlay::show_dev(panel);
        self.overlay = (size, std::time::Instant::now(), false);
    }
}

fn mode_name(mode: u8) -> &'static str {
    if mode == ALTERNATIVE { "alt" } else { "orig" }
}

/// `loaded`'s pipeline for `t`: its original checked first, the same root signature.
fn make_alt(t: &hot::Target, loaded: &Loaded) -> Result<Alt, String> {
    let original = t
        .original_bytes()
        .ok_or("the original's bytes cannot be recovered")?;
    hot::compatible(&hot::facts(&original)?, &loaded.facts)
        .map_err(|e| format!("{}: {e}", t.name))?;
    let pso = hot::create(&t.root, &loaded.bytes).map_err(|e| format!("{}: {e}", t.name))?;
    if pso.as_raw() == t.pso.as_raw() {
        return Err(format!(
            "{}: the driver returned the original pipeline",
            t.name
        ));
    }
    let program = crate::cardzones::program(t.shader.stage, &t.shader.hash);
    let card_name: &'static str =
        Box::leak(format!("{program}{}{}]", report::ALT_TAG, loaded.generation).into_boxed_str());
    Ok(Alt {
        pso,
        generation: loaded.generation,
        card_name,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_new_complete_lines_run_in_order() {
        let text =
            "1 target 3f12a9c0d4e5b6a7\n2 load alt\\a.dxil\n# note\n2 alt\n3 MARK  A1 orig\n4 orig";
        let c = commands(text, 0);
        assert_eq!(
            c.len(),
            3,
            "the repeated 2 and the unterminated 4 do not run"
        );
        assert_eq!(
            c[0],
            Command {
                seq: 1,
                verb: "target".into(),
                args: "3f12a9c0d4e5b6a7".into()
            }
        );
        assert_eq!(c[1].args, "alt\\a.dxil");
        assert_eq!(
            (c[2].verb.as_str(), c[2].args.as_str()),
            ("mark", "A1 orig")
        );
        assert!(commands(text, 3).is_empty());
        assert_eq!(commands("5 alt\r\n", 3)[0].verb, "alt");
        assert!(commands("x alt\n", 0).is_empty());
    }

    #[test]
    fn files_must_lie_inside_the_folder() {
        let dir = Path::new("E:\\dev\\u6");
        assert_eq!(inside(dir, "alt\\a.dxil").unwrap(), dir.join("alt\\a.dxil"));
        assert_eq!(
            inside(dir, "E:\\dev\\u6\\a.dxil").unwrap(),
            dir.join("a.dxil")
        );
        assert!(inside(dir, "..\\a.dxil").is_err());
        assert!(inside(dir, "alt\\..\\..\\a.dxil").is_err());
        assert!(inside(dir, "E:\\other\\a.dxil").is_err());
        assert!(inside(dir, "\\a.dxil").is_err());
        assert!(inside(dir, "").is_err());
    }
}
