// SPDX-License-Identifier: MIT
using System.Buffers;
using Microsoft.AspNetCore.Http.Features;
using Windfang.Core;

namespace Windfang.Api;

/// <summary>
/// Speicher für ankommende Stücke. Ein Stück muss ganz da sein, bevor es seine Prüfsumme bestätigt; damit viele Uploads zugleich den Server nicht füllen, teilen sich alle einen festen
/// Vorrat, und wer nichts abbekommt, wartet kurz.
/// </summary>
internal sealed class ChunkMemory
{
    /// <summary>Größte Länge aller Stücke zugleich, sofern nicht ein einzelnes größer sein darf.</summary>
    private const int Megabytes = 128;

    /// <summary>So lange darf ein Stück unterwegs sein; danach macht es anderen Platz und kommt noch einmal.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    private readonly int _total;
    private readonly SemaphoreSlim _free;
    private readonly SemaphoreSlim _turn = new(1, 1);

    public ChunkMemory(WindfangOptions options)
    {
        _total = Math.Max(Megabytes, options.MaxRequestMegabytes);
        _free = new SemaphoreSlim(_total, _total);
    }

    /// <summary>Liest den Rumpf der Anfrage ganz und gibt ihn weiter.</summary>
    public async Task<T> ReadAsync<T>(HttpContext context, Func<ReadOnlyMemory<byte>, Task<T>> use)
    {
        var ct = context.RequestAborted;
        if (context.Request.ContentLength is not { } length) throw ListRequest.BadParameter("Content-Length");
        if (length > (context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize ?? _total * 1024L * 1024L) || length > _total * 1024L * 1024L) throw CommonErrors.TooLarge.Error();
        var share = (int)((length + (1 << 20) - 1) >> 20);
        // Einer nach dem anderen sammelt seinen Anteil: Sonst hielten zwei je die Hälfte und warteten ewig aufeinander.
        await _turn.WaitAsync(ct);
        var taken = 0;
        try
        {
            for (; taken < share; taken++) await _free.WaitAsync(ct);
        }
        catch
        {
            if (taken > 0) _free.Release(taken);
            throw;
        }
        finally
        {
            _turn.Release();
        }
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Max(1, length));
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Patience);
            try
            {
                await context.Request.Body.ReadExactlyAsync(buffer.AsMemory(0, (int)length), limit.Token);
            }
            catch (EndOfStreamException)
            {
                throw CommonErrors.BadRequest.Error();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ApiException(StatusCodes.Status408RequestTimeout, CommonErrors.BadRequest.Code, CommonErrors.BadRequest.Key);
            }
            return await use(buffer.AsMemory(0, (int)length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true); // Klartext soll nicht im Speicher liegen bleiben
            if (taken > 0) _free.Release(taken);
        }
    }
}
