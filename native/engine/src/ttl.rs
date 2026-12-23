//! The packet loop behind Vodafone Sınırsız Modu.
//!
//! Packets are taken from the driver in batches and edited where they lie. Under load one
//! round trip to the kernel moves dozens of them instead of one; when there is a single
//! packet the driver returns it at once, so nothing waits for a batch to fill.

use crate::drift::Drift;
use crate::packet::{self, Ipv6};
use std::ffi::c_void;
use std::sync::atomic::{AtomicU32, AtomicU64, Ordering::Relaxed};
use std::time::Instant;

/// WINDIVERT_ADDRESS. Only the flag word is ever looked at.
#[repr(C, align(8))]
#[derive(Clone, Copy)]
pub struct Address {
    pub timestamp: i64,
    pub bits: u32,
    pub rest: [u32; 17],
}

const _: () = assert!(std::mem::size_of::<Address>() == 80);

pub const OUTBOUND: u32 = 1 << 17;
const IMPOSTOR: u32 = 1 << 19;
const IP_CHECKSUM: u32 = 1 << 21;

pub const BATCH: usize = 64;
pub const BUFFER: usize = 256 * 1024;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Driver {
    pub recv: unsafe extern "system" fn(isize, *mut u8, u32, *mut u32, u64, *mut Address, *mut u32, *mut c_void) -> i32,
    pub send: unsafe extern "system" fn(isize, *const u8, u32, *mut u32, u64, *const Address, u32, *mut c_void) -> i32,
    pub checksums: unsafe extern "system" fn(*mut u8, u32, *mut Address, u64) -> i32,
    pub last_error: unsafe extern "system" fn() -> u32,
    /// Only the smart queue uses it, to end one of its threads from the other.
    pub shutdown: unsafe extern "system" fn(isize, u32) -> i32,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Rule {
    pub time_to_live: u8,
    pub guard: u8,
    pub drop_ipv6: u8,
    pub reserved: u8,
}

/// Shared with the window, which only ever reads it.
#[repr(C)]
#[derive(Default)]
pub struct Counters {
    pub rewritten: AtomicU64,
    pub ipv6_dropped: AtomicU64,
    pub ipv6_forwarded: AtomicU64,
    pub checksum_failures: AtomicU64,
    pub batches: AtomicU64,
    pub stop: AtomicU32,
    pub reserved: AtomicU32,
}

#[derive(Debug, PartialEq, Eq, Clone, Copy)]
#[repr(u32)]
pub enum Event {
    Drift = 1,
    LoginSplit = 2,
    TransferSplit = 3,
    SplitFailed = 4,
    ChecksumFailed = 5,
}

/// What `Rule::fix` did to one packet.
#[derive(Debug, PartialEq, Eq, Clone, Copy)]
pub enum Verdict {
    Drop,
    Keep,
    Rewritten,
    ChecksumFailed,
}

impl Rule {
    fn fix(&self, packet: &mut [u8], address: &mut Address, counters: &Counters) -> Verdict {
        if packet.len() < 20 {
            return Verdict::Keep;
        }
        let at = match packet[0] >> 4 {
            4 => 8,
            6 => {
                if self.drop_ipv6 != 0 {
                    match packet::ipv6_disposition(packet) {
                        Ipv6::Drop => {
                            counters.ipv6_dropped.fetch_add(1, Relaxed);
                            return Verdict::Drop;
                        }
                        Ipv6::ForwardOnLink => {
                            counters.ipv6_forwarded.fetch_add(1, Relaxed);
                            return Verdict::Keep;
                        }
                        Ipv6::Forward => {
                            counters.ipv6_forwarded.fetch_add(1, Relaxed);
                        }
                    }
                }
                if packet.len() < 40 {
                    return Verdict::Keep;
                }
                7
            }
            _ => return Verdict::Keep,
        };

        // Re-injecting another driver's packet costs it one hop inside WinDivert.
        let target = if address.bits & IMPOSTOR != 0 { self.time_to_live.saturating_add(1) } else { self.time_to_live };
        let before = packet[at];
        // Below the guard is one of our own decoys: it has to expire on the way.
        if before < self.guard || before == target {
            return Verdict::Keep;
        }

        packet[at] = target;
        if packet::refresh_ip_checksum(packet) {
            // IPv6 has no header checksum to vouch for.
            if at == 8 {
                address.bits |= IP_CHECKSUM;
            }
            Verdict::Rewritten
        } else {
            packet[at] = before;
            Verdict::ChecksumFailed
        }
    }
}

/// Runs until the handle is shut down. Returns 0 for that, or the driver's error.
///
/// # Safety
/// `driver` must hold the WinDivert 2.2 entry points and `handle` an open handle that is
/// not closed before this returns.
pub unsafe fn run(driver: &Driver, handle: isize, rule: Rule, counters: &Counters, mut event: impl FnMut(Event)) -> i32 {
    let mut buffer = vec![0u8; BUFFER];
    let mut addresses = [ADDRESS; BATCH];
    let mut lengths = [0usize; BATCH];
    let mut drift = Drift::new(Instant::now());

    while counters.stop.load(Relaxed) == 0 {
        let mut received = 0u32;
        let mut address_bytes = std::mem::size_of_val(&addresses) as u32;
        if (driver.recv)(handle, buffer.as_mut_ptr(), BUFFER as u32, &mut received, 0,
            addresses.as_mut_ptr(), &mut address_bytes, std::ptr::null_mut()) == 0
        {
            match (driver.last_error)() {
                // The handle was shut down or closed.
                232 | 995 | 6 | 1168 => return 0,
                // A packet that did not fit: skip it rather than stop.
                122 => continue,
                0 => return -3,
                error => return error as i32,
            }
        }

        let count = (address_bytes as usize / std::mem::size_of::<Address>()).min(BATCH);
        let received = (received as usize).min(BUFFER);
        if count == 0 || received == 0 {
            continue;
        }
        counters.batches.fetch_add(1, Relaxed);

        let data = &mut buffer[..received];
        let whole = split_lengths(data, &mut lengths[..count]);
        if !whole {
            // The lengths do not add up, so where one packet ends is a guess. Editing on
            // a guess could corrupt traffic; hand the batch back as it came.
            send(driver, handle, data, &addresses[..count]);
            continue;
        }

        let mut rewritten = 0u32;
        // Packets kept so far that have not been sent: they are neighbours in the buffer
        // and go back in one call, in the order they arrived.
        let (mut run_at, mut run_first) = (0usize, 0usize);
        let mut at = 0usize;
        for i in 0..count {
            let end = at + lengths[i];
            let impostor = addresses[i].bits & IMPOSTOR != 0;
            let verdict = rule.fix(&mut data[at..end], &mut addresses[i], counters);
            match verdict {
                Verdict::Rewritten => {
                    counters.rewritten.fetch_add(1, Relaxed);
                    rewritten += !impostor as u32;
                }
                Verdict::ChecksumFailed => {
                    if counters.checksum_failures.fetch_add(1, Relaxed) == 0 {
                        event(Event::ChecksumFailed);
                    }
                }
                Verdict::Drop | Verdict::Keep => {}
            }

            let split = if verdict == Verdict::Drop { None } else { packet::split_minecraft_join(&data[at..end], rule.guard) };
            // A packet the driver refuses (an impostor that has been round two drivers until
            // its TTL ran out) is skipped there; the rest of the call still goes out.
            if verdict == Verdict::Drop || split.is_some() {
                send(driver, handle, &data[run_at..at], &addresses[run_first..i]);
                run_at = end;
                run_first = i + 1;

                if let Some((mut first, mut second, transfer)) = split {
                    let (mut a, mut b) = (addresses[i], addresses[i]);
                    let sent = (driver.checksums)(first.as_mut_ptr(), first.len() as u32, &mut a, 0) != 0
                        && (driver.checksums)(second.as_mut_ptr(), second.len() as u32, &mut b, 0) != 0
                        && send(driver, handle, &first, &[a])
                        && send(driver, handle, &second, &[b]);
                    event(if !sent { Event::SplitFailed } else if transfer { Event::TransferSplit } else { Event::LoginSplit });
                    if !sent {
                        // Identical bytes over whatever did leave: TCP keeps one copy.
                        send(driver, handle, &data[at..end], &addresses[i..=i]);
                    }
                }
            }
            at = end;
        }
        send(driver, handle, &data[run_at..at], &addresses[run_first..count]);

        if rewritten > 0 && drift.note(rewritten, Instant::now()) {
            event(Event::Drift);
        }
    }
    0
}

pub const ADDRESS: Address = Address { timestamp: 0, bits: 0, rest: [0; 17] };

/// Works out where each packet ends. False when the batch cannot be taken apart.
pub fn split_lengths(data: &[u8], lengths: &mut [usize]) -> bool {
    if let [only] = lengths {
        *only = data.len();
        return true;
    }
    let mut at = 0;
    for length in lengths.iter_mut() {
        match packet::declared_length(&data[at..]) {
            Some(value) => *length = value,
            None => return false,
        }
        at += *length;
    }
    at == data.len()
}

pub unsafe fn send(driver: &Driver, handle: isize, packets: &[u8], addresses: &[Address]) -> bool {
    if addresses.is_empty() {
        return true;
    }
    let mut sent = 0u32;
    (driver.send)(handle, packets.as_ptr(), packets.len() as u32, &mut sent, 0,
        addresses.as_ptr(), std::mem::size_of_val(addresses) as u32, std::ptr::null_mut()) != 0
        && sent as usize == packets.len()
}
