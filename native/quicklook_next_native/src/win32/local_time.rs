//! Turns a wall-clock time without a time zone into a point in time.

use windows::Win32::Foundation::{FILETIME, SYSTEMTIME};
use windows::Win32::System::Time::{
    SystemTimeToFileTime, TzSpecificLocalTimeToSystemTimeEx, DYNAMIC_TIME_ZONE_INFORMATION,
};

/// The FILETIME of `local` read in this computer's time zone, with the daylight-saving rules of
/// that date. `None` for a date or time that does not exist.
pub(crate) fn local_to_filetime(local: &SYSTEMTIME) -> Option<u64> {
    zoned_to_filetime(local, None)
}

fn zoned_to_filetime(
    local: &SYSTEMTIME,
    zone: Option<&DYNAMIC_TIME_ZONE_INFORMATION>,
) -> Option<u64> {
    let mut universal = SYSTEMTIME::default();
    let mut filetime = FILETIME::default();
    // SAFETY: every pointer is to a live, initialized value of the expected type for the whole
    // call, and an absent zone is the documented way to ask for the current one.
    unsafe {
        TzSpecificLocalTimeToSystemTimeEx(zone.map(std::ptr::from_ref), local, &mut universal)
            .ok()?;
        SystemTimeToFileTime(&universal, &mut filetime).ok()?;
    }
    Some((u64::from(filetime.dwHighDateTime) << 32) | u64::from(filetime.dwLowDateTime))
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::System::Time::EnumDynamicTimeZoneInformation;

    fn wall(year: u16, month: u16, day: u16, hour: u16, minute: u16) -> SYSTEMTIME {
        SYSTEMTIME {
            wYear: year,
            wMonth: month,
            wDay: day,
            wHour: hour,
            wMinute: minute,
            ..Default::default()
        }
    }

    /// A zone of Windows by its name, with its rules for every year.
    fn zone(name: &str) -> DYNAMIC_TIME_ZONE_INFORMATION {
        (0..)
            .map_while(|index| {
                let mut zone = DYNAMIC_TIME_ZONE_INFORMATION::default();
                // SAFETY: the pointer is to a live, initialized value for the whole call.
                let status = unsafe { EnumDynamicTimeZoneInformation(index, &mut zone) };
                (status == 0).then_some(zone)
            })
            .find(|zone| {
                String::from_utf16_lossy(&zone.TimeZoneKeyName).trim_end_matches('\0') == name
            })
            .expect("a zone of Windows")
    }

    fn unix(local: SYSTEMTIME, zone: &DYNAMIC_TIME_ZONE_INFORMATION) -> i64 {
        let filetime = zoned_to_filetime(&local, Some(zone)).expect("a real date");
        (filetime / 10_000_000) as i64 - 11_644_473_600
    }

    #[test]
    fn a_zone_east_of_greenwich_is_taken_off() {
        let china = zone("China Standard Time");
        // 2026-12-28T16:18:00Z
        assert_eq!(unix(wall(2026, 12, 29, 0, 18), &china), 1_798_474_680);
    }

    #[test]
    fn daylight_saving_follows_the_date_and_not_today() {
        let central_europe = zone("W. Europe Standard Time");
        // 2024-01-15T11:00:00Z and 2024-07-15T10:00:00Z
        assert_eq!(
            unix(wall(2024, 1, 15, 12, 0), &central_europe),
            1_705_316_400
        );
        assert_eq!(
            unix(wall(2024, 7, 15, 12, 0), &central_europe),
            1_721_037_600
        );
    }

    #[test]
    fn a_date_that_does_not_exist_has_no_time() {
        assert_eq!(local_to_filetime(&wall(2026, 2, 30, 12, 0)), None);
        assert_eq!(local_to_filetime(&wall(2026, 13, 1, 12, 0)), None);
        assert_eq!(local_to_filetime(&wall(2026, 1, 1, 24, 0)), None);
    }
}
