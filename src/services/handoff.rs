use super::{HANDOFF, Handle, MICONT, check, connect, lan};
use crate::{adapter::Profile, runtime, trust};
use anyhow::{Context, Result, ensure};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::path::Path;
use std::ptr::null;
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{FILETIME, WAIT_OBJECT_0, WAIT_TIMEOUT};
use windows_sys::Win32::System::RemoteDesktop::ProcessIdToSessionId;
use windows_sys::Win32::System::Services::*;
use windows_sys::Win32::System::SystemInformation::GetSystemTimeAsFileTime;
use windows_sys::Win32::System::Threading::*;

pub(super) fn pending(status: &SERVICE_STATUS_PROCESS, pid: u32) -> bool {
    pid != 0
        && status.dwProcessId == pid
        && status.dwServiceType == SERVICE_WIN32_OWN_PROCESS
        && status.dwCurrentState == SERVICE_START_PENDING
        && status.dwControlsAccepted & SERVICE_ACCEPT_STOP == 0
}

fn stalled(
    before: &SERVICE_STATUS_PROCESS,
    after: &SERVICE_STATUS_PROCESS,
    elapsed: Duration,
) -> bool {
    pending(before, before.dwProcessId)
        && pending(after, before.dwProcessId)
        && before.dwCheckPoint == after.dwCheckPoint
        && elapsed.as_millis() >= before.dwWaitHint.max(after.dwWaitHint).max(5000) as u128
}

// SCM can report a stale PID during START_PENDING. Pin the actual worker and
// check its image, service session and age before observing its progress.
fn worker(pid: u32, path: &Path) -> Result<OwnedHandle> {
    let access = PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE | PROCESS_TERMINATE;
    let process = unsafe { OpenProcess(access, 0, pid) };
    if process.is_null() {
        return Err(std::io::Error::last_os_error()).context("无法打开应用接力进程");
    }
    let handle = unsafe { OwnedHandle::from_raw_handle(process) };
    let mut image = vec![0u16; 32768];
    let mut length = image.len() as u32;
    let mut session = 0;
    check(unsafe { QueryFullProcessImageNameW(process, 0, image.as_mut_ptr(), &mut length) })?;
    check(unsafe { ProcessIdToSessionId(pid, &mut session) })?;
    ensure!(
        session == 0
            && String::from_utf16(&image[..length as usize])?
                .eq_ignore_ascii_case(&path.to_string_lossy()),
        "应用接力进程不属于当前托管服务"
    );
    let mut created = FILETIME::default();
    let mut now = FILETIME::default();
    unsafe {
        check(GetProcessTimes(
            process,
            &mut created,
            &mut FILETIME::default(),
            &mut FILETIME::default(),
            &mut FILETIME::default(),
        ))?;
        GetSystemTimeAsFileTime(&mut now);
    }
    let ticks = |t: FILETIME| (u64::from(t.dwHighDateTime) << 32) | u64::from(t.dwLowDateTime);
    ensure!(
        ticks(now).saturating_sub(ticks(created)) >= 180 * 10_000_000,
        "应用接力进程启动未满 3 分钟，请稍后刷新"
    );
    Ok(handle)
}

fn restart(service: &Handle, path: &Path, pid: u32) -> Result<()> {
    // SCM may start a replacement itself after the old process exits.
    let deadline = Instant::now() + Duration::from_secs(30);
    loop {
        let status = service.process_status()?;
        if status.dwCurrentState == SERVICE_STOPPED {
            ensure!(
                service.owned_start_type(path)?.is_some(),
                "应用接力服务路径已变化"
            );
            check(unsafe { StartServiceW(service.0, 0, null()) })?;
            break;
        }
        if status.dwCurrentState == SERVICE_RUNNING
            || (status.dwCurrentState == SERVICE_START_PENDING
                && status.dwProcessId != 0
                && status.dwProcessId != pid)
        {
            break;
        }
        ensure!(
            Instant::now() < deadline,
            "等待 Windows 回收应用接力服务超时"
        );
        std::thread::sleep(Duration::from_millis(250));
    }
    service
        .wait(SERVICE_RUNNING)
        .context("应用接力重启后仍未就绪")
}

