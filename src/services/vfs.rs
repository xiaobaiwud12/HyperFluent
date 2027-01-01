use super::{Handle, check, connect, lan, owns, service_key_time};
use crate::{adapter::Profile, digest, installer, removal, runtime, stage, trust};
use anyhow::{Context, Result, bail, ensure};
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::fs::{self, File};
use std::io::{Error, Read, Seek, Write};
use std::os::windows::{
    fs::{MetadataExt, OpenOptionsExt},
    io::AsRawHandle,
};
use std::path::{Path, PathBuf};
use std::ptr::{null, null_mut};
use windows_sys::Win32::Foundation::*;
use windows_sys::Win32::Storage::FileSystem::*;
use windows_sys::Win32::System::{IO::DeviceIoControl, Registry::*, Services::*};
use windows_sys::core::w;

const VERSION: &str = "6.0.2.47";
const NAME: &str = "VirtualFileSystem2";
const SYS: &str = "MiSmartShare/Drivers/distfile/VirtualFileSystem2.sys";
const DLL: &str = "MiSmartShare/dokan2.dll";
const KEY: *const u16 = w!("SYSTEM\\CurrentControlSet\\Services\\VirtualFileSystem2");
const OWNER: *const u16 = w!("SOFTWARE\\HyperFluent");
const VALUE: *const u16 = w!("VfsImage-6.0.2.47");
pub(crate) const DISTFILE_28: &[&str] = &[
    "TM2205", "TM2209", "TM2211", "TM2301", "TM2303", "TM2305", "TM2307", "TM2309", "TM2401",
    "TM2403", "TM2409", "TM2411", "TM2413", "TM2415", "TM2417", "TM2419", "TM2420", "TM2421",
    "TM2422", "TM2423", "TM2424", "TM2425", "TM2426", "TM2427", "TM2428", "TM2429", "TM2430",
    "TM2431",
];

fn supported(profile: Profile, root: &Path) -> Result<bool> {
    Ok(profile.version == VERSION
        && DISTFILE_28.contains(&runtime::client_records(profile, root, "vfs-model", "")?.as_str()))
}

fn validate_package(package: &installer::Installer) -> Result<()> {
    let mut condition = vec!["MatchProductModel"];
    condition.extend_from_slice(DISTFILE_28);
    let action = &package.actions["install"]["final"]["functions"][0];
    ensure!(
        package.manifest.product_version == VERSION
            && package.actions["support_distfile_list"] == json!(DISTFILE_28)
            && action["condition"] == json!(condition)
            && action["subject"]
                == json!([
                    "InstallDriverService",
                    r"${defaultInstallDir}\${productVersion}\MiSmartShare\Drivers\distfile\VirtualFileSystem2.sys",
                    NAME,
                    "true"
                ]),
        "安装包不符合已核对的文件服务驱动条件"
    );
    Ok(())
}

fn image() -> Result<PathBuf> {
    Ok(stage::system_directory()?.join(r"drivers\VirtualFileSystem2.sys"))
}

fn command() -> Result<String> {
    Ok(format!(r"\??\{}", image()?.display()))
}

type Id = (u32, u64);

// The image survives deregistration. Only the exact previously owned file can be reused.
#[derive(Serialize, Deserialize, PartialEq, Debug)]
#[serde(deny_unknown_fields)]
struct Owner {
    file: Id,
    written: u64,
    digest: String,
    registration: Option<(Id, u64)>,
}

fn win32(result: u32) -> Result<()> {
    if result != ERROR_SUCCESS {
        return Err(Error::from_raw_os_error(result as i32).into());
    }
    Ok(())
}

impl Owner {
    fn load() -> Result<Option<Self>> {
        let mut bytes = [0u8; 512];
        let mut size = bytes.len() as u32;
        let result = unsafe {
            RegGetValueW(
                HKEY_LOCAL_MACHINE,
                OWNER,
                VALUE,
                RRF_RT_REG_BINARY,
                null_mut(),
                bytes.as_mut_ptr().cast(),
                &mut size,
            )
        };
        if result == ERROR_FILE_NOT_FOUND {
            return Ok(None);
        }
        win32(result)?;
        Ok(Some(serde_json::from_slice(&bytes[..size as usize])?))
    }

