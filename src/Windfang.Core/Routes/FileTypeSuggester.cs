// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using IctBaden.Inspection.Types;
using Windfang.Core.Security;

namespace Windfang.Core.Routes;

/// <summary>Anfang einer Beispieldatei. Mehr als die ersten 64 KB braucht der Vorschlag nicht; die Datei selbst wird nicht gespeichert.</summary>
/// <param name="Name">Dateiname.</param>
/// <param name="Size">Größe der ganzen Datei.</param>
/// <param name="Head">Die ersten Bytes (in JSON als Base64).</param>
public sealed record FileSample(string? Name, long? Size, byte[]? Head);

/// <summary>Beispieldateien einer Art.</summary>
public sealed record FileSamples(IReadOnlyList<FileSample>? Samples);

/// <summary>Vorschlag für einen eigenen Dateityp.</summary>
public sealed record FileTypeSuggestion
{
    /// <summary>Endungen der Beispiele.</summary>
    public required IReadOnlyList<string> Extensions { get; init; }

    /// <summary>Gemeinsamer Anfang als Hex; leer, wenn es keinen gibt oder der Behälter genügt.</summary>
    public required string Magic { get; init; }

    /// <summary>Behälter, den alle Beispiele haben.</summary>
    public string? Container { get; init; }

    /// <summary>Großzügige Obergrenze nach dem größten Beispiel.</summary>
    public required long MaxBytes { get; init; }

    /// <summary>Zahl der Beispiele.</summary>
    public required int Samples { get; init; }

    /// <summary>Was die Prüfung in den Beispielen erkennt; <c>null</c>, wenn nichts oder Verschiedenes.</summary>
    public string? Detected { get; init; }

    /// <summary>
    /// Hinweise dazu, Text unter <c>filetypes.hint.&lt;Hinweis&gt;</c>: <c>program</c> (Programme bleiben Programme), <c>known</c> (die Prüfung kennt diese Art schon und untersucht sie),
    /// <c>oneSample</c> (ein zweites Beispiel macht den Vorschlag genauer), <c>noPattern</c> (kein gemeinsamer Anfang).
    /// </summary>
    public required IReadOnlyList<string> Hints { get; init; }
}

/// <summary>Leitet aus Beispieldateien einen Dateityp ab.</summary>
internal sealed class FileTypeSuggester(IFileInspector inspector)
{
    /// <summary>So viel vom Anfang einer Datei zählt.</summary>
    public const int HeadBytes = 64 * 1024;

    private const int MaxSamples = 8, LongestMagic = 32, UsualMagic = 4, ShortestMagic = 3;

    /// <summary>Alles, woraus <c>zip</c>, <c>ole</c> oder <c>xml</c> als Behälter folgt, obwohl die Prüfung es genauer benennt.</summary>
    private static readonly Dictionary<string, string> Inside = new(StringComparer.Ordinal)
    {
        ["docx"] = "zip", ["docm"] = "zip", ["xlsx"] = "zip", ["xlsm"] = "zip", ["xlsb"] = "zip", ["pptx"] = "zip", ["pptm"] = "zip", ["vsdx"] = "zip", ["vsdm"] = "zip", ["odt"] = "zip", ["ods"] = "zip", ["odp"] = "zip", ["odg"] = "zip", ["odf"] = "zip",
        ["doc"] = "ole", ["xls"] = "ole", ["ppt"] = "ole", ["l5x"] = "xml", ["svg"] = "xml",
    };

    public async Task<FileTypeSuggestion> SuggestAsync(IAccess access, FileSamples input, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesManage);
        var samples = input.Samples ?? [];
        var validation = new Validation();
        if (samples.Count == 0) validation.Add("samples", "common.required");
        else if (samples.Count > MaxSamples) validation.Add("samples", "common.tooMany", ("max", MaxSamples));
        else if (samples.Any(s => string.IsNullOrWhiteSpace(s.Name) || s.Head is null || s.Head.Length > HeadBytes || s.Size is null || s.Size < s.Head.Length)) validation.Add("samples", "common.unknownValue");
        else if (samples.Any(s => s.Head!.Length == 0)) validation.Add("samples", "filetypes.sampleEmpty");
        validation.ThrowIfInvalid();

