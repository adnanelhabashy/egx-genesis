using System.Collections.Concurrent;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api.Tests.Attachments;

/// <summary>The scanner seam's test double: by default every scan is Clean; a held scan
/// makes the quarantine window observable, and a set verdict drives Infected/Failed.</summary>
public sealed class FakeAttachmentScanner : IAttachmentScanner
{
    private readonly object gate = new();
    private TaskCompletionSource<AttachmentScanVerdict>? held;
    private int active;

    public AttachmentScanVerdict NextVerdict { get; set; } = AttachmentScanVerdict.Clean;

    /// <summary>Makes the next scan wait for <see cref="Release"/>.</summary>
    public void HoldNextScan()
    {
        lock (gate)
            held = new TaskCompletionSource<AttachmentScanVerdict>(
                TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Release(AttachmentScanVerdict verdict)
    {
        TaskCompletionSource<AttachmentScanVerdict>? waiting;
        lock (gate)
        {
            waiting = held;
            held = null;
            NextVerdict = verdict;
        }
        waiting?.TrySetResult(verdict);
    }

    public void Reset()
    {
        TaskCompletionSource<AttachmentScanVerdict>? waiting;
        lock (gate)
        {
            waiting = held;
            held = null;
            NextVerdict = AttachmentScanVerdict.Clean;
        }
        waiting?.TrySetResult(AttachmentScanVerdict.Clean);
    }

    /// <summary>Waits until no scan is in flight, so its row lock is gone before a reset.</summary>
    public async Task WaitIdleAsync()
    {
        for (var attempt = 0; attempt < 200 && Volatile.Read(ref active) > 0; attempt++)
            await Task.Delay(25);
    }

    public async Task<AttachmentScanVerdict> ScanAsync(Stream content,
        CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<AttachmentScanVerdict>? wait;
        // Release and Reset clear `held`: cleared here, a release after the scan started was lost.
        lock (gate)
            wait = held;
        Interlocked.Increment(ref active);
        try
        {
            if (wait is null)
                return NextVerdict;
            // A test that forgets to release must not wedge the worker for the whole class.
            return await wait.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref active);
        }
    }
}

/// <summary>The object store's test double: SeaweedFS is not part of the fast suite.</summary>
public sealed class InMemoryAttachmentStore : IAttachmentStore
{
    private readonly ConcurrentDictionary<string, byte[]> objects = new(StringComparer.Ordinal);

    public int Count => objects.Count;

    public bool Contains(string key) => objects.ContainsKey(key);

    public void Clear() => objects.Clear();

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken = default)
    {
        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        objects[key] = buffer.ToArray();
    }

    public Task<Stream?> OpenAsync(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream?>(objects.TryGetValue(key, out var bytes)
            ? new MemoryStream(bytes, writable: false)
            : null);

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        objects.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}
