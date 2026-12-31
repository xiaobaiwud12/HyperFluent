#[path = "../src/digest.rs"]
mod digest;
#[path = "../src/osd.rs"]
mod osd;
use std::ffi::OsString;
use std::os::windows::ffi::OsStringExt;
use std::os::windows::process::CommandExt;
use std::path::PathBuf;
use std::process::Command;
use std::ptr::null_mut;
use windows_sys::Win32::System::SystemInformation::GetSystemDirectoryW;
use windows_sys::Win32::Foundation::{
    ERROR_INSTALL_FAILURE, ERROR_INSTALL_USEREXIT, ERROR_SUCCESS, ERROR_SUCCESS_REBOOT_REQUIRED,
};
use windows_sys::Win32::System::ApplicationInstallationAndServicing::{
    MSIHANDLE, MSIRUNMODE_REBOOTATEND, MsiGetPropertyW, MsiSetMode,
};
use windows_sys::Win32::UI::Shell::{CSIDL_PROGRAM_FILES, SHGetFolderPathW};
use windows_sys::core::w;

fn supplement_osd() -> anyhow::Result<()> {
    let mut folder = [0u16; 260];
    let hr = unsafe {
        SHGetFolderPathW(null_mut(), CSIDL_PROGRAM_FILES as i32, null_mut(), 0, folder.as_mut_ptr())
    };
    anyhow::ensure!(hr == 0, "Program Files");
    let end = folder.iter().position(|c| *c == 0).unwrap();
    let program_files = PathBuf::from(OsString::from_wide(&folder[..end]));
    let base = std::fs::canonicalize(program_files)?.join(r"HyperFluent\Runtime");
    for profile in osd::profiles()? {
        let root = base.join(profile.version);
        let image = root.join(r"res\Image");
        if image.join("OSD_resource.7z").try_exists()? {
            anyhow::ensure!(std::fs::canonicalize(&image)? == image, "OSD path redirected");
            osd::expand(&root, profile.version)?;
        }
    }
    Ok(())
}

#[unsafe(no_mangle)]
pub extern "system" fn SupplementOsd(_session: MSIHANDLE) -> u32 {
    match supplement_osd() {
        Ok(()) => ERROR_SUCCESS,
        Err(_) => ERROR_INSTALL_FAILURE,
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn CompleteUninstall(session: MSIHANDLE) -> u32 {
    let mut folder = [0u16; 260];
    let mut level = [0u16; 2];
    let mut length = level.len() as u32;
    unsafe {
        if SHGetFolderPathW(
            null_mut(),
            CSIDL_PROGRAM_FILES as i32,
            null_mut(),
            0,
            folder.as_mut_ptr(),
        ) != 0
            || MsiGetPropertyW(session, w!("UILevel"), level.as_mut_ptr(), &mut length)
                != ERROR_SUCCESS
            || !(50..=53).contains(&level[0])
        {
            return ERROR_INSTALL_FAILURE;
        }
    }
    let end = folder.iter().take_while(|unit| **unit != 0).count();
    let app = PathBuf::from(OsString::from_wide(&folder[..end])).join(r"HyperFluent\App");
    let child = Command::new(app.join("HyperFluent.Desktop.exe"))
        .current_dir(app)
        .arg("--msi-uninstall")
        .arg(OsString::from_wide(&level[..1]))
        .status();
    match child
        .ok()
        .and_then(|status| status.code())
        .map(|code| code as u32)
    {
        Some(ERROR_SUCCESS) => ERROR_SUCCESS,
        Some(ERROR_INSTALL_USEREXIT) => ERROR_INSTALL_USEREXIT,
        Some(ERROR_SUCCESS_REBOOT_REQUIRED) => unsafe {
            MsiSetMode(session, MSIRUNMODE_REBOOTATEND, 1)
        },
        _ => ERROR_INSTALL_FAILURE,
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn PrepareInstall(_session: MSIHANDLE) -> u32 {
    let mut folder = [0u16; 260];
    unsafe {
        if SHGetFolderPathW(
            null_mut(),
            CSIDL_PROGRAM_FILES as i32,
            null_mut(),
            0,
            folder.as_mut_ptr(),
        ) != 0
        {
            return ERROR_SUCCESS;
        }
    }
    let end = folder.iter().take_while(|unit| **unit != 0).count();
    let app = PathBuf::from(OsString::from_wide(&folder[..end]))
        .join(r"HyperFluent\App\HyperFluent.Desktop.exe");
    if !app.exists() {
        return ERROR_SUCCESS;
    }
    let mut system = [0u16; 260];
    let length = unsafe { GetSystemDirectoryW(system.as_mut_ptr(), system.len() as u32) } as usize;
    if length == 0 || length >= system.len() {
        return ERROR_INSTALL_FAILURE;
    }
    let powershell = PathBuf::from(OsString::from_wide(&system[..length]))
        .join(r"WindowsPowerShell\v1.0\powershell.exe");
    let status = Command::new(powershell)
        .creation_flags(0x08000000)
        .env("HF_INSTALLED_APP", &app)
        .args(["-NoProfile", "-NonInteractive", "-Command", r#"
            $ErrorActionPreference = 'Stop'
            $app = $env:HF_INSTALLED_APP
            $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
            $running = [Diagnostics.Process]::GetProcessesByName('HyperFluent.Desktop') |
                Where-Object { $_.SessionId -eq $session -and $_.MainModule.FileName -eq $app }
            if (!$running) { exit 0 }
            if ([version][Diagnostics.FileVersionInfo]::GetVersionInfo($app).FileVersion -lt [version]'0.5.91.0') {
                foreach ($instance in $running) {
                    if (!$instance.HasExited) { $instance.Kill() }
                    if (!$instance.WaitForExit(5000)) { exit 1 }
                }
                exit 0
            }
            $helper = Start-Process -FilePath $app -WorkingDirectory (Split-Path -LiteralPath $app) -ArgumentList '--msi-prepare-install' -PassThru
            if (!$helper.WaitForExit(40000)) { $helper.Kill(); exit 1 }
            exit $helper.ExitCode
        "#])
        .status();
    match status {
        Ok(code) if code.success() => ERROR_SUCCESS,
        _ => ERROR_INSTALL_FAILURE,
    }
}
