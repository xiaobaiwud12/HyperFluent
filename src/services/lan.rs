use super::{Handle, SERVICES, check, connect, matches_path};
use crate::{adapter::Profile, runtime, trust};
use anyhow::{Context, Result, bail, ensure};
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::collections::BTreeMap;
use std::fs::{self, File};
use std::io::Write;
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use std::ptr::{null, null_mut};
use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_DELETE_ON_CLOSE;
use windows_sys::Win32::System::Services::*;

pub(super) const MEMBERS: [&str; 4] = [
    "micont_service",
    "dist_service",
    "DistributedService",
    "handoff_service",
];
const RECORD: &str = ".hyperfluent-lan.json";
const PENDING: &str = ".hyperfluent-lan.pending";
pub(super) const MIPC_RECORD: &str = ".mipcm_continuity_services";

pub(super) fn mipc_record(root: &Path) -> Result<Option<PathBuf>> {
    let mi = runtime::program_files()?.join("MI");
    for directory in [
        root.to_owned(),
        mi.join("XiaomiPCManager"),
        mi.join("HyperConnect"),
        mi.join("PcContinuity"),
    ] {
        let path = directory.join(MIPC_RECORD);
        if path.try_exists()? {
            return Ok(Some(path));
        }
    }
    Ok(None)
}

pub(super) fn require_no_mipc_record(root: &Path) -> Result<()> {
    if let Some(path) = mipc_record(root)? {
        bail!("请先用 MIPCPlus 处理局域网修复记录：{}", path.display());
    }
    Ok(())
}

pub(super) fn managed(root: &Path) -> Result<bool> {
    Ok(root.join(RECORD).try_exists()? || root.join(PENDING).try_exists()?)
}

pub(super) fn lock(root: &Path) -> Result<File> {
    File::options()
        .write(true)
        .create_new(true)
        .share_mode(0)
        .custom_flags(FILE_FLAG_DELETE_ON_CLOSE)
        .open(root.join(".hyperfluent-services.lock"))
        .context("无法锁定托管服务配置，请检查管理员权限和其他操作")
}

#[derive(Clone, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Config {
    start: u32,
    delayed: bool,
    dependencies: Vec<String>,
}

impl Config {
    fn read(handle: &Handle, path: &Path) -> Result<Self> {
        let (command, start, dependencies) = handle.configuration()?;
        ensure!(matches_path(&command, path), "服务路径不属于托管目录");
        let mut info = SERVICE_DELAYED_AUTO_START_INFO::default();
        let mut needed = 0;
        check(unsafe {
            QueryServiceConfig2W(
                handle.0,
                SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
                (&raw mut info).cast(),
                size_of_val(&info) as u32,
                &mut needed,
            )
        })?;
        Ok(Self {
            start,
            delayed: info.fDelayedAutostart != 0,
            dependencies,
        })
    }

    fn adjusted(&self, name: &str, account: bool) -> Self {
        let mut dependencies = self.dependencies.clone();
        let parent = if name == MEMBERS[0] {
            "MiService"
        } else {
            MEMBERS[0]
        };
        if (name != MEMBERS[0] || account)
            && !dependencies
                .iter()
                .any(|item| item.eq_ignore_ascii_case(parent))
        {
            dependencies.push(parent.to_owned());
        }
        Self {
            start: SERVICE_AUTO_START,
            delayed: true,
            dependencies,
        }
    }

    fn set(&self, handle: &Handle) -> Result<()> {
        let names: Vec<u16> = self
            .dependencies
            .join("\0")
            .encode_utf16()
            .chain([0, 0])
            .collect();
        check(unsafe {
            ChangeServiceConfigW(
                handle.0,
                SERVICE_NO_CHANGE,
                self.start,
                SERVICE_NO_CHANGE,
                null(),
                null(),
                null_mut(),
                names.as_ptr(),
                null(),
                null(),
                null(),
            )
        })?;
        let delay = SERVICE_DELAYED_AUTO_START_INFO {
            fDelayedAutostart: self.delayed.into(),
        };
        check(unsafe {
            ChangeServiceConfig2W(
                handle.0,
                SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
                (&raw const delay).cast(),
            )
        })
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Saved {
    account: bool,
    original: BTreeMap<String, Config>,
}

struct Service<'a> {
    handle: Handle,
    path: std::path::PathBuf,
    name: &'a str,
    current: Config,
    target: Config,
}

impl Service<'_> {
    fn write(&self, rollback: bool, started: &mut bool) -> Result<()> {
        let live = Config::read(&self.handle, &self.path)?;
        let (before, after) = if rollback {
            (&self.target, &self.current)
        } else {
            (&self.current, &self.target)
        };
        if rollback && live == *after {
            return Ok(());
        }
        ensure!(
            live == *before
                || (rollback
                    && live.start == before.start
                    && live.dependencies == before.dependencies),
            "配置已被其他程序修改"
        );
        if live == *after {
            return Ok(());
        }
        *started = true;
        after.set(&self.handle)?;
        ensure!(
            Config::read(&self.handle, &self.path)? == *after,
            "服务配置读回不符"
        );
        Ok(())
    }
}