pub(super) fn repair(profile: Profile, pid: u32, confirmed: Option<&str>) -> Result<()> {
    let root = runtime::managed(profile)?;
    let _lock = lan::lock(&root)?;
    lan::require_recoverable(&root)?;
    if let Some(digest) = confirmed {
        runtime::verify_interconnect(profile, &root, digest)?;
    } else {
        runtime::verify(profile, &root)?;
    }
    let manager = connect()?;
    let micont = manager.open(MICONT.0, 0)?.context("互联服务未注册")?;
    let service = manager
        .open(HANDOFF.0, SERVICE_START)?
        .context("应用接力未注册")?;
    let path = root.join(HANDOFF.1);
    let micont_path = root.join(MICONT.1);
    let _micont_file = trust::open_verified(&micont_path)?;
    let _handoff_file = trust::open_verified(&path)?;
    let check_services = || -> Result<u32> {
        ensure!(
            micont.owned_start_type(&micont_path)?.is_some()
                && matches!(
                    service.owned_start_type(&path)?,
                    Some(SERVICE_AUTO_START | SERVICE_DEMAND_START)
                ),
            "服务已禁用或属于其他安装"
        );
        lan::running_pid(&micont).context("请等待互联服务运行后再修复应用接力")
    };
    let micont_pid = check_services()?;
    let before = service.process_status()?;
    ensure!(pending(&before, pid), "应用接力状态已变化，请刷新");
    let process = worker(pid, &path)?;
    let wait = before.dwWaitHint.max(5000);
    ensure!(wait <= 30_000, "服务请求更长的启动时间，请稍后刷新");
    let start = Instant::now();
    let observation = Duration::from_millis(wait.into());
    // Windows wait timeouts can round down to a clock tick. Observe the full
    // interval before comparing SCM checkpoints, even after WAIT_TIMEOUT.
    while let Some(remaining) = observation.checked_sub(start.elapsed()) {
        let millis = remaining.as_millis() as u32 + 1;
        ensure!(
            unsafe { WaitForSingleObject(process.as_raw_handle(), millis) } == WAIT_TIMEOUT,
            "应用接力进程已变化，请刷新"
        );
    }
    lan::require_recoverable(&root)?;
    ensure!(check_services()? == micont_pid, "互联服务已重启，请刷新");
    let after = service.process_status()?;
    ensure!(
        stalled(&before, &after, start.elapsed()),
        "应用接力的状态、启动进度或等待时间已变化，请刷新"
    );
    check(unsafe { TerminateProcess(process.as_raw_handle(), 1) })?;
    ensure!(
        unsafe { WaitForSingleObject(process.as_raw_handle(), 5000) } == WAIT_OBJECT_0,
        "等待应用接力进程退出超时"
    );
    restart(&service, &path, pid)
}

#[test]
fn repair_requires_the_same_non_stoppable_worker_without_progress() {
    let before = SERVICE_STATUS_PROCESS {
        dwServiceType: SERVICE_WIN32_OWN_PROCESS,
        dwCurrentState: SERVICE_START_PENDING,
        dwCheckPoint: 1,
        dwWaitHint: 3000,
        dwProcessId: 42,
        ..Default::default()
    };
    let observed = Duration::from_secs(5);
    assert!(pending(&before, 42));
    assert!(!pending(&before, 0));
    assert!(!pending(&before, 43));
    assert!(stalled(&before, &before, observed));
    assert!(!stalled(&before, &before, Duration::from_secs(4)));
    for changed in [
        SERVICE_STATUS_PROCESS {
            dwServiceType: SERVICE_WIN32_SHARE_PROCESS,
            ..before
        },
        SERVICE_STATUS_PROCESS {
            dwCurrentState: SERVICE_RUNNING,
            ..before
        },
        SERVICE_STATUS_PROCESS {
            dwCurrentState: SERVICE_STOP_PENDING,
            ..before
        },
        SERVICE_STATUS_PROCESS {
            dwCheckPoint: 2,
            ..before
        },
        SERVICE_STATUS_PROCESS {
            dwWaitHint: 6000,
            ..before
        },
        SERVICE_STATUS_PROCESS {
            dwProcessId: 43,
            ..before
        },
        SERVICE_STATUS_PROCESS {
            dwControlsAccepted: SERVICE_ACCEPT_STOP,
            ..before
        },
    ] {
        assert!(!stalled(&before, &changed, observed));
        assert!(!stalled(&changed, &before, observed));
    }
}
