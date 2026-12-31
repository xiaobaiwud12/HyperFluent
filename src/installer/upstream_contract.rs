use crate::{
    adapter::Profile,
    installer::{self, Installer},
    stage, trust,
};
use anyhow::{Context, Result, ensure};
use serde_json::json;
use std::fs::{self, File};
use std::path::Path;

const DISTFILE_28: &[&str] = &[
    "TM2205", "TM2209", "TM2211", "TM2301", "TM2303", "TM2305", "TM2307", "TM2309", "TM2401",
    "TM2403", "TM2409", "TM2411", "TM2413", "TM2415", "TM2417", "TM2419", "TM2420", "TM2421",
    "TM2422", "TM2423", "TM2424", "TM2425", "TM2426", "TM2427", "TM2428", "TM2429", "TM2430",
    "TM2431",
];
const DISTFILE_27: &[&str] = &[
    "TM2205", "TM2209", "TM2211", "TM2301", "TM2303", "TM2305", "TM2307", "TM2309", "TM2401",
    "TM2403", "TM2409", "TM2411", "TM2413", "TM2415", "TM2417", "TM2419", "TM2420", "TM2421",
    "TM2422", "TM2423", "TM2424", "TM2425", "TM2426", "TM2427", "TM2428", "TM2429", "TM2430",
];
const EC_12: &[&str] = &[
    "TM2409", "TM2411", "TM2422", "TM2423", "TM2424", "TM2425", "TM2426", "TM2427", "TM2428",
    "TM2429", "TM2430", "TM2431",
];
const EC_11: &[&str] = &[
    "TM2409", "TM2411", "TM2422", "TM2423", "TM2424", "TM2425", "TM2426", "TM2427", "TM2428",
    "TM2429", "TM2430",
];
const P52_NEW: &[&str] = &["TM2424", "TM2431"];
const P52_OLD: &[&str] = &["TM2424"];
const IOT_8: &[&str] = &[
    "TM2424", "TM2425", "TM2426", "TM2427", "TM2428", "TM2429", "TM2430", "TM2431",
];

const VFS_SYS: &str =
    r"${defaultInstallDir}\${productVersion}\MiSmartShare\Drivers\distfile\VirtualFileSystem2.sys";
const EC_SYS: &str =
    r"${defaultInstallDir}\${productVersion}\MiSmartShare\Drivers\EcIo\XiaomiEcIo.sys";
const P52_CMD: &str = r"${defaultInstallDir}\${productVersion}\MiSmartShare\P52_Hid_Driver.cmd";
const DRIVER_INSTALL: &str =
    r"${defaultInstallDir}\${productVersion}\MiSmartShare\Driver_Install.cmd";
const IOT_EXE: &str = r"${defaultInstallDir}\${productVersion}\XiaomiIoT\XiaomiIoT.exe";
const REMOTE_EXE: &str = r"${defaultInstallDir}\${productVersion}\MiRemoteDeskService.exe";
const SERVICE_DAEMON: &str = r"${defaultInstallDir}\${productVersion}\Drivers\MiServiceDaemon.sys";
const DEVICE_SERVICE: &str =
    r"${defaultInstallDir}\${productVersion}\MiDeviceService\MiDeviceService.exe";

