// SPDX-License-Identifier: MIT
using System.IO.Compression;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Pdf;

/// <summary>Entpackt Datenströme eines PDF.</summary>
internal static class PdfFilters
{
    /// <summary>Entpackt Daten; <c>null</c>, wenn ein Verfahren unbekannt ist oder etwas nicht stimmt. Der Aufrufer gibt das Ergebnis frei.</summary>
    public static FileContent? Decode(Examination examination, FileContent data, PdfDictionary dictionary)
    {
        List<string> filters = dictionary["Filter"] switch
        {
            null => [],
            PdfName one => [one.Text],
            PdfArray many when many.Items.All(i => i is PdfName) => [.. many.Items.Cast<PdfName>().Select(n => n.Text)],
            _ => ["?"],
        };
        var parameters = dictionary["DecodeParms"];
        if (filters.Count > 8) return null;
        var current = data;
        var owned = false;
        try
        {
            for (var i = 0; i < filters.Count; i++)
            {
                if (!Predictor.TryRead(parameters is PdfArray list ? list.Items.ElementAtOrDefault(i) : i == 0 || filters.Count == 1 ? parameters : null, out var predictor)) return Give(null);
                using var stream = current.OpenStream();
                using Stream? decoder = filters[i] switch
                {
                    "FlateDecode" or "Fl" => new ZLibStream(stream, CompressionMode.Decompress),
                    "ASCIIHexDecode" or "AHx" => new MemoryStream(FromHex(stream)),
                    "ASCII85Decode" or "A85" => new MemoryStream(FromAscii85(stream)),
                    _ => null,
                };
                if (decoder is null) return Give(null);
                using var rows = predictor is null ? null : new PredictorStream(decoder, predictor);
                var next = examination.Hold(rows ?? decoder, long.MaxValue, out _, out _);
                if (owned) current.Dispose();
                (current, owned) = (next, true);
            }
            return current;
        }
        catch (Exception ex) when (Examination.IsBrokenData(ex))
        {
            return Give(null);
        }

        FileContent? Give(FileContent? result)
        {
            if (owned) current.Dispose();
            return result;
        }
    }

    private static byte[] FromHex(Stream stream)
    {
        var result = new MemoryStream();
        var high = -1;
        foreach (var b in Small(stream))
        {
            if (b == '>') break;
            if (char.IsWhiteSpace((char)b) || b == 0) continue;
            if (!char.IsAsciiHexDigit((char)b)) throw new InvalidDataException();
            var digit = b <= '9' ? b - '0' : (b | 0x20) - 'a' + 10;
            if (high < 0)
            {
                high = digit;
                continue;
            }
            result.WriteByte((byte)(high << 4 | digit));
            high = -1;
        }
        if (high >= 0) result.WriteByte((byte)(high << 4));
        return result.ToArray();
    }

    private static byte[] FromAscii85(Stream stream)
    {
        var result = new MemoryStream();
        ulong word = 0;
        var count = 0;
        foreach (var b in Small(stream))
        {
            if (b == '~') break;
            if (char.IsWhiteSpace((char)b) || b == 0) continue;
            if (b == 'z' && count == 0)
            {
                result.Write([0, 0, 0, 0]);
                continue;
            }
            if (b is < (byte)'!' or > (byte)'u') throw new InvalidDataException();
            word = word * 85 + b - '!';
            if (++count < 5) continue;
            if (word > uint.MaxValue) throw new InvalidDataException();
            result.Write([(byte)(word >> 24), (byte)(word >> 16), (byte)(word >> 8), (byte)word]);
            (word, count) = (0, 0);
        }
        if (count == 1) throw new InvalidDataException();
        if (count > 1)
        {
            for (var i = count; i < 5; i++) word = word * 85 + 84;
            for (var i = 0; i < count - 1; i++) result.WriteByte((byte)(word >> (24 - 8 * i)));
        }
        return result.ToArray();
    }

    /// <summary>Textkodierte Daten sind selten und klein; Größeres gilt als nicht lesbar.</summary>
    private static byte[] Small(Stream stream)
    {
        const int Largest = 64 << 20;
        if (stream.Length > Largest) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Vorhersage nach PNG: Jede Zeile beginnt mit ihrem Verfahren. So packen fast alle Programme ihre Querverweise.</summary>
    /// <param name="Row">Byte je Zeile.</param>
    /// <param name="Pixel">Byte je Bildpunkt.</param>
    private sealed record Predictor(int Row, int Pixel)
    {
        /// <summary><c>false</c>, wenn die Angaben nicht lesbar sind oder ein anderes Verfahren meinen.</summary>
        public static bool TryRead(PdfValue? parameters, out Predictor? predictor)
        {
            predictor = null;
            if (parameters is null or PdfWord { Text: "null" }) return true;
            if (parameters is not PdfDictionary values || values.Unclear) return false;
            if (!Whole(values["Predictor"], 1, out var kind) || kind == 1) return kind == 1;
            if (kind is < 10 or > 15 || !Whole(values["Colors"], 1, out var colors) || !Whole(values["BitsPerComponent"], 8, out var bits) || !Whole(values["Columns"], 1, out var columns)) return false;
            if (colors is < 1 or > 32 || bits is not (1 or 2 or 4 or 8 or 16) || columns is < 1 or > 1_000_000) return false;
            predictor = new Predictor((int)((colors * bits * columns + 7) / 8), (int)Math.Max(1, colors * bits / 8));
            return true;
        }

        private static bool Whole(PdfValue? value, long normal, out long result)
        {
            result = value is PdfNumber number ? (long)number.Value : normal;
            return value is null || value is PdfNumber { Value: var given } && given == result;
        }
    }

    private sealed class PredictorStream(Stream source, Predictor predictor) : Stream
    {
        private byte[] _row = new byte[predictor.Row];
        private byte[] _above = new byte[predictor.Row];
        private int _used = predictor.Row;
        private int _filled = predictor.Row;

        public override int Read(Span<byte> buffer)
        {
            if (_used == _filled && !Next()) return 0;
            var take = Math.Min(buffer.Length, _filled - _used);
            _row.AsSpan(_used, take).CopyTo(buffer);
            _used += take;
            return take;
        }

        private bool Next()
        {
            var kind = source.ReadByte();
            if (kind < 0) return false;
            (_row, _above) = (_above, _row);
            _filled = source.ReadAtLeast(_row, _row.Length, false);
            _used = 0;
            _row.AsSpan(_filled).Clear();
            for (var i = 0; i < _filled; i++)
            {
                var left = i < predictor.Pixel ? 0 : _row[i - predictor.Pixel];
                var corner = i < predictor.Pixel ? 0 : _above[i - predictor.Pixel];
                _row[i] += (byte)(kind switch
                {
                    0 => 0,
                    1 => left,
                    2 => _above[i],
                    3 => (left + _above[i]) / 2,
                    4 => Paeth(left, _above[i], corner),
                    _ => throw new InvalidDataException(),
                });
            }
            return _filled > 0;
        }

        private static int Paeth(int left, int above, int corner)
        {
            var estimate = left + above - corner;
            var (toLeft, toAbove, toCorner) = (Math.Abs(estimate - left), Math.Abs(estimate - above), Math.Abs(estimate - corner));
            return toLeft <= toAbove && toLeft <= toCorner ? left : toAbove <= toCorner ? above : corner;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
