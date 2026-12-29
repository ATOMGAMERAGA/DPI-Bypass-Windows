//! Finds the speed at which the line's own queue stays empty.
//!
//! Nobody knows the real speed of a home line, least of all a mobile one, so it is found
//! by watching the round trip: when it rises while a direction is busy that direction is
//! eased off, and when it stays down the speed creeps back up.
//!
//! The round trip of a phone's connection also rises by itself, without any queue. So the
//! lowest of several measurements counts, and a limit that costs speed has to prove itself:
//! it is lifted for a moment, and if the line then carries clearly more, it was wrong.

/// Extra delay, in milliseconds, that counts as a queue.
pub const HIGH: f64 = 15.0;
const LOW: f64 = 7.0;

/// Share of its speed a direction keeps while the queue it caused empties.
const EMPTYING: f64 = 0.6;

const FLOOR: f64 = 300_000.0;

/// Measurements looked at together, one second of them. A queue is in every one.
const WINDOW: usize = 5;

/// The most one step takes from the limit, however little is being carried at that moment.
const STEP: f64 = 0.7;

/// A limit below this share of the best speed seen has to be checked.
const SUSPECT: f64 = 0.75;

/// How long a check lasts at least, and the time between two of them.
const CHECK: u64 = 1_200_000;
const CHECK_AGAIN: u64 = 4_000_000;

/// Limits found wrong before the queue is given up on this line.
const MISTAKES: u32 = 4;

/// Share of the speed the line was just seen to have that a direction is held to.
const HOLD: f64 = 0.95;

/// Asking for more is what makes the delay come back for a moment, so on a line that keeps
/// its speed it is done ever less often: from two seconds after the last time to thirty.
const SOONEST: u64 = 2_000_000;
const LATEST: u64 = 30_000_000;

/// A direction carrying less than this cannot be what fills the line.
const BUSY: f64 = 400_000.0;

/// The two directions, as the arrays here are indexed.
pub const IN: usize = 0;
pub const OUT: usize = 1;

struct Side {
    /// Bits per second; infinite until this direction has been seen filling the line.
    rate: f64,
    /// Where the last queue appeared.
    knee: f64,
    eased_at: u64,
    /// How long to stay below the knee before trying for more.
    patience: u64,
    /// Until then this direction runs slower still, so that what already waits can leave.
    emptying_until: u64,
    first: f64,
    /// The most this direction has carried, and when that was.
    best: f64,
    /// When the last check began, and what it has shown so far.
    checked_at: u64,
    checking: Option<f64>,
}

pub struct Pace {
    base: f64,
    recent: [f64; WINDOW],
    seen: usize,
    sides: [Side; 2],
    last: u64,
    /// The extra delay before anything was done, for telling whether it helped.
    before: f64,
    started: u64,
    unhelped_since: Option<u64>,
    /// Times something was eased since the delay was last gone.
    steps: u32,
    mistakes: u32,
}

impl Side {
    /// Lifts a limit that costs speed for a moment. True when it turns out to be wrong.
    fn check(&mut self, now: u64, carried: f64) -> bool {
        if let Some(shown) = self.checking {
            let grew = carried > shown * 1.1;
            let shown = shown.max(carried);
            self.checking = Some(shown);
            // Senders need a moment to notice, so it goes on while the speed still rises.
            if now < self.checked_at + CHECK || (grew && now < self.checked_at + 4 * CHECK) {
                return false;
            }
            self.checking = None;
            self.checked_at = now;
            let wrong = shown > self.rate * 1.3;
            self.best = shown.max(self.rate);
            if wrong {
                (self.rate, self.knee, self.patience) = (shown, shown, SOONEST);
                self.eased_at = now;
            }
            return wrong;
        }

        self.best = self.best.max(carried);
        // The first limit rests on one moment, so it is checked whatever it is.
        let doubtful = self.checked_at == 0 || self.rate < self.best * SUSPECT;
        if self.rate.is_finite() && doubtful && carried > self.rate * 0.7
            && now >= self.emptying_until + 1_000_000 && now >= self.checked_at.max(self.eased_at) + CHECK_AGAIN / 2
            && now >= self.checked_at + CHECK_AGAIN
        {
            (self.checking, self.checked_at) = (Some(carried), now);
        }
        false
    }
}

impl Pace {
    /// `carried` is what each direction carried, in bits per second, when the queue was
    /// noticed; `before` the round trip at that time and `base` the one on a quiet line.
    pub fn new(now: u64, base: f64, before: f64, carried: [f64; 2]) -> Self {
        let mut pace = Self {
            base,
            recent: [before; WINDOW],
            seen: 0,
            sides: carried.map(|carried| Side { rate: f64::INFINITY, knee: f64::INFINITY, eased_at: 0, patience: SOONEST, emptying_until: 0, first: f64::INFINITY,
                best: carried, checked_at: 0, checking: None }),
            last: now,
            before: (before - base).max(0.0),
            started: now,
            unhelped_since: None,
            steps: 0,
            mistakes: 0,
        };
        pace.ease(now, pace.before, carried);
        pace
    }

