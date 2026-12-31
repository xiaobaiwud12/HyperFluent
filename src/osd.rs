use anyhow::{Context, Result, ensure};
use serde::Deserialize;
use sevenz_rust2::{ArchiveReader, Password};
use std::{
    fs,
    io::{self, Cursor, Read, Write},
    path::Path,
};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Images<'a> {
    pub version: &'a str,
    osd_sha256: &'a str,
}

pub fn profiles() -> Result<Vec<Images<'static>>> {
    Ok(serde_json::from_str(include_str!(
        "../compatibility/runtimes.json"
    ))?)
}

// Upgrade has only the installed copy. Pin the same bytes used to build the removal reference.
pub fn expand(root: &Path, version: &str) -> Result<usize> {
    let contract = profiles()?
        .into_iter()
        .find(|p| p.version == version)
        .context("未知 OSD 资源版本")?;
    let directory = root.join(r"res\Image");
    let file = directory.join("OSD_resource.7z");
    ensure!(
        fs::symlink_metadata(&file)?.is_file(),
        "OSD 资源不是普通文件"
    );
    let mut bytes = Vec::new();
    fs::File::open(file)?
        .take(32 * 1024 * 1024)
        .read_to_end(&mut bytes)?;
    ensure!(
        crate::digest::sha256(&bytes)? == contract.osd_sha256,
        "OSD 归档与对应版本原包不一致"
    );
    let mut archive = ArchiveReader::new(Cursor::new(bytes), Password::empty())?;
    let mut added = 0;
    archive.for_each_entries(|entry, reader| {
        // Both pinned archives contain only flat PNGs. Never replace a user's image.
        let name = Path::new(entry.name());
        if entry.is_directory
            || entry.is_anti_item
            || name.file_name() != Some(name.as_os_str())
            || name.extension() != Some("png".as_ref())
        {
            return Err(io::Error::other("OSD 归档包含非预期文件").into());
        }
        let path = directory.join(name);
        match fs::symlink_metadata(&path) {
            Ok(info) if info.is_file() => {
                io::copy(reader, &mut io::sink())?;
            }
            Ok(_) => return Err(io::Error::other("OSD 图片路径不是普通文件").into()),
            Err(e) if e.kind() == io::ErrorKind::NotFound => {
                let mut data = Vec::new();
                reader.read_to_end(&mut data)?;
                if data.len() as u64 != entry.size {
                    return Err(io::Error::other("OSD 图片不完整").into());
                }
                let temp = path.with_extension(format!("png.{}.tmp", std::process::id()));
                let mut output = fs::File::create_new(&temp)?;
                let result = output.write_all(&data);
                drop(output);
                let linked = result.and_then(|_| fs::hard_link(&temp, &path));
                fs::remove_file(temp)?;
                linked?;
                added += 1;
            }
            Err(e) => return Err(e.into()),
        }
        Ok(true)
    })?;
    Ok(added)
}
