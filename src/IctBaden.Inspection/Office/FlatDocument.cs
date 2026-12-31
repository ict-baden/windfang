// SPDX-License-Identifier: MIT
using System.Xml;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Office;

/// <summary>
/// Office-Dokument, das als eine einzige XML-Datei gespeichert ist: Word und Excel 2003, Word als „Flat OPC“, flaches OpenDocument, Visio 2003. Ein Doppelklick öffnet es in Office, samt Makros;
/// Binäres steht darin als Base64 und wird wie ein Teil eines gewöhnlichen Dokuments geprüft.
/// </summary>
internal sealed class FlatDocument : IDisposable
{
    private const string Package = "http://schemas.microsoft.com/office/2006/xmlPackage";
    private const string Word2003 = "http://schemas.microsoft.com/office/word/2003/wordml";
    private const string OpenDocument = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";

    private readonly ExaminedFile _file;
    private readonly OfficeParts _parts;
    private readonly bool _isPackage;
    private readonly bool _known;
    private readonly char[] _characters = new char[8 * 1024];
    private readonly byte[] _decoded = new byte[6 * 1024 + 3];
    private OfficeMarkup _markup;
    private OfficePart _part = new("", "", []);
    private HeldContent? _binary;
    private int _binaryDepth;
    private int _kept;
    private bool _broken;

    private FlatDocument(ExaminedFile file, string root, bool openDocument, bool known)
    {
        _file = file;
        _isPackage = root == Package;
        _known = known;
        _parts = new OfficeParts(file, openDocument, false, () => false);
        _markup = new OfficeMarkup(openDocument);
    }

    /// <summary>Erkennt das Dokument an seinem ersten Element; <c>null</c> für gewöhnliches XML.</summary>
    /// <param name="file">Datei.</param>
    /// <param name="reader">Steht auf dem ersten Element.</param>
    /// <param name="application">Eine Anweisung am Anfang (<c>mso-application</c>) nennt das Programm, das die Datei öffnet.</param>
    public static FlatDocument? For(ExaminedFile file, XmlReader reader, bool application)
    {
        var space = reader.NamespaceURI;
        var known = space is Package or Word2003 or "urn:schemas-microsoft-com:office:spreadsheet" || space == OpenDocument && reader.LocalName == "document";
        // Visio 2003 und was Office sonst noch annimmt: Es gehört Office, aber was darin zählt, ist hier nicht bekannt
        return known || application || space.StartsWith("http://schemas.microsoft.com/visio/", StringComparison.Ordinal) ? new FlatDocument(file, space, space == OpenDocument, known) : null;
    }

    /// <summary>Nimmt den nächsten Knoten auf.</summary>
    public void Visit(XmlReader reader)
    {
        if (_binary is not null)
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == _binaryDepth) EndBinary();
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA) Decode(reader);
            else if (reader.NodeType == XmlNodeType.Element) _broken = true;
            return;
        }
        if (reader.NodeType == XmlNodeType.Element)
        {
            if (_isPackage && reader is { LocalName: "part", NamespaceURI: Package })
            {
                Report();
                _part = new OfficePart((reader.GetAttribute("name", Package) ?? "").TrimStart('/'), (reader.GetAttribute("contentType", Package) ?? "").Trim().ToLowerInvariant(), []);
                _parts.Announced(_part, _file.Path.Length == 0 ? _part.Name : _file.Path + " › " + _part.Name);
            }
            else if (reader.LocalName is "binData" or "binaryData" or "binary-data")
            {
                if (!_isPackage) _part = Binary(reader.GetAttribute("name", reader.NamespaceURI) ?? "");
                if (reader.IsEmptyElement) return;
                _binary = new HeldContent(_file.Examination.Memory);
                (_binaryDepth, _kept, _broken) = (reader.Depth, 0, false);
                return;
            }
        }
        _markup.Visit(reader);
    }

    /// <summary>Alles ist gelesen.</summary>
    public void Finish()
    {
        Report();
        _file.Findings.Add(FindingIds.OfficeFlat, Verdict.Notice, _file.Path);
        if (!_known) _file.Findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, _file.Path);
        if (_parts.Macros) _file.Findings.Add(FindingIds.OfficeMacros, _file.Examination.Active, _file.Path);
    }

    public void Dispose() => _binary?.Dispose();

    private string Path => _part.Name.Length == 0 ? _file.Path : _file.Path.Length == 0 ? _part.Name : _file.Path + " › " + _part.Name;

    private void Report()
    {
        _parts.Report(_markup, Path);
        _markup = new OfficeMarkup(_markup.IsOpenDocument);
    }

    /// <summary>Word 2003 benennt seine Beilagen fest: „editdata.mso“ sind die Makros, „oledata.mso“ die eingebetteten Objekte, alles andere Bilder.</summary>
    private static OfficePart Binary(string name) => new(name.Length == 0 ? "binary-data" : name[(name.LastIndexOfAny(['/', '\\']) + 1)..], name.ToLowerInvariant() switch
    {
        "editdata.mso" => "application/vnd.ms-office.vbaproject",
        "oledata.mso" => "application/vnd.openxmlformats-officedocument.oleobject",
        _ => "",
    }, []);

    /// <summary>Base64 kommt in Stücken; je vier Zeichen ergeben drei Byte.</summary>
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
                _broken = true;
                written = 0;
            }
            _file.Examination.CountExpanded(written);
            _binary!.Append(_decoded.AsSpan(0, written));
            _characters.AsSpan(whole, filled - whole).CopyTo(_characters);
            _kept = filled - whole;
        }
    }

    private void EndBinary()
    {
        using var content = _binary!.Finish();
        _binary = null;
        if (_broken || _kept > 0) _file.Findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, Path);
        if (!_isPackage && _part.Type.EndsWith(".oleobject", StringComparison.Ordinal)) _file.Findings.Add(FindingIds.OfficeOle, _file.Examination.Active, Path);
        _file.Examination.CountEntries(1);
        _file.Examination.CheckEntrySize(content.Length, Path);
        if (!_isPackage) _parts.Announced(_part, Path);
        _parts.Check(_part, content, Path);
        _file.Examination.HandOver(content, Names.NameRules.Extension(_part.FileName));
        if (!_isPackage) _part = new OfficePart("", "", []);
    }
}
