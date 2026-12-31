use crate::{adapter::Profile, trust};
use anyhow::{Context, Result, ensure};
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::ptr::null_mut;
use windows_sys::Win32::Storage::FileSystem::{
    GetFileVersionInfoSizeW, GetFileVersionInfoW, VS_FIXEDFILEINFO, VerQueryValueW,
};
use windows_sys::Win32::UI::Shell::{CSIDL_PROGRAM_FILES, SHGetFolderPathW};

pub fn program_files() -> Result<PathBuf> {
    shell_folder(CSIDL_PROGRAM_FILES)
}

pub fn shell_folder(folder: u32) -> Result<PathBuf> {
    let mut path = [0u16; 260];
    let status =
        unsafe { SHGetFolderPathW(null_mut(), folder as i32, null_mut(), 0, path.as_mut_ptr()) };
    ensure!(status == 0, "无法定位系统目录 {folder} 0x{status:08X}");
    let length = path
        .iter()
        .position(|unit| *unit == 0)
        .context("系统路径无效")?;
    Ok(PathBuf::from(String::from_utf16(&path[..length])?))
}

pub fn managed(profile: Profile) -> Result<PathBuf> {
    Ok(program_files()?
        .join(r"HyperFluent\Runtime")
        .join(profile.version))
}

pub(crate) const MANAGER_DLL: &str = "XiaomiPCManager.dll";

pub fn verify(profile: Profile, root: &Path) -> Result<()> {
    verify_with_manager(profile, root, &root.join(MANAGER_DLL))
}

// Only the desktop connection can ask the user about the control-center DLL.
// All other required files must pass before reporting that choice.
pub(crate) fn check_connection(profile: Profile, root: &Path) -> Result<Option<String>> {
    verify_components(profile, root)?;
    Ok(verify_manager(&root.join(MANAGER_DLL))
        .err()
        .map(|error| format!("{error:#}")))
}

pub(crate) fn verify_interconnect(profile: Profile, root: &Path, digest: &str) -> Result<()> {
    verify_components(profile, root)?;
    ensure!(
        crate::stage::check_manager_file(&root.join(MANAGER_DLL), digest)?,
        "未找到 {MANAGER_DLL}"
    );
    Ok(())
}

// Preflight a replacement against the installed client and every other required file.
pub(crate) fn verify_with_manager(profile: Profile, root: &Path, dll: &Path) -> Result<()> {
    verify_components(profile, root)?;
    verify_manager(dll)
}

fn verify_manager(dll: &Path) -> Result<()> {
    trust::open_verified(dll).with_context(|| format!("运行时文件检查失败 {MANAGER_DLL}"))?;
    Ok(())
}

fn verify_components(profile: Profile, root: &Path) -> Result<()> {
    let client = root.join("XiaomiPCManager.exe");
    let _verified = trust::open_verified(&client)?;
    let version = file_version(&client)?;
    ensure!(version == profile.version, "不支持此客户端版本 {version}");
    for name in [
        "XiaomiHost.exe",
        "xpmcli.exe",
        r"MiSmartShare\MiSmartShareHost.exe",
        r"MiSmartShare\MiDropTransfer.dll",
    ] {
        trust::open_verified(&root.join(name))
            .with_context(|| format!("运行时文件检查失败 {name}"))?;
        if name.ends_with(".exe") {
            ensure!(
                file_version(&root.join(name))? == profile.version,
                "运行时组件版本不匹配 {name}"
            );
        }
    }
    Ok(())
}

pub(crate) fn verify_device_service(
    profile: Profile,
    executable: &Path,
) -> Result<[std::fs::File; 2]> {
    let (service, _) = trust::open_verified(executable)?;
    ensure!(
        file_version(executable)? == profile.service,
        "小米设备服务版本不匹配，管家 {} 需要 {}",
        profile.version,
        profile.service
    );
    let (entry, _) = trust::open_verified(&executable.with_file_name("MiDeviceServiceEntry.dll"))?;
    Ok([service, entry])
}

