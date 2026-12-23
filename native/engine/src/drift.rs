//! Notices that ordinary packets are leaving at the wrong TTL again.
//!
//! Port of `HopLimitDriftDetector`. The clock is read once per batch, not per packet.

use std::time::{Duration, Instant};

const THRESHOLD: u32 = 64;
const WINDOW: Duration = Duration::from_secs(10);
const FIRST_BACKOFF: Duration = Duration::from_secs(30);
const LAST_BACKOFF: Duration = Duration::from_secs(15 * 60);

pub struct Drift {
    window: Instant,
    count: u32,
    quiet_until: Instant,
    backoff: Duration,
}

impl Drift {
    pub fn new(now: Instant) -> Self {
        Self { window: now, count: 0, quiet_until: now + FIRST_BACKOFF, backoff: FIRST_BACKOFF }
    }

    /// Notes rewritten packets; true when the adapter's own setting should be put back.
    pub fn note(&mut self, packets: u32, now: Instant) -> bool {
        if now.duration_since(self.window) >= WINDOW {
            if self.count < THRESHOLD {
                self.backoff = FIRST_BACKOFF;
            }
            self.window = now;
            self.count = 0;
        }
        self.count = self.count.saturating_add(packets);
        if self.count < THRESHOLD || now < self.quiet_until {
            return false;
        }
        self.quiet_until = now + self.backoff;
        self.backoff = (self.backoff * 2).min(LAST_BACKOFF);
        self.window = now;
        self.count = 0;
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_flood_is_reported_with_growing_pauses() {
        let start = Instant::now();
        let at = |seconds| start + Duration::from_secs(seconds);
        let mut drift = Drift::new(start);
        let reports: Vec<u64> = (0..300).filter(|&s| drift.note(100, at(s))).collect();
        assert_eq!(reports, [30, 60, 120, 240], "half a minute to settle, then twice as long each time");
    }

    #[test]
    fn a_trickle_is_not_drift() {
        let start = Instant::now();
        let mut drift = Drift::new(start);
        assert!((0..100).all(|i| !drift.note(5, start + Duration::from_secs(40 + 11 * i))));
    }
}
