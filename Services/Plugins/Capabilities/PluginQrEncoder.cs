namespace MacExplorer.Services.Plugins.Capabilities;

/// <summary>
/// Dependency-free ISO/IEC 18004 QR Code (Byte mode, ECC Level M, Versions 1–4)
/// encoder used by the plugin <c>canvas.render</c> <c>qr</c> layer on macOS and Windows.
/// </summary>
internal static class PluginQrEncoder
{
    private readonly record struct VersionSpec(int Version, int Size, int DataCodewords, int EccCodewords, int[] Align);

    // ECC Level M specifications (single block for Versions 1–4).
    private static readonly VersionSpec[] Specs =
    [
        new(1, 21, 16, 10, []),
        new(2, 25, 28, 16, [6, 18]),
        new(3, 29, 44, 26, [6, 22]),
        new(4, 33, 64, 36, [6, 26]),
    ];

    public static bool[,]? Encode(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text ?? "");
        // Byte mode header: 4 bits mode (0100) + 8 bits length + payload + 4 bits terminator.
        VersionSpec? chosen = null;
        foreach (var s in Specs)
        {
            if (4 + 8 + bytes.Length * 8 <= s.DataCodewords * 8)
            {
                chosen = s;
                break;
            }
        }
        if (chosen is not { } spec) return null;

        var bits = new List<int>(spec.DataCodewords * 8);
        AppendBits(bits, 0b0100, 4);
        AppendBits(bits, bytes.Length, 8);
        foreach (var b in bytes) AppendBits(bits, b, 8);
        int maxBits = spec.DataCodewords * 8;
        int termLen = Math.Min(4, maxBits - bits.Count);
        AppendBits(bits, 0, termLen);
        while (bits.Count % 8 != 0) bits.Add(0);

        var data = new byte[spec.DataCodewords];
        for (int i = 0; i < bits.Count / 8; i++)
        {
            int v = 0;
            for (int j = 0; j < 8; j++) v = (v << 1) | bits[i * 8 + j];
            data[i] = (byte)v;
        }
        int padIdx = bits.Count / 8;
        bool alt = false;
        while (padIdx < data.Length)
        {
            data[padIdx++] = alt ? (byte)0x11 : (byte)0xEC;
            alt = !alt;
        }

        var ecc = ComputeReedSolomon(data, spec.EccCodewords);
        var all = new byte[data.Length + ecc.Length];
        Array.Copy(data, 0, all, 0, data.Length);
        Array.Copy(ecc, 0, all, data.Length, ecc.Length);

        int n = spec.Size;
        var modules = new bool[n, n];
        var isFunc = new bool[n, n];

        DrawFinder(modules, isFunc, 0, 0);
        DrawFinder(modules, isFunc, n - 7, 0);
        DrawFinder(modules, isFunc, 0, n - 7);
        DrawTiming(modules, isFunc, n);
        if (spec.Align.Length >= 2)
            DrawAlignment(modules, isFunc, spec.Align[^1], spec.Align[^1]);
        // Dark module
        modules[n - 8, 8] = true;
        isFunc[n - 8, 8] = true;
        // Reserve format areas
        ReserveFormat(isFunc, n);

