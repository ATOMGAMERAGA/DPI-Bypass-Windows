//! Finds the speed at which the line stays full and its own queue stays short.
//!
//! Nobody knows the real speed of a home line, least of all a mobile one, so it is found
//! by watching the round trip. A queue of a few milliseconds is left standing on purpose:
//! while there is one the line is never idle, so nothing of its speed is given up. Only
//! what waits beyond that is drained, and slowly enough that a phone's connection, whose
//! round trip also rises by itself, does not pay for a queue that was never there.

/// Extra delay, in milliseconds, that counts as a queue when nothing is being held yet.
pub const HIGH: f64 = 15.0;

/// The queue that is left standing on a line whose round trip is steady.
const STANDING: f64 = 5.0;

/// Measurements looked at together. A queue is in every one, jitter is not.
const WINDOW: usize = 5;

/// The most that is held back while a queue drains.
const DRAIN: f64 = 0.4;

const FLOOR: f64 = 300_000.0;

/// A direction carrying less than this cannot be what fills the line.
const BUSY: f64 = 400_000.0;

/// The two directions, as the arrays here are indexed.
pub const IN: usize = 0;
pub const OUT: usize = 1;

struct Side {
    /// What the line carries, in bits per second; infinite until this direction has been
    /// seen filling it.
    line: f64,
    /// What this direction is held to right now.
    rate: f64,
    /// Measurements in a row that showed room for more.
    calm: i32,
    /// What the line was last seen to carry while this direction used all of it.
    best: f64,
    proven: bool,
    /// The speed at which the queue last came back.
    knee: f64,
    /// When that was last gone back to.
    trusted_at: u64,
    /// What was carried lately, newest last.
    lately: [f64; 3],
}

pub struct Pace {
    base: f64,
    recent: [f64; WINDOW],
    seen: usize,
    /// How much one round trip differs from the next by itself.
    jitter: f64,
    /// The most of that this line is believed to do: a queue that comes and goes looks alike.
    uneven: f64,
    extra: f64,
    sides: [Side; 2],
    /// The extra delay before anything was done, for telling whether it helped.
    before: f64,
    /// Since when there has been more queue than is left standing.
    high_since: Option<u64>,
    /// Since when at least half of the first delay has been there without a break.
    unhelped_since: Option<u64>,
    last: u64,
}

impl Pace {
    /// `carried` is what each direction carried, in bits per second, when the queue was
    /// noticed; `before` the round trip at that time, `base` the one on a quiet line and
    /// `uneven` how far that one usually lies above its lowest.
    pub fn new(now: u64, base: f64, before: f64, uneven: f64, carried: [f64; 2]) -> Self {
        let extra = (before - base).max(0.0);
        let mut pace = Self {
            base,
            recent: [before; WINDOW],
            seen: 0,
            jitter: 0.0,
            uneven: 3.0 + 3.0 * uneven.max(0.0),
            extra,
            sides: carried.map(|carried| Side { line: f64::INFINITY, rate: f64::INFINITY, calm: 0, best: carried, proven: false, knee: 0.0, trusted_at: 0, lately: [carried; 3] }),
            before: extra,
            high_since: Some(now),
            unhelped_since: Some(now),
            last: now,
        };
        // One round trip covers both directions, so the likelier one is held first and the
        // other joins only when that did not help. Home lines usually send at an eighth of
        // the speed they receive at, or less.
        let likelier = if carried[OUT] * 8.0 > carried[IN] { OUT } else { IN };
        pace.sides[likelier].line = carried[likelier].max(FLOOR);
        // Told of hardly any delay, it starts from a speed that was found earlier.
        pace.sides[likelier].proven = extra < HIGH + 2.0;
        pace.apply(extra);
        pace
    }

    pub fn rate(&self, side: usize) -> f64 {
        self.sides[side].rate
    }

    pub fn jitter(&self) -> f64 {
        self.jitter
    }

