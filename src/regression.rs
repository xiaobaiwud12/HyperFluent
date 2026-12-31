use crate::{adapter, drivers, installer, stage, trust};
use anyhow::{Context, Result, ensure};
use serde::Deserialize;
use serde_json::json;
use std::collections::BTreeMap;
use std::io::Cursor;
use std::path::Path;

#[path = "installer/upstream_contract.rs"]
mod upstream_contract;

fn sample(product: &str, version: &str) -> Vec<u8> {
    let manifest = serde_json::to_vec(&json!({
        "productName": product, "productVersion": version,
        "mainAppName": format!("{product}.exe"), "support_tm_list": ["TM2420"],
        "packages": [{"name":"main", "files":["example"]}]
    }))
    .unwrap();
    let mut bytes = vec![0; 512];
    bytes[..2].copy_from_slice(b"MZ");
    bytes[60] = 64;
    bytes[64..68].copy_from_slice(b"PE\0\0");
    bytes[70] = 1;
    bytes[84] = 160;
    bytes[88..90].copy_from_slice(&0x20bu16.to_le_bytes());
    bytes[264..268].copy_from_slice(&512u32.to_le_bytes());
    bytes.extend_from_slice(b"TS\0\0\x02\0\0\0");
    bytes.extend_from_slice(&1u32.to_le_bytes());
    bytes.extend_from_slice(&[0; 16]);
    bytes.extend_from_slice(&(manifest.len() as u32).to_le_bytes());
    bytes.extend(manifest);
    bytes.extend_from_slice(&2u32.to_le_bytes());
    bytes.extend_from_slice(b"main");
    bytes.extend_from_slice(&[0; 12]);
    bytes.extend_from_slice(&32u32.to_le_bytes());
    bytes.extend_from_slice(b"7z\xbc\xaf\x27\x1c");
    bytes.extend_from_slice(&[0; 26]);
    let certificate = (bytes.len() as u32).next_multiple_of(8);
    bytes[232..236].copy_from_slice(&certificate.to_le_bytes());
    bytes
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RuntimeContract {
    version: String,
    manager_sha256: String,
    main_files: usize,
    models: usize,
    model_codes: Vec<String>,
    package_files: BTreeMap<String, usize>,
    components: BTreeMap<String, Vec<String>>,
    interfaces: Vec<String>,
}

fn runtime_contracts() -> Vec<RuntimeContract> {
    serde_json::from_str(include_str!("../compatibility/runtimes.json"))
        .expect("invalid embedded runtime catalog")
}

fn manifest_differences(manifest: &installer::Manifest, contract: &RuntimeContract) -> Vec<String> {
    let mut differences = Vec::new();
    if contract.package_files.get("main") != Some(&contract.main_files) {
        differences.push(format!(
            "合同 mainFiles={} 与 packageFiles.main={:?} 不一致",
            contract.main_files,
            contract.package_files.get("main")
        ));
    }
    if contract.models != contract.model_codes.len() {
        differences.push(format!(
            "合同 models={} 与 modelCodes 数量 {} 不一致",
            contract.models,
            contract.model_codes.len()
        ));
    }
    let actual: BTreeMap<_, _> = manifest
        .packages
        .iter()
        .map(|package| (package.name.as_str(), package.files.len()))
        .collect();
    for (name, expected) in &contract.package_files {
        match actual.get(name.as_str()) {
            Some(count) if count == expected => {}
            Some(count) => {
                differences.push(format!("组件包 {name} 文件数 {count}，合同 {expected}"))
            }
            None => differences.push(format!("组件包 {name} 缺失（合同 {expected} 个文件）")),
        }
    }
    for (name, count) in &actual {
        if !contract.package_files.contains_key(*name) {
            differences.push(format!("组件包 {name} 不在合同（{count} 个文件）"));
        }
    }
    let models = manifest.models.as_deref().unwrap_or_default();
    let missing = contract
        .model_codes
        .iter()
        .filter(|code| !models.iter().any(|model| model.eq_ignore_ascii_case(code)))
        .map(String::as_str)
        .collect::<Vec<_>>();
    if !missing.is_empty() {
        differences.push(format!("机型缺失 {}", missing.join("、")));
    }
    let extra = models
        .iter()
        .filter(|model| {
            !contract
                .model_codes
                .iter()
                .any(|code| code.eq_ignore_ascii_case(model))
        })
        .map(String::as_str)
        .collect::<Vec<_>>();
    if !extra.is_empty() {
        differences.push(format!("机型新增 {}", extra.join("、")));
    }
    for (archive, required) in &contract.components {
        let Some(package) = manifest
            .packages
            .iter()
            .find(|package| package.name.as_str() == archive.as_str())
        else {
            continue;
        };
        let missing = required
            .iter()
            .filter(|member| {
                !package
                    .files
                    .iter()
                    .any(|file| file.eq_ignore_ascii_case(member.as_str()))
            })
            .map(String::as_str)
            .collect::<Vec<_>>();
        if !missing.is_empty() {
            differences.push(format!("组件 {archive} 缺少 {}", missing.join("、")));
        }
    }
    differences
}

fn interface_missing<'a>(code: &str, interfaces: &'a [String]) -> Vec<&'a str> {
    interfaces
        .iter()
        .filter(|marker| !code.contains(marker.as_str()))
        .map(String::as_str)
        .collect()
}

