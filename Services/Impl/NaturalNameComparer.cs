using System.Runtime.CompilerServices;

namespace MacExplorer.Services.Impl;

/// <summary>
/// Allocation-free natural numeric string comparer that matches Finder/Explorer intuition:
/// contiguous ASCII digit runs are compared by numeric value without integer overflow,
/// non-digit characters use OrdinalIgnoreCase order, and ties fall back to OrdinalIgnoreCase
/// to guarantee a strict weak ordering.
/// </summary>
internal static class NaturalNameComparer
{
    public static int Compare(string? left, string? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left == null) return -1;
        if (right == null) return 1;
        return Compare(left.AsSpan(), right.AsSpan());
    }

    public static int Compare(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        var i = 0;
        var j = 0;
        var leftLen = left.Length;
        var rightLen = right.Length;

        while (i < leftLen && j < rightLen)
        {
            var ca = left[i];
            var cb = right[j];
            var aDigit = IsAsciiDigit(ca);
            var bDigit = IsAsciiDigit(cb);

            if (aDigit && bDigit)
            {
                var aEnd = SkipDigits(left, i + 1);
                var bEnd = SkipDigits(right, j + 1);

                var aSig = SkipLeadingZeros(left, i, aEnd);
                var bSig = SkipLeadingZeros(right, j, bEnd);
                var aSigLen = aEnd - aSig;
                var bSigLen = bEnd - bSig;
                if (aSigLen != bSigLen)
                    return aSigLen < bSigLen ? -1 : 1;

                for (var k = 0; k < aSigLen; k++)
                {
                    var da = left[aSig + k];
                    var db = right[bSig + k];
                    if (da != db)
                        return da < db ? -1 : 1;
                }

                i = aEnd;
                j = bEnd;
                continue;
            }

            if (aDigit || bDigit)
            {
                // All ASCII digits occupy [48..57] contiguously with no non-digit code units between them.
                // Mapping every numeric token to '0' (48) against a non-digit preserves transitivity
                // and keeps punctuation < digits < letters < CJK.
                var foldedNonDigit = bDigit ? FoldChar(ca) : FoldChar(cb);
                var cmp = bDigit
                    ? foldedNonDigit.CompareTo('0')
                    : '0'.CompareTo(foldedNonDigit);
                if (cmp != 0)
                    return cmp;
                // A non-digit cannot fold to '0'; unreachable safeguard.
                i++;
                j++;
                continue;
            }

            if (ca < 128 && cb < 128)
            {
                var ua = ToUpperAscii(ca);
                var ub = ToUpperAscii(cb);
                if (ua != ub)
                    return ua < ub ? -1 : 1;
            }
            else if (ca != cb)
            {
                var cmp = left.Slice(i, 1).CompareTo(right.Slice(j, 1), StringComparison.OrdinalIgnoreCase);
                if (cmp != 0)
                    return cmp;
            }

            i++;
            j++;
        }

        if (i != leftLen || j != rightLen)
            return i == leftLen ? -1 : 1;

        // Primary token sequences are equal (for example, "01" vs "1" or "a01b" vs "a1b").
        // Fall back to OrdinalIgnoreCase as a deterministic secondary key for strict weak ordering.
        return left.CompareTo(right, StringComparison.OrdinalIgnoreCase);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (ulong Prefix, ulong FirstNumber) PackKey(string value)
    {
        ulong acc = 0;
        var len = value.Length;
        var limit = len < 8 ? len : 8;
        for (var i = 0; i < limit; i++)
        {
            var c = value[i];
            if (c >= 128)
            {
                var folded = char.ToUpperInvariant(c);
                if (folded < 128 && new ReadOnlySpan<char>(in c).Equals(new ReadOnlySpan<char>(in folded), StringComparison.OrdinalIgnoreCase))
                {
                    c = folded;
                }
                else
                {
                    var shift = (8 - i) * 8;
                    var prefix = shift == 64 ? ulong.MaxValue : (acc << shift) | ((1UL << shift) - 1UL);
                    return (prefix, 0);
                }
            }
            if (IsAsciiDigit(c))
            {
                var shift = (8 - i - 1) * 8;
                var prefix = ((acc << 8) | '0') << shift;
                var firstNum = ParseFirstNumber(value, i);
                return (prefix, firstNum);
            }
            acc = (acc << 8) | ToUpperAscii(c);
        }
        if (limit < 8)
            acc <<= (8 - limit) * 8;
        return (acc, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ParseFirstNumber(string value, int start)
    {
        var len = value.Length;
        while (start < len && value[start] == '0')
            start++;
        var num = 0UL;
        var digits = 0;
        while (start < len)
        {
            var d = (uint)(value[start] - '0');
            if (d > 9)
                break;
            if (digits >= 19)
                return ulong.MaxValue;
            num = num * 10 + d;
            digits++;
            start++;
        }
        return num;
    }

    /// <summary>
    /// Packs up to 8 leading ASCII characters for fast pre-comparison without breaking natural sort.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong PackPrefix(string value) => PackKey(value).Prefix;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiDigit(char c) => (uint)(c - '0') <= ('9' - '0');

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char ToUpperAscii(char c)
        => (uint)(c - 'a') <= ('z' - 'a') ? (char)(c - 32) : c;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char FoldChar(char c)
        => c < 128 ? ToUpperAscii(c) : char.ToUpperInvariant(c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SkipDigits(ReadOnlySpan<char> span, int index)
    {
        while (index < span.Length && IsAsciiDigit(span[index]))
            index++;
        return index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SkipLeadingZeros(ReadOnlySpan<char> span, int start, int end)
    {
        while (start < end && span[start] == '0')
            start++;
        return start;
    }
}
