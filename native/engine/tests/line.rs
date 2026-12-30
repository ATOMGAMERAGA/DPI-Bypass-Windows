//! A home line, simulated: downloads that behave like TCP CUBIC, a modem with one long
//! queue, and the round trip a game would see, with and without the smart queue.

use dpibypass_native::{pace::Pace, shaper::Line};
use std::{cell::RefCell, collections::VecDeque, rc::Rc};

const PACKET: usize = 1500;
const STEP: u64 = 100;

struct Sender {
    window: f64,
    peak: f64,
    cut_at: u64,
    slow_start: bool,
    in_flight: usize,
    /// Fixed speed in bits per second instead, for traffic that ignores every signal.
    fixed: Option<f64>,
    due: f64,
    bbr: Option<Bbr>,
}

/// A sender that measures the line rather than waiting for losses, as most large
/// download servers do: the best speed and the shortest trip it has seen lately decide
/// how fast it sends, and a lost packet changes nothing.
struct Bbr {
    /// Speed in bytes per microsecond over each recent round trip.
    speeds: VecDeque<f64>,
    trips: VecDeque<(u64, f64)>,
    delivered: usize,
    round_at: u64,
    round: usize,
    starting: bool,
    stalled: usize,
    tokens: f64,
    /// Until then it sends next to nothing, to see the shortest trip again.
    looking_until: u64,
}

impl Bbr {
    fn new() -> Self {
        Self { speeds: VecDeque::new(), trips: VecDeque::new(), delivered: 0, round_at: 0, round: 0, starting: true, stalled: 0, tokens: 0.0, looking_until: 0 }
    }

    fn acked(&mut self, now: u64, sent_at: u64) {
        self.delivered += PACKET;
        let trip = (now - sent_at) as f64;
        while self.trips.back().is_some_and(|t| t.1 >= trip) { self.trips.pop_back(); }
        self.trips.push_back((now, trip));
        while self.trips.front().is_some_and(|t| t.0 + 10_000_000 < now) {
            self.trips.pop_front();
            if self.looking_until + 5_000_000 < now { self.looking_until = now + 200_000 + trip as u64; }
        }
        let shortest = self.trips[0].1;
        if (now - self.round_at) as f64 >= shortest {
            let speed = self.delivered as f64 / (now - self.round_at) as f64;
            let best = self.best();
            self.stalled = if speed > best * 1.25 { 0 } else { self.stalled + 1 };
            self.starting &= self.stalled < 3;
            self.speeds.push_back(speed);
            if self.speeds.len() > 10 { self.speeds.pop_front(); }
            (self.delivered, self.round_at) = (0, now);
            self.round += 1;
        }
    }

    fn best(&self) -> f64 {
        self.speeds.iter().copied().fold(0.0, f64::max)
    }

    /// Packets it may have under way, and the speed it sends them at.
    fn allowance(&self, now: u64) -> (f64, f64) {
        if self.speeds.is_empty() { return (10.0, f64::INFINITY); }
        if now < self.looking_until { return (4.0, self.best()); }
        let gain = if self.starting { 2.9 } else { [1.25, 0.75, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0][self.round % 8] };
        let window = self.best() * self.trips[0].1 * if self.starting { 2.9 } else { 2.0 } / PACKET as f64;
        (window.max(4.0) + 3.0, self.best() * gain)
    }
}

struct Packet {
    flow: usize,
    sent_at: u64,
    size: usize,
}

/// A packet inside the smart queue, noted as lost unless it comes out again.
struct Held {
    packet: Option<Packet>,
    lost: Rc<RefCell<Vec<Packet>>>,
}

impl Drop for Held {
    fn drop(&mut self) {
        self.lost.borrow_mut().extend(self.packet.take());
    }
}

struct Outcome {
    /// Extra round trip in milliseconds, sorted: what the line's queue adds to a game.
    extra: Vec<f64>,
    /// How long a steady stream of large game packets waited in our own queue.
    own: Vec<f64>,
    share: f64,
    /// The same over the first ten seconds after the queue was noticed.
    early: f64,
    helpless: bool,
    /// Share of the packets that reached this computer and were dropped here.
    wasted: f64,
}

fn at(sorted: &[f64], share: f64) -> f64 {
    sorted[((sorted.len() - 1) as f64 * share) as usize]
}

