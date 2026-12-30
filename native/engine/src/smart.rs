//! Runs the smart queue on the driver: one thread takes packets, another sends them when
//! their turn comes.

use crate::pace::{Pace, OUT};
use crate::packet;
use crate::shaper::{Item, Line};
use crate::ttl::{self, Address, Driver, ADDRESS, BATCH, BUFFER, OUTBOUND};
use std::panic::{catch_unwind, resume_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicI64, Ordering::Relaxed};
use std::sync::{Condvar, Mutex, MutexGuard};
use std::time::{Duration, Instant};

const SHUTDOWN_RECV: u32 = 1;
const SHUTDOWN_BOTH: u32 = 3;

/// What was seen when the queue was noticed.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct Start {
    pub quiet_ms: f64,
    pub busy_ms: f64,
    /// How far a quiet round trip usually lies above the lowest.
    pub uneven_ms: f64,
    /// Bits per second, received and sent.
    pub carried: [f64; 2],
    pub mtu: u32,
    pub reserved: u32,
}

/// Shared with the app while this runs. It writes the first two, this writes the rest.
#[repr(C)]
#[derive(Default)]
pub struct Shared {
    /// The last measured round trip in microseconds, and how many there have been.
    pub round_trip: AtomicI64,
    pub round_trips: AtomicI64,
    /// Bits per second each direction is held to; zero while it is left alone.
    pub limit: [AtomicI64; 2],
    pub carried: [AtomicI64; 2],
    pub packets: AtomicI64,
    pub dropped: AtomicI64,
    pub largest: [AtomicI64; 2],
    /// One once easing off has turned out not to help.
    pub helpless: AtomicI64,
    /// How uneven the round trip is found to be by itself, in microseconds.
    pub jitter: AtomicI64,
    /// How much longer it gets merely because the line is busy, in microseconds.
    pub busy: AtomicI64,
    /// How much the speed of the line moves, in thousandths.
    pub swing: AtomicI64,
}

struct State {
    lines: [Line<Address>; 2],
    ended: bool,
}

struct Queue {
    state: Mutex<State>,
    arrived: Condvar,
    clock: Instant,
}

impl Queue {
    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    fn now(&self) -> u64 {
        self.clock.elapsed().as_micros() as u64 + 1
    }
}

/// Runs until the handle is shut down for receiving. Returns 0 for that, or the error.
///
/// # Safety
/// `driver` must hold the WinDivert 2.2 entry points and `handle` an open handle that is
/// not closed before this returns.
pub unsafe fn run(driver: &Driver, handle: isize, start: &Start, shared: &Shared) -> i32 {
    let queue = Queue {
        state: Mutex::new(State { lines: [Line::new(true), Line::new(false)], ended: false }),
        arrived: Condvar::new(),
        clock: Instant::now(),
    };
    std::thread::scope(|scope| {
        let sender = scope.spawn(|| {
            urgent();
            let sent = catch_unwind(AssertUnwindSafe(|| forward(driver, handle, start, shared, &queue)));
            if !matches!(sent, Ok(0)) {
                // Nobody would send what the other thread takes, so it must not take any.
                (driver.shutdown)(handle, SHUTDOWN_BOTH);
            }
            sent
        });
        let received = catch_unwind(AssertUnwindSafe(|| receive(driver, handle, start, shared, &queue)));
        if !matches!(received, Ok(0)) {
            (driver.shutdown)(handle, SHUTDOWN_RECV);
        }
        queue.lock().ended = true;
        queue.arrived.notify_one();
        let sent = sender.join().unwrap_or(Ok(-2));
        match (received, sent) {
            (Ok(0), Ok(error)) | (Ok(error), Ok(_)) => error,
            (Err(panic), _) | (_, Err(panic)) => resume_unwind(panic),
        }
    })
}

unsafe fn receive(driver: &Driver, handle: isize, start: &Start, shared: &Shared, queue: &Queue) -> i32 {
    let mut buffer = vec![0u8; BUFFER];
    let mut addresses = [ADDRESS; BATCH];
    let mut lengths = [0usize; BATCH];
    let mtu = start.mtu as usize;
    loop {
        let mut received = 0u32;
        let mut address_bytes = std::mem::size_of_val(&addresses) as u32;
        if (driver.recv)(handle, buffer.as_mut_ptr(), BUFFER as u32, &mut received, 0,
            addresses.as_mut_ptr(), &mut address_bytes, std::ptr::null_mut()) == 0
        {
            match (driver.last_error)() {
                232 | 995 | 6 | 1168 => return 0,
                122 => continue,
                0 => return -3,
                error => return error as i32,
            }
        }
        let count = (address_bytes as usize / std::mem::size_of::<Address>()).min(BATCH);
        let data = &buffer[..(received as usize).min(BUFFER)];
        if count == 0 || data.is_empty() {
            continue;
        }
        if !ttl::split_lengths(data, &mut lengths[..count]) {
            ttl::send(driver, handle, data, &addresses[..count]);
            continue;
        }
        shared.packets.fetch_add(count as i64, Relaxed);

        let mut state = queue.lock();
        let now = queue.now();
        let mut at = 0;
        for (&length, address) in lengths[..count].iter().zip(&addresses) {
            let bytes = &data[at..at + length];
            at += length;
            let side = (address.bits & OUTBOUND != 0) as usize;
            shared.largest[side].fetch_max(length as i64, Relaxed);
            let parts = if side == OUT { packet::split_large(bytes, mtu) } else { None };
            match parts {
                None => state.lines[side].push(now, bytes.to_vec(), *address),
                Some(parts) => for mut part in parts {
                    let mut address = *address;
                    (driver.checksums)(part.as_mut_ptr(), part.len() as u32, &mut address, 0);
                    state.lines[side].push(now, part, address);
                },
            }
        }
        drop(state);
        queue.arrived.notify_one();
    }
}

