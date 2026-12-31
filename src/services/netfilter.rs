use super::{Handle, connect, owns};
use crate::{adapter::Profile, removal, runtime, stage};
use anyhow::Result;
use serde::{Deserialize, Serialize};
use std::fs::{self, File};
use std::io::{Error, ErrorKind, Read, Write};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::ptr::{null, null_mut};
use windows_sys::Win32::Foundation::{
    ERROR_FILE_NOT_FOUND, ERROR_MORE_DATA, ERROR_SERVICE_MARKED_FOR_DELETE, ERROR_SUCCESS, FILETIME,
};
use windows_sys::Win32::Storage::FileSystem::{FILE_ATTRIBUTE_REPARSE_POINT, FILE_SHARE_READ};
use windows_sys::Win32::System::{Registry::*, Services::*};

const NAME: &str = "netfilter2";
const VERSION: &str = "6.0.2.47";
const PAYLOAD: &str = r"Plugins\netfilter2\netfilter2.sys";
pub const RECORD: &str = ".hf-netfilter2.json";

type Identity = (u32, u64);

#[derive(Serialize, Deserialize, PartialEq)]
#[serde(deny_unknown_fields)]
struct Registration {
    root: Identity,
    driver: Identity,
    written: u64,
    key_time: u64,
}

fn system_driver() -> Result<PathBuf> {
    Ok(stage::system_directory()?.join(r"drivers\netfilter2.sys"))
}

// A replacement registration can point at the very same system file.
fn key_time() -> Result<Option<u64>> {
    let mut key = null_mut();
    let mut time = FILETIME::default();
    unsafe {
        let result = RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            windows_sys::w!("SYSTEM\\CurrentControlSet\\Services\\netfilter2"),
            0,
            KEY_QUERY_VALUE,
            &mut key,
        );
        if result == ERROR_FILE_NOT_FOUND {
            return Ok(None);
        }
        if result != ERROR_SUCCESS {
            return Err(Error::from_raw_os_error(result as i32).into());
        }
        let result = RegQueryInfoKeyW(
            key,
            null_mut(),
            null_mut(),
            null(),
            null_mut(),
            null_mut(),
            null_mut(),
            null_mut(),
            null_mut(),
            null_mut(),
            null_mut(),
            &mut time,
        );
        RegCloseKey(key);
        if result != ERROR_SUCCESS {
            return Err(Error::from_raw_os_error(result as i32).into());
        }
    }
    Ok(Some(
        (u64::from(time.dwHighDateTime) << 32) | u64::from(time.dwLowDateTime),
    ))
}

fn exclusive(profile: Profile, root: &Path) -> Result<bool> {
    let manager = connect()?;
    for &(name, member) in super::SERVICES {
        if let Some(service) = manager.open(name, 0)?
            && service.owned_start_type(&root.join(member))?.is_none()
        {
            return Ok(false);
        }
    }
    Ok(runtime::client_records(profile, root, "netfilter-scope", "")? == "exclusive")
}

pub fn before_device(profile: Profile, root: &Path) -> Result<Option<Identity>> {
    if profile.version != VERSION
        || root.join(RECORD).try_exists()?
        || system_driver()?.try_exists()?
        || key_time()?.is_some()
        || connect()?.open(NAME, 0)?.is_some()
        || !exclusive(profile, root)?
    {
        return Ok(None);
    }
    Ok(Some(removal::identity(root)?))
}

fn system_image(command: &str, system: &Path) -> bool {
    let path = system.to_string_lossy();
    command.eq_ignore_ascii_case(&path)
        || command.eq_ignore_ascii_case(&format!(r"\??\{path}"))
        || command.eq_ignore_ascii_case(r"\SystemRoot\System32\drivers\netfilter2.sys")
        || command.eq_ignore_ascii_case(r"System32\drivers\netfilter2.sys")
}

fn snapshot(
    service: &Handle,
    root: &Path,
    expected: &[u8],
) -> Result<Option<(Registration, File)>> {
    let system = system_driver()?;
    let Some(stamp) = key_time()? else {
        return Ok(None);
    };
    let (image, start, dependencies) = service.configuration()?;
    let status = service.process_status()?;
    if status.dwServiceType != SERVICE_KERNEL_DRIVER
        || start != SERVICE_SYSTEM_START
        || !dependencies.is_empty()
        || !system_image(&image, &system)
    {
        return Ok(None);
    }
    let result = match_image(root, &system, expected, stamp)?;
    if key_time()? != Some(stamp) {
        return Ok(None);
    }
    Ok(result)
}

fn match_image(
    root: &Path,
    system: &Path,
    expected: &[u8],
    stamp: u64,
) -> Result<Option<(Registration, File)>> {
    let metadata = match fs::symlink_metadata(system) {
        Err(e) if e.kind() == ErrorKind::NotFound => return Ok(None),
        other => other?,
    };
    if !metadata.is_file()
        || metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
        || metadata.len() != expected.len() as u64
        || expected.is_empty()
    {
        return Ok(None);
    }
    let mut file = File::options()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .open(system)?;
    let mut bytes = Vec::new();
    file.read_to_end(&mut bytes)?;
    if bytes != expected {
        return Ok(None);
    }
    Ok(Some((
        Registration {
            root: removal::identity(root)?,
            driver: removal::file_identity(&file)?,
            written: file.metadata()?.last_write_time(),
            key_time: stamp,
        },
        file,
    )))
}

