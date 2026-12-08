using System.Globalization;
using System.Runtime.InteropServices;

namespace Sable.SIL;

/// <summary>
///     The zone the system is set to as a POSIX TZ rule, asked as the runtime's
///     system_time_zone asks (runtime/platform_win32.c): Windows keeps its zones
///     in the registry, by its own names, and this is the rule its clocks keep
///     this year. Empty elsewhere, where /etc/localtime says.
/// </summary>
static class SystemTimeZone {
    internal static string Find() {
        if (!OperatingSystem.IsWindows() || GetDynamicTimeZoneInformation(out var zone) == uint.MaxValue) {
            return "";
        }

        var standard = zone.Bias + zone.StandardBias;
        var rule = Name(-standard) + Offset(standard);
        if (zone.DaylightDate.Month != 0 && zone.StandardDate.Month != 0 && zone.DynamicDaylightTimeDisabled == 0) {
            var daylight = zone.Bias + zone.DaylightBias;
            rule += Name(-daylight) + Offset(daylight) + Change(zone.DaylightDate) + Change(zone.StandardDate);
        }

        return rule;
    }

    /// <summary>"&lt;+01&gt;", "&lt;-0330&gt;": of minutes east of UTC.</summary>
    static string Name(long east) {
        var magnitude = Math.Abs(east);
        var sign = east < 0 ? '-' : '+';
        return magnitude % 60 == 0
            ? string.Create(CultureInfo.InvariantCulture, $"<{sign}{magnitude / 60:00}>")
            : string.Create(CultureInfo.InvariantCulture, $"<{sign}{magnitude / 60:00}{magnitude % 60:00}>");
    }

    /// <summary>"-1", "-5:30", "8": of minutes west of UTC.</summary>
    static string Offset(long west) {
        var magnitude = Math.Abs(west);
        var sign = west < 0 ? "-" : "";
        return magnitude % 60 == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{sign}{magnitude / 60}")
            : string.Create(CultureInfo.InvariantCulture, $"{sign}{magnitude / 60}:{magnitude % 60:00}");
    }

    static string Change(SystemTime at) {
        string day;
        if (at.Year == 0) {
            day = string.Create(CultureInfo.InvariantCulture, $",M{at.Month}.{at.Day}.{at.DayOfWeek}");
        } else {
            var leap = DateTime.IsLeapYear(at.Year) && at.Month > 2 ? 1 : 0;
            int[] before = [0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334];
            day = string.Create(CultureInfo.InvariantCulture, $",{before[(at.Month - 1) % 12] + leap + at.Day - 1}");
        }

        long seconds = at.Hour * 3600L + at.Minute * 60L + at.Second + (at.Milliseconds > 0 ? 1 : 0);
        return day + (seconds % 3600 == 0 ? string.Create(CultureInfo.InvariantCulture, $"/{seconds / 3600}")
            : seconds % 60 == 0 ? string.Create(CultureInfo.InvariantCulture, $"/{seconds / 3600}:{seconds / 60 % 60:00}")
            : string.Create(CultureInfo.InvariantCulture, $"/{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SystemTime {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DynamicTimeZoneInformation {
        public int Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string StandardName;
        public SystemTime StandardDate;
        public int StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DaylightName;
        public SystemTime DaylightDate;
        public int DaylightBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string TimeZoneKeyName;
        public byte DynamicDaylightTimeDisabled;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    static extern uint GetDynamicTimeZoneInformation(out DynamicTimeZoneInformation zone);
}
