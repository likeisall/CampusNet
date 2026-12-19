use std::ptr;

use base64::Engine;
use halcyon_core::accounts::{PasswordProtector, DPAPI_MACHINE_PREFIX, DPAPI_USER_PREFIX};
use windows_sys::Win32::Foundation::LocalFree;
use windows_sys::Win32::Security::Cryptography::{
    CryptProtectData, CryptUnprotectData, CRYPTPROTECT_LOCAL_MACHINE, CRYPTPROTECT_UI_FORBIDDEN,
    CRYPT_INTEGER_BLOB,
};

/// Primary DPAPI entropy for Halcyon current-user accounts (`accounts.txt`).
const USER_ENTROPY: &[u8] = b"Halcyon-DPAPI-v1";
/// Legacy entropy matching `CampusNet-WinUI` v2.2.2 `PasswordProtector.cs` for seamless migration.
const LEGACY_USER_ENTROPY: &[u8] = b"CampusNet-WinUI-DPAPI-v1";
/// Primary DPAPI entropy for Windows Service (`LOCAL_MACHINE`) credentials in `service-accounts.txt`.
const MACHINE_ENTROPY: &[u8] = b"Halcyon-Service-DPAPI-v1";
/// Legacy service entropy for seamless decryption during v3 rename upgrades.
const LEGACY_MACHINE_ENTROPY: &[u8] = b"CampusNet-Service-DPAPI-v1";

pub struct DpapiProtector {
    machine_scope: bool,
}

impl DpapiProtector {
    pub fn user() -> Self {
        Self { machine_scope: false }
    }

    pub fn machine() -> Self {
        Self { machine_scope: true }
    }

    fn prefix(&self) -> &'static str {
        if self.machine_scope {
            DPAPI_MACHINE_PREFIX
        } else {
            DPAPI_USER_PREFIX
        }
    }

    fn entropy(&self) -> &'static [u8] {
        if self.machine_scope {
            MACHINE_ENTROPY
        } else {
            USER_ENTROPY
        }
    }

    fn legacy_entropy(&self) -> &'static [u8] {
        if self.machine_scope {
            LEGACY_MACHINE_ENTROPY
        } else {
            LEGACY_USER_ENTROPY
        }
    }

    fn flags(&self) -> u32 {
        if self.machine_scope {
            CRYPTPROTECT_UI_FORBIDDEN | CRYPTPROTECT_LOCAL_MACHINE
        } else {
            CRYPTPROTECT_UI_FORBIDDEN
        }
    }
}

impl PasswordProtector for DpapiProtector {
    fn is_protected(&self, stored: &str) -> bool {
        let t = stored.trim_start();
        let pref = self.prefix();
        t.len() >= pref.len() && t[..pref.len()].eq_ignore_ascii_case(pref)
    }

    fn protect(&self, plain: &str) -> Result<String, String> {
        if plain.is_empty() {
            return Ok(String::new());
        }
        let mut input = plain.as_bytes().to_vec();
        let mut entropy = self.entropy().to_vec();
        let descr: Vec<u16> = "Halcyon Account Password\0".encode_utf16().collect();

        let in_blob = CRYPT_INTEGER_BLOB {
            cbData: input.len() as u32,
            pbData: input.as_mut_ptr(),
        };
        let entropy_blob = CRYPT_INTEGER_BLOB {
            cbData: entropy.len() as u32,
            pbData: entropy.as_mut_ptr(),
        };
        let mut out_blob = CRYPT_INTEGER_BLOB {
            cbData: 0,
            pbData: ptr::null_mut(),
        };

        let ok = unsafe {
            CryptProtectData(
                &in_blob,
                descr.as_ptr(),
                &entropy_blob,
                ptr::null_mut(),
                ptr::null_mut(),
                self.flags(),
                &mut out_blob,
            )
        };
        zero_slice(&mut input);
        if ok == 0 {
            return Err("Windows DPAPI 加密失败".to_string());
        }
        let cipher = if out_blob.cbData > 0 && !out_blob.pbData.is_null() {
            unsafe { std::slice::from_raw_parts(out_blob.pbData, out_blob.cbData as usize) }.to_vec()
        } else {
            Vec::new()
        };
        free_local_blob(&mut out_blob);
        let b64 = base64::engine::general_purpose::STANDARD.encode(cipher);
        Ok(format!("{}{b64}", self.prefix()))
    }

    fn unprotect(&self, stored: &str) -> Option<String> {
        if stored.is_empty() {
            return Some(String::new());
        }
        let trimmed = stored.trim();
        let pref = self.prefix();
        if trimmed.len() < pref.len() || !trimmed[..pref.len()].eq_ignore_ascii_case(pref) {
            return None;
        }
        let cipher = base64::engine::general_purpose::STANDARD
            .decode(&trimmed[pref.len()..])
            .ok()?;
        for ent in [self.entropy(), self.legacy_entropy()] {
            if let Some(plain) = unprotect_with_entropy(&cipher, ent, self.flags()) {
                return Some(plain);
            }
        }
        None
    }
}