fn store(path: &Path, saved: &Saved) -> Result<()> {
    let temp = path.with_extension(format!("tmp-{}", std::process::id()));
    let mut file = File::create_new(&temp)?;
    let result = (|| -> Result<()> {
        file.write_all(&serde_json::to_vec(saved)?)?;
        file.sync_all()?;
        drop(file);
        fs::rename(&temp, path)?;
        Ok(())
    })();
    if result.is_err() {
        fs::remove_file(temp)?;
    }
    result
}

pub(super) fn running_pid(handle: &Handle) -> Result<u32> {
    let status = handle.process_status()?;
    ensure!(
        status.dwCurrentState == SERVICE_RUNNING && status.dwProcessId != 0,
        "服务未在运行"
    );
    Ok(status.dwProcessId)
}

pub(super) fn require_recoverable(root: &Path) -> Result<()> {
    require_no_mipc_record(root)?;
    ensure!(
        !root.join(PENDING).try_exists()?,
        "请先处理未完成的局域网修复"
    );
    Ok(())
}

pub fn recover(profile: Profile, expected_pid: u32) -> Result<()> {
    let root = runtime::managed(profile)?;
    let _lock = lock(&root)?;
    require_recoverable(&root)?;
    runtime::verify(profile, &root)?;
    let manager = connect()?;
    let mut members = Vec::new();
    for name in MEMBERS {
        let handle = manager
            .open(name, SERVICE_START | SERVICE_STOP)?
            .with_context(|| format!("{name} 未注册"))?;
        let path = root.join(SERVICES.iter().find(|entry| entry.0 == name).unwrap().1);
        let config = Config::read(&handle, &path)?;
        ensure!(
            matches!(config.start, SERVICE_AUTO_START | SERVICE_DEMAND_START),
            "{name} 不支持重新启动"
        );
        for dependency in &config.dependencies {
            if let Some(index) = MEMBERS
                .iter()
                .position(|item| item.eq_ignore_ascii_case(dependency))
            {
                ensure!(index < members.len(), "互联服务的依赖顺序已变化");
            }
        }
        let pid = running_pid(&handle).with_context(|| name)?;
        if name == MEMBERS[0] {
            ensure!(pid == expected_pid, "互联服务已重启，请重新检查");
        }
        let verified = trust::open_verified(&path)?;
        members.push((name, handle, pid, path, config, verified));
    }

    let mut stopped = Vec::new();
    let result: Result<()> = (|| {
        for (name, handle, pid, path, config, _) in members.iter().rev() {
            ensure!(
                running_pid(handle)? == *pid && Config::read(handle, path)? == *config,
                "{name} 已变化，请重新检查"
            );
            check(unsafe {
                ControlService(
                    handle.0,
                    SERVICE_CONTROL_STOP,
                    &mut SERVICE_STATUS::default(),
                )
            })
            .with_context(|| format!("停止 {name}"))?;
            stopped.push((name, handle, path, config));
            handle
                .wait(SERVICE_STOPPED)
                .with_context(|| format!("等待 {name} 停止"))?;
        }
        Ok(())
    })();
    let mut failures = Vec::new();
    for (name, handle, path, config) in stopped.into_iter().rev() {
        let resume: Result<()> = (|| {
            if handle.state()? == SERVICE_STOP_PENDING {
                handle.wait(SERVICE_STOPPED)?;
            }
            ensure!(
                Config::read(handle, path)? == *config,
                "配置已被其他程序修改"
            );
            if handle.state()? == SERVICE_STOPPED {
                check(unsafe { StartServiceW(handle.0, 0, null()) })?;
            }
            handle.wait(SERVICE_RUNNING)
        })();
        if let Err(error) = resume {
            failures.push(format!("{name} {error}"));
        }
    }
    if let Err(error) = result {
        failures.insert(0, format!("停止流程中断：{error:#}"));
    }
    ensure!(
        failures.is_empty(),
        "互联服务重启未完成：{}",
        failures.join("、")
    );
    println!("{}", json!({"state":"restarted"}));
    Ok(())
}

pub(super) fn preflight(profile: Profile, root: &Path) -> Result<()> {
    require_no_mipc_record(root)?;
    if managed(root)? {
        configure(profile, "preflight")?;
    }
    Ok(())
}

pub fn run(profile: Profile, action: &str) -> Result<()> {
    ensure!(
        matches!(action, "status" | "apply" | "restore"),
        "lan status/apply/restore"
    );
    configure(profile, action)
}

