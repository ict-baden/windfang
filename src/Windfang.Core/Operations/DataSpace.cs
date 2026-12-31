// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Operations;

/// <summary>Ob im Datenordner noch Platz zum Arbeiten ist.</summary>
internal sealed class DataSpace(DataFolder folder)
{
    /// <summary>
    /// Darunter gilt der Datenträger als voll: Datenbank und Protokoll brauchen etwas Luft, und kurz vor dem Ende gelingt mal ein Schreiben und mal keines. Uploads hören schon viel früher auf.
    /// </summary>
    private const long Least = 64L << 20;

    /// <summary>Freier Platz; <c>null</c>, wenn das Betriebssystem ihn nicht nennt.</summary>
    internal Func<long?> Free { get; set; } = () => FoundationNotices.FreeBytes(folder.Root);

    /// <summary>Voll. Ist der Platz unbekannt: nein.</summary>
    public bool IsFull => Free() < Least;
}
