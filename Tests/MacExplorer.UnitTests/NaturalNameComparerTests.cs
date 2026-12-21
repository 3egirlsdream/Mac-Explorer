using System.Diagnostics;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class NaturalNameComparerTests(ITestOutputHelper output)
{
    [Fact]
    public void SortsNumericPrefixesAndEmbeddedNumbersNaturally()
    {
        var input = new[] { "1. 项目", "10. 项目", "11. 项目", "2. 项目", "20. 项目", "3. 项目" };
        var expected = new[] { "1. 项目", "2. 项目", "3. 项目", "10. 项目", "11. 项目", "20. 项目" };

        var entries = input.Select(name => MakeEntry(name)).ToArray();
        var asc = FastEntrySorter.SortStable(entries, SortField.Name, ascending: true, SortPriority.Folders);
        Assert.Equal(expected, asc.Select(e => e.Name));

        var desc = FastEntrySorter.SortStable(entries, SortField.Name, ascending: false, SortPriority.Folders);
        Assert.Equal(expected.Reverse(), desc.Select(e => e.Name));

        var vm = new SortFilterViewModel();
        var comparer = vm.BuildEntriesComparer();
        Assert.Equal(expected, entries.OrderBy(e => e, comparer).Select(e => e.Name));
    }

    [Fact]
    public void HandlesSharedPrefixLeadingZerosHugeNumbersAndCaseInsensitivity()
    {
        var input = new[]
        {
            "file10.txt",
            "file2.txt",
            "File1.txt",
            "file01.txt",
            "file_999999999999999999999999999999.txt",
            "file_1000000000000000000000000000000.txt",
            "file_2.txt",
            "file-1.txt",
            "file.txt"
        };
        var expected = new[]
        {
            "file-1.txt",
            "file.txt",
            "file01.txt",
            "File1.txt",
            "file2.txt",
            "file10.txt",
            "file_2.txt",
            "file_999999999999999999999999999999.txt",
            "file_1000000000000000000000000000000.txt"
        };

        var actual = input.OrderBy(s => s, Comparer<string>.Create(NaturalNameComparer.Compare)).ToArray();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void FastPrefixMatchesComparerOrderingAndStrictWeakOrdering()
    {
        var samples = new[]
        {
            "", "a", "A", "a0", "a1", "a01", "a2", "a10", "a.b", "a-b", "a_b", "ab",
            "0", "00", "01", "1", "2", "10", "100", "01a", "1a", "1b", "2a",
            "123456789012345678901", "123456789012345678902",
            "1. 项目", "2. 项目", "10. 项目", "项目1", "项目2", "项目10", "文件"
        };

        for (var i = 0; i < samples.Length; i++)
        {
            Assert.Equal(0, NaturalNameComparer.Compare(samples[i], samples[i]));
            var ki = NaturalNameComparer.PackKey(samples[i]);
            for (var j = 0; j < samples.Length; j++)
            {
                var kj = NaturalNameComparer.PackKey(samples[j]);
                var cmp = Math.Sign(NaturalNameComparer.Compare(samples[i], samples[j]));
                var rev = Math.Sign(NaturalNameComparer.Compare(samples[j], samples[i]));
                Assert.Equal(-cmp, rev);

                if (ki.Prefix != kj.Prefix)
                    Assert.Equal(ki.Prefix < kj.Prefix ? -1 : 1, cmp);
                else if (ki.FirstNumber != kj.FirstNumber)
                    Assert.Equal(ki.FirstNumber < kj.FirstNumber ? -1 : 1, cmp);

                for (var k = 0; k < samples.Length; k++)
                {
                    var jk = Math.Sign(NaturalNameComparer.Compare(samples[j], samples[k]));
                    var ik = Math.Sign(NaturalNameComparer.Compare(samples[i], samples[k]));
                    if (cmp < 0 && jk < 0)
                        Assert.True(ik < 0, $"Transitivity failed: {samples[i]} < {samples[j]} < {samples[k]}");
                }
            }
        }
    }

    [Fact]
    public void TypeSortTieBreakerUsesNaturalOrderAndMatchesEntriesComparer()
    {
        var entries = new[]
        {
            MakeEntry("img10.png"),
            MakeEntry("img2.png"),
            MakeEntry("doc20.txt"),
            MakeEntry("doc3.txt"),
            MakeEntry("folder10", isFolder: true),
            MakeEntry("folder2", isFolder: true)
        };

        var vmAsc = new SortFilterViewModel { SortField = SortField.Type, SortAscending = true, SortPriority = SortPriority.Folders };
        var fastAsc = FastEntrySorter.SortStable(entries, SortField.Type, true, SortPriority.Folders);
        Assert.Equal(entries.OrderBy(e => e, vmAsc.BuildEntriesComparer()).Select(e => e.Name), fastAsc.Select(e => e.Name));
        Assert.Equal(["folder2", "folder10", "img2.png", "img10.png", "doc3.txt", "doc20.txt"], fastAsc.Select(e => e.Name));

        var vmDesc = new SortFilterViewModel { SortField = SortField.Type, SortAscending = false, SortPriority = SortPriority.Folders };
        var fastDesc = FastEntrySorter.SortStable(entries, SortField.Type, false, SortPriority.Folders);
        Assert.Equal(entries.OrderBy(e => e, vmDesc.BuildEntriesComparer()).Select(e => e.Name), fastDesc.Select(e => e.Name));
        Assert.Equal(["folder2", "folder10", "doc3.txt", "doc20.txt", "img2.png", "img10.png"], fastDesc.Select(e => e.Name));
    }

    [Fact]
    public void BenchmarkNaturalSortVersusOrdinalSort()
    {
        const int count = 50_000;
        var rng = new Random(42);
        var mixed = new FileSystemEntry[count];
        var numericPrefix = new FileSystemEntry[count];
        var letters = new[] { "alpha", "beta", "gamma", "delta", "report", "photo", "archive", "backup", "document", "summary" };

        for (var i = 0; i < count; i++)
        {
            var word = letters[rng.Next(letters.Length)];
            mixed[i] = MakeEntry($"{word}_{rng.Next(1, 5000)}.txt");
            numericPrefix[i] = MakeEntry($"{rng.Next(1, 5000)}. 项目_{word}.txt");
        }

        // Warmup JIT
        _ = FastEntrySorter.SortStable(mixed[..256], SortField.Name, true, SortPriority.None);
        _ = mixed[..256].OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();

        var sw = Stopwatch.StartNew();
        _ = FastEntrySorter.SortStable(mixed, SortField.Name, true, SortPriority.None);
        var mixedNaturalMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var mixedOld = mixed.Select(e => (Prefix: LegacyPackAsciiPrefix(e.Name), e.Name, e)).ToArray();
        Array.Sort(mixedOld, static (a, b) =>
            a.Prefix != b.Prefix
                ? a.Prefix < b.Prefix ? -1 : 1
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        var mixedLegacyMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        _ = FastEntrySorter.SortStable(numericPrefix, SortField.Name, true, SortPriority.None);
        var numericNaturalMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var numOld = numericPrefix.Select(e => (Prefix: LegacyPackAsciiPrefix(e.Name), e.Name, e)).ToArray();
        Array.Sort(numOld, static (a, b) =>
            a.Prefix != b.Prefix
                ? a.Prefix < b.Prefix ? -1 : 1
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        var numericLegacyMs = sw.Elapsed.TotalMilliseconds;

        output.WriteLine($"50k mixed:   natural={mixedNaturalMs:F2}ms, legacy={mixedLegacyMs:F2}ms");
        output.WriteLine($"50k numeric: natural={numericNaturalMs:F2}ms, legacy={numericLegacyMs:F2}ms");
        Assert.True(mixedNaturalMs < 2000);
        Assert.True(numericNaturalMs < 2000);
    }

    [Fact]
    public void PackKeyMatchesOrdinalIgnoreCaseForAsciiFoldingUnicodeChars()
    {
        var samples = new[] { "\u212A", "k", "K", "L", "\u017F", "s", "S", "t", "a\u212A1", "al1", "a\u017F2", "at2" };
        foreach (var a in samples)
        {
            var ka = NaturalNameComparer.PackKey(a);
            foreach (var b in samples)
            {
                var kb = NaturalNameComparer.PackKey(b);
                var cmp = Math.Sign(NaturalNameComparer.Compare(a, b));
                if (ka.Prefix != kb.Prefix)
                    Assert.True((ka.Prefix < kb.Prefix ? -1 : 1) == cmp,
                        $"a={Escape(a)} b={Escape(b)} ka={ka.Prefix:X16} kb={kb.Prefix:X16} cmp={cmp}");
                else if (ka.FirstNumber != kb.FirstNumber)
                    Assert.True((ka.FirstNumber < kb.FirstNumber ? -1 : 1) == cmp,
                        $"a={Escape(a)} b={Escape(b)} n1={ka.FirstNumber} n2={kb.FirstNumber} cmp={cmp}");
            }
        }
    }

    private static string Escape(string s) => string.Concat(s.Select(c => c > 127 ? $"\\u{(int)c:X4}" : c.ToString()));

    private static ulong LegacyPackAsciiPrefix(string value)
    {
        ulong acc = 0;
        var limit = Math.Min(value.Length, 8);
        for (var i = 0; i < limit; i++)
        {
            var c = value[i];
            if (c >= 128)
            {
                var shift = (8 - i) * 8;
                return shift == 64 ? ulong.MaxValue : (acc << shift) | ((1UL << shift) - 1UL);
            }
            if ((uint)(c - 'a') <= ('z' - 'a')) c = (char)(c - 32);
            acc = (acc << 8) | c;
        }
        if (limit < 8) acc <<= (8 - limit) * 8;
        return acc;
    }

    private static FileSystemEntry MakeEntry(string name, bool isFolder = false)
        => new()
        {
            Name = name,
            FullPath = "/tmp/" + name,
            IsDirectory = isFolder,
            Extension = isFolder ? string.Empty : Path.GetExtension(name)
        };
}
