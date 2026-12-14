using System;
using System.Collections.Generic;
using System.Text;

namespace PhoneBridge.Desktop.Services
{
    /// <summary>
    /// Zero-dependency ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level M, Versions 1..20).
    /// Encodes pairing payloads (protocol version, sessionId, LAN candidates, PC fingerprint,
    /// >=128-bit one-time credential, expiry) into a real camera-scannable QR symbol.
    /// </summary>
    public static class QrCodeEncoder
    {
        private const int EccLevelMFormatBits = 0; // ECC Level M format indicator is 00 (binary)

        // Total codewords for Versions 1..20 (index 1..20)
        private static readonly int[] TotalCodewords = new int[]
        {
            0,
            26, 44, 70, 100, 134, 172, 196, 242, 292, 346,
            404, 466, 532, 581, 655, 733, 815, 901, 991, 1085
        };

        // ECC codewords per block for ECC Level M, Versions 1..20
        private static readonly int[] EccCodewordsPerBlockM = new int[]
        {
            0,
            10, 16, 26, 18, 24, 16, 18, 22, 22, 26,
            30, 22, 22, 24, 24, 28, 28, 26, 26, 26
        };

        // Number of error correction blocks for ECC Level M, Versions 1..20
        private static readonly int[] NumEccBlocksM = new int[]
        {
            0,
            1, 1, 1, 2, 2, 4, 4, 4, 5, 5,
            5, 8, 9, 9, 10, 10, 11, 13, 14, 16
        };

        // Alignment pattern center coordinates for Versions 1..20
        private static readonly int[][] AlignmentCoords = new int[][]
        {
            new int[0],
            new int[0],
            new int[] { 6, 18 },
            new int[] { 6, 22 },
            new int[] { 6, 26 },
            new int[] { 6, 30 },
            new int[] { 6, 34 },
            new int[] { 6, 22, 38 },
            new int[] { 6, 24, 42 },
            new int[] { 6, 26, 46 },
            new int[] { 6, 28, 50 },
            new int[] { 6, 30, 54 },
            new int[] { 6, 32, 58 },
            new int[] { 6, 34, 62 },
            new int[] { 6, 26, 46, 66 },
            new int[] { 6, 26, 48, 70 },
            new int[] { 6, 26, 50, 74 },
            new int[] { 6, 30, 54, 78 },
            new int[] { 6, 30, 56, 82 },
            new int[] { 6, 30, 58, 86 },
            new int[] { 6, 34, 62, 90 }
        };

        public sealed class QrMatrix
        {
            public int Version { get; private set; }
            public int Size { get; private set; }
            public int MaskPattern { get; private set; }
            private readonly bool[,] _modules;

            internal QrMatrix(int version, int size, int maskPattern, bool[,] modules)
            {
                Version = version;
                Size = size;
                MaskPattern = maskPattern;
                _modules = modules;
            }

            public bool GetModule(int row, int col)
            {
                if (row < 0 || row >= Size || col < 0 || col >= Size)
                {
                    return false;
                }
                return _modules[row, col];
            }
        }

        public static QrMatrix EncodeText(string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text ?? string.Empty);
            int version = SelectVersionForBytePayload(payload.Length);
            if (version < 1)
            {
                throw new ArgumentException("QR payload exceeds supported Version 20 Level M capacity (666 UTF-8 bytes).");
            }

            byte[] dataCodewords = BuildDataCodewords(payload, version);
            byte[] allCodewords = AppendEccAndInterleave(dataCodewords, version);

            int size = version * 4 + 17;
            bool[,] isFunction = new bool[size, size];
            bool[,] baseModules = new bool[size, size];

            DrawFunctionPatterns(baseModules, isFunction, version, size);
            DrawCodewords(baseModules, isFunction, allCodewords, size);

            int bestMask = 0;
            int bestPenalty = int.MaxValue;
            bool[,] bestModules = null;

            for (int mask = 0; mask < 8; mask++)
            {
                bool[,] candidate = (bool[,])baseModules.Clone();
                ApplyMask(candidate, isFunction, size, mask);
                DrawFormatBits(candidate, isFunction, size, mask);
                int penalty = EvaluatePenalty(candidate, size);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                    bestModules = candidate;
                }
            }

