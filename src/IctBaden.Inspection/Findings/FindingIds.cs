// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection;

/// <summary>
/// Alle Kennungen, die <see cref="Finding.Id"/> haben kann. Sie sind fest und werden nie für etwas anderes wiederverwendet. Der Satz dazu steht unter
/// <c>findings.&lt;kennung&gt;.text</c>, der Rat unter <c>findings.&lt;kennung&gt;.advice</c>.
/// </summary>
public static class FindingIds
{
    /// <summary>Der Dateiname fehlt.</summary>
    public const string NameEmpty = "name.empty";

    /// <summary>Steuerzeichen im Namen.</summary>
    public const string NameControl = "name.control";

    /// <summary>Zeichen, die die Leserichtung umdrehen (z. B. U+202E).</summary>
    public const string NameBidi = "name.bidi";

    /// <summary>Unsichtbare oder ungültige Zeichen im Namen.</summary>
    public const string NameInvisible = "name.invisible";

    /// <summary>Unter Windows verbotene Zeichen. Werte: <c>characters</c>.</summary>
    public const string NameForbidden = "name.forbidden";

    /// <summary>Unter Windows reservierter Gerätename. Werte: <c>name</c>.</summary>
    public const string NameReserved = "name.reserved";

    /// <summary>Punkt oder Leerzeichen am Ende.</summary>
    public const string NameTrailing = "name.trailing";

    /// <summary>Name zu lang. Werte: <c>limit</c>.</summary>
    public const string NameLong = "name.long";

    /// <summary>Dokument-Endung vor einer ausführbaren Endung. Werte: <c>extension</c>.</summary>
    public const string NameDoubleExtension = "name.doubleExtension";

    /// <summary>Viele Leerzeichen vor der Endung.</summary>
    public const string NameSpaces = "name.spaces";

    /// <summary>Lateinische, kyrillische oder griechische Buchstaben in einem Wort gemischt.</summary>
    public const string NameMixedScripts = "name.mixedScripts";

    /// <summary>Zeichen, die nur wie gewöhnliche Buchstaben oder Satzzeichen aussehen.</summary>
    public const string NameFullwidth = "name.fullwidth";

    /// <summary>Leere Datei.</summary>
    public const string TypeEmpty = "type.empty";

    /// <summary>Kein bekannter Aufbau, unbekannte Endung. Werte: <c>extension</c>.</summary>
    public const string TypeUnknown = "type.unknown";

    /// <summary>Inhalt ist ein anderer Typ als die Endung sagt. Werte: <c>expected</c>, <c>actual</c>.</summary>
    public const string TypeMismatch = "type.mismatch";

    /// <summary>Inhalt hat nicht den Aufbau, den die Endung verspricht. Werte: <c>expected</c>.</summary>
    public const string TypeNotAsNamed = "type.notAsNamed";

    /// <summary>Typ erkannt, Endung dafür ungewöhnlich. Werte: <c>extension</c>, <c>actual</c>.</summary>
    public const string TypeExtension = "type.extension";

    /// <summary>Erkannt, aber der Inhalt wird nicht untersucht. Werte: <c>actual</c>.</summary>
    public const string TypeUnsupported = "type.unsupported";

    /// <summary>Auf dieser Strecke nicht erlaubt. Werte: <c>actual</c>.</summary>
    public const string TypeNotAllowed = "type.notAllowed";

    /// <summary>Daten hinter dem Ende. Werte: <c>bytes</c>.</summary>
    public const string TypeTrailing = "type.trailing";

    /// <summary>Eigener Dateityp, Inhalt nicht beurteilt. Werte: <c>name</c>.</summary>
    public const string TypeCustom = "type.custom";

    /// <summary>Eigener Typ, falscher Anfang. Werte: <c>name</c>.</summary>
    public const string TypeCustomMagic = "type.customMagic";

    /// <summary>Eigener Typ, Größe außerhalb der Grenzen. Werte: <c>name</c>, <c>bytes</c>.</summary>
    public const string TypeCustomSize = "type.customSize";

    /// <summary>Eigener Typ, falscher Behälter. Werte: <c>name</c>, <c>expected</c>.</summary>
    public const string TypeCustomContainer = "type.customContainer";

    /// <summary>Bestandteil eines eigenen Typs, nicht beurteilt. Werte: <c>name</c>.</summary>
    public const string TypeOpaque = "type.opaque";

    /// <summary>Ausführbares Programm oder Installationspaket. Werte: <c>actual</c>.</summary>
    public const string ProgramExecutable = "program.executable";

    /// <summary>Skript oder Verknüpfung nach Endung. Werte: <c>extension</c>.</summary>
    public const string ProgramScript = "program.script";

    /// <summary>Beginnt wie ein Skript.</summary>
    public const string ProgramScriptStart = "program.scriptStart";

