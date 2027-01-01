use crate::{
    adapter::{Component, Profile},
    installer::{Archive, Installer},
};
use anyhow::{Context, Result, ensure};
use sevenz_rust2::{ArchiveEntry, BlockDecoder, Password};
use std::fs::{self, File};
use std::io::{self, BufReader, Read, Seek, SeekFrom};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_SHARE_READ, FILE_SHARE_WRITE,
};
use windows_sys::Win32::System::SystemInformation::GetSystemDirectoryW;

pub(crate) fn finish_staging<T>(directory: &Path, result: Result<T>) -> Result<T> {
    if let Err(cleanup) = fs::remove_dir_all(directory) {
        let message = format!("无法清理临时目录 {}：{cleanup}", directory.display());
        return match result {
            Ok(_) => Err(anyhow::anyhow!(message)),
            Err(error) => Err(error.context(message)),
        };
    }
    result
}

pub fn system_directory() -> Result<PathBuf> {
    let mut directory = [0u16; 260];
    let length = unsafe { GetSystemDirectoryW(directory.as_mut_ptr(), directory.len() as u32) };
    ensure!(
        length > 0 && length < directory.len() as u32,
        "无法定位 System32"
    );
    Ok(PathBuf::from(String::from_utf16(
        &directory[..length as usize],
    )?))
}

struct Payload<'a> {
    file: &'a mut File,
    archive: &'a Archive,
    position: u64,
}

impl Read for Payload<'_> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let count = self
            .file
            .take(self.archive.size - self.position)
            .read(buf)?;
        self.position += count as u64;
        Ok(count)
    }
}

impl Seek for Payload<'_> {
    fn seek(&mut self, from: SeekFrom) -> io::Result<u64> {
        let position = match from {
            SeekFrom::Start(offset) => Some(offset),
            SeekFrom::Current(delta) => self.position.checked_add_signed(delta),
            SeekFrom::End(delta) => self.archive.size.checked_add_signed(delta),
        }
        .filter(|pos| *pos <= self.archive.size)
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "超出归档范围"))?;
        self.file
            .seek(SeekFrom::Start(self.archive.offset + position))?;
        self.position = position;
        Ok(position)
    }
}

fn extract_entry(entry: &ArchiveEntry, source: &mut dyn Read, root: &Path) -> io::Result<()> {
    let name = Path::new(entry.name());
    if entry.is_anti_item
        || entry.windows_attributes & FILE_ATTRIBUTE_REPARSE_POINT != 0
        || entry.name().is_empty()
        || entry.name().contains([':', '\0'])
        || !name
            .components()
            .all(|part| matches!(part, std::path::Component::Normal(_)))
    {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            format!("无效归档项 {}", entry.name()),
        ));
    }
    let path = root.join(name);
    if entry.is_directory {
        return fs::create_dir_all(path);
    }
    fs::create_dir_all(path.parent().unwrap())?;
    let mut file = File::create_new(path)?;
    if io::copy(source, &mut file)? != entry.size {
        return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "归档内容截断"));
    }
    Ok(())
}

