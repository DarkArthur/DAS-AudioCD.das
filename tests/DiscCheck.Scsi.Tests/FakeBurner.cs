using DiscCheck.Scsi;

namespace DiscCheck.Scsi.Tests;

/// <summary>
/// A simulated CD writer for <c>BurnSession</c> tests: answers by opcode and keeps the state a real drive keeps
/// (page 0x05 set by MODE SELECT, cue sheet, written sectors, disc status). Failures are injected per opcode.
/// Starts from the real DH16AFSH responses with a blank CD-R (fixtures <c>dh16afsh-blank-*</c>).
/// </summary>
public sealed class FakeBurner : IScsiTransport, IExclusiveAccess
{
    private static readonly ScsiResult Good = new(ScsiResult.StatusGood, null, 0, null);

    public static ScsiResult Check(byte key, byte asc, byte ascq) =>
        new(ScsiResult.StatusCheckCondition, new SenseData(key, asc, ascq), 0, null);

    private byte[] _page05 = FakeScsiTransport.LoadFixture("dh16afsh-blank-mode-sense-05.bin");

    public List<byte[]> Cdbs { get; } = [];
    public List<(int Lba, int Sectors)> Writes { get; } = [];
    public byte[]? CueSheet { get; private set; }
    public byte[]? ModeSelectPage { get; private set; }
    public List<byte> WrittenData { get; } = [];

    public byte[] DiscInformation { get; set; } = FakeScsiTransport.LoadFixture("dh16afsh-blank-read-disc-information.bin");
    public byte[] Feature002E { get; set; } = FakeScsiTransport.LoadFixture("dh16afsh-blank-get-configuration-002e.bin");
    public byte[] Page2A { get; set; } = FakeScsiTransport.LoadFixture("dh16afsh-blank-mode-sense-2a.bin");

    /// <summary>When true, a MODE SELECT that asks for Test_Write is stored without the Test_Write bit (a misbehaving drive).</summary>
    public bool IgnoreTestWriteBit { get; set; }

    /// <summary>Disc information returned after the session is closed (null: same as before).</summary>
    public byte[]? DiscInformationAfterClose { get; set; }

    /// <summary>Disc information returned after BLANK (null: unchanged).</summary>
    public byte[]? DiscInformationAfterBlank { get; set; }

    public byte[]? BlankCdb { get; private set; }

    /// <summary>The blank-disc fixture with another recording status (0 blank, 1 appendable, 2 complete) and erasable bit.</summary>
    public static byte[] DiscInformationWith(int status, bool erasable)
    {
        var info = FakeScsiTransport.LoadFixture("dh16afsh-blank-read-disc-information.bin");
        info[2] = (byte)((info[2] & ~0x13) | (status & 0x03) | (erasable ? 0x10 : 0));
        return info;
    }

    /// <summary>Per-opcode scripted answers, consumed in order before the default behaviour.</summary>
    public Dictionary<byte, Queue<ScsiResult>> Script { get; } = [];

    /// <summary>Answers for TEST UNIT READY after SYNCHRONIZE CACHE (e.g. 02/04/07 while closing).</summary>
    public Queue<ScsiResult> ClosingTur { get; } = new();

    public bool LockSucceeds { get; set; } = true;
    public bool Locked { get; private set; }
    public bool UnlockCalled { get; private set; }
    public bool? TrayPrevented { get; private set; }
    public int MaxTransferBytes { get; set; } = 65536;

    private bool _closed;

    public FakeBurner Fail(byte opcode, params ScsiResult[] results)
    {
        if (!Script.TryGetValue(opcode, out var q)) Script[opcode] = q = new Queue<ScsiResult>();
        foreach (var r in results) q.Enqueue(r);
        return this;
    }

    public bool TryLockVolume(out int win32Error)
    {
        win32Error = LockSucceeds ? 0 : 32;
        Locked = LockSucceeds;
        return LockSucceeds;
    }

    public void UnlockVolume()
    {
        UnlockCalled = true;
        Locked = false;
    }

    public ScsiResult Execute(ReadOnlySpan<byte> cdb, Span<byte> data, DataDirection direction, TimeSpan timeout)
    {
        Cdbs.Add(cdb.ToArray());
        byte op = cdb[0];
        if (Script.TryGetValue(op, out var q) && q.Count > 0) return q.Dequeue();

        switch (op)
        {
            case 0x00:
                return _closed && ClosingTur.Count > 0 ? ClosingTur.Dequeue() : Good;
            case 0x1E:
                TrayPrevented = (cdb[4] & 1) != 0;
                return Good;
            case 0x51:
                return In(data, _closed && DiscInformationAfterClose is { } after ? after : DiscInformation);
            case 0x46:
                return In(data, Feature002E);
            case 0xBB:
                return Good;
            case 0x5A when cdb[2] == 0x05:
                return In(data, _page05);
            case 0x5A when cdb[2] == 0x2A:
                return In(data, Page2A);
            case 0x55:
                ModeSelectPage = data[8..].ToArray();
                var stored = (byte[])ModeSelectPage.Clone();
                if (IgnoreTestWriteBit) stored[2] &= unchecked((byte)~0x10);
                var page = (byte[])_page05.Clone();
                stored.CopyTo(page.AsSpan(8));
                _page05 = page;
                return Good;
            case 0x5D:
                CueSheet = data.ToArray();
                return Good;
            case 0x2A:
                int lba = (cdb[2] << 24) | (cdb[3] << 16) | (cdb[4] << 8) | cdb[5];
                int count = (cdb[7] << 8) | cdb[8];
                Writes.Add((lba, count));
                WrittenData.AddRange(data.ToArray());
                return Good;
            case 0x5C:
                return In(data, [0, 10, 0, 0, 0, 4, 0, 0, 0, 1, 0, 0]);
            case 0x35:
                _closed = true;
                return Good;
            case 0xA1:
                BlankCdb = cdb.ToArray();
                if (DiscInformationAfterBlank is { } blank) DiscInformation = blank;
                return Good;
            default:
                return Check(0x05, 0x20, 0x00);
        }
    }

    private static ScsiResult In(Span<byte> data, byte[] payload)
    {
        int n = Math.Min(data.Length, payload.Length);
        payload.AsSpan(0, n).CopyTo(data);
        return new ScsiResult(ScsiResult.StatusGood, null, n, null);
    }

    public void Dispose() { }
}
