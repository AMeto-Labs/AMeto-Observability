//! Instants as nanoseconds since 1970, and their text. The bench needs no calendar beyond this.

pub const SECOND: i64 = 1_000_000_000;
pub const MINUTE: i64 = 60 * SECOND;
pub const HOUR: i64 = 60 * MINUTE;

/// Nanoseconds since 1970-01-01T00:00:00Z.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub struct Instant(pub i64);

impl Instant {
    pub fn now() -> Self {
        let since = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).expect("a clock after 1970");
        Self(i64::try_from(since.as_nanos()).expect("a clock before 2262"))
    }

    #[must_use]
    pub fn plus(self, nanos: i64) -> Self {
        Self(self.0 + nanos)
    }

    /// The last whole hour at or before this instant.
    #[must_use]
    pub fn whole_hour(self) -> Self {
        Self(self.0 - self.0.rem_euclid(HOUR))
    }

    /// `2026-11-02T08:15:00.1234567Z`: seven digits, as .NET counts time.
    pub fn iso(self) -> String {
        let (seconds, nanos) = (self.0.div_euclid(SECOND), self.0.rem_euclid(SECOND));
        let (days, of_day) = (seconds.div_euclid(86_400), seconds.rem_euclid(86_400));
        let (year, month, day) = civil(days);
        format!(
            "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}.{:07}Z",
            of_day / 3600,
            of_day / 60 % 60,
            of_day % 60,
            nanos / 100
        )
    }

    /// The same moment as .NET counts it: in tenths of a microsecond since the year 1.
    pub fn ticks(self) -> i64 {
        self.0 / 100 + 621_355_968_000_000_000
    }

    /// Reads `2026-11-02T08:15:00` with a fraction of up to nine digits or none, as UTC; a blank may stand for the `T`.
    pub fn parse(text: &str) -> Option<Self> {
        let (whole, fraction) = text.split_once('.').unwrap_or((text, ""));
        let shape = whole.len() == 19
            && whole.bytes().zip("0000-00-00T00:00:00".bytes()).all(|(b, p)| match p {
                b'0' => b.is_ascii_digit(),
                b'T' => b == b'T' || b == b' ',
                _ => b == p,
            });
        if !shape
            || fraction.len() > 9
            || !fraction.bytes().all(|b| b.is_ascii_digit())
            || (text.contains('.') && fraction.is_empty())
        {
            return None;
        }
        let part = |from: usize, to: usize| whole[from..to].parse::<i64>().ok();
        let day = Self::day(part(0, 4)?, part(5, 7)?, part(8, 10)?);
        let nanos = format!("{fraction:0<9}").parse::<i64>().ok()?;
        Some(day.plus(part(11, 13)? * HOUR + part(14, 16)? * MINUTE + part(17, 19)? * SECOND + nanos))
    }

    /// Midnight, UTC, of a day.
    pub fn day(year: i64, month: i64, day: i64) -> Self {
        Self(days_from_civil(year, month, day) * 24 * HOUR)
    }
}

/// The date of a day counted from 1970-01-01 (Howard Hinnant's `civil_from_days`).
fn civil(days: i64) -> (i64, i64, i64) {
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let of_era = z.rem_euclid(146_097);
    let year_of_era = (of_era - of_era / 1460 + of_era / 36_524 - of_era / 146_096) / 365;
    let of_year = of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let shifted = (5 * of_year + 2) / 153;
    let month = if shifted < 10 { shifted + 3 } else { shifted - 9 };
    (year_of_era + era * 400 + i64::from(month <= 2), month, of_year - (153 * shifted + 2) / 5 + 1)
}

fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let y = if month <= 2 { year - 1 } else { year };
    let era = y.div_euclid(400);
    let of_era = y.rem_euclid(400);
    let of_year = (153 * (if month > 2 { month - 3 } else { month + 9 }) + 2) / 5 + day - 1;
    era * 146_097 + of_era * 365 + of_era / 4 - of_era / 100 + of_year - 719_468
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_instant_is_written_as_dotnet_writes_one() {
        assert_eq!(Instant(0).iso(), "1970-01-01T00:00:00.0000000Z");
        assert_eq!(Instant::day(2026, 11, 2).plus(8 * HOUR + 15 * MINUTE + 123_456_789).iso(), "2026-11-02T08:15:00.1234567Z");
        assert_eq!(Instant::day(2024, 2, 29).iso(), "2024-02-29T00:00:00.0000000Z");
    }

    #[test]
    fn every_day_of_four_centuries_comes_back() {
        for days in -146_097..146_097 {
            let (y, m, d) = civil(days);
            assert_eq!(days_from_civil(y, m, d), days);
        }
    }
}
