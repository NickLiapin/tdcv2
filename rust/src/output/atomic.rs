//! Writing a run's output so a failed run leaves the destination as it found it.
//!
//! The output is written to `<path>.partial` beside the destination and renamed over it only once
//! the run has finished; a run that fails drops the pending file, which removes the partial one and
//! never touches the destination, and one that is stopped leaves no more. Two runs that write one
//! destination at once have a partial file each — the second takes `<path>.2.partial` — so neither
//! can put its rows into the other's. The rename is within one directory, so within one filesystem,
//! and therefore atomic: a reader sees the old file or the new one, never half of either.
//!
//! Measured before this module, on all five implementations: a run that failed with `-o out.csv`
//! destroyed an existing `out.csv` — four truncated it to nothing, and this one deleted it.
//!
//! A symbolic link is resolved first and its TARGET written, so the link stays a link. A
//! destination that exists and is not a regular file (`-o /dev/stdout`, a named pipe) cannot be
//! replaced by a rename, so it is written directly — and so is one whose directory refuses a file
//! beside it (`/dev/stdout` redirected to a file resolves to `/dev/fd/1`).

use std::fs::File;
use std::path::{Path, PathBuf};

use crate::scratch;

/// The partial file beside a destination: the `n`th, when earlier ones belong to other runs.
pub fn partial_path(path: &Path, n: usize) -> PathBuf {
    let mut name = path.file_name().unwrap_or_default().to_os_string();
    if n > 1 {
        name.push(format!(".{n}"));
    }
    name.push(".partial");
    path.with_file_name(name)
}

/// A partial file of this run's own, or `None` when none can be made beside `target`.
fn open_partial(target: &Path) -> Option<(File, PathBuf)> {
    for n in 1.. {
        let temp = partial_path(target, n);
        // Made here or not at all: a file already there is another run's.
        match scratch::hold(|| File::create_new(&temp).map(|file| (temp.clone(), file))) {
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => {}
            Err(_) => return None,
            Ok((temp, file)) => return Some((file, temp)),
        }
    }
    None
}

/// A file written again stays as closed, or as open, as it was. Windows keeps none here.
fn keep_permissions(target: &Path, partial: &File) {
    if cfg!(unix) {
        if let Ok(there) = std::fs::metadata(target) {
            // A filesystem without permissions has none to keep.
            let _ = partial.set_permissions(there.permissions());
        }
    }
}

/// A destination being written. Commit it and it replaces the destination; drop it and the
/// destination is exactly as it was.
pub struct Pending {
    temp: Option<PathBuf>,
    target: PathBuf,
}

impl Pending {
    /// Open `path` for a run's output: the file to write to, and what to commit afterwards.
    pub fn create(path: &Path) -> std::io::Result<(File, Pending)> {
        // What a link leads to is asked before its name is: on Linux /dev/stdout leads to a pipe,
        // and the name behind it, /proc/self/fd/pipe:[22826], is no file.
        let (target, replaceable) = match std::fs::metadata(path) {
            Ok(there) if there.is_file() => (std::fs::canonicalize(path)?, true),
            Ok(_) => (path.to_path_buf(), false),
            // Nothing there yet: a new file, which a rename can always make.
            Err(_) => (path.to_path_buf(), true),
        };
        if replaceable {
            if let Some((file, temp)) = open_partial(&target) {
                keep_permissions(&target, &file);
                return Ok((
                    file,
                    Pending {
                        temp: Some(temp),
                        target,
                    },
                ));
            }
        }
        // Written in place, by the name it was given — exactly as before this module.
        let file = File::create(path)?;
        Ok((file, Pending { temp: None, target }))
    }

    /// The finished output takes the destination's place.
    pub fn commit(mut self) -> std::io::Result<()> {
        match self.temp.take() {
            Some(temp) => {
                // First, or the name would be free for another run while this one still meant to
                // remove it.
                scratch::release_and(&temp, || {
                    std::fs::rename(&temp, &self.target).inspect_err(|_| {
                        let _ = std::fs::remove_file(&temp);
                    })
                })
            }
            None => Ok(()),
        }
    }
}

impl Drop for Pending {
    fn drop(&mut self) {
        if let Some(temp) = self.temp.take() {
            let _ = std::fs::remove_file(&temp);
            scratch::release(&temp);
        }
    }
}
