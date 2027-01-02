// The IANA time zone database, compiled into the engine as V8 does without ICU
// (js-temporal-zoneinfo64.cc). tzdata.bin is made by make-tzdata.py: for each zone
// its changes of the UTC offset and, for the time after them, a POSIX TZ rule.
using System.Buffers.Binary;
using System.IO.Compression;

namespace V8Sharp.Temporal;

sealed class TimeZoneData
{
    readonly int _first;
    readonly long[] _times;
    readonly int[] _offsets;

    // The rule: standard and daylight saving offsets, and when the latter starts and ends.
    readonly bool _hasRule, _hasDst;
    readonly int _standard, _daylight;
    readonly Change _start, _end;

    /// <summary>A date in a POSIX TZ rule, and the seconds after its midnight.</summary>
    readonly record struct Change(char Kind, int Month, int Week, int Day, int Time);

    TimeZoneData(ReadOnlySpan<byte> data)
    {
        _first = BinaryPrimitives.ReadInt32LittleEndian(data);
        int n = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        _times = new long[n];
        _offsets = new int[n];
        for (int i = 0; i < n; i++)
        {
            _times[i] = BinaryPrimitives.ReadInt64LittleEndian(data[(6 + 12 * i)..]);
            _offsets[i] = BinaryPrimitives.ReadInt32LittleEndian(data[(14 + 12 * i)..]);
        }
        ReadOnlySpan<byte> rule = data[(7 + 12 * n)..];
        if (rule.Length == 0) return;
        _hasRule = true;
        int at = 0;
        SkipName(rule, ref at);
        _standard = -ReadTime(rule, ref at);
        if (at == rule.Length) return;
        _hasDst = true;
        SkipName(rule, ref at);
        _daylight = rule[at] == ',' ? _standard + 3600 : -ReadTime(rule, ref at);
        _start = ReadChange(rule, ref at);
        _end = ReadChange(rule, ref at);
    }

    static void SkipName(ReadOnlySpan<byte> s, ref int at)
    {
        if (s[at] == '<') at += s[at..].IndexOf((byte)'>') + 1;
        else while (at < s.Length && char.IsAsciiLetter((char)s[at])) at++;
    }

    static int ReadNumber(ReadOnlySpan<byte> s, ref int at)
    {
        int n = 0;
        while (at < s.Length && char.IsAsciiDigit((char)s[at])) n = n * 10 + s[at++] - '0';
        return n;
    }

    /// <summary>[+-]hh[:mm[:ss]] in seconds.</summary>
    static int ReadTime(ReadOnlySpan<byte> s, ref int at)
    {
        int sign = 1;
        if (s[at] is (byte)'+' or (byte)'-') sign = s[at++] == '-' ? -1 : 1;
        int seconds = ReadNumber(s, ref at) * 3600;
        for (int unit = 60; unit > 0 && at < s.Length && s[at] == ':'; unit /= 60) { at++; seconds += ReadNumber(s, ref at) * unit; }
        return sign * seconds;
    }

    static Change ReadChange(ReadOnlySpan<byte> s, ref int at)
    {
        at++; // ','
        char kind = char.IsAsciiDigit((char)s[at]) ? 'n' : (char)s[at++];
        int month = 0, week = 0, day = ReadNumber(s, ref at);
        if (kind == 'M')
        {
            month = day; at++;
            week = ReadNumber(s, ref at); at++;
            day = ReadNumber(s, ref at);
        }
        int time = 2 * 3600;
        if (at < s.Length && s[at] == '/') { at++; time = ReadTime(s, ref at); }
        return new Change(kind, month, week, day, time);
    }

    /// <summary>Days from 1970-01-01 (the proleptic Gregorian calendar; https://howardhinnant.github.io/date_algorithms.html).</summary>
    static long DaysFromCivil(long y, int m, int d)
    {
        y -= m <= 2 ? 1 : 0;
        long era = (y >= 0 ? y : y - 399) / 400;
        long yoe = y - era * 400;
        long doy = (153 * (m > 2 ? m - 3 : m + 9) + 2) / 5 + d - 1;
        return era * 146097 + yoe * 365 + yoe / 4 - yoe / 100 + doy - 719468;
    }

