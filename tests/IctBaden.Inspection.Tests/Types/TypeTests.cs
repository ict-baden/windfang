// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection.Tests.Types;

public sealed class TypeTests
{
    [Fact]
    public async Task ExtensionAndContentMustAgree()
    {
        var report = await Inspect.File("rezept.csv", Samples.Program, new InspectionPolicy { AllowExecutables = true });
        report.Has(FindingIds.TypeMismatch, Verdict.Blocked);
        Assert.Equal("findings.type.csv", report.Findings.Single(f => f.Id == FindingIds.TypeMismatch).Values["expected"]);
        Assert.Equal("pe", report.TypeId);
        (await Inspect.File("a.pdf", Samples.Png)).Has(FindingIds.TypeMismatch, Verdict.Blocked);
        (await Inspect.File("a.png", "Text")).Has(FindingIds.TypeMismatch, Verdict.Blocked);
        (await Inspect.File("a.png", [1, 0, 2, 0, 3])).Has(FindingIds.TypeNotAsNamed, Verdict.Blocked);
        (await Inspect.File("a.png", Samples.Png)).IsClean("png");
        (await Inspect.File("a.gif", Samples.Gif)).IsClean("gif");
        (await Inspect.File("a.png", [.. Samples.Png, .. "Anhang"u8])).Has(FindingIds.TypeTrailing, Verdict.Notice);
        (await Inspect.File("a.png", Samples.Png[..^3])).Has(FindingIds.TypeNotAsNamed, Verdict.Blocked);
    }

    [Fact]
    public async Task UnknownIsNeverFine()
    {
        var firmware = await Inspect.File("steuerung.bin", RandomNumberGenerator.GetBytes(3000).Prepend((byte)0).ToArray());
        firmware.Has(FindingIds.TypeUnknown, Verdict.Unchecked);
        Assert.Null(firmware.TypeId);
        Assert.True(firmware.Complete);
        (await Inspect.File("notiz", "nur Text")).Has(FindingIds.TypeExtension, Verdict.Notice);
        (await Inspect.File("a.txt", "")).Has(FindingIds.TypeEmpty, Verdict.Notice);
    }

    [Theory]
    [InlineData("a.ps1", "Get-Date", FindingIds.ProgramScript), InlineData("a.lnk", "x", FindingIds.ProgramScript), InlineData("a.bat", "", FindingIds.ProgramScript), InlineData("a.exe", "kein Programm", FindingIds.ProgramExecutable)]
    [InlineData("a.txt", "#!/bin/sh\necho", FindingIds.ProgramScriptStart), InlineData("a.csv", "@echo off\n", FindingIds.ProgramScriptStart), InlineData("a.dat", "\uFEFF  <?php ", FindingIds.ProgramScriptStart)]
    public async Task ScriptsAndPrograms(string name, string content, string id)
    {
        (await Inspect.File(name, content)).Has(id, Verdict.Blocked);
        (await Inspect.File(name, content, new InspectionPolicy { AllowExecutables = true })).Has(id, Verdict.Notice);
    }

    [Fact]
    public async Task OnlyAllowedTypesPass()
    {
        var policy = new InspectionPolicy { AllowedTypes = ["csv", "zip"] };
        (await Inspect.File("a.csv", "a;b\n", policy)).IsClean("csv");
        (await Inspect.File("a.txt", "Text", policy)).Has(FindingIds.TypeNotAllowed, Verdict.Blocked);
        (await Inspect.File("a.zip", Zip.Of("a.csv", "a;b\n"), policy)).IsClean("zip");
        (await Inspect.File("a.zip", Zip.Of("a.txt", "Text"), policy)).Has(FindingIds.TypeNotAllowed, Verdict.Blocked, "a.txt");
        (await Inspect.File("a.bin", [0, 1, 2], policy)).Has(FindingIds.TypeNotAllowed, Verdict.Blocked);
    }

    [Fact]
    public async Task CustomTypes()
    {
        var project = new CustomFileType("custom.projekt", "Projekt", ["prj"], "50 4B", "zip", null, null);
        var firmware = new CustomFileType("custom.firmware", "Firmware", ["bin"], "CAFE01", null, 10, 100);
        var policy = new InspectionPolicy { CustomTypes = [project, firmware], AllowedTypes = ["custom.projekt", "custom.firmware"] };
        byte[] good = [0xCA, 0xFE, 0x01, .. new byte[20]];
        var report = await Inspect.File("a.bin", good, policy);
        report.Has(FindingIds.TypeCustom, Verdict.Notice);
        Assert.Equal(("custom.firmware", Verdict.Notice), (report.TypeId, report.Verdict));
        (await Inspect.File("a.bin", [0xCA, 0xFE, 0x02, .. new byte[20]], policy)).Has(FindingIds.TypeCustomMagic, Verdict.Blocked);
        (await Inspect.File("a.bin", [.. good, .. new byte[100]], policy)).Has(FindingIds.TypeCustomSize, Verdict.Blocked);
        (await Inspect.File("a.bin", Samples.Program, policy)).Has(FindingIds.ProgramExecutable, Verdict.Blocked);

        var inside = await Inspect.File("a.prj", Zip.Of(("daten.xml", [0, 1, 2, 3]), ("index.dat", [0, 5, 5])), policy);
        inside.Has(FindingIds.TypeOpaque, Verdict.Notice, "daten.xml");
        Assert.Equal(("custom.projekt", Verdict.Notice), (inside.TypeId, inside.Verdict));
        // Die Regeln für den Behälter gelten weiter, und Programme bleiben gesperrt
        (await Inspect.File("a.prj", [.. Zip.Of("a.xml", "x"), 0], policy)).Has(FindingIds.ArchiveAppended, Verdict.Blocked);
        (await Inspect.File("a.prj", Zip.Of(("plugin.dat", Samples.Program)), policy)).Has(FindingIds.ProgramExecutable, Verdict.Blocked, "plugin.dat");
        var typo = new InspectionPolicy { CustomTypes = [firmware with { Magic = "kein Hex" }] };
        (await Inspect.File("a.bin", good, typo)).Has(FindingIds.TypeCustomMagic, Verdict.Blocked);
    }

    [Fact]
    public void TheListIsConsistent()
    {
        Assert.True(FileTypes.All.Count >= 40);
        Assert.Equal(FileTypes.All.Count, FileTypes.All.Select(t => t.Id).Distinct().Count());
        Assert.All(FileTypes.All.SelectMany(t => t.Extensions), e => Assert.Equal(e.ToLowerInvariant().Trim('.'), e));
    }
}