pub(crate) fn unpack(
    input: &mut File,
    installer: &Installer,
    name: &str,
    destination: &Path,
    members: &[String],
) -> Result<()> {
    let archive = installer
        .archives
        .get(name)
        .with_context(|| format!("原包缺少 {name} 归档"))?;
    input.seek(SeekFrom::Start(archive.offset))?;
    let mut source = BufReader::new(Payload {
        file: input,
        archive,
        position: 0,
    });
    let password = Password::empty();
    let contents = sevenz_rust2::Archive::read(&mut source, &password)
        .with_context(|| format!("无法读取 {name}.7z"))?;
    let selected = |entry: &ArchiveEntry| {
        members.is_empty()
            || members
                .iter()
                .any(|item| Path::new(item) == Path::new(entry.name()))
    };
    for entry in contents
        .files
        .iter()
        .filter(|item| !item.has_stream && selected(item))
    {
        extract_entry(entry, &mut io::empty(), destination)
            .with_context(|| format!("无法提取 {name}.7z 中的 {}", entry.name()))?;
    }
    for index in 0..contents.blocks.len() {
        let block = BlockDecoder::new(1, index, &contents, &password, &mut source);
        let Some(last) = block.entries().iter().rposition(selected) else {
            continue;
        };
        let mut remaining = last + 1;
        block
            .for_each_entries(&mut |entry, reader| {
                if selected(entry) {
                    extract_entry(entry, reader, destination).map_err(|err| {
                        sevenz_rust2::Error::Io(err, entry.name().to_owned().into())
                    })?;
                } else {
                    io::copy(reader, &mut io::sink())?;
                }
                remaining -= 1;
                Ok(remaining > 0)
            })
            .with_context(|| format!("解压 {name}.7z 失败"))?;
    }
    let required = if members.is_empty() {
        &installer
            .manifest
            .packages
            .iter()
            .find(|item| item.name == name)
            .context("原包缺少必要组件")?
            .files
    } else {
        members
    };
    for member in required {
        ensure!(
            destination.join(member).is_file(),
            "{name}.7z 缺少 {member}"
        );
    }
    Ok(())
}

fn merge_services(files: &Path, target: &Path) -> Result<()> {
    let entries = fs::read_dir(files)?.collect::<io::Result<Vec<_>>>()?;
    for (index, entry) in entries.iter().enumerate() {
        let destination = target.join(entry.file_name());
        if let Err(error) = move_file(&entry.path(), Some(&destination), 0) {
            let mut failure = error.context(format!("无法补装 {}", destination.display()));
            for installed in entries[..index].iter().rev() {
                let path = target.join(installed.file_name());
                if let Err(rollback) = move_file(&path, Some(&installed.path()), 0) {
                    failure = failure.context(format!("无法回退 {}：{rollback:#}", path.display()));
                }
            }
            return Err(failure);
        }
    }
    Ok(())
}

pub fn deploy_services(
    profile: Profile,
    input: &mut File,
    installer: &Installer,
    root: &Path,
    account: bool,
    device: bool,
) -> Result<()> {
    ensure!(
        installer.manifest.product_version == profile.version,
        "不支持此管家版本"
    );
    crate::runtime::verify(profile, root)?;
    let target = root.join("MiService");
    let existing = target.try_exists()?;
    if existing {
        ensure!(
            fs::symlink_metadata(&target)?.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0,
            "小米服务目录已重定向"
        );
        if account {
            for entry in fs::read_dir(&target)? {
                ensure!(
                    entry?.file_name() == "MiDeviceService",
                    "账号服务目录中已有文件，未覆盖"
                );
            }
        }
        ensure!(
            !device || !target.join("MiDeviceService").try_exists()?,
            "设备服务目录已存在"
        );
    }
    let staging = root.join(format!(".services-{}", std::process::id()));
    fs::create_dir(&staging)?;
    let result = (|| -> Result<()> {
        unpack(
            input,
            installer,
            "dependences",
            &staging,
            &["MiService2_Setup.exe".to_owned()],
        )?;
        let (mut setup, _) = crate::trust::open_verified(&staging.join("MiService2_Setup.exe"))?;
        let package = crate::installer::parse_service(profile.service, &mut setup)?;
        let files = staging.join("files");
        if account {
            crate::progress::detail("提取并验证小米账号服务 MiService 及运行库");
            for name in ["main", "vc2015"] {
                unpack(&mut setup, &package, name, &files, &[])?;
            }
            for member in [
                "MiService.exe",
                "MiAccountBroker.exe",
                "MiAccount.dll",
                "Account.dll",
            ] {
                crate::trust::open_verified(&files.join(member))
                    .with_context(|| format!("账号组件验证失败 {member}"))?;
            }
        }
        if device {
            crate::progress::detail("提取并验证小米设备服务 MiDeviceService 及 64 位运行库");
            let directory = files.join("MiDeviceService");
            for name in ["MiDeviceService", "vc2015_x64"] {
                unpack(&mut setup, &package, name, &directory, &[])?;
            }
            crate::runtime::verify_device_service(profile, &directory.join("MiDeviceService.exe"))?;
        }
        if existing {
            merge_services(&files, &target)
        } else {
            move_file(&files, Some(&target), 0)
        }
    })();
    finish_staging(&staging, result)
}