unsafe fn forward(driver: &Driver, handle: isize, start: &Start, shared: &Shared, queue: &Queue) -> i32 {
    let mut pace = Pace::new(queue.now(), start.quiet_ms, start.busy_ms, start.uneven_ms, start.carried);
    let mut seen = shared.round_trips.load(Relaxed);
    let mut from = (queue.now(), [0u64; 2]);
    let (mut packets, mut addresses) = (Vec::with_capacity(BUFFER), Vec::with_capacity(BATCH));
    let mut refused = 0usize;
    let publish = |pace: &Pace, state: &mut State| for side in 0..2 {
        let rate = pace.rate(side);
        state.lines[side].set_rate(rate);
        shared.limit[side].store(if rate.is_finite() { rate as i64 } else { 0 }, Relaxed);
    };

    let mut state = queue.lock();
    publish(&pace, &mut state);
    loop {
        let now = queue.now();
        let measured = shared.round_trips.load(Relaxed);
        if measured != seen && now - from.0 > 50_000 {
            seen = measured;
            let sent = [state.lines[0].sent, state.lines[1].sent];
            let carried = [0, 1].map(|i| (sent[i] - from.1[i]) as f64 * 8e6 / (now - from.0) as f64);
            from = (now, sent);
            pace.sample(now, shared.round_trip.load(Relaxed) as f64 / 1000.0, carried);
            publish(&pace, &mut state);
            for (slot, carried) in shared.carried.iter().zip(carried) {
                slot.store(carried as i64, Relaxed);
            }
            shared.dropped.store((state.lines[0].dropped + state.lines[1].dropped) as i64, Relaxed);
            shared.jitter.store((pace.jitter() * 1000.0) as i64, Relaxed);
            shared.busy.store((pace.busy() * 1000.0) as i64, Relaxed);
            shared.swing.store((pace.swing() * 1000.0) as i64, Relaxed);
            shared.helpless.store(pace.helpless(now) as i64, Relaxed);
        }

        let ended = state.ended;
        packets.clear();
        addresses.clear();
        let mut take = |item: Item<Address>| {
            packets.extend_from_slice(&item.bytes);
            addresses.push(item.tag);
        };
        // Ending: what is left goes out now, a full batch at a time.
        let left = if ended { state.lines.iter_mut().flat_map(|line| line.drain()).collect() } else { vec![] };
        for line in state.lines.iter_mut() {
            for _ in 0..BATCH / 2 {
                match line.pop(now) {
                    Some(item) => take(item),
                    None => break,
                }
            }
        }
        if ended {
            drop(state);
            for item in left {
                ttl::send(driver, handle, &item.bytes, &[item.tag]);
            }
            return 0;
        }
        if addresses.is_empty() {
            state = if state.lines.iter().all(Line::is_empty) {
                queue.arrived.wait_timeout(state, Duration::from_millis(200)).unwrap_or_else(|p| p.into_inner()).0
            } else {
                drop(state);
                // Precise to about half a millisecond on Windows 10 and later, unlike
                // waiting on the condition with a time limit.
                std::thread::sleep(Duration::from_micros(700));
                queue.lock()
            };
            continue;
        }
        drop(state);
        // One packet the driver will not take is that packet's bad luck; none at all for
        // this long means the handle is finished, and ending puts the line back as it was.
        refused = if ttl::send(driver, handle, &packets, &addresses) { 0 } else { refused + addresses.len() };
        if refused > 200 {
            return -4;
        }
        state = queue.lock();
    }
}

/// Late packets are the one thing this must not cause.
fn urgent() {
    #[cfg(windows)]
    {
        #[link(name = "kernel32")]
        extern "system" {
            fn GetCurrentThread() -> isize;
            fn SetThreadPriority(thread: isize, priority: i32) -> i32;
        }
        const HIGHEST: i32 = 2;
        unsafe { SetThreadPriority(GetCurrentThread(), HIGHEST) };
    }
}
