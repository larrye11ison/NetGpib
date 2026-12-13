using System.Runtime.InteropServices;

namespace NetGpib.Core.Gpib;

// P/Invoke signatures taken from the real linux-gpib headers (ib.h, gpib_user.h, gpib.h)
// cloned from https://git.code.sf.net/p/linux-gpib/git on the target Pi, not from memory.
internal static partial class NativeGpib
{
    private const string LibGpib = "gpib";

    [LibraryImport(LibGpib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int ibfind(string dev);

    [LibraryImport(LibGpib)]
    public static partial int ibdev(int boardIndex, int pad, int sad, int timo, int sendEoi, int eosMode);

    [LibraryImport(LibGpib)]
    public static partial int ibln(int ud, int pad, int sad, out short foundListener);

    [LibraryImport(LibGpib)]
    public static partial int ibwrt(int ud, byte[] buf, long count);

    [LibraryImport(LibGpib)]
    public static partial int ibrd(int ud, byte[] buf, long count);

    [LibraryImport(LibGpib)]
    public static partial int ibclr(int ud);

    [LibraryImport(LibGpib)]
    public static partial int ibsic(int ud);

    // int ibrsp(int ud, char *spr) - serial poll: reads the device's status byte over the bus
    // management lines, outside the normal message (reply) queue.
    [LibraryImport(LibGpib)]
    public static partial int ibrsp(int ud, out byte statusByte);

    [LibraryImport(LibGpib)]
    public static partial int ibtmo(int ud, int timeout);

    // int ibwait(int ud, int status_mask) - on a board descriptor, waits (up to the board's
    // timeout) for any of the given ibsta bits, e.g. SRQI | TIMO for "a device wants service".
    [LibraryImport(LibGpib)]
    public static partial int ibwait(int ud, int statusMask);

    // int ibtrg(int ud) - Group Execute Trigger (GET) to one device.
    [LibraryImport(LibGpib)]
    public static partial int ibtrg(int ud);

    [LibraryImport(LibGpib)]
    public static partial int ibonl(int ud, int online);

    [LibraryImport(LibGpib)]
    public static partial int ThreadIbsta();

    [LibraryImport(LibGpib)]
    public static partial int ThreadIberr();

    [LibraryImport(LibGpib)]
    public static partial long ThreadIbcntl();
}

// Values from enum gpib_timeout in gpib_user.h.
internal static class GpibTimeout
{
    public const int TNone = 0;
    public const int T10us = 1;
    public const int T30us = 2;
    public const int T100us = 3;
    public const int T300us = 4;
    public const int T1ms = 5;
    public const int T3ms = 6;
    public const int T10ms = 7;
    public const int T30ms = 8;
    public const int T100ms = 9;
    public const int T300ms = 10;
    public const int T1s = 11;
    public const int T3s = 12;
    public const int T10s = 13;
    public const int T30s = 14;
    public const int T100s = 15;
    public const int T300s = 16;
    public const int T1000s = 17;

    // The code as a duration (TNone: no timeout, as long as possible), for adapters that take
    // milliseconds: 1, 3, 10, 30 ... from 10 µs up.
    public static double ToMilliseconds(int code)
    {
        if (code <= TNone)
            return double.PositiveInfinity;
        var us = (code % 2 == 1 ? 10.0 : 30.0) * Math.Pow(10, (code - 1) / 2);
        return us / 1000.0;
    }
}

// Bit numbers from enum ibsta_bit_numbers / ibsta_bits in gpib.h.
[Flags]
internal enum IbSta
{
    Dcas = 1 << 0,
    Dtas = 1 << 1,
    Lacs = 1 << 2,
    Tacs = 1 << 3,
    Atn = 1 << 4,
    Cic = 1 << 5,
    Rem = 1 << 6,
    Lok = 1 << 7,
    Cmpl = 1 << 8,
    Event = 1 << 9,
    Spoll = 1 << 10,
    Rqs = 1 << 11,
    Srqi = 1 << 12,
    End = 1 << 13,
    Timo = 1 << 14,
    Err = 1 << 15,
}