    fn save(&self) -> Result<()> {
        let bytes = serde_json::to_vec(self)?;
        let mut key = null_mut();
        unsafe {
            win32(RegCreateKeyExW(
                HKEY_LOCAL_MACHINE,
                OWNER,
                0,
                null(),
                0,
                KEY_SET_VALUE,
                null(),
                &mut key,
                null_mut(),
            ))?;
            let result = RegSetValueExW(
                key,
                VALUE,
                0,
                REG_BINARY,
                bytes.as_ptr(),
                bytes.len() as u32,
            );
            RegCloseKey(key);
            win32(result)
        }
    }

    fn from_file(file: &mut File) -> Result<Self> {
        let mut bytes = Vec::new();
        file.rewind()?;
        file.read_to_end(&mut bytes)?;
        Ok(Self {
            file: removal::file_identity(file)?,
            written: file.metadata()?.last_write_time(),
            digest: digest::sha256(&bytes)?,
            registration: None,
        })
    }

    fn matches(&self, file: &Self) -> bool {
        self.file == file.file && self.written == file.written && self.digest == file.digest
    }
}

fn read_image() -> Result<(Owner, File)> {
    let path = image()?;
    let meta = fs::symlink_metadata(&path)?;
    ensure!(
        meta.is_file()
            && meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0
            && fs::canonicalize(&path)?
                == fs::canonicalize(stage::system_directory()?)?
                    .join(r"drivers\VirtualFileSystem2.sys"),
        "系统文件服务驱动已重定向"
    );
    let (mut file, _) = trust::open_verified(&path)?;
    Ok((Owner::from_file(&mut file)?, file))
}

fn matches_service(service: &Handle) -> Result<bool> {
    let (path, start, deps) = service.configuration()?;
    Ok(path.eq_ignore_ascii_case(&command()?)
        && start == SERVICE_AUTO_START
        && deps.is_empty()
        && service.process_status()?.dwServiceType == SERVICE_FILE_SYSTEM_DRIVER)
}

fn check_mounts(success: bool, bytes: u32) -> Result<()> {
    ensure!(success, "无法核实虚拟文件系统挂载状态，已停止维护");
    ensure!(bytes == 0, "虚拟文件系统仍有挂载，请先断开文件访问");
    Ok(())
}

fn idle() -> Result<()> {
    // Dokany 2.1.0.1000 sys/public.h FSCTL_EVENT_MOUNTPOINT_LIST.
    // The DLL returns NULL for both an empty list and a failed query.
    let control = File::options()
        .access_mode(0)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
        .open(r"\\.\VirtualFileSystem_2")
        .context("无法打开虚拟文件系统控制接口")?;
    let mut buffer = [0u8; 16384];
    let mut bytes = 0;
    let success = unsafe {
        DeviceIoControl(
            control.as_raw_handle(),
            (9 << 16) | (0x80d << 2),
            null(),
            0,
            buffer.as_mut_ptr().cast(),
            buffer.len() as u32,
            &mut bytes,
            null_mut(),
        )
    };
    check_mounts(success != 0, bytes)
}

fn managed(profile: Profile, root: &Path) -> Result<()> {
    ensure!(
        fs::canonicalize(root)?
            == fs::canonicalize(runtime::program_files()?)?
                .join(r"HyperFluent\Runtime")
                .join(VERSION),
        "托管运行时目录已重定向"
    );
    runtime::verify(profile, root)
}

fn conflicts(profile: Profile, root: &Path) -> Result<bool> {
    let manager = connect()?;
    for name in ["dokan2", "VirtualFileSystem"] {
        if manager.open(name, 0)?.is_some() {
            return Ok(true);
        }
    }
    for &(name, member) in super::SERVICES {
        if let Some(service) = manager.open(name, 0)?
            && service.owned_start_type(&root.join(member))?.is_none()
        {
            return Ok(true);
        }
    }
    Ok(runtime::client_records(profile, root, "vfs-scope", "")? != "exclusive")
}

fn state(root: &Path, owner: Option<&Owner>) -> Result<&'static str> {
    let registered = service_key_time(KEY)?;
    let exists = image()?.try_exists()?;
    let Some(owner) = owner else {
        return Ok(
            if registered.is_some() || exists || connect()?.open(NAME, 0)?.is_some() {
                "external"
            } else {
                "missing"
            },
        );
    };
    if owner.registration.is_some() && delete_pending()? {
        return Ok("pending");
    }
    if !exists {
        return Ok(if registered.is_some() {
            "external"
        } else {
            "missing"
        });
    }
    if !owner.matches(&read_image()?.0) {
        return Ok("external");
    }
    let Some(stamp) = registered else {
        return Ok(if connect()?.open(NAME, 0)?.is_none() {
            "missing"
        } else {
            "pending"
        });
    };
    if !root.is_dir() || owner.registration != Some((removal::identity(root)?, stamp)) {
        return Ok("external");
    }
    let Some(service) = connect()?.open(NAME, 0)? else {
        return Ok("pending");
    };
    if !matches_service(&service)? {
        return Ok("external");
    }
    Ok(if service.state()? == SERVICE_RUNNING {
        "installed"
    } else {
        "partial"
    })
}

