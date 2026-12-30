//! The smart queue on a stand-in driver, with its real threads and the real clock.

use dpibypass_native::smart::{self, Shared, Start};
use dpibypass_native::ttl::{Address, Driver, ADDRESS, OUTBOUND};
use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering::SeqCst};
use std::sync::Mutex;
use std::time::{Duration, Instant};

static WAITING: Mutex<VecDeque<(Vec<u8>, u32)>> = Mutex::new(VecDeque::new());
static SENT: Mutex<Vec<(Instant, Vec<u8>, u32)>> = Mutex::new(Vec::new());
static CLOSED: AtomicBool = AtomicBool::new(false);
static REFUSE: AtomicBool = AtomicBool::new(false);
static CHECKSUMS: AtomicU32 = AtomicU32::new(0);
static ONE_AT_A_TIME: Mutex<()> = Mutex::new(());

unsafe extern "system" fn recv(_: isize, out: *mut u8, room: u32, got: *mut u32, _: u64, addresses: *mut Address, address_bytes: *mut u32, _: *mut c_void) -> i32 {
    loop {
        let mut waiting = WAITING.lock().unwrap();
        if !waiting.is_empty() {
            let (mut bytes, mut count) = (0usize, 0usize);
            while count < 64 && waiting.front().is_some_and(|(p, _)| bytes + p.len() <= room as usize) {
                let (packet, bits) = waiting.pop_front().unwrap();
                std::ptr::copy_nonoverlapping(packet.as_ptr(), out.add(bytes), packet.len());
                *addresses.add(count) = Address { bits, ..ADDRESS };
                bytes += packet.len();
                count += 1;
            }
            *got = bytes as u32;
            *address_bytes = (count * std::mem::size_of::<Address>()) as u32;
            return 1;
        }
        if CLOSED.load(SeqCst) {
            return 0;
        }
        drop(waiting);
        std::thread::sleep(Duration::from_micros(200));
    }
}

unsafe extern "system" fn send(_: isize, data: *const u8, length: u32, sent: *mut u32, _: u64, addresses: *const Address, address_bytes: u32, _: *mut c_void) -> i32 {
    if REFUSE.load(SeqCst) {
        return 0;
    }
    let data = std::slice::from_raw_parts(data, length as usize);
    let mut at = 0;
    for i in 0..address_bytes as usize / std::mem::size_of::<Address>() {
        let size = u16::from_be_bytes([data[at + 2], data[at + 3]]) as usize;
        SENT.lock().unwrap().push((Instant::now(), data[at..at + size].to_vec(), (*addresses.add(i)).bits));
        at += size;
    }
    assert_eq!(at, data.len());
    *sent = length;
    1
}

unsafe extern "system" fn checksums(_: *mut u8, _: u32, _: *mut Address, _: u64) -> i32 {
    CHECKSUMS.fetch_add(1, SeqCst);
    1
}

unsafe extern "system" fn last_error() -> u32 {
    232
}

unsafe extern "system" fn shutdown(_: isize, _: u32) -> i32 {
    CLOSED.store(true, SeqCst);
    1
}

const DRIVER: Driver = Driver { recv, send, checksums, last_error, shutdown };

fn tcp(port: u16, sequence: u32, payload: usize, flags: u8) -> Vec<u8> {
    let mut b = vec![0u8; 40 + payload];
    let length = b.len() as u16;
    b[0] = 0x45;
    b[2..4].copy_from_slice(&length.to_be_bytes());
    b[4..6].copy_from_slice(&7u16.to_be_bytes());
    b[8] = 64;
    b[9] = 6;
    b[20..22].copy_from_slice(&port.to_be_bytes());
    b[24..28].copy_from_slice(&sequence.to_be_bytes());
    b[32] = 0x50;
    b[33] = flags;
    for (i, byte) in b[40..].iter_mut().enumerate() {
        *byte = (sequence as usize + i) as u8;
    }
    b
}

fn sequence(b: &[u8]) -> u32 {
    u32::from_be_bytes(b[24..28].try_into().unwrap())
}

fn run(start: Start, packets: Vec<(Vec<u8>, u32)>, during: impl FnOnce(&Shared)) -> (i32, Vec<(Instant, Vec<u8>, u32)>) {
    WAITING.lock().unwrap().extend(packets);
    SENT.lock().unwrap().clear();
    CLOSED.store(false, SeqCst);
    let shared = Shared::default();
    let result = std::thread::scope(|scope| {
        let running = scope.spawn(|| unsafe { smart::run(&DRIVER, 1, &start, &shared) });
        // Also when a check in there fails, or the queue would run on for ever.
        let checked = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| during(&shared)));
        CLOSED.store(true, SeqCst);
        if let Err(failed) = checked {
            std::panic::resume_unwind(failed);
        }
        running.join().unwrap()
    });
    (result, std::mem::take(&mut SENT.lock().unwrap()))
}