pub fn after_device(profile: Profile, root: &Path, before: Identity) -> Result<()> {
    if !owns(root, "MiDeviceService")? || !exclusive(profile, root)? {
        return Ok(());
    }
    if let Some(service) = connect()?.open(NAME, 0)?
        && service.state()? == SERVICE_RUNNING
        && let Some((record, _file)) = snapshot(&service, root, &fs::read(root.join(PAYLOAD))?)?
        && record.root == before
    {
        let mut file = File::create_new(root.join(RECORD))?;
        file.write_all(&serde_json::to_vec(&record)?)?;
        file.sync_all()?;
    }
    Ok(())
}

impl Registration {
    fn load(profile: Profile, root: &Path) -> Result<Option<Self>> {
        if profile.version != VERSION {
            return Ok(None);
        }
        let path = root.join(RECORD);
        let meta = match fs::symlink_metadata(&path) {
            Err(e) if e.kind() == ErrorKind::NotFound => return Ok(None),
            other => other?,
        };
        if !meta.is_file()
            || meta.len() > 512
            || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
        {
            return Ok(None);
        }
        let Ok(registered) = serde_json::from_slice::<Registration>(&fs::read(path)?) else {
            return Ok(None);
        };
        if registered.root != removal::identity(root)? {
            return Ok(None);
        }
        Ok(Some(registered))
    }
}

pub struct Removal {
    registered: Registration,
    expected: Option<Vec<u8>>,
}

impl Removal {
    pub fn prepare(
        profile: Profile,
        root: &Path,
        reference: &Path,
        renamed: bool,
    ) -> Result<Option<Self>> {
        let Some(registered) = Registration::load(profile, root)? else {
            return Ok(None);
        };
        // Renaming follows service cleanup. A resumed file sweep must never claim a new service.
        let expected = if !renamed && exclusive(profile, root)? {
            Some(fs::read(reference.join(PAYLOAD))?)
        } else {
            None
        };
        Ok(Some(Self {
            registered,
            expected,
        }))
    }

    pub fn apply(self, profile: Profile, root: &Path) -> Result<bool> {
        let Some(expected) = self.expected else {
            return Ok(false);
        };
        if !exclusive(profile, root)? {
            return Ok(false);
        }
        let manager = connect()?;
        let Some(service) = manager.open(NAME, SERVICE_ENUMERATE_DEPENDENTS)? else {
            return Ok(false);
        };
        let mut needed = 0;
        let mut count = 0;
        if unsafe {
            EnumDependentServicesW(
                service.0,
                SERVICE_STATE_ALL,
                null_mut(),
                0,
                &mut needed,
                &mut count,
            )
        } == 0
        {
            let error = Error::last_os_error();
            if error.raw_os_error() == Some(ERROR_MORE_DATA as i32) {
                return Ok(false);
            }
            return Err(error.into());
        }
        let Some((current, _locked)) = snapshot(&service, root, &expected)? else {
            return Ok(false);
        };
        if self.registered != current || count != 0 {
            return Ok(false);
        }
        // Keep the original SCM handle and system file pinned while obtaining DELETE.
        let Some(delete) = manager.open(NAME, 0x10000)? else {
            return Ok(false);
        };
        if key_time()? != Some(current.key_time) {
            return Ok(false);
        }
        // Never stop the live network filter or delete its system image.
        if unsafe { DeleteService(delete.0) } == 0 {
            let error = Error::last_os_error();
            if error.raw_os_error() != Some(ERROR_SERVICE_MARKED_FOR_DELETE as i32) {
                return Err(error.into());
            }
        }
        Ok(true)
    }
}

#[test]
fn registration_requires_same_directory_key_and_image() -> Result<()> {
    let parent = std::env::temp_dir().join(format!("hf-netfilter-{}", std::process::id()));
    fs::create_dir(&parent)?;
    let root = parent.join(VERSION);
    fs::create_dir(&root)?;
    let system = parent.join("netfilter2.sys");
    let profile = crate::adapter::profile(VERSION).unwrap();
    let original = b"original";
    assert!(Registration::load(profile, &root)?.is_none());
    assert!(system_image(
        r"\SystemRoot\System32\drivers\netfilter2.sys",
        &system
    ));
    assert!(!system_image(r"C:\external\netfilter2.sys", &system));
    assert!(!system_image(
        r"System32\drivers\netfilter2.sys extra",
        &system
    ));
    assert!(match_image(&root, &system, original, 123)?.is_none());
    fs::write(&system, original)?;
    let record = match_image(&root, &system, original, 123)?.unwrap().0;
    assert!(match_image(&root, &system, b"modified", 123)?.is_none());
    assert!(match_image(&root, &system, original, 124)?.unwrap().0 != record);
    fs::write(root.join(RECORD), serde_json::to_vec(&record)?)?;
    assert!(Registration::load(profile, &root)? == Some(record));
    let compatible = crate::adapter::profile("6.0.0.39").unwrap();
    assert!(Registration::load(compatible, &root)?.is_none());
    fs::rename(&system, parent.join("old.sys"))?;
    fs::write(&system, original)?;
    assert!(
        match_image(&root, &system, original, 123)?
            .unwrap()
            .0
            .driver
            != Registration::load(profile, &root)?.unwrap().driver
    );
    let retained = parent.join("retained");
    fs::rename(&root, &retained)?;
    assert!(
        Removal::prepare(profile, &retained, &parent, true)?
            .unwrap()
            .expected
            .is_none()
    );
    fs::create_dir(&root)?;
    fs::copy(retained.join(RECORD), root.join(RECORD))?;
    assert!(Registration::load(profile, &root)?.is_none());
    fs::write(root.join(RECORD), b"{")?;
    assert!(Registration::load(profile, &root)?.is_none());
    fs::remove_dir_all(parent)?;
    Ok(())
}