fn configure(profile: Profile, action: &str) -> Result<()> {
    let root = runtime::managed(profile)?;
    let path = root.join(RECORD);
    let pending = root.join(PENDING);
    let write = matches!(action, "apply" | "restore");
    let _lock = if write { Some(lock(&root)?) } else { None };
    let interrupted = pending.try_exists()?;
    ensure!(!interrupted || !path.try_exists()?, "存在冲突的局域网记录");
    let restoring = interrupted || path.try_exists()?;
    if write {
        ensure!(
            restoring == (action == "restore"),
            "局域网修复状态已变化，请刷新"
        );
        require_no_mipc_record(&root)?;
        runtime::verify(profile, &root)?;
    } else if let Some(record) = mipc_record(&root)? {
        println!("{}", json!({"state":"external", "mipcLanRecord":record}));
        return Ok(());
    }
    let manager = connect()?;
    let mut saved: Saved = if restoring {
        let data: Saved =
            serde_json::from_reader(File::open(if interrupted { &pending } else { &path })?)?;
        ensure!(
            !data.original.is_empty()
                && data
                    .original
                    .keys()
                    .all(|name| MEMBERS.contains(&name.as_str())),
            "局域网还原记录无效"
        );
        data
    } else {
        let account = match manager.open("MiService", 0)? {
            Some(service) => service.configuration()?.1 != SERVICE_DISABLED,
            None => false,
        };
        Saved {
            account,
            original: BTreeMap::new(),
        }
    };
    let mut services = Vec::new();
    let mut verified = Vec::new();
    let mut core_available = false;
    for name in MEMBERS {
        if restoring && !saved.original.contains_key(name) {
            continue;
        }
        let Some(handle) = manager.open(name, if write { SERVICE_CHANGE_CONFIG } else { 0 })?
        else {
            ensure!(!restoring, "{name} 已被移除，保留原记录");
            continue;
        };
        let member = SERVICES.iter().find(|item| item.0 == name).unwrap().1;
        let executable = root.join(member);
        let current = Config::read(&handle, &executable).with_context(|| name)?;
        let target = if restoring {
            let original = &saved.original[name];
            ensure!(
                matches!(original.start, SERVICE_AUTO_START | SERVICE_DEMAND_START)
                    && original
                        .dependencies
                        .iter()
                        .all(|item| !item.is_empty() && !item.contains('\0')),
                "{name} 原始配置无效"
            );
            let applied = original.adjusted(name, saved.account);
            ensure!(
                current == *original
                    || current == applied
                    || (interrupted
                        && ((current.start == applied.start
                            && current.dependencies == applied.dependencies)
                            || (current.start == original.start
                                && current.dependencies == original.dependencies))),
                "{name} 已被外部修改，未覆盖配置"
            );
            original.clone()
        } else {
            if current.start == SERVICE_DISABLED {
                continue;
            }
            if name == MEMBERS[0] {
                core_available = true;
            }
            let adjusted = current.adjusted(name, saved.account);
            if current == adjusted {
                continue;
            }
            saved.original.insert(name.to_owned(), current.clone());
            adjusted
        };
        if write || action == "preflight" {
            verified.push(trust::open_verified(&executable)?);
        }
        services.push(Service {
            handle,
            path: executable,
            name,
            current,
            target,
        });
    }
    let state = if restoring {
        if interrupted || services.iter().any(|item| item.current == item.target) {
            "partial"
        } else {
            "applied"
        }
    } else if !core_available {
        "unavailable"
    } else if services.is_empty() {
        "configured"
    } else {
        "ready"
    };
    if action == "preflight" {
        ensure!(restoring, "局域网记录已变化");
        return Ok(());
    }
    if !write {
        println!(
            "{}",
            json!({"state":state, "account":saved.account, "services":saved.original.keys().collect::<Vec<_>>()})
        );
        return Ok(());
    }
    if restoring {
        services.reverse();
        if !interrupted {
            fs::rename(&path, &pending)?;
        }
    } else {
        ensure!(state == "ready", "当前状态不支持应用修复");
        store(&pending, &saved)?;
    }
    for (index, service) in services.iter().enumerate() {
        let mut started = false;
        if let Err(error) = service.write(false, &mut started) {
            let mut failures = Vec::new();
            for changed in services[..index + usize::from(started)].iter().rev() {
                if let Err(reason) = changed.write(true, &mut started) {
                    failures.push(format!("{} {reason}", changed.name));
                }
            }
            if !failures.is_empty() {
                bail!(
                    "{} {error}，还原未完成：{}",
                    service.name,
                    failures.join("、")
                );
            }
            if !restoring {
                fs::remove_file(&pending)?;
            } else if !interrupted {
                fs::rename(&pending, &path)?;
            }
            bail!("{} {error}，已回退本次操作", service.name);
        }
    }
    if restoring {
        fs::remove_file(pending)?;
    } else {
        fs::rename(pending, path)?;
    }
    println!(
        "{}",
        json!({"state":if restoring { "restored" } else { "applied" }})
    );
    Ok(())
}
