// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;

namespace IctBaden.Inspection.Tests;

/// <summary>Kleine Beispieldateien. Nichts davon ist Schadsoftware; das Programm hat keinen ausführbaren Inhalt.</summary>
internal static class Samples
{
    /// <summary>Ein Punkt, durchsichtig.</summary>
    public static readonly byte[] Gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

    public static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    /// <summary>Mit Python erzeugt: a.csv, 204 Byte, gepackt mit BZip2.</summary>
    public static readonly byte[] ZipWithBZip2 = Convert.FromBase64String(
        "UEsDBC4AAAAMAAAAIVy0OaI2MwAAAMwAAAAFAAAAYS5jc3ZCWmg5MUFZJlNZoiHrPwAAZUkAABAwCDAAIAAwwAKVGR7EXUWotRezPi7kinChIURD1n5QSwECLgMuAAAADAAAACFctDmiNjMAAADMAAAABQAAAAAAAAAA" +
        "AAAAgAEAAAAAYS5jc3ZQSwUGAAAAAAEAAQAzAAAAVgAAAAAA");

    /// <summary>Mit 7-Zip erzeugt: a.txt, ordner/b.csv.</summary>
    public static readonly byte[] SevenZip = Convert.FromBase64String(
        "N3q8ryccAATh8rl4KwIAAAAAAAAhAAAAAAAAAB4sG5XgFc8Bvl0ALRlJJut3OF6VShqJ2oJZm9nDKaWp0xQ8eRKwTNQLMn8DVjjJSlG4m6VmTtYFYHtpgHuqdpPdvsAw4XCEkX8qLvryzA2xaMvv8gllSaTXHhE11BNKUuM90S" +
        "ylpjlj9WwScMaq+co48w0Z3RZFbW/QY9MfTgem4r2oiLwwtc6le1rrUwSW4GWPs0LJNSCj1XqFKfJsJBK8puLPR9jE1fdeyCNbz019Qw8Od8kucnnlhjKkoDQ/iD8hQA6IGsSTJctmxm1oxflhYa70dyyyOaDbYserdH2teceJ" +
        "r7DJe8kfc1nRnV4iH/RbDAovk5PU032J8ewvHDMtUDzro+RxxMNlt72T2yTs3Ol+XMEvYs7fExRLwLzjrDWioNoHznXmRiD3WeuPjzehXXkWx4AhBN1BppYw/C97RmF3Cor2UL1F9XZlQ0k1zWEiVaU/FxN7kVc5mILxV9rs0C" +
        "CIboFkfR1rN9XsmfOHh0LRPqQq6HQF9nEVliJT7LBYvZilFE1qcrLtb8uuVOU1J8Rhr6uDpIY5PBAqMgrBD8Mnaj5iF+BpSKmwHJCtSpbgJou2HEl5Vh069f6ZeRHPlFpCQ5HdEAAAAACBMweuD9U8NQqXJNP+s3AWsVHulUaf" +
        "d8mbrumAfZYlVx4BPKOoYD4d5vPU/06ETFxFunyLANH52hCRH8jjkmGf9TtXSUarIXpc/1gpcWI68Fz3iUCpKLk+FI13FKC/uyI3JIAXBoHGAQllAAcLAQABIwMBAQVdABAAAAx2CgFyA7LjAAA=");

    /// <summary>h.txt und eine leere Datei.</summary>
    public static readonly byte[] SevenZipWithEmpty = Convert.FromBase64String("N3q8ryccAATtGqTeVwAAAAAAAAAgAAAAAAAAAE33yl0BAAVIYWxsbwoAAACBMweuD85vVl76Dfokg9wXd2LyF4XOOhBJVqdU9VhBUb5WOue1562lE2SqkNVr6WaqY2ueuKa5TgQj3SH1bggMB9bkIPQ5eW4o9AAXBgoBCU0ABwsBAAEjAwEBBV0AEAAADF4KAVI6Kp4AAA==");

    /// <summary>a.txt mit Kennwort.</summary>
    public static readonly byte[] SevenZipEncrypted = Convert.FromBase64String(
        "N3q8ryccAAQmi6GuAAEAAAAAAABWAAAAAAAAAFGWD62cJWwl8mgsJDMI9RS5cEOdpzl7YfUTIV0Fslk1Nc07reEAm7b8ehtjZSKS5HLYE5hYy0+tR8SPEMyzhhUipTjkr0sDT9VF7T/AJt4DQ6vldXAO62tZGMYMsIeYr9wgDs" +
        "f2N5AENeFA16UkbqtdO9uv5N4qB3oTcAVe+OwjOIa0GlG56PqfKnFEdH5iwg7FtzCz/Ua+zQCjarDJkgKkeSamBBV1xVPLA1JMzn+4kVdJmaFwpuYVpbDEifv4e4DAxF2qw1S0MtU8uP0jKbgHXKyCVOYvJNT12bGUR/jOjTOt" +
        "x0zCkh2Dx4v2a5iBr/np+pYUN/pLJamz8yAnSWIS5eXpAQQGAAEJgQAABwsBAAIkBvEHARJTD3V7Lr1bWT+5VDodDU0DFIohIQEAAQAMgPOPNAAICgFCe/5dAAAFARENAGEALgB0AHgAdAAAABUGAQAggKSBAAA=");

