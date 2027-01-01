mod adapter;
mod digest;
mod direct;
mod drivers;
mod installer;
mod logs;
mod osd;
mod progress;
#[cfg(test)]
mod regression;
mod removal;
mod runtime;
mod services;
mod stage;
mod trust;

use anyhow::{Context, Result, bail, ensure};
use serde_json::json;
use std::{env, path::Path};

fn main() {
    if let Err(error) = run() {
        progress::failure(&error);
        eprintln!("{error:#}");
        std::process::exit(1);
    }
}

fn run() -> Result<()> {
    let argv: Vec<_> = env::args().skip(1).collect();
    let mut args = argv.as_slice();
    if matches!(args, [command] if command == "--handoff-recovery-service") {
        return services::handoff::dispatch();
    }
    if let [flag, id, rest @ ..] = args
        && flag == "--progress"
    {
        progress::connect(id)?;
        args = rest;
    }
    let (profile, args) = match args {
        [option, version, rest @ ..] if option == "--runtime" => (
            adapter::profile(version).context("未适配的运行时版本")?,
            rest,
        ),
        rest => (adapter::primary(), rest),
    };
    if let [command, action, pid] = args
        && command == "lan"
        && action == "recover"
    {
        return services::lan::recover(profile, pid.parse().context("需要自检时的互联服务进程号")?);
    }
    if let [command, action] = args
        && command == "lan"
    {
        return services::lan::run(profile, action);
    }
    if let [command, action, rest @ ..] = args
        && matches!(
            command.as_str(),
            "pad-drivers" | "cast-drivers" | "camera-drivers" | "vfs-drivers"
        )
    {
        let state = match (action.as_str(), rest) {
            ("diagnose", []) if command == "cast-drivers" => {
                print!("{}", drivers::diagnose(profile)?);
                return Ok(());
            }
            ("status", []) if command == "vfs-drivers" => services::vfs::status(profile)?.into(),
            ("remove", []) if command == "vfs-drivers" => services::vfs::remove(profile)?.into(),
            ("install", [path]) if command == "vfs-drivers" => {
                services::vfs::install(profile, Path::new(path))?.into()
            }
            ("status" | "remove", []) => drivers::run(profile, command, action, None)?,
            ("install", [path]) => drivers::install(profile, command, Path::new(path))?,
            _ => bail!("{command} status | install <原始安装包> | remove"),
        };
        println!("{}", json!({"state":state}));
        if action != "status" && state == "pending" {
            std::process::exit(3010);
        }
        return Ok(());
    }
    if let [command, action] = args
        && command == "clients"
    {
        let state = runtime::clients(profile, action)?;
        println!("{}", json!({"state":state}));
        return Ok(());
    }
    if let [command, action] = args
        && command == "direct"
    {
        let state = direct::run(profile, action)?;
        println!("{}", json!({"state":state}));
        return Ok(());
    }
    if let [command, action, targets @ ..] = args
        && command == "services"
    {
        let (confirmed, targets) = match targets {
            [option, digest, rest @ ..] if option == "--confirmed-manager" => {
                (Some(digest.as_str()), rest)
            }
            _ => (None, targets),
        };
        progress::begin(targets.len());
        return services::run(profile, action, targets, confirmed);
    }
    if let [command, root] = args
        && command == "check-connection"
    {
        let error = runtime::check_connection(profile, Path::new(root))?;
        println!("{}", json!({"adapter":profile.id, "managerError":error}));
        return Ok(());
    }
    if let [command, root] = args
        && command == "verify"
    {
        runtime::verify(profile, Path::new(root))?;
        println!(
            "{}",
            json!({"runtime":profile.version, "adapter":profile.id})
        );
        return Ok(());
    }
    let mut with_account = false;
    let mut device_model = None;
    let mut groups = &[][..];
    let (path, request) = match args {
        [command, path, _] if command == "repair-manager" => (path, None),
        [command, path, options @ ..] if command == "setup" => {
            with_account = options.first().is_some_and(|option| option == "--account");
            let rest = &options[usize::from(with_account)..];
            device_model = rest
                .first()
                .and_then(|option| option.strip_prefix("--device-service="));
            groups = &rest[usize::from(device_model.is_some())..];
            (path, None)
        }
        [command, path, drivers @ ..] if command == "setup-drivers" => {
            ensure!(!drivers.is_empty(), "请选择驱动组");
            groups = drivers;
            (path, None)
        }
        [command, path, model] if command == "deploy-device" => {
            device_model = Some(model.as_str());
            (path, None)
        }
        [command, path]
            if matches!(
                command.as_str(),
                "inspect"
                    | "deploy"
                    | "deploy-account"
                    | "uninstall"
                    | "uninstall-preview"
                    | "uninstall-full"
            ) =>
        {
            (path, None)
        }
        [command, path, output, ids @ ..] if command == "stage" => (path, Some((output, ids))),
        _ => bail!(
            "hyperfluent-core [--runtime <版本>] inspect <exe> | stage <exe> <新目录> <组件...> | deploy <exe> | setup <exe> [--account] [--device-service=TMxxxx] [驱动组...] | setup-drivers <exe> <驱动组...> | deploy-account <exe> | deploy-device <exe> <TMxxxx> | verify <版本目录> | repair-manager <exe> <原文件 SHA256 或 missing> | uninstall-preview <exe> | uninstall <exe> | services <操作> [名称...] | lan status/apply/restore | lan recover <pid> | direct status/enable/remove | (pad-drivers|cast-drivers|camera-drivers|vfs-drivers) status/install <exe>/remove | clients status/register/remove"
        ),
    };
    if !groups.is_empty() {
        drivers::check_plan(profile, groups)?;
    }
    let with_device = device_model.is_some();
    progress::begin(match args[0].as_str() {
        "setup" => {
            5 + usize::from(with_account || with_device)
                + usize::from(with_account)
                + usize::from(with_device)
                + services::INTERCONNECT.len()
                + groups.len()
        }
        "setup-drivers" => 3 + groups.len(),
        "deploy" | "repair-manager" => 5,
        "uninstall-full" => 15 + services::SERVICES.len(),
        "deploy-account" => 4,
        "deploy-device" => 5,
        _ => 3,
    });
    progress::next("验证安装包数字签名和小米发布者");
    let (mut file, publisher) = trust::open_verified(Path::new(path))?;
    progress::next("读取安装包版本和归档目录");
    let installer = installer::parse(&mut file).context("无法读取小米电脑管家安装包")?;
    progress::next("核对互联、服务和右键扩展组件清单");
    let components = adapter::components(&installer)?;
    if !matches!(args[0].as_str(), "inspect" | "stage") {
        ensure!(
            installer.manifest.product_version == profile.version,
            "安装包与所选版本 {} 不一致",
            profile.version
        );
    }
    if args[0] == "repair-manager" {
        return stage::repair_manager(profile, &mut file, &installer, &args[2]);
    }
    if let Some(model) = device_model {
        ensure!(
            installer
                .manifest
                .models
                .as_ref()
                .is_some_and(|models| models.iter().any(|item| item.eq_ignore_ascii_case(model))),
            "此安装包的支持机型列表不包含 {model}，未安装小米设备服务"
        );
        services::require_missing("MiDeviceService")?;
    }
    if matches!(
        args[0].as_str(),
        "uninstall" | "uninstall-preview" | "uninstall-full"
    ) {
        let pending = stage::uninstall(profile, &mut file, &installer, &args[0])?;
        if pending {
            std::process::exit(3010);
        }
        return Ok(());
    }
    if matches!(args[0].as_str(), "deploy" | "setup") {
        progress::next("检查已有安装及同名服务冲突");
        services::check_new_install()?;
        if with_account {
            services::require_missing("MiService")?;
        }
        progress::next("解压小米电脑管家主程序和互联组件");
        let root = runtime::managed(profile)?;
        ensure!(!removal::journal(&root).try_exists()?, "请先继续完成上次卸载");
        stage::deploy(profile, &mut file, &installer, &root)?;
    }
    let mut filter_baseline = None;
    if with_account || with_device || args[0] == "deploy-account" {
        progress::next("提取并验证小米服务安装包 MiService2_Setup.exe");
        stage::deploy_services(
            profile,
            &mut file,
            &installer,
            &runtime::managed(profile)?,
            with_account || args[0] == "deploy-account",
            with_device,
        )?;
        if with_account || with_device {
            let mut targets = Vec::new();
            if with_account {
                targets.push("MiService".to_owned());
            }
            if with_device {
                filter_baseline =
                    services::netfilter::before_device(profile, &runtime::managed(profile)?)?;
                targets.push("MiDeviceService".to_owned());
            }
            services::run(profile, "start", &targets, None)?;
        }
    }
    if args[0] == "setup" {
        services::start_interconnect(profile)?;
    }
    if let Some(before) = filter_baseline {
        services::netfilter::after_device(profile, &runtime::managed(profile)?, before)?;
    }
    if matches!(args[0].as_str(), "setup" | "setup-drivers") {
        let mut restart = false;
        for group in groups {
            progress::next(&format!("安装驱动 · {}", progress::driver(group)));
            let state = drivers::install_from(profile, group, &mut file, &installer)
                .with_context(|| format!("未能安装 {group}"))?;
            restart |= state == "pending";
        }
        if restart {
            std::process::exit(3010);
        }
        return Ok(());
    }
    if let Some((output, ids)) = request {
        stage::extract(&mut file, &installer, &components, ids, Path::new(output))?;
    }
    let packages: Vec<_> = installer
        .manifest
        .packages
        .iter()
        .map(|package| {
            json!({
                "name": package.name,
                "files": package.files.len(),
                "bytes": installer.archives[&package.name].size,
            })
        })
        .collect();
    let report = json!({
        "core": env!("CARGO_PKG_VERSION"),
        "publisher": publisher,
        "runtime": installer.manifest.product_version,
        "adapter": adapter::profile(&installer.manifest.product_version).map(|item| item.id),
        "models": installer.manifest.models,
        "packages": packages,
        "components": components,
    });
    println!("{report}");
    Ok(())
}