pub(crate) fn check_service_runtime(files: &[String], system: &Path) -> Result<()> {
    for library in ["msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll"] {
        let shared = format!(r"MiSmartShare\{library}");
        let bundled = files.iter().any(|name| name.eq_ignore_ascii_case(library))
            && files.iter().any(|name| name.eq_ignore_ascii_case(&shared));
        ensure!(
            bundled || system.join(library).is_file(),
            "小米互联服务缺少 {library}。请先安装 Microsoft Visual C++ v14 运行库（x64），再重新部署。"
        );
    }
    Ok(())
}

pub fn deploy(
    profile: Profile,
    input: &mut File,
    installer: &Installer,
    root: &Path,
) -> Result<()> {
    ensure!(
        installer.manifest.product_version == profile.version,
        "此运行时版本仅支持清单查看"
    );
    ensure!(!root.try_exists()?, "目标版本已经存在，保留原有文件");
    let main = installer
        .manifest
        .packages
        .iter()
        .find(|item| item.name == "main")
        .context("清单缺少 main")?;
    check_service_runtime(&main.files, &system_directory()?)?;
    let parent = root.parent().context("运行时目录无效")?;
    fs::create_dir_all(parent).context("写入 Program Files 需要管理员权限")?;
    let pending = parent.join(format!(".installing-{}", std::process::id()));
    fs::create_dir(&pending)?;
    let result = (|| -> Result<()> {
        for (name, directory) in [("main", ""), ("shellExt", "MiSmartShare")] {
            crate::progress::detail(match name {
                "main" => "解压小米管家和互联宿主",
                _ => "解压小米互传右键扩展",
            });
            unpack(input, installer, name, &pending.join(directory), &[])?;
        }
        crate::progress::detail("验证解压后的核心组件签名和版本");
        crate::runtime::verify(profile, &pending)?;
        crate::osd::expand(&pending, profile.version)?;
        fs::rename(&pending, root).context("无法启用新运行时")?;
        Ok(())
    })();
    match result {
        Ok(()) => Ok(()),
        Err(error) => finish_staging(&pending, Err(error)),
    }
}

// Compare the file the user saw. Only repair accepts a confirmed absence.
pub(crate) fn check_manager_file(target: &Path, expected: &str) -> Result<bool> {
    let metadata = match fs::symlink_metadata(target) {
        Err(error) if error.kind() == io::ErrorKind::NotFound && expected == "missing" => {
            return Ok(false);
        }
        other => other.context("无法核对管家 DLL，请重新检查")?,
    };
    ensure!(
        metadata.is_file() && metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0,
        "管家 DLL 已重定向或不是普通文件"
    );
    let file = File::options()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .open(target)?;
    let mut bytes = Vec::new();
    const LIMIT: u64 = 128 * 1024 * 1024;
    file.take(LIMIT + 1).read_to_end(&mut bytes)?;
    ensure!(bytes.len() as u64 <= LIMIT, "管家 DLL 过大，无法核对");
    let actual = crate::digest::sha256(&bytes)?;
    ensure!(expected == actual, "文件在确认后发生了变化，请重新检查");
    Ok(true)
}

pub fn repair_manager(
    profile: Profile,
    input: &mut File,
    installer: &Installer,
    expected: &str,
) -> Result<()> {
    use crate::runtime;

    let root = runtime::managed(profile)?;
    let program_files = runtime::program_files()?;
    ensure!(
        !program_files
            .join(r"MI\XiaomiPCManager")
            .join(profile.version)
            .join("XiaomiPCManager.exe")
            .try_exists()?,
        "检测到同版本原版管家，请使用原厂修复入口"
    );
    ensure!(
        fs::canonicalize(&root)?
            == fs::canonicalize(&program_files)?
                .join(r"HyperFluent\Runtime")
                .join(profile.version),
        "运行时目录已重定向"
    );
    restore_manager(profile, input, installer, &root, expected)
}