    /// <summary>Auch die Namen verschlüsselt.</summary>
    public static readonly byte[] SevenZipEncryptedNames = Convert.FromBase64String(
        "N3q8ryccAAQwiYm+YAEAAAAAAAAvAAAAAAAAACcL1y5KAWWX3Uc0UpxBbLlyOTQLVNGWe8WI3INdMu6pHNZk9ao2lY0Y2OLP7JpftMSwncLArcurj1ECIOyphqNArxdGM0DvL2y1It1amx3J9ocSg26SpYVCyVcRYrlYmYRp16" +
        "5mlsjsm4FS4RKCmswYnFyb9WhtkKgU7uaMFMTfi1ZF3rM6LcpbVShIAxdVV/6kO37Gu3w31ZTM6mt6ZjOYUaf8wy3Sas1sIievw3bp5YAM64SlkGjV882e1jG6uQ8hx96lrd9tt+H6fmputF/9un6BV/s04/fWlrzZMwNj3TFu" +
        "rBynTVz2Gg7C/C71p2oHHHYiNNfJr5bzzxI1VPppdmNgDWMliWPlU5D5Yp9O+L0tPCyQxf02j+RCTwZ0azLTq0PP5zLNtuLVfxxRormaO85Dw1no+U813UGsTiQpe0AML/DxuPeo/Vm09YOseYXZkk4nkI0YEaettK2FHXGvQL" +
        "6XFwaBAAEJYAAHCwEAASQG8QcBElMPteyXBXUhuC9bhKD5wnG4nAxWCgGi6gy4AAA=");

    /// <summary>a.txt und eine Verknüpfung darauf.</summary>
    public static readonly byte[] SevenZipLink = Convert.FromBase64String(
        "N3q8ryccAARqKkGtUAEAAAAAAAAhAAAAAAAAAOa8Ck/gDzgA8V0ALRlJJut3OF6VShqJ2oJZm9nDKaWp0xQ8eRKwTNQLMn8DVjjJSlG4m6VmTtYFYHtpgHuqdpPdvsAw4XCEkX8qLvryzA2xaMvv8gllSaTXHhE11BNKUuM90S" +
        "ylpjlj9WwScMaq+co48w0Z3RZFbW/QY9MfTgem4r2oiLwwtc6le1rrUwSW4GWPs0LJNSCj1XqFKfJsJBK8puLPR9jE1fdeyCNbz019Qw8Od8kucnnlhjKkoDQ/iD8hQA6IGsSTJctmxm1oxflhYa70dyyyOaDbYserdH2teceJ" +
        "r7DJe8kfc1nRnV4iH/RbL1/JN8orJ0d8AAAAAIEzB64P1TJV3OclR1cF0xyjWCKTrjT3DEIZ9U2X9N3/3cR2oSnj73w4TBbqIsld/RTnRTpoXFyHaVXJBfhGCNIaPyJtSIbqP3dHI9UdicSMO1s1yAAXBoD5AQlXAAcLAQABIw" +
        "MBAQVdABAAAAxWCgFVMqDvAAA=");

    /// <summary>Windows-Programm mit einem Abschnitt voller Nullen; es kann nichts.</summary>
    public static readonly byte[] Program = CreateProgram();

    private static byte[] CreateProgram()
    {
        var file = new byte[1024];
        "MZ"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x3C), 0x80);
        "PE\0\0"u8.CopyTo(file.AsSpan(0x80));
        var coff = file.AsSpan(0x84);
        BinaryPrimitives.WriteUInt16LittleEndian(coff, 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(coff[2..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(coff[16..], 240);
        BinaryPrimitives.WriteUInt16LittleEndian(coff[18..], 0x22);
        var optional = file.AsSpan(0x98);
        BinaryPrimitives.WriteUInt16LittleEndian(optional, 0x20B);
        BinaryPrimitives.WriteUInt32LittleEndian(optional[108..], 16);
        var section = file.AsSpan(0x98 + 240);
        ".text"u8.CopyTo(section);
        BinaryPrimitives.WriteUInt32LittleEndian(section[8..], 512);
        BinaryPrimitives.WriteUInt32LittleEndian(section[12..], 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(section[16..], 512);
        BinaryPrimitives.WriteUInt32LittleEndian(section[20..], 512);
        return file;
    }

    /// <summary>Dokument im ZIP: Inhaltstypen mit dem Haupttyp, dazu beliebige Teile.</summary>
    public static byte[] Office(string mainType, params (string Name, string Text)[] parts) => Office(mainType, "", [.. parts.Select(p => (p.Name, Encoding.UTF8.GetBytes(p.Text)))]);

    public static byte[] Office(string mainType, string moreTypes, (string Name, byte[] Data)[] parts) => Zip.Of(
    [
        ("[Content_Types].xml", Encoding.UTF8.GetBytes($"""<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="bin" ContentType="application/vnd.openxmlformats-officedocument.oleObject"/><Default Extension="png" ContentType="image/png"/><Override PartName="/word/document.xml" ContentType="{mainType}"/>{moreTypes}</Types>""")),
        ("_rels/.rels", Encoding.UTF8.GetBytes(Relations(("officeDocument", "word/document.xml", false)))),
        .. parts,
    ]);

    public const string Word = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
    public const string WordMacro = "application/vnd.ms-word.document.macroEnabled.main+xml";
    public const string Excel = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";
    public const string ExcelMacro = "application/vnd.ms-excel.sheet.macroEnabled.main+xml";

    public static string Relations(params (string Type, string Target, bool External)[] items) =>
        """<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">"""
        + string.Concat(items.Select((r, i) => $"""<Relationship Id="r{i}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/{r.Type}" Target="{r.Target}"{(r.External ? " TargetMode=\"External\"" : "")}/>""")) + "</Relationships>";
}