pub fn status(profile: Profile) -> Result<&'static str> {
    let root = runtime::managed(profile)?;
    if !supported(profile, &root)? {
        return Ok("unsupported");
    }
    if conflicts(profile, &root)? {
        return Ok("external");
    }
    state(&root, Owner::load()?.as_ref())
}

fn register(root: &Path, mut owner: Owner) -> Result<()> {
    let scm = unsafe { OpenSCManagerW(null(), null(), SC_MANAGER_CREATE_SERVICE) };
    if scm.is_null() {
        return Err(Error::last_os_error().into());
    }
    let manager = Handle(scm);
    let path: Vec<_> = command()?.encode_utf16().chain([0]).collect();
    let raw = unsafe {
        CreateServiceW(
            manager.0,
            w!("VirtualFileSystem2"),
            null(),
            SERVICE_START | SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS | 0x10000,
            SERVICE_FILE_SYSTEM_DRIVER,
            SERVICE_AUTO_START,
            SERVICE_ERROR_IGNORE,
            path.as_ptr(),
            null(),
            null_mut(),
            null(),
            null(),
            null(),
        )
    };
    if raw.is_null() {
        return Err(Error::last_os_error().into());
    }
    let service = Handle(raw);
    let result = (|| -> Result<()> {
        ensure!(matches_service(&service)?, "文件服务驱动配置已变更");
        owner.registration = Some((
            removal::identity(root)?,
            service_key_time(KEY)?.context("驱动登记缺失")?,
        ));
        owner.save()?;
        check(unsafe { StartServiceW(service.0, 0, null()) })?;
        service.wait(SERVICE_RUNNING)
    })();
    if let Err(error) = result {
        if service.state()? == SERVICE_STOPPED && matches_service(&service)? {
            check(unsafe { DeleteService(service.0) }).context("文件服务驱动注册回滚失败")?;
        }
        return Err(error);
    }
    Ok(())
}

fn signed_payload(
    file: &mut File,
    package: &installer::Installer,
    staging: &Path,
    root: &Path,
) -> Result<Vec<u8>> {
    stage::unpack(file, package, "main", staging, &[SYS.into(), DLL.into()])?;
    let (mut source, _) = trust::open_verified(&staging.join(SYS))?;
    let _library = trust::open_verified(&staging.join(DLL))?;
    let _managed_library = trust::open_verified(&root.join(DLL))?;
    ensure!(
        fs::read(root.join(DLL))? == fs::read(staging.join(DLL))?,
        "托管文件接口与原包不一致"
    );
    let mut bytes = Vec::new();
    source.rewind()?;
    source.read_to_end(&mut bytes)?;
    Ok(bytes)
}

