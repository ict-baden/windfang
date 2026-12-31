// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.Http;
using Windfang.Api;
using Windfang.Core;

namespace Windfang.Tests.Shipments;

/// <summary>Wer wie viel Speicher für ankommende Stücke bekommt.</summary>
public sealed class ChunkMemoryTests
{
    private const int Whole = 64 << 20;
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task One_sender_gets_at_most_half_and_waits_only_for_himself()
    {
        var memory = new ChunkMemory(new WindfangOptions { DataFolder = "" }, TimeSpan.FromHours(1));
        using var first = new Upload(memory, "lena", Whole);
        await first.Reading.WaitAsync(Limit);
        using var second = new Upload(memory, "lena", Whole);
        using var other = new Upload(memory, "otto", Whole);
        await other.Reading.WaitAsync(Limit); // vorbei an lenas zweitem
        Assert.False(second.Reading.IsCompleted);

        // Der Vorrat ist voll; nun warten alle, auch Kleines, damit Großes an die Reihe kommt.
        using var third = new Upload(memory, "nora", 1);
        Assert.False(third.Reading.IsCompleted);
        other.Dispose();
        await third.Reading.WaitAsync(Limit);
        Assert.False(second.Reading.IsCompleted);
        first.Dispose();
        await second.Reading.WaitAsync(Limit);
    }

    [Fact]
    public async Task Whoever_gives_up_waiting_leaves_nothing_behind()
    {
        var memory = new ChunkMemory(new WindfangOptions { DataFolder = "" }, TimeSpan.FromHours(1));
        using var first = new Upload(memory, "lena", Whole);
        await first.Reading.WaitAsync(Limit);
        for (var i = 0; i < 5; i++)
        {
            using var waiting = new Upload(memory, "lena", Whole);
            Assert.False(waiting.Reading.IsCompleted);
            waiting.Dispose();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.Done.WaitAsync(Limit));
        }
        first.Dispose();
        using var last = new Upload(memory, "lena", Whole);
        await last.Reading.WaitAsync(Limit);
    }

    /// <summary>Wer ankündigt und nicht schickt, verliert seinen Platz und kommt noch einmal; <c>send</c> und der Browser tun das bei 408 von selbst.</summary>
    [Fact]
    public async Task Whoever_sends_far_too_slowly_makes_room()
    {
        var memory = new ChunkMemory(new WindfangOptions { DataFolder = "" }, TimeSpan.FromMilliseconds(200));
        using var slow = new Upload(memory, "lena", Whole);
        var error = await Assert.ThrowsAsync<ApiException>(() => slow.Done.WaitAsync(Limit));
        Assert.Equal(StatusCodes.Status408RequestTimeout, error.Status);
        using var next = new Upload(memory, "lena", Whole);
        await next.Reading.WaitAsync(Limit);
    }

    /// <summary>Ein Stück, von dem ein Byte kommt und dann nichts mehr, bis jemand auflegt.</summary>
    private sealed class Upload : IDisposable
    {
        private readonly CancellationTokenSource _aborted = new();
        private readonly Trickle _body = new();

        public Upload(ChunkMemory memory, string owner, int length)
        {
            var context = new DefaultHttpContext { RequestAborted = _aborted.Token };
            (context.Request.ContentLength, context.Request.Body) = (length, _body);
            Done = memory.ReadAsync(context, owner, content => Task.FromResult(content.Length));
        }

        public Task<int> Done { get; }

        /// <summary>Der Platz ist da, der Server liest.</summary>
        public Task Reading => _body.Reading.Task;

        public void Dispose() => _aborted.Cancel();
    }

    private sealed class Trickle : MemoryStream
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Reading.TrySetResult() && buffer.Length > 1) return 1;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