    /// Slowing down has been tried and the delay stayed: something else fills the line.
    pub fn helpless(&self, now: u64) -> bool {
        self.unhelped_since.is_some_and(|since| now.saturating_sub(since) > 8_000_000)
    }

    /// The queue that is left alone. More of it where the round trip is uneven, as less
    /// could not be told from the line's own ups and downs.
    fn standing(&self) -> f64 {
        // On a slow line a single packet takes longer than that.
        let slowest = self.sides.iter().map(|side| side.line).fold(f64::INFINITY, f64::min);
        STANDING.max(20e6 / slowest) + self.jitter.min(20.0)
    }

    /// One measured round trip, with what each direction carried since the last one. For
    /// what is received that is everything that arrived, also what was dropped after.
    pub fn sample(&mut self, now: u64, round_trip: f64, carried: [f64; 2]) {
        let step = ((now - self.last) as f64 / 200_000.0).min(5.0);
        self.last = now;
        let [older, previous] = [2, 1].map(|ago| self.recent[(self.seen + WINDOW - ago) % WINDOW]);
        self.recent[self.seen % WINDOW] = round_trip;
        self.seen += 1;
        // The quiet round trip drifts up very slowly, in case the route itself changed.
        self.base = if round_trip < self.base { round_trip } else { self.base + (round_trip - self.base) * 0.0005 };
        // Only what stands out on both sides: a queue comes and goes, it does not spike.
        // One that stands out by this much is a lost answer.
        let spike = previous - round_trip.max(older);
        if spike < 1000.0 {
            self.jitter += (spike.clamp(0.0, 40.0) * 3.0 - self.jitter) * 0.04;
            self.jitter = self.jitter.min(self.uneven);
        }

        // The lowest of several, and of fewer where one says enough: on a steady line, and
        // when each is higher than the one before.
        let latest = [4, 3, 2, 1].map(|ago| self.recent[(self.seen + 4 * WINDOW - ago) % WINDOW]);
        let climbing = self.seen >= 4 && latest.windows(2).all(|pair| pair[0] < pair[1]);
        let window = if climbing { 2 } else { (2 + (self.jitter / 2.0) as usize).min(WINDOW) };
        let was = self.extra;
        self.extra = (0..window.min(self.seen)).map(|i| self.recent[(self.seen - 1 - i) % WINDOW])
            .fold(f64::INFINITY, f64::min) - self.base;
        let (extra, standing) = (self.extra, self.standing());

        let since = self.high_since.unwrap_or(now);
        self.high_since = (extra > standing).then_some(since);

        if extra <= HIGH.max(self.before * 0.5) + standing {
            self.unhelped_since = None;
        } else {
            self.unhelped_since.get_or_insert(now);
        }

        // The queue should be shrinking by now; if not, the other direction is in it too.
        let stuck = extra > standing + HIGH && now - since > 1_500_000 && extra > was - 2.0;
        // The line delivers less than it was allowed to: the queue is on that side.
        let inbound = &self.sides[IN];
        let filled = inbound.line.is_finite() && carried[IN] > inbound.rate * 0.6 && carried[IN] < inbound.rate * 0.97;
        for (i, side) in self.sides.iter_mut().enumerate() {
            side.lately.rotate_left(1);
            side.lately[2] = carried[i];
            let most = side.lately.iter().copied().fold(0.0, f64::max);
            if side.line.is_infinite() {
                if stuck && most > BUSY {
                    side.line = most;
                }
                continue;
            }

            let using = carried[i] > side.rate * 0.85;
            if extra > standing {
                // The first speed rests on one moment, in which little may have been asked
                // for. It counts as found once the queue has gone and come back.
                if side.calm > 0 {
                    side.proven = true;
                    // On the receiving side the line itself shows whether it was full.
                    side.knee = if i == OUT || filled { side.line } else { 0.0 };
                }
                side.calm = 0;
                if extra > standing + HIGH && now - side.trusted_at < 2_000_000 && (i == OUT || filled) {
                    side.best = side.best.min(side.line.max(side.best * 0.7));
                    side.trusted_at = 0;
                }
                let least = side.lately.iter().copied().fold(f64::INFINITY, f64::min);
                if using && i == IN && (carried[i] / side.rate - 1.0).abs() > 0.03 {
                    // With a queue in front of it the line delivers exactly what it can.
                    side.line += (carried[i] - side.line) * 0.3;
                } else if using && i == OUT && extra > was + 2.0 && !filled {
                    // What leaves faster than the line takes it shows in how fast the
                    // queue grows.
                    let takes = carried[i] / (1.0 + (extra - was) / (200.0 * step.max(0.25)));
                    side.line += (takes.min(side.line) - side.line) * 0.5;
                } else if using && extra > was - 1.0 && !(i == OUT && filled) {
                    side.line *= 1.0 - if i == IN { 0.003 } else { 0.01 } * step;
                } else if !using && extra > standing + HIGH + 2.0 * self.jitter.min(20.0) && extra > was - 2.0
                    && most < side.rate * 0.85 && least > most * 0.8 && most > BUSY
                {
                    // It carries far less than it may, evenly, and still a queue stands:
                    // the line is slower now. Or the program asks for no more, so what it
                    // was before is kept in mind.
                    side.line = most.max(side.line * 0.75);
                }
            } else if using && round_trip - self.base <= standing + 3.0 * self.jitter {
                // Room for more: gently next to the speed that is known, and ever faster
                // when the queue still does not come back.
                side.calm += 1;
                // What is sent cannot be seen arriving, so there a step too far shows late.
                let (fastest, first) = if i == IN { (0.25, 1.0) } else { (0.06, 0.15) };
                // Around the speed where the queue was last seen the steps stay small.
                let near = side.line > side.knee * 0.85 && side.line < side.knee * 1.1;
                let gain = if side.proven { (0.006 * 1.6f64.powi(side.calm.min(20))).min(if near { 0.015 } else { fastest }) } else { first };
                side.line *= 1.0 + gain * step * (1.0 - extra.max(0.0) / standing).max(0.1);
                // Never far ahead of what really comes through.
                side.line = side.line.min(most * if side.proven { 1.5 } else { 2.0 });
                if side.line < side.best * 0.8 {
                    // Lowered for something that has passed. Were it to come straight back,
                    // the line really is slower.
                    side.line = side.best * 0.8;
                    side.trusted_at = now;
                }
            }
            side.line = side.line.max(FLOOR);
            // Believed only slowly to have become slower: a phone's connection has moments
            // that look like it, and a program that asks for less does too.
            if carried[i].min(side.line) > side.best {
                side.best = carried[i].min(side.line);
            } else if extra > standing && now - since > 3_000_000 {
                side.best += (side.line - side.best) * 0.05 * step;
            }
        }
        self.apply(extra);
    }

