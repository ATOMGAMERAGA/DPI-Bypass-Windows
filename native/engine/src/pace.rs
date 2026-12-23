//! Finds the speed at which the line's own queue stays empty.
//!
//! Nobody knows the real speed of a home line, least of all a mobile one, so it is found
//! by watching the round trip: when it rises while a direction is busy that direction is
//! eased off, and when it stays down the speed creeps back up.

/// Extra delay, in milliseconds, that counts as a queue.
pub const HIGH: f64 = 15.0;
const LOW: f64 = 7.0;

/// Share of its speed a direction keeps while the queue it caused empties.
const EMPTYING: f64 = 0.6;

const FLOOR: f64 = 300_000.0;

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
}

pub struct Pace {
    base: f64,
    recent: [f64; 3],
    seen: usize,
    sides: [Side; 2],
    last: u64,
    /// The extra delay before anything was done, for telling whether it helped.
    before: f64,
    started: u64,
    unhelped_since: Option<u64>,
    /// Times something was eased since the delay was last gone.
    steps: u32,
}

impl Pace {
    /// `carried` is what each direction carried, in bits per second, when the queue was
    /// noticed; `before` the round trip at that time and `base` the one on a quiet line.
    pub fn new(now: u64, base: f64, before: f64, carried: [f64; 2]) -> Self {
        let mut pace = Self {
            base,
            recent: [before; 3],
            seen: 0,
            sides: carried.map(|_| Side { rate: f64::INFINITY, knee: f64::INFINITY, eased_at: 0, patience: SOONEST, emptying_until: 0, first: f64::INFINITY }),
            last: now,
            before: (before - base).max(0.0),
            started: now,
            unhelped_since: None,
            steps: 0,
        };
        pace.ease(now, pace.before, carried);
        pace
    }

    pub fn rate(&self, side: usize) -> f64 {
        let side = &self.sides[side];
        if self.last < side.emptying_until { (side.rate * EMPTYING).max(FLOOR) } else { side.rate }
    }

    /// Slowing down has been tried and the delay stayed: something else fills the line.
    pub fn helpless(&self, now: u64) -> bool {
        self.unhelped_since.is_some_and(|since| now.saturating_sub(since) > 6_000_000)
    }

    /// One measured round trip, with what each direction carried since the last one.
    pub fn sample(&mut self, now: u64, round_trip: f64, carried: [f64; 2]) {
        self.recent[self.seen % 3] = round_trip;
        self.seen += 1;
        // The quiet round trip drifts up very slowly, in case the route itself changed.
        self.base = if round_trip < self.base { round_trip } else { self.base + (round_trip - self.base) * 0.001 };

        let mut sorted = self.recent;
        sorted.sort_by(f64::total_cmp);
        let extra = sorted[1] - self.base;
        let step = (now - self.last) as f64 / 200_000.0;
        self.last = now;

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
            let speed = side.rate.min(carried[i]);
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
}