struct Home {
    speed: fn(f64) -> f64,
    buffer_ms: f64,
    trip_ms: f64,
    flows: usize,
    /// Traffic of another device on the same line, in bits per second.
    other: f64,
    /// Sent from this computer, so its packets meet the smart queue before the modem.
    upload: bool,
    bbr: bool,
    /// A phone's radio: the measured round trip also rises by itself.
    radio: bool,
    /// How much longer the round trip gets by itself, without any queue, while the line is busy.
    rise: f64,
    /// How much single measurements stray, in milliseconds, as on a loaded computer.
    stray: f64,
    /// How far the measured speed is off, as a share of it.
    blur: f64,
    /// Packets a server may have under way at most, as the receiver's window allows.
    most: f64,
    seconds: u64,
}

fn header(flow: usize) -> Vec<u8> {
    let mut b = vec![0u8; PACKET];
    b[0] = 0x45;
    b[9] = 6;
    b[20..22].copy_from_slice(&(flow as u16).to_be_bytes());
    b
}

/// Runs the line and measures the second half, after things have settled.
fn run(home: &Home, smart: bool) -> Outcome {
    let one_way = (home.trip_ms * 500.0) as u64;
    let mut senders: Vec<Sender> = (0..home.flows).map(|_| Sender {
        window: 10.0, peak: 0.0, cut_at: 0, slow_start: true, in_flight: 0, fixed: None, due: 0.0,
        bbr: home.bbr.then(Bbr::new),
    }).collect();
    senders.push(Sender { window: 0.0, peak: 0.0, cut_at: 0, slow_start: false, in_flight: 0, fixed: Some(home.other), due: 0.0, bbr: None });
    let other = home.flows;
    let game = home.flows + 1;

    let mut modem: VecDeque<Packet> = VecDeque::new();
    let (mut modem_bytes, mut modem_free) = (0usize, 0f64);
    let mut arriving: VecDeque<(u64, Packet)> = VecDeque::new();
    let mut acks: VecDeque<(u64, usize, u64, bool)> = VecDeque::new();
    let mut probes: VecDeque<(u64, f64)> = VecDeque::new();
    let mut line: Line<Held> = Line::new(!home.upload);
    let lost = Rc::new(RefCell::new(vec![]));
    let mut pace: Option<Pace> = None;
    let (mut carried, mut carried_at) = (0u64, 0u64);
    let mut high = 0;
    let (mut extra, mut own, mut delivered, mut possible) = (vec![], vec![], 0f64, 0f64);
    let mut helpless = false;
    let (mut started, mut early) = (0u64, 0f64);
    let mut now = 0u64;
    let end = home.seconds * 1_000_000;
    let mut game_due = 0u64;
    let (mut busy, mut most_speed) = (0f64, 0f64);
    let (mut seed, mut bump, mut bump_until) = (7u64, 0.0f64, 0u64);
    let mut random = move || {
        seed = seed.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
        (seed >> 33) as f64 / (1u64 << 31) as f64
    };

    while now < end {
        now += STEP;
        let speed = (home.speed)(now as f64 / 1e6) / 8e6;
        most_speed = most_speed.max(speed);
        // Stopped altogether for a moment, it still has the same room.
        let pace_of = if speed > 0.0 { speed } else { most_speed };
        let buffer = (pace_of * home.buffer_ms * 1000.0) as usize;
        let measured = now > end / 2;

        // Servers.
        while acks.front().is_some_and(|a| a.0 <= now) {
            let (_, flow, sent_at, lost) = acks.pop_front().unwrap();
            let s = &mut senders[flow];
            s.in_flight -= 1;
            if s.fixed.is_some() {
                continue;
            }
            if let Some(bbr) = &mut s.bbr {
                if !lost { bbr.acked(now, sent_at); }
                continue;
            }
            if lost {
                if sent_at >= s.cut_at {
                    s.peak = s.window;
                    s.window = (s.window * 0.7).max(2.0);
                    s.cut_at = now;
                    s.slow_start = false;
                }
            } else if s.slow_start {
                s.window += 1.0;
            } else {
                let k = (s.peak * 0.3 / 0.4).cbrt();
                let t = (now - s.cut_at) as f64 / 1e6;
                let goal = 0.4 * (t - k).powi(3) + s.peak;
                s.window += ((goal - s.window) / s.window).clamp(0.01 / s.window, 0.5);
            }
        }
        let mut offered = vec![];
        for (flow, s) in senders.iter_mut().enumerate() {
            match s.fixed {
                Some(rate) => {
                    s.due += rate / 8e6 * STEP as f64;
                    while s.due >= PACKET as f64 {
                        s.due -= PACKET as f64;
                        s.in_flight += 1;
                        offered.push(Packet { flow, sent_at: now, size: PACKET });
                    }
                }
                None => {
                    if let Some(bbr) = &mut s.bbr {
                        let (window, speed) = bbr.allowance(now);
                        s.window = window;
                        bbr.tokens = (bbr.tokens + speed * STEP as f64).min(4.0 * PACKET as f64);
                        while (s.in_flight as f64) < window && bbr.tokens >= PACKET as f64 {
                            bbr.tokens -= PACKET as f64;
                            s.in_flight += 1;
                            offered.push(Packet { flow, sent_at: now, size: PACKET });
                        }
                        continue;
                    }
                    let mut burst = 0;
                    while (s.in_flight as f64) < s.window.min(home.most) && burst < 4 {
                        s.in_flight += 1;
                        burst += 1;
                        offered.push(Packet { flow, sent_at: now, size: PACKET });
                    }
                }
            }
        }
        if now >= game_due {
            game_due = now + 50_000;
            offered.push(Packet { flow: game, sent_at: now, size: 1100 });
        }

        // An upload waits its turn here first.
        if home.upload && pace.is_some() {
            let (ours, rest): (Vec<_>, Vec<_>) = offered.drain(..).partition(|packet| packet.flow != other);
            offered = rest;
            for packet in ours {
                let mut bytes = header(packet.flow);
                bytes.truncate(packet.size);
                line.push(now, bytes, Held { packet: Some(packet), lost: lost.clone() });
            }
            while let Some(mut item) = line.pop(now) {
                let packet = item.tag.packet.take().unwrap();
                if packet.flow == game && measured {
                    own.push((now - packet.sent_at) as f64 / 1000.0);
                }
                offered.push(packet);
            }
        }

        // The modem: one queue, first come first served.
        for packet in offered {
            if modem_bytes + packet.size > buffer {
                if packet.flow != game {
                    acks.push_back((now + 2 * one_way, packet.flow, packet.sent_at, true));
                }
            } else {
                modem_bytes += packet.size;
                modem.push_back(packet);
            }
        }
        modem_free = modem_free.max(now as f64 - STEP as f64);
        while let Some(packet) = modem.front() {
            if speed == 0.0 || modem_free > now as f64 {
                break;
            }
            modem_free += packet.size as f64 / speed;
            busy += packet.size as f64;
            modem_bytes -= packet.size;
            arriving.push_back((now + one_way, modem.pop_front().unwrap()));
        }

        // This computer.
        let mut deliver = |packet: Packet, acks: &mut VecDeque<(u64, usize, u64, bool)>| {
            if packet.flow != game {
                acks.push_back((now + one_way, packet.flow, packet.sent_at, false));
                if started > 0 && now < started + 10_000_000 && packet.flow != other {
                    early += packet.size as f64 / pace_of / 1e7;
                }
                if measured && packet.flow != other {
                    delivered += packet.size as f64;
                }
            }
        };
        while arriving.front().is_some_and(|a| a.0 <= now) {
            let (_, packet) = arriving.pop_front().unwrap();
            if pace.is_some() && !home.upload && packet.flow != other {
                let mut bytes = header(packet.flow);
                bytes.truncate(packet.size);
                let sent_at = if packet.flow == game { now } else { packet.sent_at };
                carried += packet.size as u64;
                line.push(now, bytes, Held { packet: Some(Packet { sent_at, ..packet }), lost: lost.clone() });
            } else {
                if packet.flow != other { carried += packet.size as u64; }
                deliver(packet, &mut acks);
            }
        }
        while let Some(mut item) = if home.upload { None } else { line.pop(now) } {
            let packet = item.tag.packet.take().unwrap();
            if packet.flow == game && measured {
                own.push((now - packet.sent_at) as f64 / 1000.0);
            }
            deliver(packet, &mut acks);
        }
        // The sender learns of a dropped packet from the gap it leaves.
        for packet in lost.borrow_mut().drain(..) {
            if packet.flow != game {
                acks.push_back((now + one_way, packet.flow, packet.sent_at, true));
            }
        }

        // The round trip, five times a second.
        if now % 200_000 == 0 {
            let queued = modem_bytes as f64 / pace_of / 1000.0;
            if home.radio && now >= bump_until {
                bump = if random() < 0.3 { 15.0 + 40.0 * random() } else { 0.0 };
                bump_until = now + 600_000 + (2_400_000.0 * random()) as u64;
            }
            let own = if home.radio { bump - 12.0 * (1.0 - random()).ln() } else { 0.0 };
            let own = own + if busy > pace_of * 200_000.0 * 0.4 { home.rise } else { 0.0 };
            busy = 0.0;
            let own = own - home.stray * (1.0 - random()).ln();
            // The answers keep their order in this list, which is close enough.
            probes.push_back((now + 2 * one_way + (queued * 1000.0) as u64, home.trip_ms + queued + own));
            if measured {
                extra.push(queued);
            }
            possible += if measured { pace_of * 200_000.0 } else { 0.0 };
        }
        if probes.front().is_some_and(|p| p.0 <= now) {
            let (_, trip) = probes.pop_front().unwrap();
            let span = (now - carried_at).max(1) as f64;
            let mut speeds = [0.0; 2];
            speeds[home.upload as usize] = carried as f64 * 8e6 / span * (1.0 + home.blur * (random() + random() + random() - 1.5));
            (carried, carried_at) = (0, now);
            match &mut pace {
                Some(pace) => {
                    pace.sample(now, trip, speeds);
                    helpless |= pace.helpless(now);
                    // Given up on, the line is let go for a long while.
                    line.set_rate(if helpless { f64::INFINITY } else { pace.rate(home.upload as usize) });
                }
                None => {
                    high = if trip > home.trip_ms + 15.0 { high + 1 } else { 0 };
                    if high >= 3 && started == 0 { started = now; }
                    if smart && high >= 3 {
                        let p = Pace::new(now, home.trip_ms, trip, if home.radio { 8.0 } else { home.stray * 0.7 }, speeds);
                        line.set_rate(p.rate(home.upload as usize));
                        pace = Some(p);
                    }
                }
            }
        }
    }
    extra.sort_by(f64::total_cmp);
    own.sort_by(f64::total_cmp);
    Outcome { extra, own, share: delivered / possible, early, helpless, wasted: line.dropped as f64 / (line.sent as f64 / PACKET as f64) }
}