fn restore_manager(
    profile: Profile,
    input: &mut File,
    installer: &Installer,
    root: &Path,
    expected: &str,
) -> Result<()> {
    use crate::runtime::{self, MANAGER_DLL};
    use windows_sys::Win32::Storage::FileSystem::{
        MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH,
    };
    ensure!(
        installer.manifest.product_version == profile.version,
        "安装包版本与运行时不一致"
    );
    let staging = root.join(format!(".repair-{}", std::process::id()));
    fs::create_dir(&staging)?;
    let result = (|| {
        crate::progress::next("提取并验证同版本原厂文件和其余运行时组件");
        unpack(
            input,
            installer,
            "main",
            &staging,
            &[MANAGER_DLL.to_owned()],
        )?;
        let original = staging.join(MANAGER_DLL);
        runtime::verify_with_manager(profile, root, &original)?;
        let target = root.join(MANAGER_DLL);
        let mut flags = MOVEFILE_WRITE_THROUGH;
        if check_manager_file(&target, expected)? {
            flags |= MOVEFILE_REPLACE_EXISTING;
        }
        move_file(&original, Some(&target), flags)
            .context("无法替换 XiaomiPCManager.dll，请退出占用程序后重试")?;
        crate::progress::next("重新验证完整运行时");
        runtime::verify(profile, root).context("文件已还原，但完整运行时校验未通过")
    })();
    finish_staging(&staging, result)
}

#[cfg(test)]
const ABC_SHA256: &str = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";

#[test]
fn repair_requires_the_confirmed_file_or_confirmed_absence() -> Result<()> {
    let root = std::env::temp_dir().join(format!("hf-repair-{}", std::process::id()));
    fs::create_dir(&root)?;
    let target = root.join(crate::runtime::MANAGER_DLL);
    assert!(!check_manager_file(&target, "missing")?);
    assert!(check_manager_file(&target, ABC_SHA256).is_err());
    fs::write(&target, b"abc")?;
    assert!(check_manager_file(&target, ABC_SHA256)?);
    assert!(check_manager_file(&target, "missing").is_err());
    fs::write(&target, b"changed")?;
    assert!(check_manager_file(&target, ABC_SHA256).is_err());
    assert!(check_manager_file(&root, "missing").is_err());
    finish_staging(&root, Ok(()))
}

#[cfg(test)]
pub(crate) fn test_manager_recovery(
    profile: Profile,
    input: &mut File,
    package: &Installer,
    root: &Path,
    original: &str,
) -> Result<()> {
    let target = root.join(crate::runtime::MANAGER_DLL);
    let backup = root.join("XiaomiPCManager.dll.orig.bak");
    assert!(check_manager_file(&target, original)?);
    fs::write(&backup, b"untrusted")?;
    fs::write(&target, b"abc")?;
    assert!(crate::runtime::verify(profile, root).is_err());
    assert!(crate::runtime::check_connection(profile, root)?.is_some());
    crate::runtime::verify_interconnect(profile, root, ABC_SHA256)?;
    assert!(crate::runtime::verify_interconnect(profile, root, original).is_err());
    let host = root.join("XiaomiHost.exe");
    let saved = root.join("saved.exe");
    fs::rename(&host, &saved)?;
    assert!(crate::runtime::check_connection(profile, root).is_err());
    assert!(crate::runtime::verify_interconnect(profile, root, ABC_SHA256).is_err());
    assert!(restore_manager(profile, input, package, root, ABC_SHA256).is_err());
    assert_eq!(fs::read(&target)?, b"abc");
    fs::rename(saved, host)?;
    restore_manager(profile, input, package, root, ABC_SHA256)?;
    assert!(check_manager_file(&target, original)?);
    assert!(crate::runtime::check_connection(profile, root)?.is_none());
    fs::remove_file(&target)?;
    assert!(crate::runtime::verify_interconnect(profile, root, "missing").is_err());
    restore_manager(profile, input, package, root, "missing")?;
    assert!(check_manager_file(&target, original)?);
    assert_eq!(fs::read(backup)?, b"untrusted");
    crate::runtime::verify(profile, root)
}

