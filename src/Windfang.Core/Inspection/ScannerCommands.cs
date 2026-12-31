// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Scanners;
using Engine = IctBaden.Inspection.Scanners;

namespace Windfang.Core.Inspection;

/// <summary>Programme als Scanner aus <c>windfang.json</c> prüfen, bevor der Server startet.</summary>
internal static class ScannerCommands
{
    /// <summary>Was an einem Eintrag falsch ist, auf Deutsch für die Konsole; <c>null</c>, wenn nichts.</summary>
    public static string? Problem(WindfangOptions options, string name)
    {
        if (name.Length is 0 or > 40 || !name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')) return "Der Name braucht Kleinbuchstaben, Ziffern oder Striche, höchstens 40.";
        var factory = new ScannerFactory(new ScannerEnvironment { WorkFolder = Path.GetFullPath(options.DataFolder), Commands = options.ScannerCommands });
        var problem = factory.Validate(new ScannerSettings { Id = "probe", Kind = Engine.ScannerKind.Command, Address = name }).FirstOrDefault();
        return problem?.Id switch
        {
            null => null,
            "settings.command-program" => "program braucht den vollständigen Pfad eines Programms; .cmd und .bat gehen nicht.",
            "settings.command-file" => "In arguments fehlt {file}, der Platz für die Datei.",
            "settings.command-exit-codes" => "cleanExitCodes und infectedExitCodes brauchen je mindestens einen Wert, und keiner darf in beiden stehen.",
            "settings.command-signatures" => "signaturePath braucht den vollständigen Pfad.",
            "settings.command-pattern" => "threatPattern ist kein regulärer Ausdruck, den der Server benutzen kann (keine Rückverweise, keine Vorausschau).",
            _ => $"{problem.Field}: {problem.Id}",
        };
    }
}