pub fn install(profile: Profile, path: &Path) -> Result<&'static str> {
    let root = runtime::managed(profile)?;
    ensure!(
        supported(profile, &root)?,
        "原厂文件服务驱动不适用于此版本或机型"
    );
    managed(profile, &root)?;
    let _lock = lan::lock(&root)?;
    ensure!(
        owns(&root, "XiaomiService")? && owns(&root, "dist_service")?,
        "请先完成独立部署并核对服务归属"
    );
    ensure!(!removal::journal(&root).try_exists()?, "请先完成上次卸载");
    let (mut file, _) = trust::open_verified(path)?;
    let package = installer::parse(&mut file)?;
    validate_package(&package)?;
    let staging = root.join(format!(".vfs-{}", std::process::id()));
    fs::create_dir(&staging)?;
    let result = (|| {
        let bytes = signed_payload(&mut file, &package, &staging, &root)?;
        let expected = digest::sha256(&bytes)?;
        ensure!(!conflicts(profile, &root)?, "外部文件服务占用");
        let previous = Owner::load()?;
        let current = state(&root, previous.as_ref())?;
        ensure!(
            matches!(current, "missing" | "installed" | "partial"),
            "文件服务驱动状态为 {current}"
        );
        let created = if !image()?.try_exists()? {
            ensure!(current == "missing", "系统驱动已变化");
            let mut target = File::options()
                .create_new(true)
                .write(true)
                .share_mode(0)
                .open(image()?)?;
            let id = removal::file_identity(&target)?;
            let write = target.write_all(&bytes).and_then(|_| target.sync_all());
            drop(target);
            if let Err(error) = write {
                rollback_file(&image()?, id)?;
                return Err(error.into());
            }
            Some(id)
        } else {
            ensure!(
                previous.as_ref().is_some_and(|old| old.digest == expected),
                "保留外部驱动映像"
            );
            None
        };
        let (owner, _locked) = read_image()?;
        ensure!(owner.digest == expected, "系统文件服务映像与原包不一致");
        ensure!(
            match created {
                Some(id) => id == owner.file,
                None => previous.as_ref().is_some_and(|old| old.matches(&owner)),
            },
            "系统驱动映像已替换"
        );
        if current == "missing" {
            if let Err(error) = owner.save() {
                drop(_locked);
                if let Some(id) = created {
                    rollback_file(&image()?, id)?;
                }
                return Err(error);
            }
            register(&root, owner)?;
        } else {
            let old = previous.context("未找到驱动归属")?;
            if current == "partial" {
                let service = connect()?
                    .open(NAME, SERVICE_START)?
                    .context("驱动已移除")?;
                ensure!(
                    matches_service(&service)?
                        && service.state()? == SERVICE_STOPPED
                        && service_key_time(KEY)? == old.registration.map(|v| v.1),
                    "文件服务配置已改变"
                );
                check(unsafe { StartServiceW(service.0, 0, null()) })?;
                service.wait(SERVICE_RUNNING)?;
            }
        }
        Ok("installed")
    })();
    stage::finish_staging(&staging, result)
}

fn rollback_file(path: &Path, created: Id) -> Result<()> {
    let file = File::options()
        .access_mode(0x10000 | FILE_READ_ATTRIBUTES)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .share_mode(0)
        .open(path)?;
    ensure!(
        removal::file_identity(&file)? == created,
        "系统驱动文件被替换，已保留"
    );
    let disposition = FILE_DISPOSITION_INFO { DeleteFile: true };
    check(unsafe {
        SetFileInformationByHandle(
            file.as_raw_handle(),
            FileDispositionInfo,
            (&raw const disposition).cast(),
            size_of::<FILE_DISPOSITION_INFO>() as u32,
        )
    })
}

fn delete_pending() -> Result<bool> {
    let mut flag = 0u32;
    let mut size = 4u32;
    let result = unsafe {
        RegGetValueW(
            HKEY_LOCAL_MACHINE,
            KEY,
            w!("DeleteFlag"),
            RRF_RT_REG_DWORD,
            null_mut(),
            (&raw mut flag).cast(),
            &mut size,
        )
    };
    if result == ERROR_FILE_NOT_FOUND {
        return Ok(false);
    }
    win32(result)?;
    Ok(flag == 1)
}

// A matching registration carries the original managed directory ID even if
// a prior removal already deregistered the interconnect services.
pub fn cleanup(profile: Profile, root: &Path, apply: bool) -> Result<&'static str> {
    if profile.version != VERSION {
        return Ok("unsupported");
    }
    if service_key_time(KEY)?.is_none() {
        return Ok("missing");
    }
    let _lock = if apply { Some(lan::lock(root)?) } else { None };
    let Some(owner) = Owner::load()? else {
        return Ok("external");
    };
    let Some((id, stamp)) = owner.registration else {
        return Ok("missing");
    };
    if removal::identity(root)? != id {
        return Ok("external");
    }
    if delete_pending()? {
        return Ok("pending");
    }
    if conflicts(profile, root)? {
        return Ok("external");
    }
    let Some(current) = service_key_time(KEY)? else {
        return Ok("missing");
    };
    if current != stamp || !image()?.try_exists()? {
        return Ok("external");
    }
    let (actual, _locked) = read_image()?;
    if !owner.matches(&actual) {
        return Ok("external");
    }
    let access = if apply {
        SERVICE_ENUMERATE_DEPENDENTS | 0x10000
    } else {
        0
    };
    let Some(service) = connect()?.open(NAME, access)? else {
        return Ok("pending");
    };
    if !matches_service(&service)? {
        return Ok("external");
    }
    if apply {
        let mut needed = 0;
        let mut count = 0;
        let success = unsafe {
            EnumDependentServicesW(
                service.0,
                SERVICE_STATE_ALL,
                null_mut(),
                0,
                &mut needed,
                &mut count,
            )
        };
        if success == 0 && Error::last_os_error().raw_os_error() == Some(ERROR_MORE_DATA as i32) {
            return Ok("external");
        }
        check(success)?;
        ensure!(count == 0, "有其他服务依赖文件服务驱动");
    }
    let state = service.state()?;
    match state {
        SERVICE_RUNNING => idle()?,
        SERVICE_STOPPED => (),
        _ => bail!("文件服务驱动正在切换状态"),
    }
    if !apply {
        return Ok("installed");
    }
    ensure!(
        service_key_time(KEY)? == Some(stamp) && Owner::load()?.as_ref() == Some(&owner),
        "文件服务驱动归属已改变"
    );
    check(unsafe { DeleteService(service.0) })?;
    drop(service);
    if state == SERVICE_RUNNING || service_key_time(KEY)?.is_some() {
        return Ok("pending");
    }
    Ok("missing")
}

