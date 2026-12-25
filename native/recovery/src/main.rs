//! `DpiBypass.Recovery.exe`: puts the machine's DNS back if the engine dies.
//!
//! It spends its life waiting for one process - or looks once, when Windows starts, for
//! what a power cut left behind - so it is not worth a .NET runtime. It has
//! no window and no console, and does no recovery itself: when a snapshot was left behind
//! it runs `DpiBypass.exe --restore-dns`, the same code that changed the settings.

#![cfg_attr(windows, windows_subsystem = "windows")]

#[cfg(windows)]
mod windows;

/// What the command line asks for.
#[derive(Debug, PartialEq, Eq)]
enum Job {
    /// Wait for this process to end, then recover.
    Watch(u32),
    /// Recover now.
    Restore,
    /// Recover now, unless an engine is running and the redirection is its own.
    RestoreOrphaned,
    Unknown,
}

fn parse(arguments: &[String]) -> Job {
    let verb = arguments.first().map(|a| a.trim_start_matches(['-', '/']).to_ascii_lowercase());
    match verb.as_deref() {
        Some("restore-dns") => Job::Restore,
        Some("restore-orphaned-dns") => Job::RestoreOrphaned,
        Some("dns-watchdog") => match arguments.get(1).and_then(|p| p.parse().ok()) {
            Some(pid) if pid > 0 => Job::Watch(pid),
            _ => Job::Unknown,
        },
        _ => Job::Unknown,
    }
}

fn main() {
    let arguments: Vec<String> = std::env::args_os().skip(1).map(|a| a.to_string_lossy().into_owned()).collect();
    let job = parse(&arguments);
    #[cfg(windows)]
    std::process::exit(windows::run(job));
    #[cfg(not(windows))]
    std::process::exit(if job == Job::Unknown { 2 } else { 0 });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn job(line: &str) -> Job {
        parse(&line.split_whitespace().map(String::from).collect::<Vec<_>>())
    }

    #[test]
    fn only_the_three_jobs_are_accepted() {
        assert_eq!(job("--dns-watchdog 42"), Job::Watch(42));
        assert_eq!(job("--restore-dns"), Job::Restore);
        assert_eq!(job("/Restore-DNS"), Job::Restore);
        assert_eq!(job("--restore-orphaned-dns"), Job::RestoreOrphaned);
        for bad in ["", "--dns-watchdog", "--dns-watchdog 0", "--dns-watchdog x", "--dns-watchdog -5", "--show"] {
            assert_eq!(job(bad), Job::Unknown, "{bad}");
        }
    }
}