#[test]
fn installer_requires_expected_product_records_and_components() {
    let primary = adapter::primary();
    let bytes = sample("XiaomiPCManager", primary.version);
    let package = installer::parse(&mut Cursor::new(&bytes)).unwrap();
    assert!(adapter::components(&package).is_err());
    let unknown = sample("XiaomiPCManager", "99.0.0.1");
    let foreign = installer::parse(&mut Cursor::new(unknown)).unwrap();
    assert!(adapter::components(&foreign).unwrap().is_empty());
    assert!(adapter::profile("99.0.0.1").is_none());
    let service = sample("MiService", primary.service);
    assert!(installer::parse(&mut Cursor::new(&service)).is_err());
    assert!(installer::parse_service(primary.service, &mut Cursor::new(&service)).is_ok());
    assert!(installer::parse_service("0.0.0.1", &mut Cursor::new(service)).is_err());
    for offset in [0, 64, 232, 512, 520, bytes.len() - 32] {
        let mut damaged = bytes.clone();
        damaged[offset] = 0;
        assert!(
            installer::parse(&mut Cursor::new(damaged)).is_err(),
            "offset {offset}"
        );
    }
}

#[test]
fn runtime_contracts_cover_adapter_components() {
    for contract in runtime_contracts() {
        assert_eq!(contract.package_files["main"], contract.main_files);
        assert_eq!(contract.model_codes.len(), contract.models);
        let packages: Vec<_> = contract
            .package_files
            .keys()
            .map(|name| installer::Package {
                name: name.clone(),
                files: contract.components.get(name).cloned().unwrap_or_default(),
                destination: Some(match name.as_str() {
                    "main" | "dependences" => {
                        "\x24{defaultInstallDir}\\\x24{productVersion}".to_owned()
                    }
                    "shellExt" => {
                        "\x24{defaultInstallDir}\\\x24{productVersion}\\MiSmartShare".to_owned()
                    }
                    _ => String::new(),
                }),
            })
            .collect();
        let package = installer::Installer {
            actions: serde_json::Value::Null,
            manifest: installer::Manifest {
                product_name: "XiaomiPCManager".to_owned(),
                product_version: contract.version,
                main_app_name: "XiaomiPCManager.exe".to_owned(),
                packages,
                models: Some(contract.model_codes),
            },
            archives: BTreeMap::new(),
        };
        assert_eq!(adapter::components(&package).unwrap().len(), 15);
    }
}

#[test]
fn upstream_rejects_same_count_replacements() {
    let contract = RuntimeContract {
        manager_sha256: String::new(),
        version: "6.0.2.47".to_owned(),
        main_files: 2,
        models: 2,
        model_codes: vec!["TM2420".to_owned(), "TM2421".to_owned()],
        package_files: BTreeMap::from([("main".to_owned(), 2)]),
        components: BTreeMap::from([(
            "main".to_owned(),
            vec![
                "XiaomiPCManager.exe".to_owned(),
                "XiaomiHost.exe".to_owned(),
            ],
        )]),
        interfaces: vec!["get_workLoad_mode".to_owned()],
    };
    let manifest = installer::Manifest {
        product_name: "XiaomiPCManager".to_owned(),
        product_version: "6.0.2.47".to_owned(),
        main_app_name: "XiaomiPCManager.exe".to_owned(),
        packages: vec![installer::Package {
            name: "main".to_owned(),
            files: vec!["XiaomiPCManager.exe".to_owned(), "decoy.exe".to_owned()],
            destination: Some("\x24{defaultInstallDir}\\\x24{productVersion}".to_owned()),
        }],
        models: Some(vec!["TM2420".to_owned(), "TM9999".to_owned()]),
    };
    assert_eq!(manifest.packages[0].files.len(), contract.main_files);
    assert_eq!(manifest.models.as_ref().unwrap().len(), contract.models);
    assert_eq!(
        manifest_differences(&manifest, &contract),
        [
            "机型缺失 TM2421",
            "机型新增 TM9999",
            "组件 main 缺少 XiaomiHost.exe",
        ]
    );
    assert_eq!(
        interface_missing("nothing", &contract.interfaces),
        ["get_workLoad_mode"]
    );
    assert!(interface_missing("call get_workLoad_mode now", &contract.interfaces).is_empty());
}