        // Auch der Anfang einer Datei ist von außen: Bestimmen darf ihn nur der Hilfsprozess
        var found = new List<string?>();
        foreach (var sample in samples) found.Add((await inspector.InspectAsync("sample", new Head(sample.Head!), new InspectionPolicy { AllowExecutables = true, Timeout = TimeSpan.FromMinutes(1) }, ct)).TypeId);
        return Suggest(samples, found);
    }

    /// <summary>Der Vorschlag selbst, ohne Hilfsprozess. <paramref name="found"/> nennt je Beispiel den erkannten Typ.</summary>
    internal static FileTypeSuggestion Suggest(IReadOnlyList<FileSample> samples, IReadOnlyList<string?> found)
    {
        var detected = found.Distinct().Count() == 1 ? found[0] : null;
        var containers = found.Select(t => t is null ? null : FileTypeService.Containers.Contains(t) ? t : Inside.GetValueOrDefault(t)).Distinct().ToList();
        var container = containers.Count == 1 ? containers[0] : null;
        var program = found.Any(t => FileTypes.Find(t)?.Group is FileTypeGroup.Program or FileTypeGroup.Script);
        // Text hat keine Kennbytes; was mehrere Dateien gemeinsam haben, kann trotzdem eine Kopfzeile sein
        var text = found.All(t => FileTypes.Find(t)?.Group == FileTypeGroup.Text);
        var magic = container is not null || (text && samples.Count == 1) ? [] : Magic([.. samples.Select(s => s.Head!)]);

        var extensions = samples.Select(s => Path.GetExtension(s.Name!.Replace('\\', '/').Split('/')[^1]).TrimStart('.').ToLowerInvariant()).Where(e => e.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var hints = new List<string>();
        if (program) hints.Add("program");
        else if (extensions.Count > 0 && extensions.All(e => FileTypes.ByExtension(e) is { Inspected: true } known && known.Id == detected)) hints.Add("known");
        if (samples.Count == 1 && magic.Length > 0) hints.Add("oneSample");
        if (container is null && magic.Length == 0) hints.Add("noPattern");
        return new FileTypeSuggestion
        {
            Extensions = extensions, Magic = Convert.ToHexStringLower(magic), Container = container, MaxBytes = Generous(samples.Max(s => s.Size!.Value)), Samples = samples.Count, Detected = detected, Hints = hints,
        };
    }

    /// <summary>
    /// Gemeinsamer Anfang. Bei einem einzigen Beispiel weiß niemand, wo die Kennung endet: dann ein lesbares Wort am Anfang, sonst die ersten vier Bytes.
    /// </summary>
    private static byte[] Magic(IReadOnlyList<byte[]> heads)
    {
        var shared = heads[0].AsSpan(0, Math.Min(heads[0].Length, LongestMagic));
        foreach (var head in heads.Skip(1)) shared = shared[..shared.CommonPrefixLength(head)];
        if (heads.Count == 1)
        {
            var word = 0;
            while (word < shared.Length && shared[word] is > 0x20 and < 0x7F) word++;
            shared = shared[..Math.Min(shared.Length, word >= UsualMagic ? word : UsualMagic)];
        }
        // Nullen am Anfang oder zwei gleiche Bytes haben auch viele andere Dateien
        return shared.Length < ShortestMagic || shared.IndexOfAnyExcept((byte)0) < 0 ? [] : shared.ToArray();
    }

    /// <summary>Das Zehnfache, aufgerundet auf 1, 2 oder 5 mal eine Zehnerpotenz in MB.</summary>
    private static long Generous(long largest)
    {
        var megabytes = Math.Max(1, Math.Ceiling(largest * 10.0 / (1 << 20)));
        var power = Math.Pow(10, Math.Floor(Math.Log10(megabytes)));
        return (long)(new[] { 1, 2, 5, 10 }.First(step => step * power >= megabytes) * power) << 20;
    }

    private sealed class Head(byte[] bytes) : IInspectionSource
    {
        public long Length => bytes.Length;

        public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            var part = bytes.AsMemory((int)Math.Min(offset, bytes.Length));
            part = part[..Math.Min(part.Length, buffer.Length)];
            part.CopyTo(buffer);
            return ValueTask.FromResult(part.Length);
        }
    }
}
