use crate::Job;
use std::ffi::{c_void, OsString};
use std::fs::{File, OpenOptions};
use std::os::windows::ffi::OsStringExt;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Child, Command};
use std::time::Duration;

type Handle = *mut c_void;

const SYNCHRONIZE: u32 = 0x0010_0000;
const INFINITE: u32 = u32::MAX;
const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const COMMON_APPDATA: i32 = 0x23;
const SEARCH_SYSTEM32: u32 = 0x800;
const EXTENDED_LIMITS: i32 = 9;
const KILL_ON_CLOSE: u32 = 0x2000;

#[link(name = "kernel32")]
extern "system" {
    fn OpenProcess(access: u32, inherit: i32, pid: u32) -> Handle;
    fn WaitForSingleObject(handle: Handle, milliseconds: u32) -> u32;
    fn CloseHandle(handle: Handle) -> i32;
    fn LoadLibraryExW(name: *const u16, file: Handle, flags: u32) -> Handle;
    fn GetProcAddress(module: Handle, name: *const u8) -> *const c_void;
    fn CreateJobObjectW(security: *const c_void, name: *const u16) -> Handle;
    fn SetInformationJobObject(job: Handle, class: i32, info: *const c_void, length: u32) -> i32;
    fn AssignProcessToJobObject(job: Handle, process: Handle) -> i32;
}

/// JOBOBJECT_EXTENDED_LIMIT_INFORMATION on 64-bit Windows; only the flags are used.
#[repr(C)]
#[derive(Default)]
struct JobLimits {
    times: [i64; 2],
    flags: u32,
    _pad: u32,
    sizes: [usize; 3],
    affinity: usize,
    classes: [u32; 2],
    io: [u64; 6],
    memory: [usize; 4],
}

const _: () = assert!(std::mem::size_of::<JobLimits>() == 144 || std::mem::size_of::<usize>() != 8);

/// 0 = nothing left to restore, 1 = the original settings are still pending, 2 = bad call.
pub fn run(job: Job) -> i32 {
    // Held until the end, so an engine that starts meanwhile waits its turn.
    let _alone = match job {
        Job::RestoreOrphaned if !pending() => return 0,
        Job::RestoreOrphaned => match engine_lock() {
            Ok(lock) => lock,
            Err(EngineRunning) => return 0,
        },
        _ => None,
    };
    match job {
        Job::Unknown => return 2,
        Job::Watch(pid) => {
            wait_for(pid);
            // An orderly stop removes the snapshot before the process ends; give what a
            // crash was writing a moment to settle.
            std::thread::sleep(Duration::from_millis(500));
        }
        Job::Restore | Job::RestoreOrphaned => {}
    }

    for attempt in 1..=3u64 {
        if !pending() {
            return 0;
        }
        restore();
        if attempt < 3 && pending() {
            std::thread::sleep(Duration::from_secs(attempt * 2));
        }
    }
    pending() as i32
}

fn wait_for(pid: u32) {
    // No handle means it had already gone: recovering is still the right thing to do.
    unsafe {
        let process = OpenProcess(SYNCHRONIZE, 0, pid);
        if !process.is_null() {
            WaitForSingleObject(process, INFINITE);
            CloseHandle(process);
        }
    }
}

/// Whether original DNS settings are still waiting to be put back.
fn pending() -> bool {
    match state_directory() {
        Some(directory) => directory.join("dns-snapshot.json").exists(),
        // Cannot tell, so let the app itself look.
        None => true,
    }
}

struct EngineRunning;

/// The file an engine keeps open, for itself alone, as long as it runs.
fn engine_lock() -> Result<Option<File>, EngineRunning> {
    const SHARING_VIOLATION: i32 = 32;
    let Some(directory) = state_directory() else { return Ok(None) };
    let file = directory.join("engine-owner.lock");
    match OpenOptions::new().read(true).write(true).create(true).truncate(false).share_mode(0).open(file) {
        Ok(lock) => Ok(Some(lock)),
        Err(error) if error.raw_os_error() == Some(SHARING_VIOLATION) => Err(EngineRunning),
        Err(_) => Ok(None),
    }
}

fn state_directory() -> Option<PathBuf> {
    type GetFolderPath = unsafe extern "system" fn(Handle, i32, Handle, u32, *mut u16) -> i32;
    let name: Vec<u16> = "shell32.dll\0".encode_utf16().collect();
    let mut path = [0u16; 260];
    unsafe {
        // Loaded only once it is needed, which is normally never.
        let shell = LoadLibraryExW(name.as_ptr(), std::ptr::null_mut(), SEARCH_SYSTEM32);
        if shell.is_null() {
            return None;
        }
        let function = GetProcAddress(shell, c"SHGetFolderPathW".as_ptr().cast());
        if function.is_null() {
            return None;
        }
        let function: GetFolderPath = std::mem::transmute(function);
        if function(std::ptr::null_mut(), COMMON_APPDATA, std::ptr::null_mut(), 0, path.as_mut_ptr()) != 0 {
            return None;
        }
    }
    let end = path.iter().position(|&c| c == 0)?;
    Some(Path::new(&OsString::from_wide(&path[..end])).join("DPI Bypass"))
}

fn restore() {
    let Some(folder) = std::env::current_exe().ok().and_then(|p| p.parent().map(Path::to_path_buf)) else { return };
    let started = Command::new(folder.join("DpiBypass.exe"))
        .arg("--restore-dns")
        .current_dir(&folder)
        .creation_flags(CREATE_NO_WINDOW)
        .spawn();
    if let Ok(mut child) = started {
        // Setup ends this process when it has waited long enough; the one doing the work
        // must not be left behind holding the files Setup is about to replace.
        let job = tie(&child);
        let _ = child.wait();
        if !job.is_null() {
            unsafe { CloseHandle(job) };
        }
    }
}

fn tie(child: &Child) -> Handle {
    unsafe {
        let job = CreateJobObjectW(std::ptr::null(), std::ptr::null());
        if !job.is_null() {
            let limits = JobLimits { flags: KILL_ON_CLOSE, ..Default::default() };
            SetInformationJobObject(job, EXTENDED_LIMITS, (&limits as *const JobLimits).cast(), std::mem::size_of::<JobLimits>() as u32);
            AssignProcessToJobObject(job, child.as_raw_handle() as Handle);
        }
        job
    }
}