    /// <summary>Daten hinter dem Programm. Werte: <c>bytes</c>.</summary>
    public const string ProgramOverlay = "program.overlay";

    /// <summary>Im Programm steckt ein ZIP, in das niemand hineingesehen hat.</summary>
    public const string ProgramArchive = "program.archive";

    /// <summary>Daten vor dem Archiv.</summary>
    public const string ArchivePrefix = "archive.prefix";

    /// <summary>Daten hinter dem Archiv oder ein zweites Archiv.</summary>
    public const string ArchiveAppended = "archive.appended";

    /// <summary>Aufbau des Archivs beschädigt.</summary>
    public const string ArchiveDamaged = "archive.damaged";

    /// <summary>Versteckte Daten zwischen Einträgen.</summary>
    public const string ArchiveGap = "archive.gap";

    /// <summary>Einträge überlappen.</summary>
    public const string ArchiveOverlap = "archive.overlap";

    /// <summary>Zwei Stellen beschreiben denselben Eintrag verschieden.</summary>
    public const string ArchiveMismatch = "archive.mismatch";

    /// <summary>Pfad führt aus dem Zielordner oder ist mehrdeutig.</summary>
    public const string ArchivePath = "archive.path";

    /// <summary>Der Pfad eines Eintrags ist länger oder tiefer, als es irgendein Programm braucht.</summary>
    public const string ArchivePathLong = "archive.pathLong";

    /// <summary>Derselbe Name mehrfach.</summary>
    public const string ArchiveDuplicate = "archive.duplicate";

    /// <summary>Verknüpfung im Archiv.</summary>
    public const string ArchiveLink = "archive.link";

    /// <summary>Gerätedatei oder andere besondere Einträge.</summary>
    public const string ArchiveSpecial = "archive.special";

    /// <summary>Angekündigte Länge stimmt nicht.</summary>
    public const string ArchiveSize = "archive.size";

    /// <summary>Prüfsumme stimmt nicht.</summary>
    public const string ArchiveCrc = "archive.crc";

    /// <summary>Name nicht lesbar.</summary>
    public const string ArchiveNameInvalid = "archive.nameInvalid";

    /// <summary>TAR ohne Endmarke.</summary>
    public const string ArchiveNoEnd = "archive.noEnd";

    /// <summary>Verschlüsselt.</summary>
    public const string ArchiveEncrypted = "archive.encrypted";

    /// <summary>Unbekanntes Packverfahren. Werte: <c>method</c>.</summary>
    public const string ArchiveMethod = "archive.method";

    /// <summary>Teil eines mehrteiligen Archivs.</summary>
    public const string ArchiveMultipart = "archive.multipart";

    /// <summary>Lässt sich nicht entpacken.</summary>
    public const string ArchiveUnreadable = "archive.unreadable";

    /// <summary>Zu tief verschachtelt. Werte: <c>limit</c>.</summary>
    public const string LimitDepth = "limit.depth";

    /// <summary>Zu viele Einträge. Werte: <c>limit</c>.</summary>
    public const string LimitEntries = "limit.entries";

    /// <summary>Entpackt zu groß. Werte: <c>limit</c> (in MB).</summary>
    public const string LimitSize = "limit.size";

    /// <summary>Zu stark gepackt. Werte: <c>limit</c>.</summary>
    public const string LimitRatio = "limit.ratio";

    /// <summary>Ein Eintrag ist entpackt größer als das, was die Virenscanner ganz prüfen. Werte: <c>limit</c> (in MB zu 1024 × 1024 Byte, wie beim Scanner eingestellt).</summary>
    public const string LimitEntrySize = "limit.entrySize";

    /// <summary>VBA-Makros.</summary>
    public const string OfficeMacros = "office.macros";

    /// <summary>Makros in einem Dokument, das keine haben darf.</summary>
    public const string OfficeMacrosHidden = "office.macrosHidden";

    /// <summary>Excel-4-Makros.</summary>
    public const string OfficeExcel4 = "office.excel4";

    /// <summary>ActiveX-Steuerelement.</summary>
    public const string OfficeActiveX = "office.activeX";

    /// <summary>Eingebettetes OLE-Objekt.</summary>
    public const string OfficeOle = "office.ole";

    /// <summary>Eingebettetes Dokument, mitgeprüft.</summary>
    public const string OfficeEmbedded = "office.embedded";

    /// <summary>Lädt beim Öffnen fremde Inhalte. Werte: <c>target</c>.</summary>
    public const string OfficeExternal = "office.external";

    /// <summary>Verknüpfung auf eine andere Datei. Werte: <c>target</c>.</summary>
    public const string OfficeLink = "office.link";

    /// <summary>DDE-Befehl.</summary>
    public const string OfficeDde = "office.dde";

    /// <summary>Tabellenblatt, das sich nicht einblenden lässt.</summary>
    public const string OfficeHiddenSheet = "office.hiddenSheet";

