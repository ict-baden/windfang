// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Vault;

namespace Windfang.Core.Inspection;

/// <summary>
/// Teilt den laufenden Prüfungen Platz für entpackte Daten zu, bevor sie schreiben. Sonst füllte ein kleines Archiv mit riesigem Inhalt den Datenträger, und die Datenbank stünde still. Es zählt
/// alles zusammen: was andere Prüfungen belegen, was Uploads angekündigt haben und die Reserve, die immer frei bleibt.
/// </summary>
internal sealed class InspectionSpace(InspectionPlaces places, IVault vault, VaultLimits limits, PromisedSpace promised)
{
    /// <summary>Auf einem eigenen Laufwerk bleibt nur so viel frei, dass das Dateisystem noch arbeitet.</summary>
    private const long SmallReserve = 64L << 20;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _used;

    /// <summary>So viel dürfen alle Prüfungen zusammen belegen.</summary>
    public long Largest { get; init; } = 8L << 30;

    /// <summary>Belegt durch laufende Prüfungen.</summary>
    public long Used => Interlocked.Read(ref _used);

    /// <summary>Platz für eine Prüfung; beim Verwerfen wird er frei.</summary>
    public ITempSpace Begin() => new Share(this);

    private async ValueTask<bool> TakeAsync(long bytes, long written, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Das vorige Stück liegt schon auf der Platte und fehlt dort beim freien Platz
            promised.Add(-written);
            if (Used + bytes > Largest || !await FitsAsync(bytes, ct))
            {
                promised.Add(written);
                return false;
            }
            promised.Add(bytes);
            Interlocked.Add(ref _used, bytes);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> FitsAsync(long bytes, CancellationToken ct)
    {
        if (places.IsApart) return FoundationNotices.FreeBytes(places.Unpacked) is not { } own || own - promised.Bytes - bytes >= SmallReserve;
        var free = limits.FreeBytes is { } given ? given() : FoundationNotices.FreeBytes(places.Unpacked);
        return free is null || free - (await vault.SpaceAsync(ct)).AnnouncedBytes - promised.Bytes - bytes >= limits.Reserve;
    }

    private sealed class Share(InspectionSpace space) : ITempSpace
    {
        private long _taken;
        private long _last;

        public async ValueTask<bool> TakeAsync(long bytes, CancellationToken ct)
        {
            if (!await space.TakeAsync(bytes, _last, ct)) return false;
            _taken += bytes;
            _last = bytes;
            return true;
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
