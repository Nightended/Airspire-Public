using System;
using System.Security.Cryptography;

// The hashes identify compatibility profiles, not a trust decision. All other
// versions remain eligible for the ordinary synchronous loader.
internal sealed class PortableStartup
{
    // Only the serialization scan is shared. Keep normal dependency checks,
    // processor observation and Harmony ordering for these versions.
    internal static bool SavedScanAllowed(string id, byte[] image)
    {
        string expected = id switch
        {
            "JmcModLib" => "2483A7E1D3CD32D00E1670C5C3F82EBD3D9D17F9DEB0436A18498FF67D78945F",
            "QuickSL" => "74165C2EFDB5495094164A1D2461E4C049A6C20492B13D8ADA1BA72EDFC120C2",
            "sts2_lan_connect" => "5711C28F0B4EFA938A8D585DD91EC419EB46817B444F6CD72BD9E10C3F461599",
            _ => ""
        };
        return expected.Length == 0 ? Audited(id, image) : Convert.ToHexString(SHA256.HashData(image)) == expected;
    }

    internal static bool GroupedProfile(string[] ids) => ids is
        ["JmcModLib", "QuickSL"] or ["JmcModLib", "QuickSL", "sts2_lan_connect"] or
        ["JmcModLib", "sts2_lan_connect", "QuickSL"];

    internal static bool Audited(string id, byte[] image)
    {
        string expected = id switch
        {
            "BonModConfig" => "700910C42384B1DF3158BD2901CB9FFDC400D6BC4FD89FE21A32A4B25B6D75D0",
            "FreeLoadout" => "A679574B16FD288D1AA1CCEF68DF4DAC829CB6B68C083E3E299FAFF19334CBDF",
            _ => ""
        };
        return expected.Length != 0 && Convert.ToHexString(SHA256.HashData(image)) == expected;
    }

    // Only unique contiguous targets in the verified v0.115.0 initialization
    // loop. Never merge repeated Damage, LoseHpInternal or NGame._Input hooks.
    private static readonly int[][] Runs =
    {
        new[] { 0x5f36, 0x5fde, 0x1a6b, 0x1a6c, 0x7433, 0x73e8, 0x7418, 0x7434,
            0x743a, 0x824c, 0x8254, 0x8251, 0x8f58, 0x8f59 },
        new[] { 0x56fc, 0x56f6, 0x56f5, 0x570a, 0x570b, 0x194e, 0x194d, 0x194f,
            0x168b, 0x1068, 0x10b4, 0x19ad, 0x0f23 },
        new[] { 0x5a4c, 0x662a, 0x8ade, 0x8b50, 0x0dd1, 0x7f5f, 0x97e0, 0x8b53,
            0x9687, 0x1a37, 0x1a91, 0x1a94, 0x7bdf, 0x7f75, 0x8c42, 0x0d32,
            0x1586, 0x0d62, 0x1584, 0x19d5, 0x1a9c, 0x1a9d, 0x098b, 0x5893,
            0x1d51, 0x589d, 0x0dbd, 0x5486, 0x184c, 0x1d5f, 0x8c69 }
    };
    internal enum Step { Immediate, Queue, Commit, Mismatch }
    private int run, index;
    internal bool Pending => index != 0;

    internal Step Accept(int token)
    {
        if (run == Runs.Length) return Step.Immediate;
        var targets = Runs[run];
        if (token != (0x06000000 | targets[index]))
            return Pending ? Step.Mismatch : Step.Immediate;
        if (++index < targets.Length) return Step.Queue;
        index = 0;
        run++;
        return Step.Commit;
    }

    internal bool Stop()
    {
        bool flush = Pending;
        index = 0;
        run = Runs.Length;
        return flush;
    }
}
