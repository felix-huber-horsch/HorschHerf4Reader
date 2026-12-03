using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace HorschHerf4Reader.Herf4;

/// <summary>One measurement channel of an herf4 file, including its samples.</summary>
public sealed class Herf4Channel
{
    public required string Letter { get; init; }
    public required string Name { get; init; }
    public required string Unit { get; init; }
    public double RangeMin { get; init; }
    public double RangeMax { get; init; }
    public double[] Values { get; set; } = [];

    public double Min => Values.Length > 0 ? Values.Min() : double.NaN;
    public double Max => Values.Length > 0 ? Values.Max() : double.NaN;
    public double Mean => Values.Length > 0 ? Values.Average() : double.NaN;

    public double StdDev
    {
        get
        {
            if (Values.Length < 2) return 0;
            double mean = Mean;
            return Math.Sqrt(Values.Sum(v => (v - mean) * (v - mean)) / (Values.Length - 1));
        }
    }

    public string DisplayName => string.IsNullOrEmpty(Unit) ? Name : $"{Name} [{Unit}]";
}

/// <summary>
/// Reader for HYDAC HMG 4000 measurement files (*.herf4).
/// Layout (reverse-engineered, little-endian):
///  * binary header, then a UTF-16LE info text ("=== Allgemeines === ... === Messkanäle ===")
///  * per-channel descriptor blocks
///  * one data block per channel: marker 6c 21 37 ce, N x float32 samples, 4 zero bytes
/// </summary>
public sealed class Herf4File
{
    private static readonly byte[] Marker = [0x6c, 0x21, 0x37, 0xce];

    public required string FilePath { get; init; }
    public string FileName => Path.GetFileName(FilePath);
    public string InfoText { get; private init; } = "";
    public int RateMs { get; private init; } = 1;
    public int SampleCount { get; private init; }
    public DateTime? Start { get; private init; }
    public string Device { get; private init; } = "";
    public List<Herf4Channel> Channels { get; } = [];

    public double DurationSeconds => SampleCount * RateMs / 1000.0;

    public static Herf4File Load(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        string info = ExtractInfoText(data);

        var file = new Herf4File
        {
            FilePath = path,
            InfoText = info,
            RateMs = MatchInt(info, @"(\d+) Millisekunden Messrate") ?? 1,
            SampleCount = MatchInt(info, @"\d+ Kan.le, (\d+) Datens.tze")
                          ?? throw new InvalidDataException("Sample count not found in info text."),
            Start = ParseStart(info),
            Device = Regex.Match(info, @"Aufgenommen mit ([^\r\n]+)") is { Success: true } d ? d.Groups[1].Value.Trim() : "",
        };

        // "  * A: MP_01_ID_13 0,00 bis 25,00 bar"
        foreach (Match m in Regex.Matches(info, @"\*\s+(\w+): ([^\r\n]+?) (-?[\d,]+) bis (-?[\d,]+) ?([^\r\n]*)"))
        {
            file.Channels.Add(new Herf4Channel
            {
                Letter = m.Groups[1].Value,
                Name = m.Groups[2].Value.Trim(),
                RangeMin = ParseGermanDouble(m.Groups[3].Value),
                RangeMax = ParseGermanDouble(m.Groups[4].Value),
                Unit = m.Groups[5].Value.Trim(),
            });
        }

        int channelCount = MatchInt(info, @"(\d+) Kan.le") ?? file.Channels.Count;
        if (file.Channels.Count < channelCount)
            throw new InvalidDataException($"Info text lists {file.Channels.Count} channels, header says {channelCount}.");
        if (file.Channels.Count > channelCount)
            file.Channels.RemoveRange(channelCount, file.Channels.Count - channelCount);

        file.ReadSamples(data);
        return file;
    }

    /// <summary>Rebuilds a measurement from stored data (e.g. a saved evaluation), without the original file.</summary>
    public static Herf4File FromStored(string filePath, string infoText, int rateMs, int sampleCount,
        DateTime? start, string device, IEnumerable<Herf4Channel> channels)
    {
        var file = new Herf4File
        {
            FilePath = filePath,
            InfoText = infoText,
            RateMs = rateMs,
            SampleCount = sampleCount,
            Start = start,
            Device = device,
        };
        file.Channels.AddRange(channels);
        return file;
    }

    private void ReadSamples(byte[] data)
    {
        int n = SampleCount, nch = Channels.Count;
        int block = 4 + 4 * n + 4;
        var span = data.AsSpan();

        // find a chain of nch consecutive data blocks, each starting with the marker
        int start = span.IndexOf(Marker);
        while (start >= 0)
        {
            if ((long)start + (long)nch * block <= data.Length && IsBlockChain(data, start, nch, block))
                break;
            int next = span[(start + 1)..].IndexOf(Marker);
            start = next < 0 ? -1 : start + 1 + next;
        }
        if (start < 0) throw new InvalidDataException("Data blocks not found.");

        for (int k = 0; k < nch; k++)
        {
            int off = start + k * block + 4;
            var values = new double[n];
            for (int i = 0; i < n; i++)
                values[i] = Math.Round(BitConverter.ToSingle(data, off + 4 * i), 6);
            Channels[k].Values = values;
        }
    }

    private static bool IsBlockChain(byte[] data, int start, int count, int block)
    {
        for (int k = 0; k < count; k++)
            if (!data.AsSpan(start + k * block, 4).SequenceEqual(Marker)) return false;
        return true;
    }

    /// <summary>Finds the first run of ≥20 printable UTF-16LE (Latin-1 range) characters.</summary>
    private static string ExtractInfoText(byte[] data)
    {
        static bool Printable(byte b) => b is 0x09 or 0x0a or 0x0d || b is >= 0x20 and <= 0x7e || b >= 0xa0;

        for (int i = 0; i + 1 < data.Length; i++)
        {
            int j = i;
            while (j + 1 < data.Length && data[j + 1] == 0 && Printable(data[j])) j += 2;
            if ((j - i) / 2 >= 20)
                return Encoding.Unicode.GetString(data, i, j - i);
        }
        throw new InvalidDataException("No info text found – not an herf4 file?");
    }

    private static int? MatchInt(string text, string pattern) =>
        Regex.Match(text, pattern) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;

    private static DateTime? ParseStart(string text)
    {
        var m = Regex.Match(text, @"Gestartet am (\S+)\s+(\S+)");
        return m.Success && DateTime.TryParseExact($"{m.Groups[1].Value} {m.Groups[2].Value}", "dd.MM.yy HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : null;
    }

    private static double ParseGermanDouble(string s) =>
        double.Parse(s.Replace(',', '.'), CultureInfo.InvariantCulture);

    /// <summary>Writes a CSV using the current culture (e.g. ';' separator and ',' decimals for German Excel).</summary>
    public void ExportCsv(string path)
    {
        var culture = CultureInfo.CurrentCulture;
        string sep = culture.TextInfo.ListSeparator;
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(sep, ["time_s", .. Channels.Select(c => c.DisplayName)]));
        for (int i = 0; i < SampleCount; i++)
        {
            sb.Append((i * RateMs / 1000.0).ToString(culture));
            foreach (var c in Channels)
                sb.Append(sep).Append(c.Values[i].ToString(culture));
            sb.AppendLine();
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }
}
