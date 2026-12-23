//! `DpiBypass.Updater.exe`: the window that is there while the app is not.
//!
//! Setup replaces every file of the app, so the app cannot show how that is going. This
//! can: it is one small file, it runs from a temporary copy, and it needs nothing of what
//! is being replaced. It asks Windows for permission once, shows Setup's own progress and
//! starts the new version as the user it was started by.
//!
//! What it says on its standard output is for the app that started it: `started` once
//! Setup is running, and nothing at all when the user said no.

#![cfg_attr(windows, windows_subsystem = "windows")]

mod canvas;
mod sha256;
#[cfg(windows)]
mod windows;

/// Permission was refused, and nothing has been changed.
pub const REFUSED: i32 = 3;
/// The setup is not the file the app checked.
pub const DAMAGED: i32 = 4;
/// Setup ran and did not finish.
pub const FAILED: i32 = 5;

#[derive(Debug, Default, PartialEq, Eq)]
pub struct Options {
    pub setup: String,
    pub sha256: String,
    /// The installed program: its icon now, and what to start afterwards.
    pub app: String,
    pub version: String,
    /// Protection was on, so it goes on again.
    pub resume: bool,
    pub light: bool,
    pub still: bool,
}

fn parse(arguments: &[String]) -> Option<Options> {
    let mut options = Options::default();
    let mut rest = arguments.iter();
    while let Some(name) = rest.next() {
        match name.as_str() {
            "--resume" => options.resume = true,
            "--light" => options.light = true,
            "--still" => options.still = true,
            "--setup" => options.setup = rest.next()?.clone(),
            "--sha256" => options.sha256 = rest.next()?.to_ascii_lowercase(),
            "--app" => options.app = rest.next()?.clone(),
            "--version" => options.version = rest.next()?.clone(),
            _ => return None,
        }
    }

    let complete = !options.setup.is_empty() && !options.app.is_empty() && options.sha256.len() == 64;
    complete.then_some(options)
}

/// What the window is showing.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum Stage {
    Asking,
    /// The old version is being closed; how long that takes is not known.
    Closing,
    /// Files are being replaced, out of a thousand.
    Copying(u32),
    Opening,
    Failed,
}

impl Stage {
    pub fn title(self) -> &'static str {
        match self {
            Stage::Asking => "İzin bekleniyor",
            Stage::Closing | Stage::Copying(_) => "Güncelleniyor",
            Stage::Opening => "Güncelleme tamam",
            Stage::Failed => "Güncelleme kurulamadı",
        }
    }

    pub fn detail(self) -> &'static str {
        match self {
            Stage::Asking => "Windows izin istiyor. Çıkan pencerede “Evet”e bas.",
            Stage::Closing => "Eski sürüm kapatılıyor…",
            Stage::Copying(1000) => "Son ayarlar yapılıyor…",
            Stage::Copying(_) => "Yeni sürüm kuruluyor. Bir şey yapman gerekmiyor.",
            Stage::Opening => "Uygulama açılıyor…",
            Stage::Failed => "Uygulama yeniden açılıyor. Daha sonra tekrar deneyebilirsin.",
        }
    }

    /// How full the bar is, or nothing when that is not known.
    pub fn progress(self) -> Option<f32> {
        match self {
            Stage::Copying(done) => Some(done as f32 / 1000.0),
            Stage::Opening => Some(1.0),
            _ => None,
        }
    }
}

fn main() {
    let arguments: Vec<String> = std::env::args_os().skip(1).map(|a| a.to_string_lossy().into_owned()).collect();
    let Some(options) = parse(&arguments) else { std::process::exit(2) };
    #[cfg(windows)]
    std::process::exit(windows::run(options));
    #[cfg(not(windows))]
    std::process::exit(i32::from(sha256::of(options.setup.as_bytes()) == options.sha256));
}

#[cfg(test)]
mod tests {
    use super::*;

    fn read(line: &str) -> Option<Options> {
        parse(&line.split_whitespace().map(String::from).collect::<Vec<_>>())
    }

    #[test]
    fn a_complete_order_is_read() {
        let hash = "AB".repeat(32);
        let options = read(&format!("--setup C:\\s.exe --sha256 {hash} --app C:\\a.exe --version 1.2.3.4 --resume")).unwrap();
        assert_eq!(options.sha256, "ab".repeat(32));
        assert_eq!((options.setup.as_str(), options.app.as_str(), options.version.as_str()), ("C:\\s.exe", "C:\\a.exe", "1.2.3.4"));
        assert!(options.resume && !options.light && !options.still);
    }

    #[test]
    fn an_incomplete_or_unknown_order_is_refused() {
        let hash = "a".repeat(64);
        for bad in [
            String::new(),
            "--setup s.exe --app a.exe".into(),
            "--setup s.exe --app a.exe --sha256 abc".into(),
            format!("--sha256 {hash} --app a.exe"),
            format!("--setup s.exe --sha256 {hash}"),
            format!("--setup s.exe --app a.exe --sha256 {hash} --version"),
            format!("--setup s.exe --app a.exe --sha256 {hash} --other"),
        ] {
            assert_eq!(read(&bad), None, "{bad}");
        }
    }

    #[test]
    fn the_bar_only_shows_what_is_known() {
        assert_eq!(Stage::Closing.progress(), None);
        assert_eq!(Stage::Copying(250).progress(), Some(0.25));
        assert_eq!(Stage::Copying(1000).progress(), Some(1.0));
        assert_eq!(Stage::Failed.progress(), None);
    }
}
