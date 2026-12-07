using System.Security.Cryptography;

namespace PowerTraces.ClickHouse;

/// <summary>Log ids made from the time, with no round-trip to the database: milliseconds since
/// 2020 in the high bits, then a random number for this process, then a counter. Ids grow with
/// time, so they follow the Logs table's (Timestamp, Id) order closely and the table's min-max
/// index on Id finds a log by its id quickly. Two processes would have to pick the same random
/// number and write in the same millisecond to make the same id.</summary>
internal static class ClickHouseLogIds
{
    private const int SequenceBits = 12;
    private const int NodeBits = 10;
    private const long SequenceMask = (1L << SequenceBits) - 1;
    private static readonly long Epoch = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly long Node = RandomNumberGenerator.GetInt32(1 << NodeBits);

    private static readonly Lock Gate = new();
    private static long _lastMillis;
    private static long _sequence;

    /// <summary><paramref name="count"/> new ids, in increasing order.</summary>
    public static long[] Next(int count)
    {
        var ids = new long[count];
        lock (Gate)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Epoch;
            if (now > _lastMillis)
            {
                _lastMillis = now;
                _sequence = 0;
            }

            for (var i = 0; i < count; i++)
            {
                // A millisecond's counter ran out: borrow the next millisecond, so ids stay unique
                // and keep growing.
                if (_sequence > SequenceMask)
                {
                    _lastMillis++;
                    _sequence = 0;
                }

                ids[i] = (_lastMillis << (SequenceBits + NodeBits)) | (Node << SequenceBits) | _sequence++;
            }
        }

        return ids;
    }
}