pub fn remove(profile: Profile) -> Result<&'static str> {
    let root = runtime::managed(profile)?;
    if profile.version != VERSION {
        return Ok("unsupported");
    }
    managed(profile, &root)?;
    if Owner::load()?.is_none() {
        return state(&root, None);
    }
    cleanup(profile, &root, true)
}

pub fn require_detached(profile: Profile, root: &Path) -> Result<()> {
    if profile.version != VERSION {
        return Ok(());
    }
    let Some(owner) = Owner::load()? else {
        return Ok(());
    };
    if let Some((id, _)) = owner.registration
        && id == removal::identity(root)?
    {
        check_detached(state(root, Some(&owner))?)?;
    }
    Ok(())
}

fn check_detached(state: &str) -> Result<()> {
    ensure!(
        matches!(state, "missing" | "pending" | "external"),
        "请先移除托管文件服务驱动"
    );
    Ok(())
}

#[test]
fn protect_mounts_and_registration() -> Result<()> {
    assert!(check_mounts(false, 0).is_err());
    assert!(check_mounts(true, 1).is_err());
    check_mounts(true, 0)?;
    for state in ["installed", "partial"] {
        assert!(check_detached(state).is_err());
    }
    for state in ["external", "missing", "pending"] {
        check_detached(state)?;
    }
    let old = crate::adapter::profile("6.0.0.39").unwrap();
    assert!(!supported(old, Path::new(""))?);
    assert_eq!(cleanup(old, Path::new(""), true)?, "unsupported");
    assert!(DISTFILE_28.contains(&"TM2420") && !DISTFILE_28.contains(&"TM0000"));
    Ok(())
}

#[test]
fn only_reuse_or_rollback_the_same_file() -> Result<()> {
    let dir = std::env::temp_dir().join(format!("hf-vfs-file-{}", std::process::id()));
    fs::create_dir(&dir)?;
    let path = dir.join("driver");
    fs::write(&path, b"test")?;
    let saved = Owner::from_file(&mut File::open(&path)?)?;
    let mut current = Owner::from_file(&mut File::open(&path)?)?;
    assert!(saved.matches(&current));
    current.written += 1;
    assert!(!saved.matches(&current));
    fs::rename(&path, dir.join("old"))?;
    fs::write(&path, b"test")?;
    let changed = Owner::from_file(&mut File::open(&path)?)?;
    assert!(!saved.matches(&changed));
    assert!(rollback_file(&path, saved.file).is_err());
    assert!(path.exists());
    rollback_file(&path, changed.file)?;
    assert!(!path.exists());
    fs::remove_dir_all(dir)?;
    Ok(())
}

#[test]
#[ignore = "requires the signed Xiaomi 6.0.2.47 installer"]
fn signed_vfs_contract() -> Result<()> {
    let path = std::env::var("HF_INSPECT_INSTALLER")?;
    let (mut file, _) = trust::open_verified(Path::new(&path))?;
    let mut package = installer::parse(&mut file)?;
    validate_package(&package)?;
    let root = std::env::temp_dir().join(format!("hf-vfs-{}", std::process::id()));
    fs::create_dir(&root)?;
    let result = (|| -> Result<()> {
        let bytes = signed_payload(&mut file, &package, &root, &root)?;
        ensure!(!bytes.is_empty(), "缺少驱动");
        println!(
            "signed SYS bytes={} DLL bytes={}",
            bytes.len(),
            root.join(DLL).metadata()?.len()
        );
        package.actions["install"]["final"]["functions"][0]["condition"][1] = json!("TM0000");
        assert!(validate_package(&package).is_err());
        Ok(())
    })();
    stage::finish_staging(&root, result)
}