#[test]
fn service_runtime_is_needed_in_both_executable_directories() {
    let mut files = Vec::new();
    let absent = std::env::temp_dir().join(format!("hf-no-crt-{}", std::process::id()));
    for name in ["msvcp140.dll", "VCRUNTIME140.dll", "vcruntime140_1.dll"] {
        files.push(name.to_owned());
        let error = stage::check_service_runtime(&files, &absent).unwrap_err();
        assert!(error.to_string().contains(&name.to_ascii_lowercase()));
        files.push(format!(r"MiSmartShare\{name}"));
    }
    stage::check_service_runtime(&files, &absent).unwrap();
}

#[test]
fn reject_invalid_driver_plan_before_touching_windows() {
    for groups in [
        vec!["unknown"],
        vec!["cast-drivers", "pad-drivers"],
        vec!["pad-drivers", "pad-drivers"],
    ] {
        let options = groups.into_iter().map(str::to_owned).collect::<Vec<_>>();
        assert!(drivers::check_plan(adapter::primary(), &options).is_err());
    }
}

#[test]
#[ignore = "requires signed Xiaomi installer; run eng/Check-Upstream.ps1"]
fn upstream() -> Result<()> {
    let path = std::env::var("HF_INSPECT_INSTALLER")?;
    let (mut input, _) = trust::open_verified(Path::new(&path))?;
    let package = installer::parse(&mut input)?;
    let version = &package.manifest.product_version;
    let profile = adapter::profile(version).context("unadapted version; no deployment")?;
    ensure!(
        std::env::var("HF_EXPECT_RUNTIME")? == profile.version,
        "runtime changed"
    );
    let contract = runtime_contracts()
        .into_iter()
        .find(|item| item.version == profile.version)
        .with_context(|| format!("缺少 {} 的上游合同", profile.version))?;
    let root = std::env::temp_dir().join(format!("hf-audit-{}", std::process::id()));
    std::fs::create_dir(&root)?;
    let result = (|| -> Result<()> {
        let script = "dist/static/js/main.js";
        let files = [
            script,
            "OSDLauncher.exe",
            "OSDUtility.exe",
            "MiDisFre.ini",
            "res/Image/OSD_resource.7z",
        ]
        .map(str::to_owned);
        stage::unpack(&mut input, &package, "main", &root, &files)?;
        crate::runtime::verify_osd(profile, &root)?;
        let count = crate::osd::expand(&root, version)?;
        ensure!(
            count == if version == "6.0.2.47" { 1904 } else { 1700 },
            "OSD 资源数变化"
        );
        let images = root.join("res/Image");
        let custom = images.join("CapsLock_Dark.png");
        let missing = images.join("WorkloadTurbo_Light@500.png");
        std::fs::write(&custom, b"custom")?;
        std::fs::remove_file(&missing)?;
        ensure!(
            crate::osd::expand(&root, version)? == 1
                && missing.is_file()
                && std::fs::read(custom)? == b"custom",
            "OSD 补缺失败"
        );
        std::fs::write(images.join("OSD_resource.7z"), b"changed")?;
        ensure!(
            crate::osd::expand(&root, version).is_err(),
            "错误 OSD 归档被接受"
        );
        println!("OSD images={count}, repaired=1, custom preserved, changed archive rejected");
        let code = std::fs::read_to_string(root.join(script))?;
        let missing = interface_missing(&code, &contract.interfaces);
        println!(
            "runtime={version} interface markers={} missing={missing:?}",
            contract.interfaces.len()
        );
        let components = adapter::components(&package)?;
        let models = package.manifest.models.as_deref().unwrap_or_default();
        let inventory = package
            .manifest
            .packages
            .iter()
            .map(|item| format!("{}={}", item.name, item.files.len()))
            .collect::<Vec<_>>()
            .join(" ");
        println!(
            "adapter={} packages=[{inventory}] models={} [{}] components={} [{}] required={}",
            profile.id,
            models.len(),
            models.join(","),
            components.len(),
            components
                .iter()
                .map(|item| item.id)
                .collect::<Vec<_>>()
                .join(","),
            contract.components.values().map(Vec::len).sum::<usize>()
        );
        let mut differences = manifest_differences(&package.manifest, &contract);
        if !missing.is_empty() {
            differences.push(format!("接口标志缺失 {}", missing.join("、")));
        }
        ensure!(
            differences.is_empty(),
            "上游合同差异：\n{}",
            differences.join("\n")
        );
        let runtime = root.join("runtime");
        let ids = [
            "host",
            "control-center",
            "business",
            "command",
            "share-host",
            "transfer",
            "shell",
        ]
        .map(str::to_owned);
        stage::extract(&mut input, &package, &components, &ids, &runtime)?;
        stage::test_manager_recovery(
            profile,
            &mut input,
            &package,
            &runtime,
            &contract.manager_sha256,
        )?;
        stage::deploy_services(profile, &mut input, &package, &runtime, true, true)?;
        ensure!(
            stage::deploy_services(profile, &mut input, &package, &runtime, false, true).is_err(),
            "duplicate device service accepted"
        );
        upstream_contract::verify(profile, &mut input, &package, &runtime, &root)?;
        Ok(())
    })();
    stage::finish_staging(&root, result)
}
