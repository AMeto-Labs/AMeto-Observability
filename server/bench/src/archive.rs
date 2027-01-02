//! A data directory as one file. A write-ahead log is a file of 64 MB with a few kilobytes in it: packed, it costs nothing.

use std::fs::File;
use std::io::{BufReader, BufWriter, copy};
use std::path::{Path, PathBuf};

use anyhow::{Context, Result};
use zip::write::SimpleFileOptions;
use zip::{CompressionMethod, ZipArchive, ZipWriter};

/// Packs everything under `from`, in the order of the names and with no times, so the same files give the same archive.
pub fn pack(from: &Path, to: &Path) -> Result<()> {
    let mut files = Vec::new();
    collect(from, &mut files)?;
    files.sort();
    let mut zip = ZipWriter::new(BufWriter::new(File::create(to).with_context(|| to.display().to_string())?));
    let options = SimpleFileOptions::default().compression_method(CompressionMethod::Deflated).compression_level(Some(9));
    for file in files {
        let name = file.strip_prefix(from)?.to_string_lossy().replace('\\', "/");
        zip.start_file(name, options)?;
        copy(&mut BufReader::new(File::open(&file)?), &mut zip)?;
    }
    zip.finish()?;
    Ok(())
}

pub fn unpack(from: &Path, to: &Path) -> Result<()> {
    let file = File::open(from).with_context(|| from.display().to_string())?;
    ZipArchive::new(BufReader::new(file))?.extract(to).with_context(|| from.display().to_string())
}

fn collect(directory: &Path, files: &mut Vec<PathBuf>) -> Result<()> {
    for entry in std::fs::read_dir(directory)? {
        let entry = entry?;
        if entry.file_type()?.is_dir() {
            collect(&entry.path(), files)?;
        } else {
            files.push(entry.path());
        }
    }
    Ok(())
}
