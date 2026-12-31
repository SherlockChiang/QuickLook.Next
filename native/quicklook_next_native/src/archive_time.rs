//! Modification times as archives store them, turned into Unix seconds.
//!
//! ZIP and RAR 4.x keep a DOS date and time: the wall clock where the file was packed, without a
//! time zone. It is read as local time, the way Explorer does, so it shows what the packer saw.
//! A time outside 1970 to 9999 is not known: listings use zero for that.

use crate::win32::local_time::local_to_filetime;
use windows::Win32::Foundation::SYSTEMTIME;

const FILETIME_TICKS_PER_SECOND: u64 = 10_000_000;
const FILETIME_UNIX_EPOCH_SECONDS: i64 = 11_644_473_600;
/// 9999-12-31, the last day the App can show in every time zone.
const LATEST_UNIX_SECONDS: i64 = 253_402_214_400;

/// Unix seconds of a DOS date and time, or `None` when they are not a real date.
pub(crate) fn dos_to_unix(date: u16, time: u16) -> Option<i64> {
    local_to_filetime(&SYSTEMTIME {
        wYear: (date >> 9) + 1980,
        wMonth: (date >> 5) & 0x0f,
        wDay: date & 0x1f,
        wHour: time >> 11,
        wMinute: (time >> 5) & 0x3f,
        wSecond: (time & 0x1f) * 2,
        ..Default::default()
    })
    .and_then(filetime_to_unix)
}

/// Unix seconds of a Windows FILETIME, which is in UTC.
pub(crate) fn filetime_to_unix(filetime: u64) -> Option<i64> {
    let seconds = i64::try_from(filetime / FILETIME_TICKS_PER_SECOND).ok()?;
    known_unix(seconds - FILETIME_UNIX_EPOCH_SECONDS)
}

/// `unix` when it is a time a listing can show. Archives may claim any number.
pub(crate) fn known_unix(unix: i64) -> Option<i64> {
    (1..=LATEST_UNIX_SECONDS).contains(&unix).then_some(unix)
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use windows::Win32::Foundation::FILETIME;
    use windows::Win32::System::Time::{FileTimeToSystemTime, SystemTimeToTzSpecificLocalTimeEx};

    pub(crate) fn dos_date(year: u16, month: u16, day: u16) -> u16 {
        ((year - 1980) << 9) | (month << 5) | day
    }

    pub(crate) fn dos_time(hour: u16, minute: u16, second: u16) -> u16 {
        (hour << 11) | (minute << 5) | (second / 2)
    }

    /// What the clock on this computer showed at `unix`, which is what the App displays.
    pub(crate) fn wall_clock(unix: i64) -> (u16, u16, u16, u16, u16, u16) {
        let ticks = (unix + FILETIME_UNIX_EPOCH_SECONDS) as u64 * FILETIME_TICKS_PER_SECOND;
        let filetime = FILETIME {
            dwLowDateTime: ticks as u32,
            dwHighDateTime: (ticks >> 32) as u32,
        };
        let mut universal = SYSTEMTIME::default();
        let mut local = SYSTEMTIME::default();
        // SAFETY: every pointer is to a live, initialized value for the whole call.
        unsafe {
            FileTimeToSystemTime(&filetime, &mut universal).expect("system time");
            SystemTimeToTzSpecificLocalTimeEx(None, &universal, &mut local).expect("local time");
        }
        (
            local.wYear,
            local.wMonth,
            local.wDay,
            local.wHour,
            local.wMinute,
            local.wSecond,
        )
    }

    #[test]
    fn a_dos_time_shows_the_same_wall_clock_again() {
        for (year, month, day, hour, minute, second) in [
            (1980, 1, 2, 0, 0, 0),
            (2024, 2, 29, 23, 59, 58),
            (2025, 3, 1, 9, 5, 0),
            (2026, 12, 29, 0, 18, 30),
            (2107, 12, 30, 12, 0, 0),
        ] {
            let unix = dos_to_unix(dos_date(year, month, day), dos_time(hour, minute, second))
                .expect("a real date");
            assert_eq!(wall_clock(unix), (year, month, day, hour, minute, second));
        }
    }

    #[test]
    fn a_dos_time_that_is_no_date_is_not_known() {
        assert_eq!(dos_to_unix(0, 0), None);
        assert_eq!(dos_to_unix(dos_date(2025, 2, 29), 0), None);
        assert_eq!(dos_to_unix(dos_date(2026, 1, 1), u16::MAX), None);
        assert_eq!(dos_to_unix(u16::MAX, u16::MAX), None);
    }

    #[test]
    fn a_filetime_outside_unix_time_is_not_known() {
        assert_eq!(filetime_to_unix(0), None);
        assert_eq!(filetime_to_unix(116_444_736_000_000_000), None);
        assert_eq!(
            filetime_to_unix(134_429_482_800_000_000),
            Some(1_798_474_680)
        );
        assert_eq!(filetime_to_unix(u64::MAX), None);
        assert_eq!(known_unix(-1), None);
        assert_eq!(known_unix(LATEST_UNIX_SECONDS), Some(LATEST_UNIX_SECONDS));
        assert_eq!(known_unix(LATEST_UNIX_SECONDS + 1), None);
    }
}
