use crate::{adapter::Profile, runtime, trust};
use anyhow::{Context, Result, bail, ensure};
use serde_json::json;
use std::io::Error;
use std::path::Path;
use std::process::Command;
use std::ptr::{null, null_mut};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{
    ERROR_SERVICE_DOES_NOT_EXIST, ERROR_SERVICE_MARKED_FOR_DELETE,
};
use windows_sys::Win32::System::Services::*;

pub(crate) mod handoff;
pub mod lan;
pub(crate) mod netfilter;
pub(crate) mod vfs;

const MICONT: (&str, &str) = ("micont_service", r"MiSmartShare\micont_service.exe");
const HANDOFF: (&str, &str) = ("handoff_service", r"MiSmartShare\handoff\handoff_svc.exe");

pub(crate) const SERVICES: &[(&str, &str)] = &[
    ("MiService", r"MiService\MiService.exe"),
    (
        "MiDeviceService",
        r"MiService\MiDeviceService\MiDeviceService.exe",
    ),
    ("XiaomiService", "XiaomiService.exe"),
    ("MAFSvr", r"MiSmartShare\MAFSvr.exe"),
    MICONT,
    ("DistributedService", r"MiSmartShare\DistributedService.exe"),
    HANDOFF,
    ("dist_service", r"MiSmartShare\dist_service.exe"),
    ("MiPlayCastService", r"MiSmartShare\MiPlayCastService.exe"),
];

fn protected(name: &str) -> bool {
    matches!(name, "MiService" | "MiDeviceService")
}

struct Handle(SC_HANDLE);

impl Drop for Handle {
    fn drop(&mut self) {
        unsafe { CloseServiceHandle(self.0) };
    }
}

fn check(success: i32) -> Result<()> {
    if success == 0 {
        return Err(Error::last_os_error().into());
    }
    Ok(())
}

impl Handle {
    fn open(&self, name: &str, access: u32) -> Result<Option<Handle>> {
        let wide: Vec<_> = name.encode_utf16().chain([0]).collect();
        let handle = unsafe {
            OpenServiceW(
                self.0,
                wide.as_ptr(),
                SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS | access,
            )
        };
        if !handle.is_null() {
            return Ok(Some(Handle(handle)));
        }
        let error = Error::last_os_error();
        if error.raw_os_error() == Some(ERROR_SERVICE_DOES_NOT_EXIST as i32) {
            return Ok(None);
        }
        Err(error.into())
    }

    fn configuration(&self) -> Result<(String, u32, Vec<String>)> {
        let mut buffer = [0usize; 8192 / size_of::<usize>()];
        let config = buffer.as_mut_ptr().cast::<QUERY_SERVICE_CONFIGW>();
        let mut needed = 0;
        unsafe {
            check(QueryServiceConfigW(
                self.0,
                config,
                size_of_val(&buffer) as u32,
                &mut needed,
            ))?;
            let start = (*config).lpBinaryPathName;
            let end = buffer.as_ptr().add(buffer.len()).cast::<u16>();
            let units = std::slice::from_raw_parts(start, end.offset_from(start) as usize);
            let count = units
                .iter()
                .position(|unit| *unit == 0)
                .context("服务路径无效")?;
            let command = String::from_utf16(&units[..count])?;
            let mut dependencies = Vec::new();
            let names = (*config).lpDependencies;
            if !names.is_null() {
                let mut units = std::slice::from_raw_parts(names, end.offset_from(names) as usize);
                while units.first() != Some(&0) {
                    let length = units
                        .iter()
                        .position(|unit| *unit == 0)
                        .context("服务依赖无效")?;
                    dependencies.push(String::from_utf16(&units[..length])?);
                    units = &units[length + 1..];
                }
            }
            Ok((command, (*config).dwStartType, dependencies))
        }
    }

    fn owned_start_type(&self, path: &Path) -> Result<Option<u32>> {
        let (command, start, _) = self.configuration()?;
        Ok(matches_path(&command, path).then_some(start))
    }

    fn process_status(&self) -> Result<SERVICE_STATUS_PROCESS> {
        let mut status = SERVICE_STATUS_PROCESS::default();
        let mut needed = 0;
        check(unsafe {
            QueryServiceStatusEx(
                self.0,
                SC_STATUS_PROCESS_INFO,
                (&raw mut status).cast(),
                size_of_val(&status) as u32,
                &mut needed,
            )
        })?;
        Ok(status)
    }