    fn apply(&mut self, extra: f64) {
        // A queue of a given length leaves in about as many times that as is said here.
        let patience = 300.0 + 1200.0 * ((self.jitter - 5.0) / 10.0).clamp(0.0, 1.0);
        let drain = ((extra - self.standing()) / patience).clamp(0.0, DRAIN);
        for side in &mut self.sides {
            side.rate = (side.line * (1.0 - drain)).max(FLOOR);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Both directions full at once, each with its own queue, seen through one round trip.
    #[test]
    fn a_line_full_both_ways_is_eased_both_ways() {
        for offered in [[100e6f64, 100e6], [100e6, 0.3e6], [6e6, 100e6]] {
            let line = [50e6f64, 5e6];
            let (mut queued, mut extra) = ([100.0f64; 2], vec![]);
            let mut pace: Option<Pace> = None;
            for i in 1..400u64 {
                let now = i * 200_000;
                let mut carried = [0.0; 2];
                for side in 0..2 {
                    let sent = offered[side].min(pace.as_ref().map_or(f64::INFINITY, |p| p.rate(side)));
                    queued[side] = (queued[side] + (sent - line[side]) / line[side] * 200.0).clamp(0.0, 200.0);
                    carried[side] = sent.min(line[side]);
                }
                let trip = 20.0 + queued[0] + queued[1];
                match &mut pace {
                    Some(pace) => pace.sample(now, trip, carried),
                    None => pace = Some(Pace::new(now, 20.0, trip, 0.0, carried)),
                }
                if i > 200 {
                    extra.push(trip - 20.0);
                }
                assert!(!pace.as_ref().unwrap().helpless(now));
            }
            extra.sort_by(f64::total_cmp);
            let pace = pace.unwrap();
            assert!(extra[extra.len() / 2] < 10.0, "{offered:?}: {extra:?}");
            for side in 0..2 {
                assert!(pace.rate(side).min(offered[side]) > line[side].min(offered[side]) * 0.75, "{offered:?} side {side}: {}", pace.rate(side));
            }
        }
    }

    /// Extra delay a phone's radio adds by itself: small steps all the time, and now and
    /// then a stretch of it. No queue, so nothing a slower transfer could take away.
    struct Radio {
        seed: u64,
        until: u64,
        level: f64,
    }

    impl Radio {
        fn random(&mut self) -> f64 {
            self.seed = self.seed.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
            (self.seed >> 33) as f64 / (1u64 << 31) as f64
        }

        fn delay(&mut self, now: u64) -> f64 {
            if now >= self.until {
                self.level = if self.random() < 0.3 { 15.0 + 40.0 * self.random() } else { 0.0 };
                self.until = now + 600_000 + (2_400_000.0 * self.random()) as u64;
            }
            self.level - 12.0 * (1.0 - self.random()).ln()
        }
    }

    /// Share of what was asked for that came through, on a phone's connection.
    fn over_a_phone(seed: u64, line: f64, asked: impl Fn(u64) -> f64) -> (f64, f64, bool) {
        let mut radio = Radio { seed, until: 0, level: 0.0 };
        let (mut queued, mut pace) = (0.0f64, None::<Pace>);
        let (mut wanted, mut got, mut helpless, mut lowest) = (0.0, 0.0, false, f64::INFINITY);
        for i in 1..600u64 {
            let now = i * 200_000;
            let ask = asked(i);
            let rate = pace.as_ref().map_or(f64::INFINITY, |p| if helpless { f64::INFINITY } else { p.rate(IN) });
            let sent = ask.min(rate);
            queued = (queued + (sent - line) / line * 200.0).clamp(0.0, 300.0);
            let carried = if queued > 0.0 { line } else { sent };
            let trip = 45.0 + radio.delay(now) + queued;
            match &mut pace {
                Some(pace) => {
                    pace.sample(now, trip, [carried, 0.0]);
                    helpless |= pace.helpless(now);
                    if !helpless { lowest = lowest.min(pace.rate(IN)); }
                }
                None if trip > 60.0 && carried > 1e6 => pace = Some(Pace::new(now, 45.0, trip, 8.0, [carried, 0.0])),
                None => {}
            }
            wanted += ask.min(line);
            got += sent.min(line);
        }
        (got / wanted, lowest, helpless)
    }

    #[test]
    fn a_phones_own_jitter_does_not_slow_the_line_down() {
        for (name, asked) in [
            ("one download", (|_| 100e6) as fn(u64) -> f64),
            ("video, a burst every few seconds", |i| if i % 20 < 5 { 100e6 } else { 0.3e6 }),
            ("browsing", |i| [3e6, 30e6, 1.5e6, 8e6, 0.5e6][(i / 4 % 5) as usize]),
            ("a steady stream", |_| 8e6),
        ] {
            for (seed, line) in (1..=24).zip([40e6, 5e6, 15e6, 100e6].into_iter().cycle()) {
                let (share, lowest, helpless) = over_a_phone(seed, line, asked);
                println!("{name} {seed}, {:.0} Mbit/s: {:.0}% of the speed, lowest limit {:.1} Mbit/s, gave up {helpless}", line / 1e6, share * 100.0, lowest / 1e6);
                assert!(share > 0.7, "{name} {seed}: {share}");
            }
        }
    }
}
