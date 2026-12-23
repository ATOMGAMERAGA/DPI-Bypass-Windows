//! `DpiBypass.Native.dll`: the C boundary DpiBypass.Core calls through `NativeTtlLoop`.
//!
//! The driver's entry points are handed in rather than linked, so the same library is
//! driven by a fake one in the tests and never searches for a DLL itself.

pub mod drift;
pub mod pace;
pub mod packet;
pub mod shaper;
pub mod smart;
pub mod ttl;

use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};

/// Bumped whenever a structure or a signature below changes. The app falls back to its
/// own implementation when it does not match.
pub const ABI: u32 = 2;

#[no_mangle]
pub extern "system" fn dpb_abi_version() -> u32 {
    ABI
}

/// Runs the hotspot loop on the calling thread until its handle is shut down.
///
/// Returns 0 after a shutdown, a Win32 error, or a negative number for a fault of its own.
///
/// # Safety
/// Every pointer must be valid until this returns. See [`ttl::run`].
#[no_mangle]
pub unsafe extern "system" fn dpb_ttl_run(
    driver: *const ttl::Driver,
    handle: isize,
    rule: *const ttl::Rule,
    counters: *const ttl::Counters,
    event: extern "system" fn(*mut c_void, u32),
    context: *mut c_void,
) -> i32 {
    if driver.is_null() || rule.is_null() || counters.is_null() {
        return -1;
    }
    let (driver, rule, counters) = (*driver, *rule, &*counters);
    catch_unwind(AssertUnwindSafe(|| ttl::run(&driver, handle, rule, counters, |e| event(context, e as u32))))
        .unwrap_or(-2)
}

/// Runs the smart queue on the calling thread and one of its own until its handle is shut
/// down for receiving. Whatever is still waiting by then is sent on, not lost.
///
/// Returns as [`dpb_ttl_run`] does.
///
/// # Safety
/// Every pointer must be valid until this returns. See [`smart::run`].
#[no_mangle]
pub unsafe extern "system" fn dpb_queue_run(
    driver: *const ttl::Driver,
    handle: isize,
    start: *const smart::Start,
    shared: *const smart::Shared,
) -> i32 {
    if driver.is_null() || start.is_null() || shared.is_null() {
        return -1;
    }
    catch_unwind(AssertUnwindSafe(|| smart::run(&*driver, handle, &*start, &*shared))).unwrap_or(-2)
}