fn compare_directory(
    root: &Path,
    reference: &Path,
    relative: &Path,
    matched: &mut Vec<PathBuf>,
    kept: &mut Vec<PathBuf>,
    folders: &mut Vec<PathBuf>,
) -> Result<()> {
    for entry in fs::read_dir(root.join(relative))? {
        let entry = entry?;
        let path = relative.join(entry.file_name());
        let metadata = entry.metadata()?;
        ensure!(
            metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0,
            "目录中有重解析点 {}",
            path.display()
        );
        if metadata.is_dir() {
            compare_directory(root, reference, &path, matched, kept, folders)?;
            if reference.join(&path).is_dir() {
                folders.push(path);
            }
        } else if reference.join(&path).is_file() && same_file(root, reference, &path)? {
            matched.push(path);
        } else {
            kept.push(path);
        }
    }
    Ok(())
}

fn generated_data(path: &Path) -> bool {
    if matches!(
        path.to_str(),
        Some(
            r"MiService\login_report.ini" | r"MiService\SSO_SDK.ini" | r"MiSmartShare\storage.lyra"
        )
    ) {
        return true;
    }
    if path.parent() != Some(Path::new(r"MiService\Icon"))
        || path.extension().is_none_or(|ext| ext != "jpg")
    {
        return false;
    }
    path.file_stem()
        .and_then(|stem| stem.to_str())
        .is_some_and(|stem| {
            stem.len() == 36
                && stem.bytes().enumerate().all(|(index, byte)| {
                    if matches!(index, 8 | 13 | 18 | 23) {
                        byte == b'-'
                    } else {
                        byte.is_ascii_hexdigit()
                    }
                })
        })
}

#[test]
fn removal_preserves_modified_files_and_unknown_account_data() -> Result<()> {
    let root = std::env::temp_dir().join(format!("hf-cleanup-{}", std::process::id()));
    fs::create_dir(&root)?;
    let installed = root.join("installed");
    let original = root.join("original");
    for directory in [&installed, &original] {
        fs::create_dir(directory)?;
        fs::write(directory.join("same"), b"original")?;
        fs::write(directory.join("edited"), b"original")?;
    }
    fs::write(installed.join("edited"), b"modified")?;
    fs::write(installed.join("extra"), b"user")?;
    let mut matched = Vec::new();
    let mut kept = Vec::new();
    compare_directory(
        &installed,
        &original,
        Path::new(""),
        &mut matched,
        &mut kept,
        &mut Vec::new(),
    )?;
    finish_staging(&root, Ok(()))?;
    kept.sort();
    assert_eq!(matched, [PathBuf::from("same")]);
    assert_eq!(kept, [PathBuf::from("edited"), PathBuf::from("extra")]);
    assert!(generated_data(Path::new(
        r"MiService\Icon\12345678-1234-1234-1234-123456789abc.jpg"
    )));
    assert!(!generated_data(Path::new(r"MiService\Icon\other.jpg")));
    assert!(!generated_data(Path::new(r"MiService\Logs\user.txt")));
    Ok(())
}

#[test]
fn removal_compares_open_plugin_database_and_preserves_edits() -> Result<()> {
    let root = std::env::temp_dir().join(format!("hf-database-{}", std::process::id()));
    fs::create_dir(&root)?;
    let reference = root.join("original");
    let path = Path::new(r"Plugins\data\rubbish.db");
    let current = root.join(path);
    fs::create_dir_all(root.join(r"Plugins\data"))?;
    fs::create_dir_all(reference.join(r"Plugins\data"))?;
    fs::write(&current, b"original")?;
    fs::write(reference.join(path), b"original")?;
    let writer = File::options().write(true).open(&current)?;
    let matched = same_file(&root, &reference, path);
    fs::write(&current, b"modified")?;
    let modified = same_file(&root, &reference, path);
    drop(writer);
    finish_staging(&root, Ok(()))?;
    assert!(matched?);
    assert!(!modified?);
    Ok(())
}

