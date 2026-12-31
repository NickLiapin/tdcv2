//! A run's temporary files: where they go, and that they go away again.
//!
//! A hunt for repeated records writes its piles on disk. They used to go beside the config, so in a
//! folder that cannot be written to this port went on with another engine and gave other rows, and a
//! run that was stopped left them there.
#![cfg(unix)]

use std::os::unix::fs::PermissionsExt as _;
use std::os::unix::process::ExitStatusExt as _;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

const PAIRS: &str = r#"<tdc><env count="1000000" seed="b" local="en" mode="disk"><uniq>
  <sequence name="A"><gen type="number" value="1..60000"/></sequence>
  <sequence name="B"><gen type="number" value="1..60000"/></sequence>
</uniq></env><block><line><data>${{A}},${{B}}</data></line></block></tdc>"#;

/// A folder with an empty `temp`, and the config in a folder that cannot be written to.
fn folder(name: &str) -> PathBuf {
    let root = std::env::temp_dir().join(format!("tdc-scratch-{}-{name}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(root.join("temp")).unwrap();
    std::fs::create_dir_all(root.join("configs")).unwrap();
    std::fs::write(root.join("configs/pairs.tdc"), PAIRS).unwrap();
    writable(&root, 0o555);
    root
}

fn writable(root: &Path, mode: u32) {
    let mode = std::fs::Permissions::from_mode(mode);
    std::fs::set_permissions(root.join("configs"), mode).unwrap();
}

fn names(dir: &Path) -> Vec<String> {
    let mut names: Vec<String> = std::fs::read_dir(dir)
        .unwrap()
        .map(|entry| entry.unwrap().file_name().into_string().unwrap())
        .collect();
    names.sort();
    names
}

fn run(root: &Path, temp: &str) -> Command {
    let mut command = Command::new(env!("CARGO_BIN_EXE_tdcv2"));
    command
        .arg(root.join("configs/pairs.tdc"))
        .arg("-o")
        .arg(root.join("out.csv"))
        .env("TMPDIR", root.join(temp))
        .stderr(Stdio::piped());
    command
}

/// Not by Ctrl-C's signal: a test run started in the background has that one ignored, and so do its
/// children. The command line treats the two alike.
#[test]
fn a_stopped_run_leaves_nothing() {
    let root = folder("stop");
    let child = run(&root, "temp").spawn().unwrap();
    let end = Instant::now() + Duration::from_secs(60);
    while names(&root.join("temp")).is_empty() {
        assert!(Instant::now() < end, "waited a minute for the piles");
        std::thread::sleep(Duration::from_millis(5));
    }
    Command::new("kill")
        .arg(child.id().to_string())
        .status()
        .unwrap();
    let done = child.wait_with_output().unwrap();
    assert_eq!(done.status.signal(), Some(15));
    assert_eq!(String::from_utf8_lossy(&done.stderr), "");
    assert_eq!(names(&root.join("temp")), Vec::<String>::new());
    assert_eq!(names(&root.join("configs")), ["pairs.tdc"]);
    assert_eq!(names(&root), ["configs", "temp"]);
    writable(&root, 0o755);
    std::fs::remove_dir_all(&root).unwrap();
}

#[test]
fn a_temporary_folder_that_cannot_be_written_to_is_named() {
    let root = folder("absent");
    let done = run(&root, "absent").output().unwrap();
    assert_eq!(done.status.code(), Some(1));
    assert_eq!(
        String::from_utf8_lossy(&done.stderr),
        format!(
            "tdcv2: cannot write temporary files to \"{}\" — set TMPDIR to a folder that can be \
             written to\n",
            root.join("absent").display()
        )
    );
    assert_eq!(names(&root), ["configs", "temp"]);
    writable(&root, 0o755);
    std::fs::remove_dir_all(&root).unwrap();
}