pub(crate) fn verify(
    profile: Profile,
    input: &mut File,
    package: &Installer,
    runtime: &Path,
    root: &Path,
) -> Result<()> {
    let manifest = &package.actions;
    let is_new = profile.version == "6.0.2.47";
    let condition = |models: &[&str]| {
        let mut terms = vec!["MatchProductModel"];
        terms.extend_from_slice(models);
        json!(terms)
    };
    let vfs = if is_new { DISTFILE_28 } else { DISTFILE_27 };
    assert_eq!(manifest["support_distfile_list"], json!(vfs));
    let install = &manifest["install"]["final"]["functions"];
    let uninstall = &manifest["uninstall"]["final"]["functions"];
    for (action, name) in [
        (&install[0], "InstallDriverService"),
        (&uninstall[0], "UninstallDriverService"),
    ] {
        assert_eq!(
            action["subject"],
            json!([name, VFS_SYS, "VirtualFileSystem2", "true"])
        );
        assert_eq!(action["condition"], condition(vfs));
    }
    assert_eq!(
        install[1]["subject"],
        json!(["InstallDriver", EC_SYS, "XiaomiEcIo"])
    );
    assert_eq!(
        install[1]["condition"],
        condition(if is_new { EC_12 } else { EC_11 })
    );
    assert_eq!(
        install[2]["subject"],
        json!(["StartProcessLog", DRIVER_INSTALL])
    );
    assert_eq!(install[3]["subject"], json!(["StartProcessLog", P52_CMD]));
    assert_eq!(
        install[3]["condition"],
        condition(if is_new { P52_NEW } else { P52_OLD })
    );
    assert_eq!(install[3]["ignoreError"], true);
    assert!(
        manifest["uninstall"]["prepare"]["functions"]
            .as_array()
            .unwrap()
            .iter()
            .any(|row| row["subject"].to_string().contains("Driver_Uninstall.cmd"))
    );
    for section in ["install", "uninstall"] {
        let prepare = manifest[section]["prepare"]["functions"]
            .as_array()
            .unwrap();
        assert!(
            prepare
                .iter()
                .any(|row| row["subject"][0] == "UninstallDriver" && row["subject"][1] == EC_SYS)
        );
    }
    if is_new {
        assert_eq!(
            install[7]["subject"],
            json!(["SvcInstall", IOT_EXE, "XiaomiIoTSvc", "XiaomiIoTSvc"])
        );
        assert_eq!(install[7]["condition"], condition(IOT_8));
        assert_eq!(install[7]["ignoreError"], true);
        assert_eq!(
            install[14]["subject"],
            json!(["StartProcess", REMOTE_EXE, "/service"])
        );
    } else {
        assert!(!install.to_string().contains("MiRemoteDeskService.exe"));
        assert!(!install.to_string().contains("XiaomiIoTSvc"));
    }
    let contract_root = root.join("upstream-contract");
    let main_root = contract_root.join("main");
    let mut members = vec![
        r"MiSmartShare\Driver_Install.cmd".to_owned(),
        r"MiSmartShare\Driver_Uninstall.cmd".to_owned(),
        r"MiSmartShare\P52_Hid_Driver.cmd".to_owned(),
        r"MiSmartShare\Drivers\distfile\VirtualFileSystem.inf".to_owned(),
        r"MiSmartShare\Drivers\EcIo\XiaomiEcIo.inf".to_owned(),
        r"MiSmartShare\Drivers\VirtualControlHID\VirtualControlHID.inf".to_owned(),
    ];
    if is_new {
        members.push(r"XiaomiIoT\IoTDriver\IoTDriver.inf".to_owned());
    }
    stage::unpack(input, package, "main", &main_root, &members)?;

    verify_main_payload(&main_root, is_new)?;
    let service_setup = contract_root.join("MiService2_Setup.exe");
    stage::unpack(
        input,
        package,
        "dependences",
        &contract_root,
        &["MiService2_Setup.exe".to_owned()],
    )?;
    let (mut service_input, _) = trust::open_verified(&service_setup)?;
    let service_package = installer::parse_service(profile.service, &mut service_input)?;
    ensure!(
        service_package.manifest.product_version == profile.service,
        "MiService2 版本与 profile.service 不一致"
    );

    let service = &service_package.actions;
    let actions = &service["install"]["final"]["functions"];
    assert_eq!(
        actions[0]["subject"],
        json!(["LoadDriver", "MiServiceDaemon", SERVICE_DAEMON])
    );
    assert_eq!(
        actions[1]["subject"],
        json!(["StartProcess", DEVICE_SERVICE, "/Service"])
    );
    assert_eq!(actions[0]["ignoreError"], true);
    assert_eq!(actions[1]["ignoreError"], true);
    for section in ["install", "uninstall"] {
        let prepare = service[section]["prepare"]["functions"].as_array().unwrap();
        assert!(
            prepare
                .iter()
                .any(|row| row["subject"] == json!(["UnloadDriver", "MiServiceDaemon"]))
        );
    }
    assert!(
        !actions
            .to_string()
            .to_ascii_lowercase()
            .contains("xiaomisysmon")
    );
    verify_xiaomisysmon_inf(runtime)
}