    fn state(&self) -> Result<u32> {
        Ok(self.process_status()?.dwCurrentState)
    }

    fn wait(&self, target: u32) -> Result<()> {
        let deadline = Instant::now() + Duration::from_secs(30);
        loop {
            let state = self.state()?;
            if state == target {
                return Ok(());
            }
            ensure!(
                matches!(state, SERVICE_STOP_PENDING | SERVICE_START_PENDING),
                "服务未达到目标状态，当前状态 {state}"
            );
            ensure!(Instant::now() < deadline, "服务状态切换超时");
            std::thread::sleep(Duration::from_millis(250));
        }
    }

    fn apply(&self, name: &str, path: &Path, action: &str) -> Result<()> {
        let access = match action {
            "start" if protected(name) => SERVICE_START,
            "remove" if protected(name) => 0x10000,
            "start" => SERVICE_START | SERVICE_CHANGE_CONFIG,
            "automatic" | "manual" => SERVICE_CHANGE_CONFIG,
            "stop" => SERVICE_STOP,
            "remove" => SERVICE_STOP | 0x10000,
            _ => bail!("未知服务操作"),
        };
        let mut service = self.open(name, access)?;
        let installing = service.is_none() && action == "start";
        let _verified;
        if matches!(action, "start" | "automatic") && name != "MiDeviceService" {
            _verified = trust::open_verified(path)?;
        }
        if installing {
            let status = Command::new(path)
                .current_dir(path.parent().unwrap())
                .arg(match name {
                    "MiPlayCastService" => "install",
                    "MiDeviceService" => "/Service",
                    _ => "/service",
                })
                .status()?;
            ensure!(status.success(), "官方注册程序返回 {status}");
            service = self.open(name, access)?;
            ensure!(service.is_some(), "官方程序未注册服务");
        }
        let Some(service) = service else {
            return Ok(());
        };
        let start_type = service
            .owned_start_type(path)?
            .context("同名服务属于其他安装")?;
        if protected(name) && action == "remove" {
            return check(unsafe { DeleteService(service.0) });
        }
        if (installing && !protected(name)) || matches!(action, "automatic" | "manual") {
            let mode = if action == "automatic" {
                SERVICE_AUTO_START
            } else {
                SERVICE_DEMAND_START
            };
            if start_type != mode {
                check(unsafe {
                    ChangeServiceConfigW(
                        service.0,
                        SERVICE_NO_CHANGE,
                        mode,
                        SERVICE_NO_CHANGE,
                        null(),
                        null(),
                        null_mut(),
                        null(),
                        null(),
                        null(),
                        null(),
                    )
                })?;
            }
            if !installing {
                return Ok(());
            }
        }
        let state = service.state()?;
        if action == "start" {
            if state == SERVICE_STOPPED {
                check(unsafe { StartServiceW(service.0, 0, null()) })?;
            }
            if name == HANDOFF.0 {
                service.wait(SERVICE_RUNNING).context(
                    "应用接力未就绪。如持续显示「启动中」超过 3 分钟，请选择「修复应用接力」",
                )?;
            } else {
                service.wait(SERVICE_RUNNING)?;
            }
            if name == "MiDeviceService" {
                ensure!(
                    service.owned_start_type(path)? == Some(SERVICE_AUTO_START),
                    "小米设备服务未按原厂设置自动启动"
                );
            }
            return Ok(());
        }
        if state != SERVICE_STOPPED && state != SERVICE_STOP_PENDING {
            check(unsafe {
                ControlService(
                    service.0,
                    SERVICE_CONTROL_STOP,
                    &mut SERVICE_STATUS::default(),
                )
            })?;
        }
        service.wait(SERVICE_STOPPED)?;
        if action == "remove" {
            check(unsafe { DeleteService(service.0) })?;
        }
        Ok(())
    }
}

fn matches_path(command: &str, path: &Path) -> bool {
    let expected = path.to_string_lossy();
    command.eq_ignore_ascii_case(&expected)
        || command
            .strip_prefix('"')
            .and_then(|rest| rest.split_once('"'))
            .is_some_and(|(exe, args)| {
                exe.eq_ignore_ascii_case(&expected) && (args.is_empty() || args.starts_with(' '))
            })
}

