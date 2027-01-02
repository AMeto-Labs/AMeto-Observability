//! Which version each file of a data directory is of, read from its first bytes.

use std::collections::BTreeMap;
use std::io::Read;
use std::path::Path;

use anyhow::Result;

use crate::archive;

/// The formats the C# server writes: the magic number a file begins with, and where its version stands.
const FORMATS: [(u32, &str, usize, usize); 11] = [
    (0x5244_4C47, "log segment (.seg)", 4, 2),
    (0x5244_5741, "log WAL", 4, 2),
    (0x5244_4D54, "metric segment (.mts)", 4, 2),
    (0x5244_4D57, "metric WAL", 4, 2),
    (0x5244_5443, "trace segment (.trc)", 4, 2),
    (0x5244_5357, "span WAL (spans.wal)", 4, 2),
    (0x474F_4C53, "span log", 4, 2),
    (0x4B52_4D53, "span mark", 4, 2),
    (0x4A54_4D41, "template journal", 4, 2),
    (0x4750_4D41, "page group", 4, 2),
    (0x5849_5041, "page index", 4, 2),
];

/// The kind and the version of a file by its first bytes; nothing for a file of another program.
pub fn kind_of(head: &[u8]) -> Option<(&'static str, u32)> {
    let magic = u32::from_le_bytes(head.get(..4)?.try_into().ok()?);
    let (_, name, at, size) = FORMATS.iter().find(|(m, ..)| *m == magic || m.swap_bytes() == magic)?;
    let bytes = head.get(*at..at + size)?;
    Some((name, bytes.iter().rev().fold(0, |n, &b| n << 8 | u32::from(b))))
}

/// Kind and version of files, with how many there are of them and their size.
pub type Versions = BTreeMap<(String, String), (usize, u64)>;

/// Every version found under `root`, in a packed directory (`data.zip`) of it as well.
pub fn versions(root: &Path) -> Result<Versions> {
    let mut all = Versions::new();
    walk(root, &mut all)?;
    Ok(all)
}

fn walk(directory: &Path, all: &mut Versions) -> Result<()> {
    for entry in std::fs::read_dir(directory)? {
        let entry = entry?;
        let name = entry.file_name().to_string_lossy().into_owned();
        if entry.file_type()?.is_dir() {
            walk(&entry.path(), all)?;
        } else if name == "data.zip" {
            archive::each(&entry.path(), |path, size, file| {
                add(all, path.rsplit('/').next().unwrap_or(path), size, &head(file)?);
                Ok(())
            })?;
        } else {
            let head = head(&mut std::fs::File::open(entry.path())?)?;
            add(all, &name, entry.metadata()?.len(), &head);
        }
    }
    Ok(())
}

fn head(file: &mut dyn Read) -> Result<Vec<u8>> {
    let mut head = Vec::new();
    file.take(64).read_to_end(&mut head)?;
    Ok(head)
}

fn add(all: &mut Versions, name: &str, size: u64, head: &[u8]) {
    let key = match kind_of(head) {
        Some((kind, version)) => (kind.to_string(), version.to_string()),
        None if head.starts_with(b"SQLite format 3") => (format!("SQLite ({name})"), "3".into()),
        None => (format!("other ({})", name.rsplit_once('.').map_or(name, |(_, e)| e)), "-".into()),
    };
    let found = all.entry(key).or_insert((0, 0));
    found.0 += 1;
    found.1 += size;
}