            return new QrMatrix(version, size, bestMask, bestModules);
        }

        private static int SelectVersionForBytePayload(int byteCount)
        {
            for (int v = 1; v <= 20; v++)
            {
                int dataCapacityBytes = TotalCodewords[v] - (EccCodewordsPerBlockM[v] * NumEccBlocksM[v]);
                int charCountBits = v <= 9 ? 8 : 16;
                int totalDataBitsNeeded = 4 + charCountBits + (byteCount * 8);
                if (totalDataBitsNeeded <= dataCapacityBytes * 8)
                {
                    return v;
                }
            }
            return -1;
        }

        private static byte[] BuildDataCodewords(byte[] payload, int version)
        {
            int dataCapacityBytes = TotalCodewords[version] - (EccCodewordsPerBlockM[version] * NumEccBlocksM[version]);
            int dataCapacityBits = dataCapacityBytes * 8;
            List<bool> bits = new List<bool>(dataCapacityBits);

            // Mode indicator: Byte mode = 0100
            AppendBits(bits, 0x4, 4);
            // Character count indicator: 8 bits for V1..9, 16 bits for V10..26
            int countBits = version <= 9 ? 8 : 16;
            AppendBits(bits, payload.Length, countBits);

            for (int i = 0; i < payload.Length; i++)
            {
                AppendBits(bits, payload[i], 8);
            }

            // Terminator (up to 4 zero bits)
            int terminator = Math.Min(4, dataCapacityBits - bits.Count);
            AppendBits(bits, 0, terminator);

            // Pad to byte boundary
            while (bits.Count % 8 != 0)
            {
                bits.Add(false);
            }

            // Pad codewords 0xEC, 0x11 alternating
            byte[] padBytes = new byte[] { 0xEC, 0x11 };
            int padIdx = 0;
            while (bits.Count < dataCapacityBits)
            {
                AppendBits(bits, padBytes[padIdx], 8);
                padIdx ^= 1;
            }

            byte[] result = new byte[dataCapacityBytes];
            for (int i = 0; i < dataCapacityBytes; i++)
            {
                int val = 0;
                for (int b = 0; b < 8; b++)
                {
                    val = (val << 1) | (bits[i * 8 + b] ? 1 : 0);
                }
                result[i] = (byte)val;
            }
            return result;
        }

        private static void AppendBits(List<bool> bits, int value, int bitCount)
        {
            for (int i = bitCount - 1; i >= 0; i--)
            {
                bits.Add(((value >> i) & 1) != 0);
            }
        }

        private static byte[] AppendEccAndInterleave(byte[] data, int version)
        {
            int numBlocks = NumEccBlocksM[version];
            int blockEccLen = EccCodewordsPerBlockM[version];
            int rawCodewords = TotalCodewords[version];
            int numShortBlocks = numBlocks - (rawCodewords % numBlocks);
            int shortBlockLen = rawCodewords / numBlocks;

            byte[][] dataBlocks = new byte[numBlocks][];
            byte[][] eccBlocks = new byte[numBlocks][];
            byte[] rsDiv = ComputeReedSolomonDivisor(blockEccLen);

            int offset = 0;
            for (int i = 0; i < numBlocks; i++)
            {
                int dataLen = shortBlockLen - blockEccLen + (i < numShortBlocks ? 0 : 1);
                byte[] block = new byte[dataLen];
                Buffer.BlockCopy(data, offset, block, 0, dataLen);
                offset += dataLen;

                dataBlocks[i] = block;
                eccBlocks[i] = ComputeReedSolomonRemainder(block, rsDiv);
            }

            byte[] result = new byte[rawCodewords];
            int outIdx = 0;
            int maxDataLen = shortBlockLen - blockEccLen + (numShortBlocks < numBlocks ? 1 : 0);

            for (int i = 0; i < maxDataLen; i++)
            {
                for (int b = 0; b < numBlocks; b++)
                {
                    if (i < dataBlocks[b].Length)
                    {
                        result[outIdx++] = dataBlocks[b][i];
                    }
                }
            }
            for (int i = 0; i < blockEccLen; i++)
            {
                for (int b = 0; b < numBlocks; b++)
                {
                    result[outIdx++] = eccBlocks[b][i];
                }
            }

            return result;
        }

        private static byte[] ComputeReedSolomonDivisor(int degree)
        {
            byte[] result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    result[j] = GfMultiply(result[j], (byte)root);
                    if (j + 1 < degree)
                    {
                        result[j] ^= result[j + 1];
                    }
                }
                root = GfMultiply((byte)root, 0x02);
            }
            return result;
        }

        private static byte[] ComputeReedSolomonRemainder(byte[] data, byte[] divisor)
        {
            byte[] result = new byte[divisor.Length];
            for (int i = 0; i < data.Length; i++)
            {
                byte factor = (byte)(data[i] ^ result[0]);
                Buffer.BlockCopy(result, 1, result, 0, result.Length - 1);
                result[result.Length - 1] = 0;
                for (int j = 0; j < divisor.Length; j++)
                {
                    result[j] ^= GfMultiply(divisor[j], factor);
                }
            }
            return result;
        }

        private static byte GfMultiply(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int version, int size)
        {
            // Timing patterns
            for (int i = 0; i < size; i++)
            {
                SetFunctionModule(modules, isFunction, 6, i, i % 2 == 0);
                SetFunctionModule(modules, isFunction, i, 6, i % 2 == 0);
            }

            // Three finder patterns + separators
            DrawFinderPattern(modules, isFunction, size, 3, 3);
            DrawFinderPattern(modules, isFunction, size, 3, size - 4);
            DrawFinderPattern(modules, isFunction, size, size - 4, 3);

            // Alignment patterns
            int[] coords = AlignmentCoords[version];
            int numAlign = coords.Length;
            for (int i = 0; i < numAlign; i++)
            {
                for (int j = 0; j < numAlign; j++)
                {
                    bool skip = (i == 0 && j == 0)
                        || (i == 0 && j == numAlign - 1)
                        || (i == numAlign - 1 && j == 0);
                    if (!skip)
                    {
                        DrawAlignmentPattern(modules, isFunction, coords[i], coords[j]);
                    }
                }
            }

            // Reserve format information areas (placeholder mask 0, overwritten per mask)
            DrawFormatBits(modules, isFunction, size, 0);

            // Version information bits (Versions >= 7)
            if (version >= 7)
            {
                DrawVersionBits(modules, isFunction, version, size);
            }
        }

        private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int size, int centerRow, int centerCol)
        {
            for (int dr = -4; dr <= 4; dr++)
            {
                for (int dc = -4; dc <= 4; dc++)
                {
                    int r = centerRow + dr;
                    int c = centerCol + dc;
                    if (r >= 0 && r < size && c >= 0 && c < size)
                    {
                        int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                        bool dark = dist != 2 && dist != 4;
                        SetFunctionModule(modules, isFunction, r, c, dark);
                    }
                }
            }
        }

        private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int centerRow, int centerCol)
        {
            for (int dr = -2; dr <= 2; dr++)
            {
                for (int dc = -2; dc <= 2; dc++)
                {
                    int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                    SetFunctionModule(modules, isFunction, centerRow + dr, centerCol + dc, dist != 1);
                }
            }
        }

        private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int size, int mask)
        {
            int data = (EccLevelMFormatBits << 3) | mask;
            int rem = data;
            for (int i = 0; i < 10; i++)
            {
                rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            }
            int bits = ((data << 10) | rem) ^ 0x5412;

            // Top-left copy
            for (int i = 0; i <= 5; i++)
            {
                SetFunctionModule(modules, isFunction, i, 8, ((bits >> i) & 1) != 0);
            }
            SetFunctionModule(modules, isFunction, 7, 8, ((bits >> 6) & 1) != 0);
            SetFunctionModule(modules, isFunction, 8, 8, ((bits >> 7) & 1) != 0);
            SetFunctionModule(modules, isFunction, 8, 7, ((bits >> 8) & 1) != 0);
            for (int i = 9; i < 15; i++)
            {
                SetFunctionModule(modules, isFunction, 8, 14 - i, ((bits >> i) & 1) != 0);
            }

            // Bottom-left and top-right copy
            for (int i = 0; i < 8; i++)
            {
                SetFunctionModule(modules, isFunction, 8, size - 1 - i, ((bits >> i) & 1) != 0);
            }
            for (int i = 8; i < 15; i++)
            {
                SetFunctionModule(modules, isFunction, size - 15 + i, 8, ((bits >> i) & 1) != 0);
            }
            // Fixed dark module
            SetFunctionModule(modules, isFunction, size - 8, 8, true);
        }

        private static void DrawVersionBits(bool[,] modules, bool[,] isFunction, int version, int size)
        {
            int rem = version;
            for (int i = 0; i < 12; i++)
            {
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            }
            int bits = (version << 12) | rem;

            for (int i = 0; i < 18; i++)
            {
                bool dark = ((bits >> i) & 1) != 0;
                int a = size - 11 + (i % 3);
                int b = i / 3;
                SetFunctionModule(modules, isFunction, a, b, dark);
                SetFunctionModule(modules, isFunction, b, a, dark);
            }
        }

        private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int row, int col, bool dark)
        {
            modules[row, col] = dark;
            isFunction[row, col] = true;
        }

        private static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] codewords, int size)
        {
            int bitIndex = 0;
            int totalBits = codewords.Length * 8;

            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6)
                {
                    right = 5;
                }
                for (int vert = 0; vert < size; vert++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int col = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int row = upward ? (size - 1 - vert) : vert;
                        if (!isFunction[row, col] && bitIndex < totalBits)
                        {
                            bool bit = ((codewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                            modules[row, col] = bit;
                            bitIndex++;
                        }
                    }
                }
            }
        }

        private static void ApplyMask(bool[,] modules, bool[,] isFunction, int size, int mask)
        {
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    if (isFunction[r, c])
                    {
                        continue;
                    }
                    bool invert;
                    switch (mask)
                    {
                        case 0: invert = ((r + c) % 2) == 0; break;
                        case 1: invert = (r % 2) == 0; break;
                        case 2: invert = (c % 3) == 0; break;
                        case 3: invert = ((r + c) % 3) == 0; break;
                        case 4: invert = (((r / 2) + (c / 3)) % 2) == 0; break;
                        case 5: invert = ((r * c) % 2) + ((r * c) % 3) == 0; break;
                        case 6: invert = ((((r * c) % 2) + ((r * c) % 3)) % 2) == 0; break;
                        case 7: invert = ((((r + c) % 2) + ((r * c) % 3)) % 2) == 0; break;
                        default: invert = false; break;
                    }
                    if (invert)
                    {
                        modules[r, c] = !modules[r, c];
                    }
                }
            }
        }

        private static int EvaluatePenalty(bool[,] modules, int size)
        {
            int penalty = 0;

            // Rule 1: adjacent modules in row/col having same color
            for (int r = 0; r < size; r++)
            {
                bool runColor = false;
                int runLen = 0;
                for (int c = 0; c < size; c++)
                {
                    if (modules[r, c] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty += 1;
                    }
                    else
                    {
                        runColor = modules[r, c];
                        runLen = 1;
                    }
                }
            }
            for (int c = 0; c < size; c++)
            {
                bool runColor = false;
                int runLen = 0;
                for (int r = 0; r < size; r++)
                {
                    if (modules[r, c] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty += 1;
                    }
                    else
                    {
                        runColor = modules[r, c];
                        runLen = 1;
                    }
                }
            }

            // Rule 2: 2x2 blocks of same color
            for (int r = 0; r < size - 1; r++)
            {
                for (int c = 0; c < size - 1; c++)
                {
                    bool color = modules[r, c];
                    if (color == modules[r, c + 1] && color == modules[r + 1, c] && color == modules[r + 1, c + 1])
                    {
                        penalty += 3;
                    }
                }
            }

            // Rule 3: finder-like patterns in rows/cols
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c <= size - 11; c++)
                {
                    if (MatchesFinderLikeHorizontal(modules, r, c))
                    {
                        penalty += 40;
                    }
                }
            }
            for (int c = 0; c < size; c++)
            {
                for (int r = 0; r <= size - 11; r++)
                {
                    if (MatchesFinderLikeVertical(modules, r, c))
                    {
                        penalty += 40;
                    }
                }
            }

            // Rule 4: balance of dark vs light modules
            int darkCount = 0;
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    if (modules[r, c]) darkCount++;
                }
            }
            int total = size * size;
            int k = Math.Abs((darkCount * 20) - (total * 10)) / total;
            penalty += k * 10;

            return penalty;
        }

        private static bool MatchesFinderLikeHorizontal(bool[,] m, int r, int c)
        {
            // 10111010000 or 00001011101
            bool p1 = m[r, c] && !m[r, c + 1] && m[r, c + 2] && m[r, c + 3] && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6]
                && !m[r, c + 7] && !m[r, c + 8] && !m[r, c + 9] && !m[r, c + 10];
            bool p2 = !m[r, c] && !m[r, c + 1] && !m[r, c + 2] && !m[r, c + 3]
                && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6] && m[r, c + 7] && m[r, c + 8] && !m[r, c + 9] && m[r, c + 10];
            return p1 || p2;
        }

        private static bool MatchesFinderLikeVertical(bool[,] m, int r, int c)
        {
            bool p1 = m[r, c] && !m[r + 1, c] && m[r + 2, c] && m[r + 3, c] && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c]
                && !m[r + 7, c] && !m[r + 8, c] && !m[r + 9, c] && !m[r + 10, c];
            bool p2 = !m[r, c] && !m[r + 1, c] && !m[r + 2, c] && !m[r + 3, c]
                && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c] && m[r + 7, c] && m[r + 8, c] && !m[r + 9, c] && m[r + 10, c];
            return p1 || p2;
        }
    }
}