#[test]
fn service_ownership_requires_the_exact_managed_executable() {
    let managed = Path::new(r"C:\Program Files\HyperFluent\Runtime\A\svc.exe");
    assert!(matches_path(r#""C:\Program Files\HYPERFLUENT\Runtime\A\svc.exe" /service"#, managed));
    assert!(matches_path(managed.to_str().unwrap(), managed));
    for command in [
        r"C:\Program Files\MI\XiaomiPCManager\A\svc.exe",
        r"C:\Program Files\HyperFluent\Runtime\B\svc.exe",
        r#""C:\Program Files\HyperFluent\Runtime\A\svc.exe".bak"#,
    ] {
        assert!(!matches_path(command, managed));
    }
    assert!(INTERCONNECT.iter().all(|name| !protected(name)));
    assert!(protected("MiService") && protected("MiDeviceService"));
}

fn service_key_time(path: *const u16) -> Result<Option<u64>> {
    use windows_sys::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_SUCCESS, FILETIME};
    use windows_sys::Win32::System::Registry::*;
    let mut key = null_mut();
    let mut time = FILETIME::default();
    unsafe {
        let result = RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            path,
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

fn connect() -> Result<Handle> {
    let scm = unsafe { OpenSCManagerW(null(), null(), SC_MANAGER_CONNECT) };
    if scm.is_null() {
        return Err(Error::last_os_error().into());
    }
    Ok(Handle(scm))
}

pub fn owns(root: &Path, name: &str) -> Result<bool> {
    let Some(service) = connect()?.open(name, 0)? else {
        return Ok(false);
    };
    let member = SERVICES
        .iter()
        .find(|item| item.0 == name)
        .context("未知服务")?
        .1;
    Ok(service.owned_start_type(&root.join(member))?.is_some())
}

pub fn remove_owned(profile: Profile, root: &Path) -> Result<bool> {
    lan::require_no_mipc_record(root)?;
    if lan::managed(root)? {
        lan::run(profile, "restore")?;
    }
    let _lock = lan::lock(root)?;
    let manager = connect()?;
    let mut pending = false;
    for &(name, member) in SERVICES.iter().rev() {
        crate::progress::next(&format!("核对并移除托管服务 · {name}"));
        let path = root.join(member);
        let Some(service) = manager.open(name, 0)? else {
            continue;
        };
        if service.owned_start_type(&path)?.is_none() {
            continue;
        }
        if let Err(error) = manager.apply(name, &path, "remove") {
            if error.downcast_ref::<Error>().and_then(Error::raw_os_error)
                != Some(ERROR_SERVICE_MARKED_FOR_DELETE as i32)
            {
                return Err(error).with_context(|| format!("移除 {name}"));
            }
            pending = true;
        }
        if protected(name) && service.state()? != SERVICE_STOPPED {
            pending = true;
        }
    }
    Ok(pending)
}

pub fn require_detached(root: &Path) -> Result<()> {
    ensure!(
        !root.join(lan::MIPC_RECORD).try_exists()?,
        "托管目录中仍有 MIPCPlus 的局域网修复记录"
    );
    ensure!(!lan::managed(root)?, "请先还原局域网启动配置");
    let manager = connect()?;
    for &(name, member) in SERVICES {
        if let Some(service) = manager.open(name, 0)? {
            ensure!(
                service.owned_start_type(&root.join(member))?.is_none(),
                "请先移除服务 {name}"
            );
        }
    }
    Ok(())
}

pub(crate) const INTERCONNECT: [&str; 6] = [
    "XiaomiService",
    "MAFSvr",
    "micont_service",
    "DistributedService",
    "handoff_service",
    "dist_service",
];

pub fn check_new_install() -> Result<()> {
    let official = runtime::program_files()?.join("MI").join("XiaomiPCManager");
    for &profile in crate::adapter::PROFILES.iter() {
        ensure!(
            !official
                .join(profile.version)
                .join("XiaomiPCManager.exe")
                .try_exists()?,
            "已安装原版管家 {}",
            profile.version
        );
        ensure!(
            !runtime::managed(profile)?.try_exists()?,
            "已有托管运行时 {}",
            profile.version
        );
    }
    let manager = connect()?;
    for name in INTERCONNECT {
        ensure!(manager.open(name, 0)?.is_none(), "已存在服务 {name}");
    }
    Ok(())
}

pub fn require_missing(name: &str) -> Result<()> {
    ensure!(connect()?.open(name, 0)?.is_none(), "已存在 {name}，未覆盖");
    Ok(())
}

pub fn start_interconnect(profile: Profile) -> Result<()> {
    run(profile, "start", &INTERCONNECT.map(str::to_owned), None)
}

pub fn run(
    profile: Profile,
    action: &str,
    targets: &[String],
    confirmed: Option<&str>,
) -> Result<()> {
    if action == "repair-handoff" {
        let [pid] = targets else {
            bail!("需要检查时的应用接力进程号");
        };
        return handoff::repair(profile, pid.parse().context("应用接力进程号无效")?, confirmed);
    }
    if confirmed.is_some() {
        ensure!(
            matches!(action, "start" | "automatic")
                && targets
                    .iter()
                    .all(|name| INTERCONNECT.contains(&name.as_str())),
            "管家 DLL 确认仅适用于启动互联服务"
        );
    }
    let root = runtime::managed(profile)?;
    let manager = connect()?;
    if action != "status" {
        ensure!(!targets.is_empty(), "请选择服务");
        let _lock = lan::lock(&root)?;
        if matches!(action, "automatic" | "manual" | "remove")
            && targets
                .iter()
                .any(|name| lan::MEMBERS.contains(&name.as_str()) || name == "MiService")
        {
            lan::require_no_mipc_record(&root)?;
            ensure!(!lan::managed(&root)?, "请先还原局域网启动配置");
        }
        let mut selected = Vec::new();
        for &(name, member) in SERVICES {
            if targets.iter().any(|target| target == name) {
                ensure!(
                    !protected(name) || matches!(action, "start" | "remove"),
                    "{name} 由原厂保护，只支持启动和移除注册"
                );
                let path = root.join(member);
                if let Some(service) = manager.open(name, 0)? {
                    ensure!(
                        service.owned_start_type(&path)?.is_some(),
                        "{name} 属于其他安装"
                    );
                } else {
                    ensure!(!matches!(action, "manual" | "automatic"), "{name} 尚未注册");
                }
                selected.push((name, path));
            }
        }
        ensure!(targets.len() == selected.len(), "未知或重复的服务名");
        let _device;
        let _osd;
        if matches!(action, "start" | "automatic") {
            let device = selected.iter().find(|(name, _)| *name == "MiDeviceService");
            if let Some((_, path)) = device {
                _device = runtime::verify_device_service(profile, path)?;
                _osd = runtime::verify_osd(profile, &root)?;
            }
            if targets.iter().any(|target| target == "MiService") {
                runtime::clients(profile, "register")?;
            } else if let Some(digest) = confirmed {
                runtime::verify_interconnect(profile, &root, digest)?;
            } else {
                runtime::verify(profile, &root)?;
                if device.is_some() {
                    runtime::register_manager(profile, &root)?;
                }
            }
        } else {
            selected.reverse();
        }
        for (name, path) in selected {
            if action == "start" {
                crate::progress::next(&format!("注册并启动服务 · {name}"));
            }
            manager
                .apply(name, &path, action)
                .with_context(|| format!("{name} {action}"))?;
        }
    }
    let mut results = Vec::new();
    let managed_lan = lan::managed(&root)?;
    let mipc_record = lan::mipc_record(&root)?;
    for &(name, member) in SERVICES {
        let service = manager.open(name, 0)?;
        let start_type = match &service {
            Some(handle) => handle.owned_start_type(&root.join(member))?,
            None => None,
        };
        let mut pending_pid = None;
        let state = match service {
            None => "missing",
            Some(_) if start_type.is_none() => "external",
            Some(handle) => {
                let status = handle.process_status()?;
                match status.dwCurrentState {
                    SERVICE_RUNNING => "running",
                    SERVICE_STOPPED => "stopped",
                    SERVICE_START_PENDING => {
                        if name == HANDOFF.0 && handoff::pending(&status, status.dwProcessId) {
                            pending_pid = Some(status.dwProcessId);
                        }
                        "starting"
                    }
                    SERVICE_STOP_PENDING => "stopping",
                    _ => "paused",
                }
            }
        };
        results.push(json!({"name": name, "state": state, "startType":start_type,
            "pendingHandoffPid":pending_pid,
            "lanManaged": managed_lan && lan::MEMBERS.contains(&name),
            "mipcLanRecord": mipc_record.as_ref().filter(|_| lan::MEMBERS.contains(&name))}));
    }
    println!("{}", json!(results));
    Ok(())
}

pub fn check_removal(profile: Profile, root: &Path) -> Result<()> {
    lan::preflight(profile, root)?;
    for &(name, member) in SERVICES {
        if owns(root, name)? {
            trust::open_verified(&root.join(member)).with_context(|| format!("核对 {name}"))?;
        }
    }
    Ok(())
}
