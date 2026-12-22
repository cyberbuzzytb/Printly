using System.Text;

namespace Printly.Core;

/// <summary>
/// A small QR code encoder (ISO/IEC 18004) for web addresses: byte mode, medium error correction, versions 1 to 6
/// (up to 106 bytes). Larger versions need extra version markings that Printly has no use for.
/// </summary>
public static class QrCode
{
    private static readonly int[] TotalCodewords = [26, 44, 70, 100, 134, 172], EccPerBlock = [10, 16, 26, 18, 24, 16], Blocks = [1, 1, 1, 2, 2, 4];

    /// <summary>The dark modules as [row, column], without the quiet zone.</summary>
    public static bool[,] Encode(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        int version = Enumerable.Range(1, 6).FirstOrDefault(v => data.Length + 2 <= DataCodewords(v));
        if (version == 0) throw new ArgumentException("This text is too long for a QR code.", nameof(text));
        byte[] codewords = Interleave(Pack(data, DataCodewords(version)), version);
        bool[,]? best = null;
        int lowest = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = Draw(codewords, version, mask);
            int penalty = Penalty(candidate);
            if (penalty < lowest) { lowest = penalty; best = candidate; }
        }
        return best!;
    }

    /// <summary>The dark modules as an SVG path, one unit per module.</summary>
    public static (int Size, string Path) SvgPath(string text)
    {
        var modules = Encode(text);
        int size = modules.GetLength(0);
        var path = new StringBuilder();
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (modules[r, c]) path.Append('M').Append(c).Append(' ').Append(r).Append("h1v1h-1z");
        return (size, path.ToString());
    }

    private static int DataCodewords(int version) => TotalCodewords[version - 1] - EccPerBlock[version - 1] * Blocks[version - 1];

    private static byte[] Pack(byte[] data, int capacity)
    {
        // Mode 0100, 8-bit length, the bytes, a 4-bit terminator: every byte straddles two codewords.
        var result = new byte[capacity];
        result[0] = (byte)(0x40 | data.Length >> 4);
        result[1] = (byte)(data.Length << 4);
        for (int i = 0; i < data.Length; i++) { result[i + 1] |= (byte)(data[i] >> 4); result[i + 2] = (byte)(data[i] << 4); }
        for (int i = data.Length + 2, pad = 0; i < capacity; i++, pad++) result[i] = pad % 2 == 0 ? (byte)0xEC : (byte)0x11;
        return result;
    }

    private static byte[] Interleave(byte[] data, int version)
    {
        // In versions 1 to 6 at this correction level all blocks have the same length.
        int blocks = Blocks[version - 1], ecc = EccPerBlock[version - 1], length = data.Length / blocks;
        var divisor = Divisor(ecc);
        var parts = Enumerable.Range(0, blocks).Select(b => data.AsSpan(b * length, length).ToArray()).ToList();
        var checks = parts.Select(p => Remainder(p, divisor)).ToList();
        var result = new List<byte>();
        for (int i = 0; i < length; i++) foreach (var p in parts) result.Add(p[i]);
        for (int i = 0; i < ecc; i++) foreach (var c in checks) result.Add(c[i]);
        return result.ToArray();
    }

    private static byte Multiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--) { z = z << 1 ^ (z >> 7) * 0x11D; z ^= (y >> i & 1) * x; }
        return (byte)z;
    }

    private static byte[] Divisor(int degree)
    {
        var result = new byte[degree];
        result[^1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++) { result[j] = Multiply(result[j], root); if (j + 1 < degree) result[j] ^= result[j + 1]; }
            root = Multiply(root, 2);
        }
        return result;
    }

    private static byte[] Remainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++) result[i] ^= Multiply(divisor[i], factor);
        }
        return result;
    }

    private static bool[,] Draw(byte[] codewords, int version, int mask)
    {
        int size = version * 4 + 17;
        var dark = new bool[size, size];
        var reserved = new bool[size, size];
        void Set(int r, int c, bool on) { if (r >= 0 && c >= 0 && r < size && c < size) { dark[r, c] = on; reserved[r, c] = true; } }

        for (int i = 0; i < size; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); }
        foreach (var (row, column) in new[] { (3, 3), (3, size - 4), (size - 4, 3) })
            for (int r = -4; r <= 4; r++)
                for (int c = -4; c <= 4; c++) { int d = Math.Max(Math.Abs(r), Math.Abs(c)); Set(row + r, column + c, d is not (2 or 4)); }
        if (version > 1)
            for (int r = -2; r <= 2; r++)
                for (int c = -2; c <= 2; c++) Set(size - 7 + r, size - 7 + c, Math.Max(Math.Abs(r), Math.Abs(c)) != 1);

        // Format: correction level M is 00, then the mask, protected by a BCH code. Written twice.
        int rest = mask;
        for (int i = 0; i < 10; i++) rest = rest << 1 ^ (rest >> 9) * 0x537;
        int format = (mask << 10 | rest) ^ 0x5412;
        bool Bit(int i) => (format >> i & 1) != 0;
        for (int i = 0; i <= 5; i++) Set(i, 8, Bit(i));
        Set(7, 8, Bit(6)); Set(8, 8, Bit(7)); Set(8, 7, Bit(8));
        for (int i = 9; i < 15; i++) Set(8, 14 - i, Bit(i));
        for (int i = 0; i < 8; i++) Set(8, size - 1 - i, Bit(i));
        for (int i = 8; i < 15; i++) Set(size - 15 + i, 8, Bit(i));
        Set(size - 8, 8, true);

        int index = 0;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int step = 0; step < size; step++)
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j, r = (right + 1 & 2) == 0 ? size - 1 - step : step;
                    if (reserved[r, c]) continue;
                    bool on = index < codewords.Length * 8 && (codewords[index >> 3] >> 7 - (index & 7) & 1) != 0;
                    index++;
                    dark[r, c] = on ^ Masked(mask, r, c);
                }
        }
        return dark;
    }

    private static bool Masked(int mask, int r, int c) => mask switch
    {
        0 => (r + c) % 2 == 0,
        1 => r % 2 == 0,
        2 => c % 3 == 0,
        3 => (r + c) % 3 == 0,
        4 => (r / 2 + c / 3) % 2 == 0,
        5 => r * c % 2 + r * c % 3 == 0,
        6 => (r * c % 2 + r * c % 3) % 2 == 0,
        _ => ((r + c) % 2 + r * c % 3) % 2 == 0,
    };

    /// <summary>Counts long runs and solid 2x2 squares, which are hard for cameras; the mask with the fewest wins.</summary>
    private static int Penalty(bool[,] m)
    {
        int size = m.GetLength(0), total = 0;
        for (int i = 0; i < size; i++)
        {
            int row = 1, column = 1;
            for (int j = 1; j <= size; j++)
            {
                if (j < size && m[i, j] == m[i, j - 1]) row++; else { if (row >= 5) total += row - 2; row = 1; }
                if (j < size && m[j, i] == m[j - 1, i]) column++; else { if (column >= 5) total += column - 2; column = 1; }
            }
        }
        for (int r = 0; r + 1 < size; r++)
            for (int c = 0; c + 1 < size; c++)
                if (m[r, c] == m[r, c + 1] && m[r, c] == m[r + 1, c] && m[r, c] == m[r + 1, c + 1]) total += 3;
        return total;
    }
}
