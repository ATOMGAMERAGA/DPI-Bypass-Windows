//! Build script of all three crates: gives the finished file the name, maker and version
//! that Windows shows in Task Manager and in a permission question, and that a signing
//! service compares with the project before it signs anything.
//!
//! Microsoft's linker takes a compiled resource file as it is, and the format of one that
//! holds nothing but a version is short, so it is written here rather than by a dependency.

use std::{env, fs, path::Path};

const PRODUCT: &str = "DPI Bypass";
const MAKER: &str = "Atom (@atomvyn)";

fn main() {
    println!("cargo:rerun-if-changed=../version.rs");
    println!("cargo:rerun-if-env-changed=DPIBYPASS_VERSION");

    let (file, description) = match env::var("CARGO_PKG_NAME").unwrap().as_str() {
        "dpibypass-native" => ("DpiBypass.Native.dll", "DPI Bypass paket yolu"),
        "dpibypass-recovery" => ("DpiBypass.Recovery.exe", "DPI Bypass ağ kurtarma"),
        "dpibypass-updater" => ("DpiBypass.Updater.exe", "DPI Bypass güncelleme"),
        other => panic!("{other} has no version information"),
    };

    // The release build passes the version of the whole app, which has four parts.
    let version = env::var("DPIBYPASS_VERSION")
        .unwrap_or_else(|_| format!("{}.0", env::var("CARGO_PKG_VERSION").unwrap()));
    let parts: Vec<u16> = version.split('.').map(|part| part.parse().expect("version")).collect();
    assert_eq!(parts.len(), 4, "a Windows version has four parts: {version}");

    let path = Path::new(&env::var("OUT_DIR").unwrap()).join("version.res");
    let strings = [
        ("CompanyName", MAKER),
        ("FileDescription", description),
        ("FileVersion", &version),
        ("LegalCopyright", &format!("Copyright (c) {MAKER}")),
        ("OriginalFilename", file),
        ("ProductName", PRODUCT),
        ("ProductVersion", &version),
    ];
    fs::write(&path, resource(&parts, &strings, file.ends_with(".dll"))).unwrap();

    if env::var("CARGO_CFG_TARGET_ENV").as_deref() == Ok("msvc") {
        let kind = if file.ends_with(".dll") { "cdylib" } else { "bins" };
        println!("cargo:rustc-link-arg-{kind}={}", path.display());
    }
}

/// A .res file: the empty entry every one starts with, then the version.
fn resource(parts: &[u16], strings: &[(&str, &str)], library: bool) -> Vec<u8> {
    let mut fixed = Vec::new();
    let number = [parts[1], parts[0], parts[3], parts[2]];
    fixed.extend(0xFEEF04BDu32.to_le_bytes());
    fixed.extend(0x0001_0000u32.to_le_bytes());
    fixed.extend(number.iter().chain(&number).flat_map(|part| part.to_le_bytes()));
    // Flags' mask, flags, Windows NT, application or library, no subtype, no date.
    for value in [0x3Fu32, 0, 0x0004_0004, if library { 2 } else { 1 }, 0, 0, 0] {
        fixed.extend(value.to_le_bytes());
    }

    // Turkish, in Unicode.
    let texts = strings.iter().map(|(key, value)| text(key, value)).collect();
    let table = block("041f04b0", &[], 0, 1, texts);
    let language = [0x041Fu16, 0x04B0].iter().flat_map(|part| part.to_le_bytes()).collect::<Vec<_>>();
    let translation = block("Translation", &language, language.len(), 0, vec![]);
    let version = block("VS_VERSION_INFO", &fixed, fixed.len(), 0, vec![
        block("StringFileInfo", &[], 0, 1, vec![table]),
        block("VarFileInfo", &[], 0, 1, vec![translation]),
    ]);

    let mut file = entry(0, 0, 0, &[]);
    file.extend(entry(16, 1, 0x30, &version));
    file
}

fn entry(kind: u16, name: u16, flags: u16, data: &[u8]) -> Vec<u8> {
    let mut out = Vec::new();
    out.extend((data.len() as u32).to_le_bytes());
    out.extend(32u32.to_le_bytes());
    for value in [0xFFFF, kind, 0xFFFF, name, 0, 0, flags, if kind == 0 { 0 } else { 0x041F }] {
        out.extend(value.to_le_bytes());
    }
    out.extend([0; 8]);
    out.extend(data);
    pad(&mut out);
    out
}

fn text(key: &str, value: &str) -> Vec<u8> {
    let wide = wide(value);
    // Counted in characters here, and in bytes everywhere else.
    block(key, &wide, wide.len() / 2, 1, vec![])
}

fn block(key: &str, value: &[u8], length: usize, text: u16, children: Vec<Vec<u8>>) -> Vec<u8> {
    let mut out = vec![0, 0];
    out.extend((length as u16).to_le_bytes());
    out.extend(text.to_le_bytes());
    out.extend(wide(key));
    pad(&mut out);
    out.extend(value);
    for child in children {
        pad(&mut out);
        out.extend(child);
    }
    let size = (out.len() as u16).to_le_bytes();
    out[..2].copy_from_slice(&size);
    out
}

fn wide(text: &str) -> Vec<u8> {
    text.encode_utf16().chain([0]).flat_map(u16::to_le_bytes).collect()
}

fn pad(out: &mut Vec<u8>) {
    out.resize(out.len().div_ceil(4) * 4, 0);
}
