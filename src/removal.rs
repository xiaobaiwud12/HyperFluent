use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use std::fs::{self, File};
use std::io::{Error, ErrorKind, Write};
use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
use std::path::{Path, PathBuf};
use windows_sys::Win32::Storage::FileSystem::{
    BY_HANDLE_FILE_INFORMATION, FILE_FLAG_BACKUP_SEMANTICS, GetFileInformationByHandle,
};

// Only a directory ID and the suffix of a sibling are persisted, never a list of
// files to delete. Rebuild that list from the signed package on every attempt.
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub struct Removal {
    suffix: u32,
    volume: u32,
    index: u64,
    pub account: bool,
    pub device: bool,
}

pub(crate) fn identity(path: &Path) -> Result<(u32, u64)> {
    ensure!(fs::symlink_metadata(path)?.is_dir(), "卸载目录已被替换");
    let directory = File::options()
        .access_mode(0x80)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
        .open(path)?;
    file_identity(&directory)
}

pub(crate) fn file_identity(file: &File) -> Result<(u32, u64)> {
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0 {
        return Err(Error::last_os_error().into());
    }
    Ok((
        info.dwVolumeSerialNumber,
        (u64::from(info.nFileIndexHigh) << 32) | u64::from(info.nFileIndexLow),
    ))
}

pub fn journal(root: &Path) -> PathBuf {
    root.with_file_name(format!(
        ".removing-{}",
        root.file_name().unwrap().to_string_lossy()
    ))
}

impl Removal {
    pub fn begin(root: &Path, account: bool, device: bool) -> Result<Self> {
        let (volume, index) = identity(root)?;
        let record = Self {
            suffix: std::process::id(),
            volume,
            index,
            account,
            device,
        };
        ensure!(!record.retained(root).try_exists()?, "保留目录已存在");
        let target = journal(root);
        let temp = target.with_extension(format!("{}.tmp", record.suffix));
        let mut file = File::create_new(&temp)?;
        let result = file
            .write_all(&serde_json::to_vec(&record)?)
            .and_then(|_| file.sync_all());
        drop(file);
        let linked = result.and_then(|_| fs::hard_link(&temp, &target));
        fs::remove_file(&temp)?;
        linked.context("无法建立卸载记录，请核实是否有另一个卸载进程")?;
        Ok(record)
    }

    pub fn retained(&self, root: &Path) -> PathBuf {
        root.with_file_name(format!(
            "{}-保留-{}",
            root.file_name().unwrap().to_string_lossy(),
            self.suffix
        ))
    }

    pub fn load(root: &Path) -> Result<Option<Self>> {
        let path = journal(root);
        let metadata = match fs::symlink_metadata(&path) {
            Err(e) if e.kind() == ErrorKind::NotFound => return Ok(None),
            other => other?,
        };
        ensure!(metadata.is_file() && metadata.len() <= 512, "卸载记录异常");
        let record: Self = serde_json::from_reader(File::open(path)?)?;
        let retained = record.retained(root);
        let current = if root.try_exists()? {
            ensure!(!retained.try_exists()?, "存在两处运行时目录，请核实");
            root
        } else {
            &retained
        };
        ensure!(
            identity(current)? == (record.volume, record.index),
            "卸载目录身份已变化"
        );
        Ok(Some(record))
    }
}

#[test]
fn resume_requires_the_same_directory() -> Result<()> {
    let parent = std::env::temp_dir().join(format!("hf-resume-{}", std::process::id()));
    fs::create_dir(&parent)?;
    let root = parent.join("6.0.2.47");
    fs::create_dir(&root)?;
    let record = Removal::begin(&root, true, false)?;
    assert!(Removal::load(&root)?.unwrap().account);
    assert!(Removal::begin(&root, true, false).is_err());
    let retained = record.retained(&root);
    fs::rename(&root, &retained)?;
    assert!(Removal::load(&root)?.is_some());
    fs::create_dir(&root)?;
    assert!(Removal::load(&root).is_err());
    fs::rename(&retained, parent.join("previous"))?;
    assert!(Removal::load(&root).is_err());
    for invalid in [
        b"{".to_vec(),
        vec![b' '; 513],
        br#"{"suffix":1,"volume":0,"index":0,"account":true,"device":false,"path":"other"}"#
            .to_vec(),
    ] {
        fs::write(journal(&root), invalid)?;
        assert!(Removal::load(&root).is_err());
    }
    fs::remove_dir_all(parent)?;
    Ok(())
}
