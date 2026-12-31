// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Vault;

namespace Windfang.Core.Inspection;

/// <summary>
/// Teilt den laufenden Prüfungen Platz für entpackte Daten zu, bevor sie schreiben. Sonst füllte ein kleines Archiv mit riesigem Inhalt den Datenträger, und die Datenbank stünde still. Es zählt,
/// was auf demselben Laufwerk liegt: andere Prüfungen, angekündigte Uploads, wenn auch der Tresor dort ist, und die Reserve, die immer frei bleibt.
/// </summary>
internal sealed class InspectionSpace(IVault vault, VaultLimits limits, PromisedSpace promised, InspectionVolume volume)
{
    /// <summary>Auf einem eigenen Laufwerk bleibt nur so viel frei, dass das Dateisystem noch arbeitet.</summary>
    private const long SmallReserve = 64L << 20;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _used;

    /// <summary>So viel bekommen alle Prüfungen zusammen in jedem Fall, solange es frei ist; auf großen Datenträgern die Hälfte dessen, was ohne sie frei wäre.</summary>
    public long Least { get; init; } = 8L << 30;

    /// <summary>Belegt durch laufende Prüfungen.</summary>
    public long Used => Interlocked.Read(ref _used);

    /// <summary>Platz für eine Prüfung; beim Verwerfen wird er frei.</summary>
    public ITempSpace Begin() => new Share(this);

    private async ValueTask<SpaceAnswer> TakeAsync(long bytes, long written, long own, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Das vorige Stück liegt schon auf der Platte und fehlt dort beim freien Platz
            promised.Add(-written);
            var answer = await AskAsync(bytes, own, ct);
            if (answer != SpaceAnswer.Granted)
            {
                promised.Add(written);
                return answer;
            }
            promised.Add(bytes);
            Interlocked.Add(ref _used, bytes);
            return SpaceAnswer.Granted;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <param name="bytes">So viel mehr.</param>
    /// <param name="own">So viel hat diese Prüfung schon.</param>
    /// <param name="ct">Abbruch.</param>
    private async Task<SpaceAnswer> AskAsync(long bytes, long own, CancellationToken ct)
    {
        var withVault = volume.IsWithVault;
        var apart = !withVault && !volume.IsWithData;
        var reserve = apart ? SmallReserve : limits.Reserve;
        var free = withVault && limits.FreeBytes is { } given ? given() : volume.FreeBytes();
        // Nennt das Betriebssystem den Platz nicht, bleibt nur die feste Grenze
        var most = free is { } now ? Math.Max(Least, (now + Used - promised.Bytes - reserve) / 2) : Least;
        // Daran änderte auch Warten nichts: Diese Datei braucht allein mehr, als alle zusammen bekommen
        if (own + bytes > most) return SpaceAnswer.TooLarge;
        var announced = withVault ? (await vault.SpaceAsync(ct)).AnnouncedBytes : 0;
        if (Used + bytes <= most && (free is null || free - announced - promised.Bytes - bytes >= reserve)) return SpaceAnswer.Granted;
        // Auf dem eigenen Laufwerk ist sonst niemand, der Platz machen könnte
        return apart && Used == own ? SpaceAnswer.TooLarge : SpaceAnswer.Busy;
    }

    private sealed class Share(InspectionSpace space) : ITempSpace
    {
        private long _taken;
        private long _last;

        public async ValueTask<SpaceAnswer> TakeAsync(long bytes, CancellationToken ct)
        {
            if (await space.TakeAsync(bytes, _last, _taken, ct) is not SpaceAnswer.Granted and var refused) return refused;
            _taken += bytes;
            _last = bytes;
            return SpaceAnswer.Granted;
        }

        public void Return(long bytes)
        {
            bytes = Math.Min(bytes, _taken);
            _taken -= bytes;
            Interlocked.Add(ref space._used, -bytes);
            if (_taken > 0) return;
            space.Forget(_last);
            _last = 0;
        }

        public void Dispose() => Return(_taken);
    }

    private void Forget(long bytes) => promised.Add(-bytes);
}
