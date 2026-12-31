use crate::{adapter::Profile, installer, runtime, stage, trust};
use anyhow::{Context, Result, ensure};
use std::{collections::BTreeMap, fs, path::Path, process::Command};

pub fn unmanaged(state: &str) -> bool {
    matches!(
        state,
        "missing"
            | "external"
            | "external-ready"
            | "external-no-bus"
            | "external-no-hid"
            | "external-hid"
            | "external-camera"
            | "external-cast"
            | "pending"
    )
}

fn can_install(group: &str, state: &str) -> bool {
    match state {
        "missing" => true,
        "external-no-bus" | "external-no-hid" | "external-hid" => group == "pad-drivers",
        "external-camera" => group == "camera-drivers",
        "external-cast" => group == "cast-drivers",
        _ => false,
    }
}

pub fn check_plan(profile: Profile, groups: &[String]) -> Result<()> {
    for (index, group) in groups.iter().enumerate() {
        ensure!(
            matches!(
                group.as_str(),
                "pad-drivers" | "cast-drivers" | "camera-drivers"
            ),
            "未知驱动组：{group}"
        );
        ensure!(!groups[..index].contains(group), "重复的驱动组：{group}");
        ensure!(group != "pad-drivers" || index == 0, "请先安装虚拟总线");
    }
    if let Some(first) = groups.first()
        && first != "pad-drivers"
    {
        ensure!(
            matches!(
                run(profile, "pad-drivers", "status", None)?.as_str(),
                "installed" | "external-ready" | "external-hid"
            ),
            "请先核对小米虚拟总线"
        );
    }
    for group in groups {
        let state = run(profile, group, "status", None)?;
        ensure!(
            can_install(group, &state),
            "{group} 状态为 {state}，未开始安装"
        );
    }
    Ok(())
}

pub fn install(profile: Profile, group: &str, path: &Path) -> Result<String> {
    let (mut file, _) = trust::open_verified(path)?;
    let package = installer::parse(&mut file)?;
    install_from(profile, group, &mut file, &package)
}

pub fn install_from(
    profile: Profile,
    group: &str,
    file: &mut fs::File,
    package: &installer::Installer,
) -> Result<String> {
    let root = runtime::managed(profile)?;
    runtime::verify(profile, &root)?;
    ensure!(
        package.manifest.product_version == profile.version,
        "请使用与托管运行时匹配的原始安装包"
    );
    let staging = root.join(format!(".pad-drivers-{}", std::process::id()));
    fs::create_dir(&staging).context("需要管理员权限或临时目录已存在")?;
    let result = (|| {
        let members: &[&str] = match group {
            "camera-drivers" => &[
                "Drivers/Camera/virtualcamera.inf",
                "Drivers/Camera/virtualcamera.cat",
                "Drivers/Camera/VirtualCamera.sys",
                "Drivers/Camera/VirtualCameraMft0.dll",
            ],
            "cast-drivers" => &[
                "Drivers/Display/VirtualDisplayDriver.inf",
                "Drivers/Display/virtualdisplaydriver.cat",
                "Drivers/Display/VirtualDisplayDriver.dll",
                "Drivers/Audio/VirtualAudio.inf",
                "Drivers/Audio/virtualaudio.cat",
                "Drivers/Audio/VirtualAudio.sys",
            ],
            "pad-drivers" => &[
                "devcon.exe",
                "Drivers/Bus/XiaomiBusEnumerator.inf",
                "Drivers/Bus/xiaomibusenumerator.cat",
                "Drivers/Bus/XiaomiBusEnumerator.sys",
                "Drivers/HID/VirtualHID.inf",
                "Drivers/HID/virtualhid.cat",
                "Drivers/HID/VirtualHID.sys",
            ],
            _ => anyhow::bail!("未知驱动组"),
        };
        let members: Vec<_> = members
            .iter()
            .map(|name| format!("MiSmartShare/{name}"))
            .collect();
        stage::unpack(file, package, "main", &staging, &members)?;
        let _verified: Vec<_> = members
            .iter()
            .filter(|name| {
                name.ends_with(".exe") || name.ends_with(".sys") || name.ends_with(".dll")
            })
            .map(|name| trust::open_verified(&staging.join(name)))
            .collect::<Result<_>>()?;
        run(
            profile,
            group,
            "install",
            Some(&staging.join("MiSmartShare")),
        )
    })();
    stage::finish_staging(&staging, result)
}

pub fn diagnose(profile: Profile) -> Result<String> {
    let output = run(profile, "cast-drivers", "diagnose", None)?;
    validate_cast_diagnostic(&output)
}

