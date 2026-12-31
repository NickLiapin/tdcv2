//! The files a run makes for itself, and their removal however the run ends.
//!
//! A hunt for repeated records over a large run keeps its piles on disk, and `-o` is written beside
//! its destination first. Both are gone when the run finishes or fails: whatever holds them removes
//! them when it is dropped. A run stopped from outside, by Ctrl-C or a `kill`, drops nothing, so
//! everything of the kind is written down here, and the command line ([`clean_up_when_stopped`])
//! removes it first and stops then.
//!
//! The folders go where the system keeps temporary files and never beside the config: a config may
//! sit in a folder that cannot be written to, and the rows must not depend on that.

use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, MutexGuard, PoisonError};

use crate::engine::{invalid, EngineResult};

static HELD: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

/// Waits for ever once the run is being stopped: the rest of it is not to meet files that are gone.
fn held() -> MutexGuard<'static, Vec<PathBuf>> {
    HELD.lock().unwrap_or_else(PoisonError::into_inner)
}

/// What `make` makes goes with the run if it is stopped before [`release`].
///
/// A stop waits for the end of `make`: one that came after a file was made and before it was
/// written down here left the file.
pub fn hold<T, E>(make: impl FnOnce() -> Result<(PathBuf, T), E>) -> Result<(PathBuf, T), E> {
    let mut held = held();
    let made = make()?;
    held.push(made.0.clone());
    Ok(made)
}

/// `path` is gone, or is the run's output now: nothing is to be removed.
pub fn release(path: &Path) {
    release_and(path, || ());
}

/// [`release`], and what goes with it: a stop waits for the end of `then`.
pub fn release_and<T>(path: &Path, then: impl FnOnce() -> T) -> T {
    let mut held = held();
    held.retain(|other| other != path);
    then()
}

/// A folder of the run's own among the system's temporary files, removed when dropped.
#[derive(Debug)]
pub struct ScratchDir {
    path: PathBuf,
}

impl ScratchDir {
    pub fn new(label: &str) -> EngineResult<ScratchDir> {
        let root = std::env::temp_dir();
        match hold(|| make(&root, label).map(|path| (path, ()))) {
            Ok((path, ())) => Ok(ScratchDir { path }),
            Err(_) => invalid(&format!(
                "cannot write temporary files to \"{}\" — set {} to a folder that can be written to",
                // As it was given, without the slash macOS ends it with.
                root.components().collect::<PathBuf>().display(),
                if cfg!(windows) { "TEMP" } else { "TMPDIR" }
            )),
        }
    }

    pub fn path(&self) -> &Path {
        &self.path
    }
}

impl Drop for ScratchDir {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.path);
        release(&self.path);
    }
}

/// Named by the process and a count of the folders it made, since the crate has no random source
/// outside a seeded run; a name that is taken, by a process of another container say, is passed
/// over.
fn make(root: &Path, label: &str) -> std::io::Result<PathBuf> {
    static MADE: AtomicU64 = AtomicU64::new(0);
    #[cfg_attr(not(unix), allow(unused_mut))]
    let mut builder = std::fs::DirBuilder::new();
    #[cfg(unix)]
    {
        use std::os::unix::fs::DirBuilderExt as _;
        // The folder it is made in is everybody's, and the values are the owner's.
        builder.mode(0o700);
    }
    loop {
        let number = MADE.fetch_add(1, Ordering::Relaxed);
        let path = root.join(format!("{label}-{}-{number}", std::process::id()));
        match builder.create(&path) {
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => {}
            Err(e) => return Err(e),
            Ok(()) => return Ok(path),
        }
    }
}

/// From here on Ctrl-C, a `kill` and a closed terminal leave nothing of the run behind.
///
/// For the command line: what a signal does belongs to the program, never to a library in it.
pub fn clean_up_when_stopped() {
    stop::listen();
}

/// Removes everything held, and leaves whoever asks about it next waiting for the end.
#[cfg_attr(not(any(unix, windows)), allow(dead_code))]
fn remove_all() {
    let paths = held();
    for path in paths.iter() {
        // A file still being written into a folder can keep it from going at the first try.
        for _ in 0..20 {
            let gone = if path.is_dir() {
                std::fs::remove_dir_all(path)
            } else {
                std::fs::remove_file(path)
            };
            if gone.is_ok() || !path.exists() {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
    }
    std::mem::forget(paths);
}

#[cfg(unix)]
mod stop {
    use std::ffi::c_void;
    use std::io::Read as _;
    use std::os::fd::IntoRawFd as _;
    use std::os::unix::net::UnixStream;
    use std::sync::atomic::{AtomicI32, Ordering};

    const SIGHUP: i32 = 1;
    const SIGINT: i32 = 2;
    const SIGTERM: i32 = 15;
    const DEFAULT: usize = 0;
    const IGNORE: usize = 1;

    /// The end the handler writes to; the thread below waits at the other.
    static WAKE: AtomicI32 = AtomicI32::new(-1);

    extern "C" {
        fn signal(number: i32, handler: usize) -> usize;
        fn raise(number: i32) -> i32;
        fn write(fd: i32, bytes: *const c_void, count: usize) -> isize;
    }

    /// A handler may do next to nothing — no lock, no allocation — so it only passes the number on.
    extern "C" fn on_signal(number: i32) {
        let byte = number as u8;
        // SAFETY: `write` is one of the calls a handler may make, and the byte outlives it.
        unsafe {
            write(WAKE.load(Ordering::Relaxed), (&raw const byte).cast(), 1);
        }
    }

    pub fn listen() {
        let Ok((mut waiting, wake)) = UnixStream::pair() else {
            return;
        };
        WAKE.store(wake.into_raw_fd(), Ordering::Relaxed);
        std::thread::spawn(move || {
            let mut number = [0u8; 1];
            if waiting.read_exact(&mut number).is_err() {
                return;
            }
            super::remove_all();
            // Ended by the signal itself, which is what a shell or a supervisor looks at.
            // SAFETY: two plain calls of the C library, with numbers it defines.
            unsafe {
                signal(i32::from(number[0]), DEFAULT);
                raise(i32::from(number[0]));
            }
        });
        for number in [SIGHUP, SIGINT, SIGTERM] {
            // SAFETY: the handler is a function of the type `signal` takes, and it is always there.
            unsafe {
                // `nohup` and a shell's background jobs have a signal ignored, and it stays ignored.
                if signal(number, on_signal as extern "C" fn(i32) as usize) == IGNORE {
                    signal(number, IGNORE);
                }
            }
        }
    }
}

#[cfg(windows)]
mod stop {
    #[link(name = "kernel32")]
    extern "system" {
        fn SetConsoleCtrlHandler(handler: extern "system" fn(u32) -> i32, add: i32) -> i32;
    }

    /// Called on a thread of its own; `0` passes the event on, and the process ends as it would.
    extern "system" fn on_event(_kind: u32) -> i32 {
        super::remove_all();
        0
    }

    pub fn listen() {
        // SAFETY: the handler is a function of the type the call takes, and it is always there.
        unsafe {
            SetConsoleCtrlHandler(on_event, 1);
        }
    }
}

#[cfg(not(any(unix, windows)))]
mod stop {
    pub fn listen() {}
}
