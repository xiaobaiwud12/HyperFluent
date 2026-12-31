use anyhow::{Result, ensure};
use windows_sys::Win32::Security::Cryptography::{BCRYPT_SHA256_ALG_HANDLE, BCryptHash};

pub fn sha256(bytes: &[u8]) -> Result<String> {
    let mut digest = [0u8; 32];
    let status = unsafe {
        BCryptHash(
            BCRYPT_SHA256_ALG_HANDLE,
            std::ptr::null(),
            0,
            bytes.as_ptr(),
            bytes.len().try_into()?,
            digest.as_mut_ptr(),
            digest.len() as u32,
        )
    };
    ensure!(status == 0, "无法核对文件指纹");
    Ok(digest.iter().map(|byte| format!("{byte:02X}")).collect())
}