fn same_file(root: &Path, reference: &Path, path: &Path) -> Result<bool> {
    let current = root.join(path);
    let mut installed = if path == Path::new(r"Plugins\data\rubbish.db") {
        // The OEM database stays open for writing until reboot. Lock its bytes
        // during comparison without denying the existing handle.
        let database = File::options()
            .read(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
            .open(&current)?;
        database.try_lock_shared()?;
        database
    } else {
        File::options()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .open(&current)?
    };
    let mut source = File::open(reference.join(path))?;
    if installed.metadata()?.len() != source.metadata()?.len() {
        return Ok(false);
    }
    let mut left = [0u8; 65536];
    let mut right = [0u8; 65536];
    loop {
        let count = installed.read(&mut left)?;
        if count == 0 {
            return Ok(true);
        }
        source.read_exact(&mut right[..count])?;
        if left[..count] != right[..count] {
            return Ok(false);
        }
    }
}

pub(crate) fn move_on_restart(path: &Path, destination: Option<&Path>) -> Result<()> {
    use windows_sys::Win32::Storage::FileSystem::MOVEFILE_DELAY_UNTIL_REBOOT;
    move_file(path, destination, MOVEFILE_DELAY_UNTIL_REBOOT)
}

fn move_file(path: &Path, destination: Option<&Path>, flags: u32) -> Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::MoveFileExW;
    let wide = |file: &Path| {
        file.as_os_str()
            .encode_wide()
            .chain([0])
            .collect::<Vec<_>>()
    };
    let name = wide(path);
    let target = destination.map(wide);
    let next = target
        .as_ref()
        .map_or(std::ptr::null(), |dest| dest.as_ptr());
    if unsafe { MoveFileExW(name.as_ptr(), next, flags) } == 0 {
        return Err(std::io::Error::last_os_error()).with_context(|| path.display().to_string());
    }
    Ok(())
}