    static bool IsLeap(long y) => y % 4 == 0 && (y % 100 != 0 || y % 400 == 0);

    /// <summary>The local second, counted from 1970, at which the change happens in a year.</summary>
    static long LocalSecond(in Change c, long year)
    {
        long day;
        switch (c.Kind)
        {
            case 'M':
                long first = DaysFromCivil(year, c.Month, 1);
                int weekday = (int)(((first + 4) % 7 + 7) % 7);
                day = first + (c.Day - weekday + 7) % 7 + 7 * (c.Week - 1);
                long next = c.Month == 12 ? DaysFromCivil(year + 1, 1, 1) : DaysFromCivil(year, c.Month + 1, 1);
                while (day >= next) day -= 7; // week 5 is the last one
                break;
            case 'J': // 1 to 365: February 29 doesn't count
                day = DaysFromCivil(year, 1, 1) + c.Day - 1 + (IsLeap(year) && c.Day >= 60 ? 1 : 0);
                break;
            default:
                day = DaysFromCivil(year, 1, 1) + c.Day;
                break;
        }
        return day * 86400 + c.Time;
    }

    /// <summary>The UTC offset in seconds at an epoch second.</summary>
    public long OffsetAt(long epochSeconds)
    {
        if (_times.Length > 0 && epochSeconds < _times[^1] || !_hasRule)
        {
            int i = Array.BinarySearch(_times, epochSeconds);
            if (i < 0) i = ~i - 1;
            return i < 0 ? _first : _offsets[i];
        }
        if (_times.Length == 0 && !_hasDst) return _first;
        if (!_hasDst) return _standard;
        // The year of the local standard time.
        long days = (long)Math.Floor((epochSeconds + _standard) / 86400.0);
        long year = 1970 + (long)Math.Floor(days / 365.2425);
        while (DaysFromCivil(year, 1, 1) > days) year--;
        while (DaysFromCivil(year + 1, 1, 1) <= days) year++;
        long start = LocalSecond(_start, year) - _standard, end = LocalSecond(_end, year) - _daylight;
        bool daylight = start < end ? epochSeconds >= start && epochSeconds < end : epochSeconds >= start || epochSeconds < end;
        return daylight ? _daylight : _standard;
    }

    static readonly Lazy<(byte[][] Bodies, Dictionary<string, (string Name, int Body)> Names)> s_database = new(Load);

    static (byte[][], Dictionary<string, (string, int)>) Load()
    {
        using Stream resource = typeof(TimeZoneData).Assembly.GetManifestResourceStream("tzdata.bin")!;
        using var inflated = new DeflateStream(resource, CompressionMode.Decompress);
        using var all = new MemoryStream();
        inflated.CopyTo(all);
        ReadOnlySpan<byte> s = all.ToArray();
        var bodies = new byte[BinaryPrimitives.ReadUInt16LittleEndian(s)][];
        int names = BinaryPrimitives.ReadUInt16LittleEndian(s[2..]);
        s = s[4..];
        for (int i = 0; i < bodies.Length; i++)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(s);
            bodies[i] = s.Slice(2, length).ToArray();
            s = s[(2 + length)..];
        }
        var map = new Dictionary<string, (string, int)>(names, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names; i++)
        {
            string name = System.Text.Encoding.ASCII.GetString(s.Slice(1, s[0]));
            s = s[(1 + s[0])..];
            map.Add(name, (name, BinaryPrimitives.ReadUInt16LittleEndian(s)));
            s = s[2..];
        }
        return (bodies, map);
    }

    /// <summary>The identifier as the database writes it and the zone's data, or null. ASCII case doesn't matter.</summary>
    public static (string Identifier, TimeZoneData Data)? Find(string name) =>
        s_database.Value.Names.TryGetValue(name, out var entry) ? (entry.Name, new TimeZoneData(s_database.Value.Bodies[entry.Body])) : null;
}