fn compare(name: &str, home: Home) -> (Outcome, Outcome) {
    let (before, after) = (run(&home, false), run(&home, true));
    println!("{name}: extra delay {:.0} -> {:.0} ms (worst twentieth {:.0} -> {:.0}), speed {:.0}% -> {:.0}% (first ten seconds {:.0}% -> {:.0}%), own queue {:.1}/{:.1} ms, dropped {:.1}%",
        at(&before.extra, 0.5), at(&after.extra, 0.5), at(&before.extra, 0.95), at(&after.extra, 0.95),
        before.share * 100.0, after.share * 100.0, before.early * 100.0, after.early * 100.0,
        if after.own.is_empty() { 0.0 } else { at(&after.own, 0.5) }, if after.own.is_empty() { 0.0 } else { at(&after.own, 0.95) }, after.wasted * 100.0);
    (before, after)
}

#[test]
fn a_busy_line_stops_delaying_everything_else() {
    for (name, speed, buffer_ms, flows, trip_ms) in [
        ("8 Mbit/s, 1 download", (|_| 8e6) as fn(f64) -> f64, 300.0, 1, 20.0),
        ("16 Mbit/s, 4 downloads", |_| 16e6, 250.0, 4, 20.0),
        ("50 Mbit/s, 8 downloads", |_| 50e6, 200.0, 8, 20.0),
        ("100 Mbit/s, 4 downloads", |_| 100e6, 150.0, 4, 20.0),
        ("1 Mbit/s upload", |_| 1e6, 600.0, 2, 20.0),
        // As on the build machine, whose servers are next door.
        ("5 Mbit/s, 6 uploads, near server", |_| 5e6, 400.0, 6, 3.0),
        ("20 Mbit/s, 6 downloads, near server", |_| 20e6, 250.0, 6, 3.0),
        ("20 Mbit/s, 6 BBR downloads, near server", |_| 20e6, 250.0, 6, 5.0),
        ("50 Mbit/s, 4 BBR downloads", |_| 50e6, 200.0, 4, 20.0),
        ("100 Mbit/s, 3 BBR downloads", |_| 100e6, 150.0, 3, 40.0),
    ] {
        let (before, after) = compare(name, Home { speed, buffer_ms, trip_ms, flows, other: 0.0, upload: name.contains("upload"), bbr: name.contains("BBR"), radio: false, rise: 0.0, stray: 0.0, blur: 0.0, most: f64::INFINITY, seconds: 60 });
        assert!(at(&before.extra, 0.5) > 20.0, "{name}: the model has to have the problem");
        let packet = 1500.0 * 8.0 / speed(0.0) * 1000.0;
        assert!(at(&after.extra, 0.5) < 20f64.max(2.5 * packet), "{name}: median");
        // Three polite senders far away hardly queue at all; that must not get worse.
        let worst = at(&before.extra, 0.95);
        assert!(at(&after.extra, 0.95) < if worst < 60.0 { worst + 5.0 } else { 45f64.max(9.0 * packet) }, "{name}: worst moments");
        assert!(after.share > before.share * 0.98, "{name}: speed given up");
        assert!(!after.helpless, "{name}");
    }
}

