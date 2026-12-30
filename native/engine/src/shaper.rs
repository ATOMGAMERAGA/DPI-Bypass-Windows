//! One direction of the smart queue: fair queueing with CoDel behind a rate limit.
//!
//! A modem keeps one long first-come-first-served queue, so a download that fills the line
//! puts 100-300 ms in front of every other packet. This holds the bulk traffic just below
//! the line's speed instead. The queue then forms here, where each connection has its own
//! place in it and one that only sends now and then goes first, and CoDel tells the
//! senders to slow down as soon as a queue starts to stand (RFC 8289, RFC 8290).
//!
//! Time is a plain microsecond count so the whole thing can be simulated.

use std::collections::VecDeque;

const FLOWS: usize = 1024;
const QUANTUM: i32 = 1514;
const TARGET: f64 = 25_000.0;
const INTERVAL: u64 = 100_000;

/// Packets each connection may always have waiting. What this computer sends may wait
/// longer: the queue is its own, and a drop there only has the same packet sent again.
const FEWEST_IN: usize = 8;
const FEWEST_OUT: usize = 16;

/// Received packets of a connection that get through for each one dropped, at least.
const SPARE: u32 = 100;

/// How far the clock may run behind before the lost time is given up. Threads wake about
/// once a millisecond, so anything much shorter would lose speed.
const CATCH_UP: f64 = 3_000.0;

/// More than this waiting in one direction and the fullest connection loses packets.
const LIMIT: usize = 6 * 1024 * 1024;

pub struct Item<T> {
    pub bytes: Vec<u8>,
    pub tag: T,
    at: u64,
}

struct Flow<T> {
    queue: VecDeque<Item<T>>,
    bytes: usize,
    credit: i32,
    listed: bool,
    // CoDel, one per connection.
    above_at: u64,
    drop_at: u64,
    drops: u32,
    last_drops: u32,
    dropping: bool,
    /// Packets that got through since the last drop.
    through: u32,
}

pub struct Line<T> {
    flows: Vec<Flow<T>>,
    new: VecDeque<u16>,
    old: VecDeque<u16>,
    waiting: usize,
    /// Bytes per microsecond; infinite while this direction is left alone.
    rate: f64,
    free_at: f64,
    /// Dropped packets already used the line when it is the incoming one.
    charge_drops: bool,
    /// Bytes that used the line, which a packet dropped after it arrived did as well.
    /// Leaving those out would make the line look slower than it is.
    pub sent: u64,
    pub dropped: u64,
}

impl<T> Line<T> {
    pub fn new(charge_drops: bool) -> Self {
        let flow = |_| Flow {
            queue: VecDeque::new(), bytes: 0, credit: 0, listed: false,
            above_at: 0, drop_at: 0, drops: 0, last_drops: 0, dropping: false, through: 0,
        };
        Self {
            flows: (0..FLOWS).map(flow).collect(),
            new: VecDeque::new(),
            old: VecDeque::new(),
            waiting: 0,
            rate: f64::INFINITY,
            free_at: 0.0,
            charge_drops,
            sent: 0,
            dropped: 0,
        }
    }

    pub fn set_rate(&mut self, bits_per_second: f64) {
        self.rate = bits_per_second / 8e6;
    }

    pub fn is_empty(&self) -> bool {
        self.waiting == 0
    }

    pub fn push(&mut self, now: u64, bytes: Vec<u8>, tag: T) {
        let index = flow_of(&bytes);
        let flow = &mut self.flows[index];
        flow.bytes += bytes.len();
        self.waiting += bytes.len();
        if self.charge_drops {
            self.sent += bytes.len() as u64;
        }
        flow.queue.push_back(Item { bytes, tag, at: now });
        if !flow.listed {
            flow.listed = true;
            flow.credit = QUANTUM;
            self.new.push_back(index as u16);
        }
        while self.waiting > LIMIT {
            let fullest = (0..FLOWS).max_by_key(|&i| self.flows[i].bytes).unwrap_or(index);
            if self.take(fullest).is_none() {
                break;
            }
            self.dropped += 1;
        }
    }

    /// The next packet, once the line is free for it.
    pub fn pop(&mut self, now: u64) -> Option<Item<T>> {
        if self.waiting == 0 || self.free_at > now as f64 {
            return None;
        }
        loop {
            let fresh = !self.new.is_empty();
            let index = *if fresh { self.new.front() } else { self.old.front() }? as usize;
            if self.flows[index].credit <= 0 {
                self.flows[index].credit += QUANTUM;
                self.leave_front(fresh);
                self.old.push_back(index as u16);
                continue;
            }
            match self.codel(index, now) {
                Some(item) => {
                    self.flows[index].through += 1;
                    self.flows[index].credit -= item.bytes.len() as i32;
                    if !self.charge_drops {
                        self.sent += item.bytes.len() as u64;
                    }
                    self.charge(item.bytes.len(), now);
                    return Some(item);
                }
                None => {
                    self.leave_front(fresh);
                    // A connection that just ran dry waits one round before it counts as
                    // new again, or it could stay ahead of everyone by sending in bursts.
                    if fresh && !self.old.is_empty() {
                        self.old.push_back(index as u16);
                    } else {
                        self.flows[index].listed = false;
                    }
                }
            }
        }
    }