        // Place data bits in zig-zag columns from bottom-right
        int bitIdx = 0;
        int totalBits = all.Length * 8;
        bool upward = true;
        for (int col = n - 1; col >= 1; col -= 2)
        {
            if (col == 6) col--;
            for (int step = 0; step < n; step++)
            {
                int row = upward ? (n - 1 - step) : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int x = col - dx;
                    if (isFunc[row, x]) continue;
                    bool dark = false;
                    if (bitIdx < totalBits)
                    {
                        dark = ((all[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    // Apply mask 0: (row + col) % 2 == 0
                    if ((row + x) % 2 == 0) dark = !dark;
                    modules[row, x] = dark;
                }
            }
            upward = !upward;
        }

        // Write format info for ECC Level M (00) + mask 0 (000) -> BCH + XOR 0x5412 = 0x5412? Wait compute precisely!
        int fmtData = (0b00 << 3) | 0b000;
        int fmtBits = ComputeFormatBits(fmtData);
        WriteFormat(modules, n, fmtBits);
        return modules;
    }

    private static void AppendBits(List<int> list, int val, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            list.Add((val >> i) & 1);
    }

    private static void DrawFinder(bool[,] m, bool[,] f, int ox, int oy)
    {
        int n = m.GetLength(0);
        for (int dy = -1; dy <= 7; dy++)
        {
            for (int dx = -1; dx <= 7; dx++)
            {
                int x = ox + dx;
                int y = oy + dy;
                if (x < 0 || y < 0 || x >= n || y >= n) continue;
                bool dark = dx >= 0 && dx <= 6 && dy >= 0 && dy <= 6 &&
                    (dx is 0 or 6 || dy is 0 or 6 || (dx >= 2 && dx <= 4 && dy >= 2 && dy <= 4));
                m[y, x] = dark;
                f[y, x] = true;
            }
        }
    }

    private static void DrawTiming(bool[,] m, bool[,] f, int n)
    {
        for (int i = 8; i < n - 8; i++)
        {
            bool dark = i % 2 == 0;
            m[6, i] = dark; f[6, i] = true;
            m[i, 6] = dark; f[i, 6] = true;
        }
    }

    private static void DrawAlignment(bool[,] m, bool[,] f, int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                int x = cx + dx;
                int y = cy + dy;
                bool dark = Math.Max(Math.Abs(dx), Math.Abs(dy)) is 0 or 2;
                m[y, x] = dark;
                f[y, x] = true;
            }
        }
    }

    private static void ReserveFormat(bool[,] f, int n)
    {
        for (int i = 0; i <= 8; i++)
        {
            f[8, i] = true;
            f[i, 8] = true;
        }
        for (int i = 0; i < 8; i++)
        {
            f[8, n - 1 - i] = true;
            f[n - 1 - i, 8] = true;
        }
    }

    private static int ComputeFormatBits(int data5)
    {
        int rem = data5 << 10;
        const int gen = 0b10100110111;
        for (int i = 14; i >= 10; i--)
        {
            if (((rem >> i) & 1) != 0)
                rem ^= gen << (i - 10);
        }
        return ((data5 << 10) | rem) ^ 0b101010000010010;
    }

    private static void WriteFormat(bool[,] m, int n, int bits)
    {
        int[] r1 = [8, 8, 8, 8, 8, 8, 8, 8, 7, 5, 4, 3, 2, 1, 0];
        int[] c1 = [0, 1, 2, 3, 4, 5, 7, 8, 8, 8, 8, 8, 8, 8, 8];
        for (int i = 0; i < 15; i++)
        {
            bool dark = ((bits >> (14 - i)) & 1) != 0;
            m[r1[i], c1[i]] = dark;
            if (i < 7) m[n - 1 - i, 8] = dark;
            else m[8, n - 15 + i] = dark;
        }
    }

    private static byte[] ComputeReedSolomon(byte[] data, int eccLen)
    {
        // Build RS generator polynomial over GF(2^8) with primitive polynomial 0x11D.
        var gen = new byte[eccLen];
        gen[eccLen - 1] = 1;
        byte root = 1;
        for (int i = 0; i < eccLen; i++)
        {
            for (int j = 0; j < eccLen; j++)
            {
                gen[j] = GfMul(gen[j], root);
                if (j + 1 < eccLen) gen[j] ^= gen[j + 1];
            }
            root = GfMul(root, 0x02);
        }
        var rem = new byte[eccLen];
        foreach (var b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, eccLen - 1);
            rem[eccLen - 1] = 0;
            for (int j = 0; j < eccLen; j++)
                rem[j] ^= GfMul(gen[j], factor);
        }
        return rem;
    }

    private static byte GfMul(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }
}