const START: Start = Start { quiet_ms: 20.0, busy_ms: 200.0, uneven_ms: 0.0, carried: [8e6, 0.0], mtu: 1500, reserved: 0 };

#[test]
fn a_busy_direction_is_held_back_and_nothing_waiting_is_lost_at_the_end() {
    let _alone = ONE_AT_A_TIME.lock().unwrap_or_else(|p| p.into_inner());
    // 300 kB of download against 4.8 Mbit/s, and a game packet that comes after all of it.
    let mut packets: Vec<_> = (0..200u32).map(|i| (tcp(1, i * 1460, 1460, 0x10), 0)).collect();
    packets.push((tcp(2, 0, 1100, 0x10), 0));
    let mut early = 0;
    let (result, sent) = run(START, packets, |shared| {
        std::thread::sleep(Duration::from_millis(60));
        early = SENT.lock().unwrap().iter().map(|p| p.1.len()).sum();
        // What the line carried, and 84% of that while its queue empties: a line is taken
        // for one whose speed changes until it has shown otherwise.
        assert_eq!(shared.limit[0].load(SeqCst), 6_720_000);
        assert_eq!(shared.limit[1].load(SeqCst), 0);
    });
    assert_eq!(result, 0);
    // 4.8 Mbit/s is 36 kB in 60 ms; a loaded test machine may be slower, never faster.
    assert!((1..55_000).contains(&early), "{early}");
    assert!(sent.iter().position(|p| p.1[21] == 2).unwrap() < 20, "the lone packet does not wait for the download");
    let order: Vec<u32> = sent.iter().filter(|p| p.1[21] == 1).map(|p| sequence(&p.1)).collect();
    assert_eq!(order, (0..200).map(|i| i * 1460).collect::<Vec<_>>());
}

#[test]
fn a_large_outgoing_packet_leaves_as_ordinary_ones() {
    let _alone = ONE_AT_A_TIME.lock().unwrap_or_else(|p| p.into_inner());
    CHECKSUMS.store(0, SeqCst);
    let whole = tcp(1, 1000, 20_000, 0x99);
    let (_, sent) = run(START, vec![(whole.clone(), OUTBOUND), (whole.clone(), 0)], |_| std::thread::sleep(Duration::from_millis(60)));
    let (out, incoming): (Vec<_>, Vec<_>) = sent.into_iter().partition(|p| p.2 & OUTBOUND != 0);
    assert_eq!(incoming.len(), 1, "what has already arrived is left whole");
    assert_eq!(incoming[0].1, whole);
    assert_eq!(out.len(), 14);
    assert_eq!(CHECKSUMS.load(SeqCst), 14);
    assert!(out.iter().all(|p| p.1.len() <= 1500));
    assert_eq!(out.iter().flat_map(|p| p.1[40..].to_vec()).collect::<Vec<_>>(), whole[40..]);
    for (i, part) in out.iter().enumerate() {
        assert_eq!(sequence(&part.1), 1000 + 1460 * i as u32);
        assert_eq!(part.1[5], 7 + i as u8);
        let (first, last) = (i == 0, i == 13);
        assert_eq!(part.1[33], 0x10 | if first { 0x80 } else { 0 } | if last { 0x09 } else { 0 });
    }
}

#[test]
fn a_driver_that_takes_nothing_ends_it() {
    let _alone = ONE_AT_A_TIME.lock().unwrap_or_else(|p| p.into_inner());
    REFUSE.store(true, SeqCst);
    let packets = (0..300u32).map(|i| (tcp(i as u16, 0, 1460, 0x10), OUTBOUND)).collect();
    let started = Instant::now();
    let (result, _) = run(Start { carried: [0.0, 900e6], ..START }, packets, |_| {
        while !CLOSED.load(SeqCst) && started.elapsed() < Duration::from_secs(5) {
            std::thread::sleep(Duration::from_millis(1));
        }
    });
    REFUSE.store(false, SeqCst);
    assert!(result == -4 || result == 0, "{result}");
    assert!(started.elapsed() < Duration::from_secs(5));
}