#[test]
fn a_mobile_line_that_slows_down_is_followed() {
    let speed = |t: f64| if (t / 15.0) as u64 % 2 == 0 { 40e6 } else { 20e6 };
    let (before, after) = compare("20-40 Mbit/s, changing", Home { speed, buffer_ms: 300.0, trip_ms: 40.0, flows: 4, other: 0.0, upload: false, bbr: false, radio: false, rise: 0.0, stray: 0.0, blur: 0.0, most: f64::INFINITY, seconds: 120 });
    assert!(at(&after.extra, 0.5) < 25.0 && at(&after.extra, 0.5) < at(&before.extra, 0.5) / 5.0);
    assert!(after.share > 0.92);
}

#[test]
fn a_line_filled_by_another_device_is_reported_rather_than_throttled_for_nothing() {
    let (_, after) = compare("another device fills it", Home { speed: |_| 20e6, buffer_ms: 200.0, trip_ms: 20.0, flows: 1, other: 21e6, upload: false, bbr: false, radio: false, rise: 0.0, stray: 0.0, blur: 0.0, most: f64::INFINITY, seconds: 60 });
    assert!(after.helpless);
    let (_, after) = compare("another device uses most of it", Home { speed: |_| 20e6, buffer_ms: 200.0, trip_ms: 20.0, flows: 2, other: 12e6, upload: false, bbr: false, radio: false, rise: 0.0, stray: 0.0, blur: 0.0, most: f64::INFINITY, seconds: 60 });
    assert!(at(&after.extra, 0.5) < 55.0 && !after.helpless);
}