pub(crate) fn verify_osd(profile: Profile, root: &Path) -> Result<[std::fs::File; 2]> {
    let utility = root.join("OSDUtility.exe");
    let (osd, _) = trust::open_verified(&utility)?;
    ensure!(
        file_version(&utility)? == profile.version,
        "小米屏幕提示组件版本不匹配"
    );
    let (launcher, _) = trust::open_verified(&root.join("OSDLauncher.exe"))?;
    Ok([osd, launcher])
}

pub fn clients(profile: Profile, action: &str) -> Result<String> {
    ensure!(
        matches!(action, "status" | "register" | "remove"),
        "未知安装登记操作"
    );
    let root = managed(profile)?;
    let _service;
    let _privacy;
    if action == "register" {
        verify(profile, &root)?;
        let service = root.join(r"MiService\MiService.exe");
        _service = trust::open_verified(&service)?;
        ensure!(
            file_version(&service)? == profile.service,
            "账号服务版本不匹配"
        );
        _privacy = trust::open_verified(&root.join(r"MiService\MiServicePrivacy.exe"))?;
    }
    client_records(profile, &root, action, profile.service)
}

pub(crate) fn register_manager(profile: Profile, root: &Path) -> Result<()> {
    client_records(profile, root, "register", "")?;
    Ok(())
}

pub(crate) fn device_task(profile: Profile, root: &Path, apply: bool) -> Result<()> {
    let action = if apply {
        "remove-device-task"
    } else {
        "check-device-task"
    };
    client_records(profile, root, action, "")?;
    Ok(())
}

pub(crate) fn client_records(
    profile: Profile,
    root: &Path,
    action: &str,
    account_version: &str,
) -> Result<String> {
    let system = crate::stage::system_directory()?;
    let output = Command::new(system.join(r"WindowsPowerShell\v1.0\powershell.exe"))
        .current_dir(&system)
        .env(
            "PSModulePath",
            system.join(r"WindowsPowerShell\v1.0\Modules"),
        )
        .env("HF_RUNTIME_VERSION", profile.version)
        .env("HF_ACCOUNT_VERSION", account_version)
        .env("HF_MANAGED_ROOT", root)
        .env("HF_CLIENT_ACTION", action)
        .args([
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            include_str!("clients.ps1"),
        ])
        .output()
        .context("无法启动 Windows PowerShell")?;
    ensure!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    Ok(String::from_utf8(output.stdout)?.trim().to_owned())
}

fn file_version(path: &Path) -> Result<String> {
    let wide: Vec<_> = path.as_os_str().encode_wide().chain([0]).collect();
    let size = unsafe { GetFileVersionInfoSizeW(wide.as_ptr(), null_mut()) };
    ensure!(size > 0, "无法读取客户端版本信息");
    let mut bytes = vec![0u8; size as usize];
    let mut value = null_mut();
    let mut length = 0;
    unsafe {
        ensure!(
            GetFileVersionInfoW(wide.as_ptr(), 0, size, bytes.as_mut_ptr().cast()) != 0,
            "读取版本资源失败"
        );
        ensure!(
            VerQueryValueW(
                bytes.as_ptr().cast(),
                windows_sys::w!("\\"),
                &mut value,
                &mut length
            ) != 0
                && length as usize >= size_of::<VS_FIXEDFILEINFO>(),
            "版本资源无效"
        );
        let info = value.cast::<VS_FIXEDFILEINFO>().read_unaligned();
        let (high, low) = (info.dwFileVersionMS, info.dwFileVersionLS);
        Ok(format!(
            "{}.{}.{}.{}",
            high >> 16,
            high & 65535,
            low >> 16,
            low & 65535
        ))
    }
}
pub fn check_client_removal(profile: Profile) -> Result<()> {
    client_records(profile, &managed(profile)?, "check-remove", profile.service)?;
    Ok(())
}