    /// <summary>Mit Kennwort geschützt.</summary>
    public const string OfficeEncrypted = "office.encrypted";

    /// <summary>Altes PowerPoint, Makros nicht erkennbar.</summary>
    public const string OfficePptMacros = "office.pptMacros";

    /// <summary>Aufbau des Dokuments beschädigt.</summary>
    public const string OfficeDamaged = "office.damaged";

    /// <summary>Ein Teil des Dokuments, dessen Bedeutung nicht feststeht.</summary>
    public const string OfficeUnknownPart = "office.unknownPart";

    /// <summary>Office-Dokument, das als XML gespeichert ist.</summary>
    public const string OfficeFlat = "office.flat";

    /// <summary>Aktive Inhalte. Werte: <c>kinds</c>.</summary>
    public const string PdfActive = "pdf.active";

    /// <summary>Eingebettete Datei, mitgeprüft.</summary>
    public const string PdfEmbedded = "pdf.embedded";

    /// <summary>Verschlüsselt.</summary>
    public const string PdfEncrypted = "pdf.encrypted";

    /// <summary>Teile nicht lesbar, Suche unvollständig.</summary>
    public const string PdfIncomplete = "pdf.incomplete";

    /// <summary>Objekt innerhalb von Binärdaten versteckt.</summary>
    public const string PdfHiddenObject = "pdf.hiddenObject";

    /// <summary>XML mit DTD.</summary>
    public const string XmlDtd = "xml.dtd";

    /// <summary>XML nicht wohlgeformt. Werte: <c>line</c>.</summary>
    public const string XmlDamaged = "xml.damaged";

    /// <summary>XML verweist auf ein Stylesheet.</summary>
    public const string XmlStylesheet = "xml.stylesheet";

    /// <summary>Skript in HTML oder SVG.</summary>
    public const string MarkupActive = "markup.active";

    /// <summary>Browser können die Seite verschieden lesen.</summary>
    public const string MarkupUnclear = "markup.unclear";

    /// <summary>JSON nicht wohlgeformt.</summary>
    public const string JsonDamaged = "json.damaged";

    /// <summary>Weder UTF-8 noch UTF-16.</summary>
    public const string TextEncoding = "text.encoding";

    /// <summary>Steuerzeichen im Text.</summary>
    public const string TextControl = "text.control";

    /// <summary>Zeichen, die die Leserichtung umdrehen, im Text.</summary>
    public const string TextBidi = "text.bidi";

    /// <summary>Zeile mit anderer Spaltenzahl. Werte: <c>row</c>, <c>expected</c>, <c>actual</c>.</summary>
    public const string CsvColumns = "csv.columns";

    /// <summary>Anführungszeichen ohne Ende. Werte: <c>row</c>.</summary>
    public const string CsvQuote = "csv.quote";

    /// <summary>Zellen beginnen wie eine Formel. Werte: <c>row</c>, <c>count</c>.</summary>
    public const string CsvFormula = "csv.formula";

    /// <summary>Zelle ruft ein Programm auf (DDE). Werte: <c>row</c>.</summary>
    public const string CsvCommand = "csv.command";

    /// <summary>Prüfsumme einer HEX- oder S-Record-Zeile falsch. Werte: <c>line</c>.</summary>
    public const string FirmwareChecksum = "firmware.checksum";

    /// <summary>Nicht signiert.</summary>
    public const string SignatureNone = "signature.none";

    /// <summary>Nach dem Signieren verändert.</summary>
    public const string SignatureChanged = "signature.changed";

    /// <summary>Gültig signiert, Herausgeber bekannt. Werte: <c>publisher</c>.</summary>
    public const string SignatureValid = "signature.valid";

    /// <summary>Gültig signiert, Kette unbekannt. Werte: <c>publisher</c>.</summary>
    public const string SignatureUntrusted = "signature.untrusted";

    /// <summary>Signatur nicht prüfbar.</summary>
    public const string SignatureUnchecked = "signature.unchecked";

    /// <summary>Zusätzliche Daten im Signaturbereich.</summary>
    public const string SignatureExtraData = "signature.extraData";

    /// <summary>Zeit abgelaufen. Werte: <c>limit</c> (in Minuten).</summary>
    public const string InspectionTimeout = "inspection.timeout";

    /// <summary>Speichergrenze erreicht.</summary>
    public const string InspectionMemory = "inspection.memory";

    /// <summary>Für die entpackten Daten war kein Platz auf dem Datenträger.</summary>
    public const string InspectionSpace = "inspection.space";

    /// <summary>Entpackt braucht der Inhalt mehr Platz, als eine einzelne Prüfung auf diesem Server je bekommt.</summary>
    public const string InspectionTooLarge = "inspection.tooLarge";