fn validate_cast_diagnostic(output: &str) -> Result<String> {
    let lines: Vec<&str> = output.lines().collect();
    ensure!(lines.first() == Some(&"schema=1"), "驱动诊断格式无效");
    let mut fields = BTreeMap::new();
    for line in lines.iter().skip(1) {
        let (key, value) = line.split_once('=').context("驱动诊断格式无效")?;
        ensure!(fields.insert(key, value).is_none(), "驱动诊断格式无效");
    }
    let keys = [
        "display.state",
        "display.parent",
        "display.inf",
        "display.repository",
        "display.service",
        "display.problem",
        "display.protected",
        "audio.state",
        "audio.parent",
        "audio.inf",
        "audio.repository",
        "audio.service",
        "audio.problem",
        "audio.protected",
    ];
    ensure!(
        fields.len() == keys.len() && keys.iter().all(|key| fields.contains_key(key)),
        "驱动诊断格式无效"
    );
    let states = ["not-enumerated", "in-use", "external", "error", "unknown"];
    let parents = ["managed", "external", "other", "none", "unknown", "mixed"];
    let infs = [
        "managed", "external", "mismatch", "none", "unknown", "mixed",
    ];
    let repositories = ["managed", "external", "mismatch", "none", "unknown"];
    let display_services = [
        "VirtualDisplayDriver",
        "WUDFRd",
        "other",
        "none",
        "unknown",
        "mixed",
    ];
    let audio_services = ["VirtualAudio", "other", "none", "unknown", "mixed"];
    let protected = ["yes", "no", "unknown"];
    for (prefix, allowed_services) in [
        ("display", &display_services[..]),
        ("audio", &audio_services[..]),
    ] {
        let state = field(&fields, &format!("{prefix}.state"))?;
        let parent = field(&fields, &format!("{prefix}.parent"))?;
        let inf = field(&fields, &format!("{prefix}.inf"))?;
        let repository = field(&fields, &format!("{prefix}.repository"))?;
        let service = field(&fields, &format!("{prefix}.service"))?;
        let problem = field(&fields, &format!("{prefix}.problem"))?;
        let guard = field(&fields, &format!("{prefix}.protected"))?;
        ensure!(states.contains(&state), "驱动诊断格式无效");
        ensure!(parents.contains(&parent), "驱动诊断格式无效");
        ensure!(infs.contains(&inf), "驱动诊断格式无效");
        ensure!(repositories.contains(&repository), "驱动诊断格式无效");
        ensure!(allowed_services.contains(&service), "驱动诊断格式无效");
        ensure!(valid_problem(problem), "驱动诊断格式无效");
        ensure!(protected.contains(&guard), "驱动诊断格式无效");
        match state {
            "not-enumerated" => ensure!(
                guard == "no"
                    && parent == "none"
                    && inf == "none"
                    && service == "none"
                    && problem == "none",
                "驱动诊断格式无效"
            ),
            "in-use" | "external" | "error" => ensure!(guard == "yes", "驱动诊断格式无效"),
            "unknown" => ensure!(guard == "yes" || guard == "unknown", "驱动诊断格式无效"),
            _ => {}
        }
    }
    let mut canonical = String::from("schema=1\n");
    for key in keys {
        canonical.push_str(key);
        canonical.push('=');
        canonical.push_str(fields[key]);
        canonical.push('\n');
    }
    Ok(canonical)
}

fn field<'a>(fields: &BTreeMap<&str, &'a str>, key: &str) -> Result<&'a str> {
    fields.get(key).copied().context("驱动诊断格式无效")
}

fn valid_problem(value: &str) -> bool {
    if matches!(value, "none" | "unknown" | "mixed") {
        return true;
    }
    match value.parse::<u32>() {
        Ok(code) => code.to_string() == value,
        Err(_) => false,
    }
}

pub fn run(profile: Profile, group: &str, action: &str, source: Option<&Path>) -> Result<String> {
    let system = stage::system_directory()?;
    let mut command = Command::new(system.join(r"WindowsPowerShell\v1.0\powershell.exe"));
    if let Some(path) = source {
        command.env("HF_PAD_SOURCE", path);
    }
    let output = command
        .current_dir(&system)
        .env(
            "PSModulePath",
            system.join(r"WindowsPowerShell\v1.0\Modules"),
        )
        .env("HF_RUNTIME_VERSION", profile.version)
        .env("HF_PAD_GROUP", group)
        .env("HF_PAD_ACTION", action)
        .args([
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            include_str!("drivers.ps1"),
        ])
        .output()
        .context("无法检查互联驱动")?;
    ensure!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    Ok(String::from_utf8(output.stdout)?.trim().to_owned())
}

#[cfg(test)]
mod tests {
    use super::validate_cast_diagnostic;

    const VALID: &str = "schema=1
display.state=in-use
display.parent=managed
display.inf=managed
display.repository=managed
display.service=WUDFRd
display.problem=0
display.protected=yes
audio.state=not-enumerated
audio.parent=none
audio.inf=none
audio.repository=external
audio.service=none
audio.problem=none
audio.protected=no
";

    #[test]
    fn accepts_expected_bindings() {
        assert_eq!(validate_cast_diagnostic(VALID).unwrap(), VALID);
    }

    #[test]
    fn rejects_untrusted_or_inconsistent_bindings() {
        let invalid = [
            VALID.replace("display.parent=managed", "display.parent=private-device"),
            VALID.replace("audio.service=none", "audio.service=WUDFRd"),
            VALID.replace("display.problem=0", "display.problem=021"),
            VALID.replace("display.problem=0", "display.problem=4294967296"),
            VALID.replace("display.protected=yes", "display.protected=no"),
            VALID.replace(
                "audio.repository=external",
                "audio.repository=external\naudio.extra=1",
            ),
        ];
        for output in invalid {
            assert!(validate_cast_diagnostic(&output).is_err());
        }
    }
}
