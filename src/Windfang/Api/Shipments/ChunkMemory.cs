// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Windfang.Core;

namespace Windfang.Api;

/// <summary>
/// Speicher für ankommende Stücke. Ein Stück muss ganz da sein, bevor es seine Prüfsumme bestätigt; damit viele Uploads zugleich den Server nicht füllen, teilen sich alle einer Seite einen festen
/// Vorrat, und wer nichts abbekommt, wartet kurz. Niemand bekommt mehr als die Hälfte, und wer zu langsam schickt, macht anderen Platz: Ein einzelner Absender hält so weder die anderen noch die
/// andere Seite auf.
/// </summary>
/// <param name="options">Größte Anfrage.</param>
/// <param name="grace">So lange darf ein Stück anfangs brauchen, auch wenn noch nichts da ist.</param>
internal sealed class ChunkMemory(WindfangOptions options, TimeSpan? grace = null)
{
    /// <summary>Größte Länge aller Stücke zugleich, sofern einzelne nicht größer sein dürfen.</summary>
    private const int Megabytes = 128;

    /// <summary>
    /// So lange darf ein Stück unterwegs sein; danach macht es anderen Platz und kommt noch einmal. Schon unterwegs muss es dazu passen: Ist die Hälfte der Zeit vorbei, ist die Hälfte da. Wer
    /// das nicht schafft, würde ohnehin nicht fertig, und so steht früh fest, dass jemand nur Platz belegt.
    /// </summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    private readonly TimeSpan _grace = grace ?? TimeSpan.FromSeconds(30);

    /// <summary>Das Doppelte der größten Anfrage: Die Hälfte für einen Absender reicht dann immer für ein ganzes Stück.</summary>
    private readonly int _total = Math.Max(Megabytes, 2 * options.MaxRequestMegabytes);

    private readonly Lock _lock = new();
    private readonly LinkedList<Place> _waiting = [];
    private readonly Dictionary<string, int> _held = new(StringComparer.Ordinal);
    private int _taken;

    /// <summary>Liest den Rumpf der Anfrage ganz und gibt ihn weiter.</summary>
    /// <param name="context">Anfrage.</param>
    /// <param name="owner">Konto oder API-Zugang, auf den der Platz zählt.</param>
    /// <param name="use">Bekommt den Inhalt; danach gilt er nicht mehr.</param>
    public async Task<T> ReadAsync<T>(HttpContext context, string owner, Func<ReadOnlyMemory<byte>, Task<T>> use)
    {
        var ct = context.RequestAborted;
        if (context.Request.ContentLength is not { } length) throw ListRequest.BadParameter("Content-Length");
        if (length > (context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize ?? long.MaxValue) || length > options.MaxRequestMegabytes * 1024L * 1024L) throw CommonErrors.TooLarge.Error();
        var place = new Place(owner, (int)Math.Max(1, (length + (1 << 20) - 1) >> 20));
        await EnterAsync(place, ct);
        try
        {
            var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Max(1, length));
            try
            {
                var content = buffer.AsMemory(0, (int)length);
                await FillAsync(context.Request.Body, content, ct);
                return await use(content);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true); // Klartext soll nicht im Speicher liegen bleiben
            }
        }
        finally
        {
            Leave(place);
        }
    }

    private async Task FillAsync(Stream body, Memory<byte> content, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var began = Stopwatch.GetTimestamp();
        try
        {
            for (var at = 0; at < content.Length;)
            {
                var left = _grace + Patience * ((double)at / content.Length) - Stopwatch.GetElapsedTime(began);
                limit.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                var read = await body.ReadAsync(content[at..], limit.Token);
                if (read == 0) throw CommonErrors.BadRequest.Error();
                at += read;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(StatusCodes.Status408RequestTimeout, CommonErrors.BadRequest.Code, CommonErrors.BadRequest.Key);
        }
    }

    private async Task EnterAsync(Place place, CancellationToken ct)
    {
        lock (_lock)
        {
            _waiting.AddLast(place);
            Admit();
        }
        try
        {
            await place.Turn.Task.WaitAsync(ct);
        }
        catch
        {
            lock (_lock)
            {
                if (_waiting.Remove(place)) Admit(); // vielleicht hielt er andere auf
                else Free(place);
            }
            throw;
        }
    }

    private void Leave(Place place)
    {
        lock (_lock) Free(place);
    }

    private void Free(Place place)
    {
        _taken -= place.Share;
        if ((_held[place.Owner] -= place.Share) == 0) _held.Remove(place.Owner);
        Admit();
    }

    /// <summary>
    /// Lässt der Reihe nach ein, wer Platz findet. Wer seine Hälfte schon ausschöpft, wartet auf sich selbst, und die anderen dürfen vorbei; reicht dagegen der Vorrat nicht, warten auch alle
    /// dahinter, sonst käme ein großes Stück nie an die Reihe.
    /// </summary>
    private void Admit()
    {
        for (var node = _waiting.First; node is not null;)
        {
            var (place, next) = (node.Value, node.Next);
            var held = _held.GetValueOrDefault(place.Owner);
            if (held + place.Share <= _total / 2)
            {
                if (_taken + place.Share > _total) return;
                _waiting.Remove(node);
                _taken += place.Share;
                _held[place.Owner] = held + place.Share;
                place.Turn.SetResult();
            }
            node = next;
        }
    }

    /// <summary>Platz für ein Stück, in MB.</summary>
    private sealed class Place(string owner, int share)
    {
        public string Owner => owner;

        public int Share => share;

        public TaskCompletionSource Turn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