#[test]
fn a_phones_connection_keeps_its_speed() {
    for (name, flows, bbr) in [("4 downloads", 4, false), ("1 video", 1, true)] {
        let (before, after) = compare(&format!("phone, 40 Mbit/s, {name}"), Home { speed: |_| 40e6, buffer_ms: 200.0, trip_ms: 45.0, flows, other: 0.0, upload: false, bbr, radio: true, rise: 0.0, stray: 0.0, blur: 0.0, most: f64::INFINITY, seconds: 120 });
        assert!(after.share > before.share * 0.95);
        assert!(at(&after.extra, 0.5) < 30.0 && !after.helpless);
    }
}

#[test]
fn a_stray_measurement_does_not_let_the_queue_come_back() {
    for stray in [1.0, 2.0, 4.0, 8.0] {
        for (flows, trip_ms, most) in [(6, 5.0, f64::INFINITY), (6, 10.0, f64::INFINITY), (4, 30.0, f64::INFINITY), (6, 6.0, 16.0)] {
            let (before, after) = compare(&format!("{flows} downloads, {trip_ms} ms away, measured {stray} ms off, at most {most} under way"),
                Home { speed: |_| 20e6, buffer_ms: 250.0, trip_ms, flows, other: 0.0, upload: false, bbr: false, radio: false, rise: 0.0, stray, blur: 0.0, most, seconds: 60 });
            assert!(at(&after.extra, 0.5) < 13.0 + 1.5 * stray);
            assert!(at(&after.extra, 0.95) < 50.0);
            assert!(after.share > before.share * 0.98);
        }
    }
}