    /// Everything still waiting, in no hurry-up order but whole: used when stopping.
    pub fn drain(&mut self) -> Vec<Item<T>> {
        self.waiting = 0;
        self.flows.iter_mut().flat_map(|flow| {
            flow.bytes = 0;
            flow.queue.drain(..)
        }).collect()
    }

    fn leave_front(&mut self, fresh: bool) {
        if fresh { self.new.pop_front() } else { self.old.pop_front() };
    }

    fn charge(&mut self, bytes: usize, now: u64) {
        self.free_at = self.free_at.max(now as f64 - CATCH_UP) + bytes as f64 / self.rate;
    }

    fn take(&mut self, index: usize) -> Option<Item<T>> {
        let item = self.flows[index].queue.pop_front()?;
        self.flows[index].bytes -= item.bytes.len();
        self.waiting -= item.bytes.len();
        Some(item)
    }

    /// Takes the head packet and says whether it has waited too long for too long.
    fn head(&mut self, index: usize, now: u64) -> (Option<Item<T>>, bool) {
        let item = self.take(index);
        // A sender cannot go below a few packets under way, and on a slow line shared by
        // several of them those alone wait longer than 5 ms. Dropping them would only have
        // them sent again.
        let fewest = if self.charge_drops { FEWEST_IN } else { FEWEST_OUT };
        let sharing = self.new.len() + self.old.len();
        let target = TARGET.max((fewest * sharing.max(1)) as f64 * QUANTUM as f64 / self.rate);
        let flow = &mut self.flows[index];
        let Some(item) = item else {
            flow.above_at = 0;
            return (None, false);
        };
        let waited = now.saturating_sub(item.at) as f64;
        if waited < target || flow.bytes <= QUANTUM as usize {
            flow.above_at = 0;
            return (Some(item), false);
        }
        if flow.above_at == 0 {
            flow.above_at = now + INTERVAL;
            return (Some(item), false);
        }
        // A packet dropped after it arrived used the line for nothing. One now and then
        // slows down a sender that listens, and more would not impress one that does not.
        let late = now >= flow.above_at && !(self.charge_drops && flow.through < SPARE);
        (Some(item), late)
    }

    fn codel(&mut self, index: usize, now: u64) -> Option<Item<T>> {
        let (mut item, mut late) = self.head(index, now);
        if self.flows[index].dropping {
            if !late {
                self.flows[index].dropping = false;
            }
            while self.flows[index].dropping && now >= self.flows[index].drop_at {
                self.flows[index].through = 0;
                self.drop(item?, now);
                self.flows[index].drops += 1;
                (item, late) = self.head(index, now);
                let flow = &mut self.flows[index];
                if late {
                    flow.drop_at = next_drop(flow.drop_at, flow.drops);
                } else {
                    flow.dropping = false;
                }
            }
        } else if late {
            self.flows[index].through = 0;
            self.drop(item?, now);
            (item, _) = self.head(index, now);
            let flow = &mut self.flows[index];
            flow.dropping = true;
            // Picks up where it left off when the queue comes straight back.
            let since = flow.drops - flow.last_drops;
            flow.drops = if since > 1 && now.saturating_sub(flow.drop_at) < 16 * INTERVAL { since } else { 1 };
            flow.last_drops = flow.drops;
            flow.drop_at = next_drop(now, flow.drops);
        }
        item
    }

    fn drop(&mut self, item: Item<T>, now: u64) {
        self.dropped += 1;
        if self.charge_drops {
            self.charge(item.bytes.len(), now);
        }
    }
}

fn next_drop(from: u64, drops: u32) -> u64 {
    from + (INTERVAL as f64 / (drops as f64).sqrt()) as u64
}

/// Which queue a packet belongs to: its addresses, protocol and ports.
fn flow_of(b: &[u8]) -> usize {
    let mut hash = 0xcbf2_9ce4_8422_2325u64;
    let mut mix = |part: &[u8]| {
        for &byte in part {
            hash = (hash ^ byte as u64).wrapping_mul(0x0000_0100_0000_01b3);
        }
    };
    match b.first().map(|v| v >> 4) {
        Some(4) if b.len() >= 20 => {
            mix(&b[12..20]);
            mix(&b[9..10]);
            let ports = (b[0] & 0x0F) as usize * 4;
            // A later fragment has no ports; the pair of addresses has to do.
            if u16::from_be_bytes([b[6], b[7]]) & 0x1FFF == 0 && b.len() >= ports + 4 {
                mix(&b[ports..ports + 4]);
            }
        }
        Some(6) if b.len() >= 44 => {
            mix(&b[8..40]);
            mix(&b[6..7]);
            mix(&b[40..44]);
        }
        _ => {}
    }
    (hash ^ (hash >> 32)) as usize % FLOWS
}
