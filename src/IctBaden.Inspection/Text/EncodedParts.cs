// SPDX-License-Identifier: MIT
using System.Text;
using System.Xml;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Text;

/// <summary>
/// Dateien, die als Base64 in gewöhnlichem XML stehen: als Text eines Elements oder als Adresse (<c>data:</c>) eines Bildes oder Verweises. Was sie bedeuten, weiß nur das Programm, das sie liest;
/// die Virenscanner bekommen sie, denn von selbst sehen sie dort nicht hinein.
/// </summary>
internal sealed class EncodedParts(Examination examination, string path) : IDisposable
{
    /// <summary>Kürzeres sind Wörter und Nummern.</summary>
    private const int Shortest = 64;

    private const string Link = "http://www.w3.org/1999/xlink";
    private readonly char[] _characters = new char[8 * 1024];
    private readonly byte[] _decoded = new byte[6 * 1024 + 3];
    private HeldContent? _held;
    private int _kept;
    private bool _plain;

    /// <summary>Nimmt den nächsten Knoten auf. Liest den Wert von Texten; der Aufrufer darf ihn danach nicht mehr brauchen.</summary>
    public void Visit(XmlReader reader)
    {
        switch (reader.NodeType)
        {
            case XmlNodeType.Element:
                End();
                if (!reader.HasAttributes) break;
                Address(reader.GetAttribute("href"));
                Address(reader.GetAttribute("href", Link));
                Address(reader.GetAttribute("src"));
                break;
            case XmlNodeType.EndElement:
                End();
                break;
            case XmlNodeType.Text or XmlNodeType.CDATA when !_plain && reader.CanReadValueChunk:
                Decode(reader);
                break;
        }
    }

    public void Dispose() => _held?.Dispose();

    /// <summary>Je vier Zeichen ergeben drei Byte. Beim ersten fremden Zeichen ist es doch nur Text.</summary>
    private void Decode(XmlReader reader)
    {
        int read;
        while ((read = reader.ReadValueChunk(_characters, _kept, _characters.Length - _kept)) > 0)
        {
            var filled = _kept;
            for (var i = _kept; i < _kept + read; i++) if (!char.IsWhiteSpace(_characters[i])) _characters[filled++] = _characters[i];
            var whole = filled / 4 * 4;
            if (!Convert.TryFromBase64Chars(_characters.AsSpan(0, whole), _decoded, out var written))
            {
                Forget();
                _plain = true;
                return;
            }
            examination.CountExpanded(written);
            if (written > 0) (_held ??= new HeldContent(examination.Memory)).Append(_decoded.AsSpan(0, written));
            _characters.AsSpan(whole, filled - whole).CopyTo(_characters);
            _kept = filled - whole;
        }
    }

    private void End()
    {
        if (_held is { } held)
        {
            // Manche lassen die Füllzeichen am Ende weg
            if (_kept is 2 or 3 && Convert.TryFromBase64String(new string(_characters, 0, _kept).PadRight(4, '='), _decoded, out var written)) held.Append(_decoded.AsSpan(0, written));
            held.Finish();
            if (held.Length >= Shortest / 4 * 3) HandOver(held);
        }
        Forget();
        _plain = false;
    }

    private void Forget()
    {
        _held?.Dispose();
        _held = null;
        _kept = 0;
    }

    private void Address(string? address)
    {
        if (address is null || !address.AsSpan().TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase) || address.IndexOf(',') is var comma && comma < 0) return;
        var data = Uri.UnescapeDataString(address[(comma + 1)..]);
        byte[] bytes;
        if (address.AsSpan(0, comma).TrimEnd().EndsWith("base64", StringComparison.OrdinalIgnoreCase))
        {
            data = string.Concat(data.Where(c => !char.IsWhiteSpace(c)));
            bytes = new byte[data.Length / 4 * 3 + 3];
            // Ein kaputtes Ende zeigt auch der Browser nicht an; alles davor schon
            var whole = data.Length / 4 * 4;
            if (!Convert.TryFromBase64String(data[..whole] + (data.Length > whole ? data[whole..].PadRight(4, '=') : ""), bytes, out var written) && !Convert.TryFromBase64String(data[..whole], bytes, out written)) return;
            bytes = bytes[..written];
        }
        else bytes = Encoding.Latin1.GetBytes(data);
        examination.CountExpanded(bytes.Length);
        using var content = new MemoryContent(bytes);
        HandOver(content);
    }

    private void HandOver(FileContent content)
    {
        examination.CheckEntrySize(content.Length, path);
        examination.HandOver(content, "bin");
    }
}