fn unprotect_with_entropy(cipher_src: &[u8], entropy_src: &[u8], flags: u32) -> Option<String> {
    let mut cipher = cipher_src.to_vec();
    let mut entropy = entropy_src.to_vec();
    let in_blob = CRYPT_INTEGER_BLOB {
        cbData: cipher.len() as u32,
        pbData: cipher.as_mut_ptr(),
    };
    let entropy_blob = CRYPT_INTEGER_BLOB {
        cbData: entropy.len() as u32,
        pbData: entropy.as_mut_ptr(),
    };
    let mut out_blob = CRYPT_INTEGER_BLOB {
        cbData: 0,
        pbData: ptr::null_mut(),
    };

    let ok = unsafe {
        CryptUnprotectData(
            &in_blob,
            ptr::null_mut(),
            &entropy_blob,
            ptr::null_mut(),
            ptr::null_mut(),
            flags,
            &mut out_blob,
        )
    };
    if ok == 0 {
        return None;
    }
    let plain_bytes = if out_blob.cbData > 0 && !out_blob.pbData.is_null() {
        unsafe { std::slice::from_raw_parts(out_blob.pbData, out_blob.cbData as usize) }.to_vec()
    } else {
        Vec::new()
    };
    free_local_blob(&mut out_blob);
    match String::from_utf8(plain_bytes) {
        Ok(s) => Some(s),
        Err(e) => {
            let mut bad = e.into_bytes();
            zero_slice(&mut bad);
            None
        }
    }
}

fn zero_slice(buf: &mut [u8]) {
    for b in buf {
        unsafe { ptr::write_volatile(b, 0) };
    }
}

fn free_local_blob(blob: &mut CRYPT_INTEGER_BLOB) {
    if !blob.pbData.is_null() {
        unsafe {
            let s = std::slice::from_raw_parts_mut(blob.pbData, blob.cbData as usize);
            zero_slice(s);
            LocalFree(blob.pbData as _);
        }
        blob.pbData = ptr::null_mut();
    }
    blob.cbData = 0;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dpapi_user_and_machine_roundtrip_and_isolation() {
        let user = DpapiProtector::user();
        let machine = DpapiProtector::machine();

        assert_eq!(user.protect("").unwrap(), "");
        assert_eq!(user.unprotect("").unwrap(), "");

        let sample = "P@ssw0rd-中文测试-2026!";
        let u_ct = user.protect(sample).expect("user protect");
        assert!(u_ct.starts_with(DPAPI_USER_PREFIX));
        assert!(user.is_protected(&u_ct));
        assert!(!machine.is_protected(&u_ct));
        assert_eq!(user.unprotect(&u_ct).as_deref(), Some(sample));
        assert_eq!(machine.unprotect(&u_ct), None);

        // Even swapping prefix must fail because user/machine entropies differ.
        let swapped_to_machine = format!(
            "{}{}",
            DPAPI_MACHINE_PREFIX,
            u_ct.strip_prefix(DPAPI_USER_PREFIX).unwrap()
        );
        assert_eq!(machine.unprotect(&swapped_to_machine), None);

        // LOCAL_MACHINE DPAPI (independent entropy).
        match machine.protect(sample) {
            Ok(m_ct) => {
                assert!(m_ct.starts_with(DPAPI_MACHINE_PREFIX));
                assert!(machine.is_protected(&m_ct));
                assert!(!user.is_protected(&m_ct));
                assert_eq!(machine.unprotect(&m_ct).as_deref(), Some(sample));
                assert_eq!(user.unprotect(&m_ct), None);

                let swapped_to_user = format!(
                    "{}{}",
                    DPAPI_USER_PREFIX,
                    m_ct.strip_prefix(DPAPI_MACHINE_PREFIX).unwrap()
                );
                assert_eq!(user.unprotect(&swapped_to_user), None);
            }
            Err(e) => panic!("machine DPAPI protect failed: {e}"),
        }

        // Legacy CampusNet-WinUI v2.2.2 entropy must still decrypt seamlessly under user scope.
        let mut legacy_in = sample.as_bytes().to_vec();
        let mut legacy_ent = LEGACY_USER_ENTROPY.to_vec();
        let mut legacy_out = CRYPT_INTEGER_BLOB { cbData: 0, pbData: ptr::null_mut() };
        let ok = unsafe {
            CryptProtectData(
                &CRYPT_INTEGER_BLOB { cbData: legacy_in.len() as u32, pbData: legacy_in.as_mut_ptr() },
                ptr::null(),
                &CRYPT_INTEGER_BLOB { cbData: legacy_ent.len() as u32, pbData: legacy_ent.as_mut_ptr() },
                ptr::null_mut(),
                ptr::null_mut(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut legacy_out,
            )
        };
        assert_ne!(ok, 0);
        let legacy_cipher = unsafe {
            std::slice::from_raw_parts(legacy_out.pbData, legacy_out.cbData as usize)
        }.to_vec();
        free_local_blob(&mut legacy_out);
        let legacy_stored = format!(
            "{}{}",
            DPAPI_USER_PREFIX,
            base64::engine::general_purpose::STANDARD.encode(legacy_cipher)
        );
        assert_eq!(user.unprotect(&legacy_stored).as_deref(), Some(sample));
        assert_eq!(machine.unprotect(&legacy_stored), None);

        // Corrupted payload must safely return None.
        assert_eq!(user.unprotect("dpapi:not-valid-base64!!!"), None);
        assert_eq!(user.unprotect("dpapi:AAAA"), None);
    }
}