pub fn uninstall(
    profile: Profile,
    input: &mut File,
    installer: &Installer,
    action: &str,
) -> Result<bool> {
    let apply = action != "uninstall-preview";
    let full = action == "uninstall-full";
    crate::progress::next("验证托管运行时路径、版本和签名");
    let mut pending = false;
    let original = crate::runtime::managed(profile)?;
    let base = original.parent().unwrap();
    let previous = crate::removal::Removal::load(&original)?;
    ensure!(
        previous.is_none() || !apply || full,
        "请继续完成上次完整卸载"
    );
    let renamed = !original.try_exists()?;
    let root = if renamed {
        previous
            .as_ref()
            .context("运行时目录不存在")?
            .retained(&original)
    } else {
        original.clone()
    };
    let expected = fs::canonicalize(crate::runtime::program_files()?)?
        .join(r"HyperFluent\Runtime")
        .join(root.file_name().unwrap());
    ensure!(fs::canonicalize(&root)? == expected, "运行时目录已重定向");
    let installed = root.metadata()?.creation_time();
    let device_owned = match &previous {
        Some(record) => record.device,
        None => crate::services::owns(&root, "MiDeviceService")?,
    };
    if device_owned && (!apply || full) {
        crate::runtime::device_task(profile, &original, false)?;
    }
    if !renamed {
        crate::runtime::verify(profile, &root)
            .context("请先在「检查与修复」中恢复同版本原件，再卸载")?;
        if full || !apply {
            crate::services::vfs::cleanup(profile, &root, false)?;
        }
        crate::services::check_removal(profile, &root)?;
        crate::runtime::check_client_removal(profile)?;
        crate::direct::run(profile, "status")?;
        for group in ["camera-drivers", "cast-drivers", "pad-drivers"] {
            let state = crate::drivers::run(profile, group, "status", None)?;
            ensure!(
                crate::drivers::unmanaged(&state)
                    || matches!(state.as_str(), "installed" | "partial"),
                "驱动组 {group} 无法安全移除：{state}"
            );
        }
    }
    if apply && !full {
        crate::services::vfs::require_detached(profile, &root)?;
        crate::services::require_detached(&root)?;
    }
    let parent = if apply {
        base.to_owned()
    } else {
        std::env::temp_dir()
    };
    let staging = parent.join(format!(".hyperfluent-check-{}", std::process::id()));
    fs::create_dir(&staging)?;
    let reference = staging.join("original");
    crate::progress::next("从原始安装包提取文件用于比对");
    let mut matched = Vec::new();
    let mut kept = Vec::new();
    let mut folders = Vec::new();
    let mut netfilter = None;
    let result = deploy(profile, input, installer, &reference).and_then(|()| {
        if full && device_owned {
            netfilter =
                crate::services::netfilter::Removal::prepare(profile, &root, &reference, renamed)?;
        }
        let services = root.join("MiService");
        if services.is_dir() {
            let device = services.join("MiDeviceService").is_dir();
            let account = renamed || !device || services.join("MiService.exe").is_file();
            deploy_services(profile, input, installer, &reference, account, device)?;
        }
        crate::progress::next("逐项比对运行时文件，保留用户修改");
        compare_directory(
            &root,
            &reference,
            Path::new(""),
            &mut matched,
            &mut kept,
            &mut folders,
        )
    });
    if full && result.is_ok() {
        kept.retain(|path| {
            if generated_data(path) && !reference.join(path).exists() {
                matched.push(path.clone());
                false
            } else {
                true
            }
        });
        let icons = PathBuf::from(r"MiService\Icon");
        if root.join(&icons).is_dir() && !folders.contains(&icons) {
            folders.insert(0, icons);
        }
    }
    finish_staging(&staging, result)?;
    let record = if full && previous.is_none() {
        let account = crate::services::owns(&root, "MiService")?
            && crate::runtime::clients(profile, "status")? == "registered";
        Some(crate::removal::Removal::begin(
            &root,
            account,
            device_owned,
        )?)
    } else {
        previous
    };
    let retained = match &record {
        Some(entry) => entry.retained(&original),
        None => parent.join(format!("{}-保留-{}", profile.version, std::process::id())),
    };
    if apply && !renamed {
        ensure!(!retained.try_exists()?, "保留目录已存在");
        if let Some(entry) = &record {
            crate::progress::next("核对账号和设备服务归属并检查局域网配置还原");
            pending |= crate::services::vfs::cleanup(profile, &root, true)? == "pending";
            pending |= crate::services::remove_owned(profile, &root)?;
            crate::progress::next("移除托管直连规则");
            crate::direct::run(profile, "remove")?;
            crate::progress::next("清理本次部署生成的小米服务日志");
            pending |=
                crate::logs::remove(root.metadata()?.created()?, entry.account, entry.device)?;
        }
        for group in ["camera-drivers", "cast-drivers", "pad-drivers"] {
            crate::progress::next(&format!(
                "核对并卸载驱动 · {}",
                crate::progress::driver(group)
            ));
            let mut state = crate::drivers::run(profile, group, "status", None)?;
            if full && matches!(state.as_str(), "installed" | "partial") {
                state = crate::drivers::run(profile, group, "remove", None)
                    .with_context(|| format!("移除驱动失败：{group}"))?;
            }
            pending |= full && state == "pending";
            ensure!(
                crate::drivers::unmanaged(&state),
                "请先检查并移除托管互联驱动：{group}"
            );
        }
        crate::progress::next("确认直连规则已移除");
        ensure!(
            crate::direct::run(profile, "status")? == "missing",
            "请先移除直连规则"
        );
        crate::progress::next("移除托管的管家和账号组件登记");
        crate::runtime::clients(profile, "remove")?;
    }
    if apply {
        if record.as_ref().is_some_and(|entry| entry.device) {
            // The task still targets the original path even after a partial cleanup renamed it.
            crate::runtime::device_task(profile, &original, true)
                .context("无法核对或移除托管设备服务的 XiaomiPCHostTask 登录任务")?;
        }
        if let Some(filter) = netfilter {
            pending |= filter.apply(profile, &root)?;
            kept.retain(|path| path != Path::new(crate::services::netfilter::RECORD));
            matched.push(PathBuf::from(crate::services::netfilter::RECORD));
        }
        let working = if renamed {
            &retained
        } else {
            match fs::rename(&root, &retained) {
                Ok(()) => &retained,
                Err(error) if full && error.raw_os_error() == Some(32) => {
                    move_on_restart(&root, Some(&retained))?;
                    pending = true;
                    &root
                }
                Err(error) => return Err(error).context("无法卸载，请先退出运行时"),
            }
        };
        let mut deferred = std::collections::HashSet::new();
        crate::progress::next(&format!(
            "清理 {} 个已核对的文件，安排重启后删除占用项",
            matched.len()
        ));
        for path in &matched {
            let file = working.join(path);
            if working == &original {
                // A pending directory move must leave the signed tree usable until reboot.
                move_on_restart(&retained.join(path), None)?;
                deferred.insert(file);
                continue;
            }
            if let Err(error) = fs::remove_file(&file) {
                if !full || !matches!(error.raw_os_error(), Some(5 | 32)) {
                    return Err(error).with_context(|| {
                        format!("未完成清理，剩余文件位于 {}", working.display())
                    });
                }
                move_on_restart(&retained.join(path), None)?;
                deferred.insert(file);
                pending = true;
            }
        }
        for path in folders.iter().map(Some).chain([None]) {
            let folder = path.map_or_else(|| working.clone(), |part| working.join(part));
            if full
                && path.is_none()
                && working != &original
                && fs::read_dir(&folder)?.next().is_none()
            {
                break;
            }
            if fs::read_dir(&folder)?.next().is_none() && working != &original {
                fs::remove_dir(folder)?;
            } else if full
                && fs::read_dir(&folder)?
                    .all(|entry| entry.is_ok_and(|item| deferred.contains(&item.path())))
            {
                let target = path.map_or_else(|| retained.clone(), |part| retained.join(part));
                move_on_restart(&target, None)?;
                deferred.insert(folder);
            }
        }
        if full {
            fs::remove_file(crate::removal::journal(&original))?;
            if working != &original && fs::read_dir(working)?.next().is_none() {
                fs::remove_dir(working)?;
            }
        }
        if full && fs::read_dir(&parent)?.next().is_none() {
            fs::remove_dir(&parent)?;
        } else if deferred.contains(working) {
            // MSI removes App before reboot. Queue Runtime and HyperFluent after the version
            // directory, so Windows removes them only if they are then empty.
            move_on_restart(&parent, None)?;
            move_on_restart(parent.parent().unwrap(), None)?;
        }
    }
    println!(
        "{}",
        serde_json::json!({
            "applied": apply, "matched": matched.len(), "preserved": kept,
            "retained": apply.then_some(retained), "installed": installed,
            "resuming": record.is_some(), "ownedAccount": record.is_some_and(|entry| entry.account)
        })
    );
    Ok(pending)
}

pub fn extract(
    input: &mut File,
    installer: &Installer,
    components: &[Component],
    ids: &[String],
    output: &Path,
) -> Result<()> {
    ensure!(!components.is_empty(), "此运行时版本仅支持清单查看");
    ensure!(!ids.is_empty(), "请指定组件");
    let mut selected = Vec::new();
    for id in ids {
        let component = components
            .iter()
            .find(|item| item.id == id)
            .with_context(|| format!("未知组件 {id}"))?;
        selected.push(component);
    }
    fs::create_dir(output).with_context(|| format!("需要全新的输出目录 {}", output.display()))?;
    for name in installer.archives.keys() {
        let group: Vec<_> = selected
            .iter()
            .filter(|item| item.archive == name)
            .collect();
        if group.is_empty() {
            continue;
        }
        let destination = output.join(group[0].directory);
        let members: Vec<_> = group
            .iter()
            .map(|item| item.member.replace('\\', "/"))
            .collect();
        unpack(input, installer, name, &destination, &members)?;
        for item in group {
            let path = output.join(&item.path);
            crate::trust::open_verified(&path)
                .with_context(|| format!("提取文件验证失败 {}", path.display()))?;
        }
    }
    Ok(())
}