    /// <summary>Hilfsprozess abgestürzt.</summary>
    public const string InspectionCrashed = "inspection.crashed";

    /// <summary>Unerwarteter Fehler beim Zerlegen.</summary>
    public const string InspectionFailed = "inspection.failed";

    /// <summary>Datei ließ sich nicht vollständig lesen.</summary>
    public const string InspectionReadFailed = "inspection.readFailed";

    /// <summary>Weitere gleichartige Befunde. Werte: <c>kind</c>, <c>count</c>.</summary>
    public const string InspectionMore = "inspection.more";

    /// <summary>Jede Kennung mit den Namen ihrer Werte (<see cref="Finding.Values"/>).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> All { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        [NameEmpty] = [],
        [NameControl] = [],
        [NameBidi] = [],
        [NameInvisible] = [],
        [NameForbidden] = ["characters"],
        [NameReserved] = ["name"],
        [NameTrailing] = [],
        [NameLong] = ["limit"],
        [NameDoubleExtension] = ["extension"],
        [NameSpaces] = [],
        [NameMixedScripts] = [],
        [NameFullwidth] = [],
        [TypeEmpty] = [],
        [TypeUnknown] = ["extension"],
        [TypeMismatch] = ["expected", "actual"],
        [TypeNotAsNamed] = ["expected"],
        [TypeExtension] = ["extension", "actual"],
        [TypeUnsupported] = ["actual"],
        [TypeNotAllowed] = ["actual"],
        [TypeTrailing] = ["bytes"],
        [TypeCustom] = ["name"],
        [TypeCustomMagic] = ["name"],
        [TypeCustomSize] = ["name", "bytes"],
        [TypeCustomContainer] = ["name", "expected"],
        [TypeOpaque] = ["name"],
        [ProgramExecutable] = ["actual"],
        [ProgramScript] = ["extension"],
        [ProgramScriptStart] = [],
        [ProgramOverlay] = ["bytes"],
        [ProgramArchive] = [],
        [ArchivePrefix] = [],
        [ArchiveAppended] = [],
        [ArchiveDamaged] = [],
        [ArchiveGap] = [],
        [ArchiveOverlap] = [],
        [ArchiveMismatch] = [],
        [ArchivePath] = [],
        [ArchivePathLong] = ["limit"],
        [ArchiveDuplicate] = [],
        [ArchiveLink] = [],
        [ArchiveSpecial] = [],
        [ArchiveSize] = [],
        [ArchiveCrc] = [],
        [ArchiveNameInvalid] = [],
        [ArchiveNoEnd] = [],
        [ArchiveEncrypted] = [],
        [ArchiveMethod] = ["method"],
        [ArchiveMultipart] = [],
        [ArchiveUnreadable] = [],
        [LimitDepth] = ["limit"],
        [LimitEntries] = ["limit"],
        [LimitSize] = ["limit"],
        [LimitRatio] = ["limit"],
        [LimitEntrySize] = ["limit"],
        [OfficeMacros] = [],
        [OfficeMacrosHidden] = [],
        [OfficeExcel4] = [],
        [OfficeActiveX] = [],
        [OfficeOle] = [],
        [OfficeEmbedded] = [],
        [OfficeExternal] = ["target"],
        [OfficeLink] = ["target"],
        [OfficeDde] = [],
        [OfficeHiddenSheet] = [],
        [OfficeEncrypted] = [],
        [OfficePptMacros] = [],
        [OfficeDamaged] = [],
        [OfficeUnknownPart] = [],
        [OfficeFlat] = [],
        [PdfActive] = ["kinds"],
        [PdfEmbedded] = [],
        [PdfEncrypted] = [],
        [PdfIncomplete] = [],
        [PdfHiddenObject] = [],
        [XmlDtd] = [],
        [XmlDamaged] = ["line"],
        [XmlStylesheet] = [],
        [MarkupActive] = [],
        [MarkupUnclear] = [],
        [JsonDamaged] = [],
        [TextEncoding] = [],
        [TextControl] = [],
        [TextBidi] = [],
        [CsvColumns] = ["row", "expected", "actual"],
        [CsvQuote] = ["row"],
        [CsvFormula] = ["row", "count"],
        [CsvCommand] = ["row"],
        [FirmwareChecksum] = ["line"],
        [SignatureNone] = [],
        [SignatureChanged] = [],
        [SignatureValid] = ["publisher"],
        [SignatureUntrusted] = ["publisher"],
        [SignatureUnchecked] = [],
        [SignatureExtraData] = [],
        [InspectionTimeout] = ["limit"],
        [InspectionMemory] = [],
        [InspectionSpace] = [],
        [InspectionTooLarge] = [],
        [InspectionCrashed] = [],
        [InspectionFailed] = [],
        [InspectionReadFailed] = [],
        [InspectionMore] = ["kind", "count"],
    };
}
