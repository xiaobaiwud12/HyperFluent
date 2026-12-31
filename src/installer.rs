use anyhow::{Context, Result, ensure};
use serde::Deserialize;
use std::collections::BTreeMap;
use std::io::{Read, Seek, SeekFrom};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Manifest {
    pub product_name: String,
    pub product_version: String,
    pub main_app_name: String,
    pub packages: Vec<Package>,
    #[serde(rename = "support_tm_list")]
    pub models: Option<Vec<String>>,
}

#[derive(Deserialize)]
pub struct Package {
    pub name: String,
    pub files: Vec<String>,
    pub destination: Option<String>,
}

pub struct Archive {
    pub offset: u64,
    pub size: u64,
}

pub struct Installer {
    #[cfg(test)]
    pub actions: serde_json::Value,
    pub manifest: Manifest,
    pub archives: BTreeMap<String, Archive>,
}

fn read_bytes<const SIZE: usize>(input: &mut impl Read) -> Result<[u8; SIZE]> {
    let mut bytes = [0; SIZE];
    input.read_exact(&mut bytes)?;
    Ok(bytes)
}

fn read_number(input: &mut impl Read) -> Result<u64> {
    Ok(u32::from_le_bytes(read_bytes(input)?) as u64)
}

fn overlay(input: &mut (impl Read + Seek)) -> Result<(u64, u64)> {
    input.rewind()?;
    ensure!(read_bytes::<2>(input)? == *b"MZ", "缺少 DOS 文件头");
    input.seek(SeekFrom::Start(60))?;
    let pe = read_number(input)?;
    input.seek(SeekFrom::Start(pe))?;
    ensure!(read_bytes::<4>(input)? == *b"PE\0\0", "无效的 PE 文件头");
    let header = read_bytes::<20>(input)?;
    let count = u16::from_le_bytes([header[2], header[3]]);
    let size = u16::from_le_bytes([header[16], header[17]]);
    let directory = match read_bytes::<2>(input)? {
        [0x0b, 0x02] => 112,
        [0x0b, 0x01] => 96,
        _ => anyhow::bail!("无法识别 PE 格式"),
    };
    ensure!(u64::from(size) >= directory + 40, "PE 目录不完整");
    let optional = pe + 24;
    input.seek(SeekFrom::Start(optional + directory + 4 * 8))?;
    let certificate = read_number(input)?;
    let mut end = 0;
    for index in 0..u64::from(count) {
        input.seek(SeekFrom::Start(
            optional + u64::from(size) + index * 40 + 16,
        ))?;
        end = end.max(read_number(input)? + read_number(input)?);
    }
    ensure!(end > 0 && end < certificate, "未找到签名区之前的附加数据");
    Ok((end, certificate))
}

pub fn parse(input: &mut (impl Read + Seek)) -> Result<Installer> {
    let package = parse_ts(input)?;
    let manifest = &package.manifest;
    ensure!(
        manifest.product_name == "XiaomiPCManager"
            && manifest
                .main_app_name
                .eq_ignore_ascii_case("XiaomiPCManager.exe")
            && manifest.models.is_some(),
        "安装包不属于小米电脑管家"
    );
    Ok(package)
}

pub fn parse_service(version: &str, input: &mut (impl Read + Seek)) -> Result<Installer> {
    let package = parse_ts(input)?;
    let manifest = &package.manifest;
    ensure!(
        manifest.product_name == "MiService"
            && manifest.product_version == version
            && manifest.main_app_name == "MiService.exe",
        "小米服务安装包不匹配，需要 MiService {version}"
    );
    Ok(package)
}

fn parse_ts(input: &mut (impl Read + Seek)) -> Result<Installer> {
    let (start, certificate) = overlay(input)?;
    input.seek(SeekFrom::Start(start))?;
    ensure!(read_bytes::<4>(input)? == *b"TS\0\0", "不支持的安装包格式");
    let count = read_number(input)?;
    let mut manifest = None;
    #[cfg(test)]
    let mut actions = serde_json::Value::Null;
    let mut archives = BTreeMap::new();
    for index in 0..count {
        let kind = read_number(input)?;
        let raw = read_bytes::<16>(input)?;
        let name = std::str::from_utf8(&raw)?.trim_end_matches('\0');
        let size = read_number(input)?;
        let offset = input.stream_position()?;
        ensure!(
            offset + size <= certificate,
            "记录 {index} 超出签名数据边界"
        );
        if index == 0 {
            ensure!(kind == 1 && name.is_empty(), "首条记录应为安装清单");
            let mut bytes = Vec::new();
            input.take(size).read_to_end(&mut bytes)?;
            manifest = Some(serde_json::from_slice::<Manifest>(&bytes).context("清单格式错误")?);
            #[cfg(test)]
            {
                actions = serde_json::from_slice(&bytes)?;
            }
        } else {
            ensure!(kind == 2 && !name.is_empty(), "未知归档记录 {index}");
            ensure!(
                size >= 32 && read_bytes::<6>(input)? == *b"7z\xbc\xaf\x27\x1c",
                "{name} 不是 7z 归档"
            );
            let previous = archives.insert(name.to_owned(), Archive { offset, size });
            ensure!(previous.is_none(), "归档名重复 {name}");
            input.seek(SeekFrom::Start(offset + size))?;
        }
    }
    let end = input.stream_position()?;
    ensure!(
        end.next_multiple_of(8) == certificate,
        "归档尾部与签名区不匹配"
    );
    let manifest = manifest.context("缺少安装清单")?;
    let mut names = std::collections::BTreeSet::new();
    for package in &manifest.packages {
        ensure!(
            names.insert(&package.name) && archives.contains_key(&package.name),
            "清单项重复或缺少归档 {}",
            package.name
        );
    }
    ensure!(names.len() == archives.len(), "包含清单未声明的归档");
    Ok(Installer {
        manifest,
        archives,
        #[cfg(test)]
        actions,
    })
}