fn verify_main_payload(root: &Path, is_new: bool) -> Result<()> {
    let driver_install = read_text(&root.join(r"MiSmartShare\Driver_Install.cmd"))?;
    for marker in [
        "call Driver_Uninstall.cmd",
        r".\devcon install .\Drivers\Bus\XiaomiBusEnumerator.inf Root\XiaomiBusEnumerator",
        r"pnputil /add-driver .\Drivers\Audio\VirtualAudio.inf /install",
        r"pnputil /add-driver .\Drivers\HID\VirtualHID.inf /install",
        r"pnputil /add-driver .\Drivers\Display\VirtualDisplayDriver.inf /install",
        r"pnputil /add-driver .\Drivers\Camera\virtualcamera.inf /install",
    ] {
        ensure!(
            driver_install.contains(marker),
            "Driver_Install.cmd 缺少 {marker}"
        );
    }
    for excluded in [
        "VirtualFileSystem",
        "XiaomiEcIo",
        "VirtualControlHID",
        "XiaomiIoT",
        "MiRemoteDeskService",
        "MiServiceDaemon",
        "xiaomisysmon",
    ] {
        ensure!(
            !driver_install.contains(excluded),
            "Driver_Install.cmd 不应包含 {excluded}"
        );
    }

    let driver_uninstall = read_text(&root.join(r"MiSmartShare\Driver_Uninstall.cmd"))?;
    for marker in [
        r#"pnputil /remove-device /deviceid "{B95B7C50-6A01-11d2-B841-00C04FAD5181}\XiaomiEcIo" /subtree"#,
        r#"pnputil /remove-device /deviceid "Xiaomi\VirtualControlHID" /subtree"#,
        r"pnputil /delete-driver .\Drivers\EcIo\XiaomiEcIo.inf /force",
        r"pnputil /delete-driver .\Drivers\VirtualControlHID\VirtualControlHID.inf /force",
    ] {
        ensure!(
            driver_uninstall.contains(marker),
            "Driver_Uninstall.cmd 缺少 {marker}"
        );
    }
    for excluded in [
        "VirtualFileSystem",
        "XiaomiIoT",
        "MiRemoteDeskService",
        "MiServiceDaemon",
        "xiaomisysmon",
    ] {
        ensure!(
            !driver_uninstall.contains(excluded),
            "Driver_Uninstall.cmd 不应包含 {excluded}"
        );
    }

    let p52 = read_text(&root.join(r"MiSmartShare\P52_Hid_Driver.cmd"))?;
    ensure!(
        p52.contains(
            r".\devcon install .\Drivers\VirtualControlHID\VirtualControlHID.inf Xiaomi\VirtualControlHID"
        ),
        "P52_Hid_Driver.cmd 内容变化"
    );

    let vfs = read_text(&root.join(r"MiSmartShare\Drivers\distfile\VirtualFileSystem.inf"))?;
    for marker in [
        "DriverPackageType = FileSystem",
        "VirtualFileSystem2.sys",
        "VirtualFileSystem2",
        "DiskDrive",
    ] {
        ensure!(vfs.contains(marker), "VirtualFileSystem.inf 缺少 {marker}");
    }
    ensure!(
        !vfs.contains("AddService"),
        "VirtualFileSystem.inf 不应直接注册服务"
    );

    let ec = read_text(&root.join(r"MiSmartShare\Drivers\EcIo\XiaomiEcIo.inf"))?;
    for marker in [
        "DriverVer = 03/15/2026,14.28.20.477",
        "XiaomiEcIo.sys",
        "XiaomiEcIo",
    ] {
        ensure!(ec.contains(marker), "XiaomiEcIo.inf 缺少 {marker}");
    }
    ensure!(
        !ec.contains("AddService"),
        "XiaomiEcIo.inf 不应直接注册服务"
    );

    let control =
        read_text(&root.join(r"MiSmartShare\Drivers\VirtualControlHID\VirtualControlHID.inf"))?;
    for marker in [
        r"Xiaomi\VirtualControlHID",
        "LowerFilters",
        "\"vhf\"",
        "AddService = VirtualControlHID",
        "SERVICE_DEMAND_START",
        "KmdfLibraryVersion = 1.15",
    ] {
        ensure!(
            control.contains(marker),
            "VirtualControlHID.inf 缺少 {marker}"
        );
    }

    if is_new {
        let iot = read_text(&root.join(r"XiaomiIoT\IoTDriver\IoTDriver.inf"))?;
        for marker in [
            r"ACPI\IOTD0000",
            "AddService = IoTDriver",
            "AddService = IoTSvc",
            "SERVICE_AUTO_START",
            "IoTService.exe",
            "IoTDriver.sys",
        ] {
            ensure!(iot.contains(marker), "IoTDriver.inf 缺少 {marker}");
        }
    }
    Ok(())
}

fn verify_xiaomisysmon_inf(runtime: &Path) -> Result<()> {
    let path = runtime.join(r"MiService\MiDeviceService\driver\xiaomisysmon.inf");
    let text = normalize_whitespace(&read_text(&path)?);
    for marker in [
        r#"Class = "ActivityMonitor""#,
        "AddService = %ServiceName%,,MiniFilter.Service",
        r#"Dependencies = "FltMgr""#,
        "ServiceType = 2",
        "StartType = 3",
        r#"LoadOrderGroup = "FSFilter Activity Monitor""#,
        r#"Instance1.Altitude = "381095""#,
        "DelService = %ServiceName%,0x200",
        "LegacyUninstall=1",
    ] {
        ensure!(text.contains(marker), "xiaomisysmon.inf 缺少 {marker}");
    }
    Ok(())
}

fn read_text(path: &Path) -> Result<String> {
    fs::read_to_string(path).with_context(|| format!("无法读取 {}", path.display()))
}

fn normalize_whitespace(text: &str) -> String {
    text.split_whitespace().collect::<Vec<_>>().join(" ")
}
