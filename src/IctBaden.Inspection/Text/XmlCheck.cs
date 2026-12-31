// SPDX-License-Identifier: MIT
using System.Text;
using System.Xml;
using System.Xml.Resolvers;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Text;

/// <summary>XML ist kaputt oder verboten.</summary>
internal sealed class XmlRejectedException(string id, int line) : Exception
{
    public string Id => id;
    public int Line => line;
}

/// <summary>Welche Angabe zur Dokumentart am Anfang stehen darf. Eigene Regeln der Datei sind nie erlaubt.</summary>
internal enum DocumentTypes
{
    /// <summary>Keine.</summary>
    None,

    /// <summary>Der bei XHTML übliche Verweis. Gelesen wird dafür nur die mitgelieferte Liste der Zeichennamen.</summary>
    Xhtml,

    /// <summary>Ein bloßer Verweis, wie ihn OpenOffice bis Fassung 2 schrieb. Gelesen wird dafür nichts.</summary>
    Reference,
}

/// <summary>Liest XML ohne DTD, ohne fremde Verweise und mit begrenzter Tiefe, ohne einen Baum aufzubauen.</summary>
internal static class XmlCheck
{
    private const int DeepestElement = 512;

    // Ohne diese Tabellen scheitert XML mit encoding="windows-1252", das ältere Werkzeuge gern schreiben
    static XmlCheck() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Geht alles durch und ruft <paramref name="visit"/> für jeden Knoten.</summary>
    /// <param name="content">Text.</param>
    /// <param name="ct">Abbruch.</param>
    /// <param name="visit">Empfänger.</param>
    /// <param name="types">Erlaubte Angabe zur Dokumentart.</param>
    /// <exception cref="XmlRejectedException">DTD, nicht wohlgeformt oder zu tief.</exception>
    public static void Read(Stream content, CancellationToken ct, Action<XmlReader>? visit, DocumentTypes types = DocumentTypes.None)
    {
        using var reader = XmlReader.Create(content, new XmlReaderSettings
        {
            DtdProcessing = types == DocumentTypes.None ? DtdProcessing.Prohibit : DtdProcessing.Parse, XmlResolver = types switch { DocumentTypes.Xhtml => new KnownTypes(), DocumentTypes.Reference => new NoTypes(), _ => null },
            MaxCharactersFromEntities = types == DocumentTypes.Xhtml ? 10_000_000 : 1024, CloseInput = false,
        });
        var elements = false;
        try
        {
            var nodes = 0;
            while (reader.Read())
            {
                if (++nodes % 1024 == 0) ct.ThrowIfCancellationRequested();
                elements |= reader.NodeType == XmlNodeType.Element;
                if (reader.Depth > DeepestElement) throw new XmlRejectedException(FindingIds.XmlDamaged, Line(reader));
                // Eigene Regeln der Datei könnten jedem Element ein Ereignis unterschieben
                if (reader.NodeType == XmlNodeType.DocumentType && !string.IsNullOrWhiteSpace(reader.Value)) throw new XmlRejectedException(FindingIds.XmlDtd, Line(reader));
                visit?.Invoke(reader);
            }
        }
        catch (XmlException ex)
        {
            // Beides ist gesperrt; der Unterschied zählt nur für den Klartext
            throw new XmlRejectedException(!elements && HasDocumentType(content) ? FindingIds.XmlDtd : FindingIds.XmlDamaged, ex.LineNumber);
        }
    }

    /// <summary>Wie <see cref="Read"/>, meldet den Fehler aber selbst; <c>false</c> dann.</summary>
    public static bool Report(FileContent content, string path, FindingList findings, CancellationToken ct, Action<XmlReader>? visit, DocumentTypes types = DocumentTypes.None)
    {
        try
        {
            using var stream = content.OpenStream();
            Read(stream, ct, visit, types);
            return true;
        }
        catch (XmlRejectedException ex)
        {
            if (ex.Id == FindingIds.XmlDtd) findings.Add(ex.Id, Verdict.Blocked, path);
            else findings.Add(ex.Id, Verdict.Blocked, path, ("line", ex.Line));
            return false;
        }
    }

    private static bool HasDocumentType(Stream content)
    {
        content.Position = 0;
        var head = new byte[64 * 1024];
        var read = content.ReadAtLeast(head, head.Length, false);
        // Ohne Nullbytes sieht UTF-16 hier aus wie ASCII
        return Encoding.Latin1.GetString(head, 0, read).Replace("\0", "", StringComparison.Ordinal).Contains("<!DOCTYPE", StringComparison.Ordinal);
    }

    /// <summary>Kennt nur die Dokumentarten von XHTML 1.0, die .NET mitbringt; jede andere bekommt dieselbe. Aus dem Netz oder von der Platte kommt nichts.</summary>
    private sealed class KnownTypes : XmlResolver
    {
        private static readonly Uri Transitional = new("http://www.w3.org/TR/xhtml1/DTD/xhtml1-transitional.dtd");
        private readonly XmlPreloadedResolver _known = new(XmlKnownDtds.Xhtml10);

        public override Uri ResolveUri(Uri? baseUri, string? relativeUri)
        {
            var uri = _known.ResolveUri(baseUri, relativeUri);
            return _known.PreloadedUris.Contains(uri) ? uri : Transitional;
        }

        public override object? GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn) => _known.GetEntity(absoluteUri, role, ofObjectToReturn);
    }

    /// <summary>Jede Dokumentart ist leer.</summary>
    private sealed class NoTypes : XmlResolver
    {
        public override Uri ResolveUri(Uri? baseUri, string? relativeUri) => new("urn:none");

        public override object? GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn) => Stream.Null;
    }

    private static int Line(XmlReader reader) => reader is IXmlLineInfo info ? info.LineNumber : 0;
}
