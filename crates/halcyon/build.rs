use std::env;
use std::fs;
use std::path::PathBuf;
use std::process::Command;

fn main() {
    println!("cargo:rerun-if-changed=app.rc");
    println!("cargo:rerun-if-changed=../../assets/icons/app.ico");
    println!("cargo:rerun-if-env-changed=CARGO_PKG_VERSION");

    let target_os = env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();
    if target_os != "windows" {
        return;
    }

    let out_dir = PathBuf::from(env::var("OUT_DIR").expect("OUT_DIR"));
    let manifest_dir = PathBuf::from(env::var("CARGO_MANIFEST_DIR").expect("CARGO_MANIFEST_DIR"));
    let target_env = env::var("CARGO_CFG_TARGET_ENV").unwrap_or_default();
    let res_obj = out_dir.join("halcyon_res.o");

    // Stamp CARGO_PKG_VERSION into a generated .rc inside OUT_DIR so VERSIONINFO never drifts.
    let pkg_ver = env::var("CARGO_PKG_VERSION").unwrap_or_else(|_| "0.0.0".to_string());
    let core_ver = pkg_ver.split(['-', '+']).next().unwrap_or("0.0.0");
    let mut parts = core_ver.split('.').map(|s| s.parse::<u32>().unwrap_or(0));
    let (maj, min, pat) = (
        parts.next().unwrap_or(0),
        parts.next().unwrap_or(0),
        parts.next().unwrap_or(0),
    );
    let ico_abs = manifest_dir
        .join("../../assets/icons/app.ico")
        .to_string_lossy()
        .replace('\\', "/");
    let tpl = fs::read_to_string(manifest_dir.join("app.rc")).expect("read app.rc");
    let rendered = tpl
        .replace("../../assets/icons/app.ico", &ico_abs)
        .replace("3,0,0,0", &format!("{maj},{min},{pat},0"))
        .replace("\"3.0.0\"", &format!("\"{pkg_ver}\""));
    let gen_rc = out_dir.join("app_generated.rc");
    fs::write(&gen_rc, rendered).expect("write generated app.rc");

    if target_env == "gnu" {
        let windres = env::var("WINDRES").unwrap_or_else(|_| "windres".to_string());
        let status = Command::new(&windres)
            .args([
                "-i",
                gen_rc.to_str().unwrap(),
                "-O",
                "coff",
                "-o",
                res_obj.to_str().unwrap(),
            ])
            .status();
        if let Ok(st) = status {
            if st.success() {
                println!("cargo:rustc-link-arg-bin=halcyon={}", res_obj.display());
            } else {
                println!("cargo:warning=windres exited with {st}; exe icon omitted");
            }
        } else {
            println!("cargo:warning=windres not found; exe icon omitted");
        }
    }
}