/// A number between 0 and 1 for each stretch of time, the same in every run.
fn chance(bucket: f64) -> f64 {
    let mut x = bucket.to_bits() ^ 0x9E37_79B9_7F4A_7C15;
    for _ in 0..3 { x = (x ^ (x >> 31)).wrapping_mul(0xBF58_476D_1CE4_E5B9); }
    (x >> 40) as f64 / (1u64 << 24) as f64
}

/// 150 to 300 Mbit/s, another speed every second and small moves in between.
fn five_g(t: f64) -> f64 {
    let (from, to) = (chance(t.floor()), chance(t.floor() + 1.0));
    1e6 * (150.0 + 150.0 * (from + (to - from) * t.fract())) * (0.85 + 0.3 * chance((t * 20.0).floor() + 0.5))
}

/// The same with a dip or a peak that lasts a second or two.
fn moody(t: f64) -> f64 {
    1e6 * (100.0 + 200.0 * chance((t / 1.5).floor()))
}

/// 250 Mbit/s, stopping altogether for 20 to 90 ms about once a second.
fn pausing(t: f64) -> f64 {
    let (second, at) = (t.floor(), t.fract());
    let from = 0.8 * chance(second);
    if at > from && at < from + 0.02 + 0.07 * chance(second + 0.5) { 0.0 } else { 250e6 }
}

#[test]
fn a_fast_line_keeps_its_speed() {
    let mut all = vec![];
    for (line, speed, radio, rise) in [
        ("200 Mbit/s blurred", (|_| 200e6) as fn(f64) -> f64, false, 0.0), ("200 Mbit/s", (|_| 200e6) as fn(f64) -> f64, false, 0.0), ("300 Mbit/s", |_| 300e6, false, 0.0), ("300 Mbit/s radio", |_| 300e6, true, 0.0),
        ("5G", five_g, false, 0.0), ("5G radio", five_g, true, 0.0), ("moody", moody, false, 0.0), ("moody radio", moody, true, 0.0),
        ("pausing", pausing, false, 0.0), ("pausing radio", pausing, true, 0.0),
        ("300 slower ping", |_| 300e6, false, 35.0), ("5G slower ping", five_g, true, 35.0), ("40 slower ping", |_| 40e6, true, 35.0),
        ("moody upload", |t| moody(t) / 6.0, false, 0.0), ("moody upload radio", |t| moody(t) / 6.0, true, 0.0),
    ] {
        for (buffer_ms, trip_ms) in [(50.0, 35.0), (200.0, 35.0)] {
            for (flows, bbr) in [(1, false), (6, false), (1, true), (6, true)] {
                all.push((format!("{line}, buffer {buffer_ms}, {flows} {}", if bbr { "BBR" } else { "CUBIC" }),
                    Home { speed, buffer_ms, trip_ms, flows, other: 0.0, upload: line.contains("upload"), bbr, radio, rise, stray: 0.0, blur: if line.contains("blurred") { 0.05 } else { 0.0 }, most: f64::INFINITY, seconds: 40 }));
            }
        }
    }
    let kept: Vec<(&str, f64, f64)> = std::thread::scope(|scope| {
        let running: Vec<_> = all.chunks(all.len().div_ceil(4)).map(|chunk| scope.spawn(move || chunk.iter().map(|(name, home)| {
            let (before, after) = compare(name, Home { ..*home });
            assert!(!after.helpless, "{name}");
            assert!(!name.contains("Mbit/s blurred") || at(&after.extra, 0.5) < 30.0, "{name}: a stray speed is no queue of the line's own");
            (name.split(',').next().unwrap(), after.share / before.share, after.early / before.early)
        }).collect::<Vec<_>>())).collect();
        running.into_iter().flat_map(|part| part.join().unwrap()).collect()
    });
    for line in kept.chunk_by(|a, b| a.0 == b.0) {
        let mean = |of: fn(&(&str, f64, f64)) -> f64| line.iter().map(of).sum::<f64>() / line.len() as f64;
        // Such a line cannot be known to the percent, but none may be given up on.
        assert!(mean(|run| run.1) > 0.95 && mean(|run| run.2) > 0.92, "{line:?}");
        assert!(line.iter().all(|run| run.1 > 0.9), "{line:?}");
    }
}