    pub fn rate(&self, side: usize) -> f64 {
        let side = &self.sides[side];
        if side.checking.is_some() {
            return f64::INFINITY;
        }
        if self.last < side.emptying_until { (side.rate * EMPTYING).max(FLOOR) } else { side.rate }
    }

    /// Slowing down has been tried and the delay stayed: something else fills the line.
    pub fn helpless(&self, now: u64) -> bool {
        self.mistakes >= MISTAKES || self.unhelped_since.is_some_and(|since| now.saturating_sub(since) > 6_000_000)
    }

    /// One measured round trip, with what each direction carried since the last one.
    pub fn sample(&mut self, now: u64, round_trip: f64, carried: [f64; 2]) {
        self.recent[self.seen % WINDOW] = round_trip;
        self.seen += 1;
        // The quiet round trip drifts up very slowly, in case the route itself changed.
        self.base = if round_trip < self.base { round_trip } else { self.base + (round_trip - self.base) * 0.001 };

        let extra = self.recent.iter().copied().fold(f64::INFINITY, f64::min) - self.base;
        let step = (now - self.last) as f64 / 200_000.0;
        self.last = now;

        for (side, &carried) in self.sides.iter_mut().zip(&carried) {
            self.mistakes += side.check(now, carried) as u32;
        }
        if self.sides.iter().any(|side| side.checking.is_some()) {
            // What is measured now belongs to the check, not to the limit.
            self.unhelped_since = None;
            return;
        }

        if extra > HIGH {
            self.ease(now, extra, carried);
        } else if extra < LOW {
            self.steps = 0;
            for (side, &carried) in self.sides.iter_mut().zip(&carried) {
                // Only a direction that uses what it has may ask for more.
                if side.rate.is_finite() && now >= side.emptying_until && carried > side.rate * 0.7 {
                    let calm = now - side.eased_at;
                    let gain = if side.rate < side.knee * 0.9 {
                        0.04
                    } else if calm > side.patience {
                        // Gently at first; a line that really is faster now shows it by
                        // still being calm, and is then followed quickly.
                        (0.01 + 0.02 * (calm - side.patience) as f64 / 1e6).min(0.08)
                    } else if side.rate < side.knee * 0.98 {
                        0.003
                    } else {
                        0.0
                    };
                    side.rate *= 1.0 + gain * step.min(5.0);
                }
            }
        }

        let tried = now - self.started > 3_000_000
            && self.sides.iter().any(|side| side.rate.is_finite() && side.rate < side.first * 0.7);
        let idle = carried.iter().all(|&carried| carried < BUSY);
        if extra > HIGH && extra > self.before * 0.5 && (tried || idle) {
            self.unhelped_since.get_or_insert(now);
        } else {
            self.unhelped_since = None;
        }
    }

    fn ease(&mut self, now: u64, extra: f64, carried: [f64; 2]) {
        // One round trip covers both directions, so the likelier one is eased first and
        // the other joins only when that did not help.
        let known = self.sides.iter().all(|side| side.knee.is_finite());
        let pressure = |i: usize| match (known, i) {
            (true, _) => carried[i] / self.sides[i].knee,
            // Home lines usually send at an eighth of the speed they receive at, or less.
            (false, OUT) => carried[i] * 8.0,
            _ => carried[i],
        };
        let likelier = if pressure(OUT) > pressure(IN) { OUT } else { IN };
        let everyone = self.steps >= 2;
        for (i, side) in self.sides.iter_mut().enumerate() {
            // Whatever was already queued has to leave before the last step can show.
            let settling = side.eased_at != 0 && now < side.eased_at.max(side.emptying_until) + 400_000;
            if settling || carried[i] < BUSY.min(side.rate * 0.5) || !(everyone || i == likelier) {
                continue;
            }
            // Little may be carried because little is asked for, so one step is never large.
            let speed = side.rate.min(carried[i].max(if side.rate.is_finite() { side.rate * STEP } else { 0.0 }));
            let steady = side.knee.is_infinite() || (speed / side.knee - 1.0).abs() < 0.12;
            side.patience = if steady { (side.patience * 2).min(LATEST) } else { SOONEST };
            side.knee = speed;
            // The first time the speed is known well: the line was full and carried just that.
            // Needing it again right away means the guess was wrong, so the step is larger.
            let again = self.steps > 0 && extra > 4.0 * HIGH;
            side.rate = (speed * if again { 0.75 } else { HOLD }).max(FLOOR);
            side.eased_at = now;
            side.emptying_until = now + (extra.min(1000.0) * 1000.0 / (1.0 - EMPTYING)) as u64;
            if side.first.is_infinite() {
                side.first = speed;
            }
            self.steps += 1;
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
                    None => pace = Some(Pace::new(now, 20.0, trip, carried)),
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
                None if trip > 60.0 && carried > 1e6 => pace = Some(Pace::new(now, 45.0, trip, [carried, 0.0])),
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
