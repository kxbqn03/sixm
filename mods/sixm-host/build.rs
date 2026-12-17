use std::{env, fs, path::PathBuf};

fn main() {
    println!("cargo:rerun-if-env-changed=SIXM_EMBED_CLIENT_DLL");
    let out = PathBuf::from(env::var_os("OUT_DIR").expect("Cargo OUT_DIR"));
    let embedded = out.join("sixm-embedded.dll");
    if let Some(source) = env::var_os("SIXM_EMBED_CLIENT_DLL")
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
    {
        assert!(source.is_absolute(), "SIXM_EMBED_CLIENT_DLL must be absolute");
        println!("cargo:rerun-if-changed={}", source.display());
        let bytes = fs::read(&source).expect("read SIXM_EMBED_CLIENT_DLL");
        assert!(
            bytes.starts_with(b"MZ") && bytes.len() > 4096 && bytes.len() <= 64 * 1024 * 1024,
            "invalid embedded SixM client DLL"
        );
        fs::write(embedded, bytes).expect("embed SixM client DLL");
    } else {
        fs::write(embedded, []).expect("write empty embedded client marker");
    }
}
