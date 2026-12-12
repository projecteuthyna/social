using System.IO.Compression;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;

namespace Social.Listening;

/// <summary>Where the archive's files go.</summary>
public interface IArchiveStore
{
    /// <summary>Writes a file whole. Writing the same name again replaces it.</summary>
    Task PutAsync(string name, ReadOnlyMemory<byte> gzip, CancellationToken cancellationToken);
}

/// <summary>Nowhere: for tests and a laptop.</summary>
public sealed class DiscardedArchive : IArchiveStore
{
    public Task PutAsync(string name, ReadOnlyMemory<byte> gzip, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A folder on disk: for trying the service on a laptop.</summary>
public sealed class FolderArchive(string folder) : IArchiveStore
{
    public async Task PutAsync(string name, ReadOnlyMemory<byte> gzip, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, gzip, cancellationToken);
    }
}

/// <summary>The blob container, written as the service's managed identity.</summary>
public sealed class BlobArchive(Uri container, TokenCredential credential) : IArchiveStore
{
    private readonly BlobContainerClient client = new(container, credential);

    public async Task PutAsync(string name, ReadOnlyMemory<byte> gzip, CancellationToken cancellationToken)
    {
        await client.GetBlobClient(name).UploadAsync(
            BinaryData.FromBytes(gzip),
            new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = "application/gzip" } },
            cancellationToken);
    }
}

/// <summary>A closed file, waiting to be written.</summary>
/// <param name="ThroughUs">The time of the last post in it: once it is written, the stream is safe up to here.</param>
public sealed record ArchiveFile(string Name, byte[] Gzip, int Posts, long RawBytes, long ThroughUs);

/// <summary>
/// Collects posts into files: one post to a line, as Jetstream sent it,
/// compressed. A file holds a few minutes of one hour, and is named for the
/// hour and for the time of its first post, so a reader can go straight to a
/// span of time and the same stretch of stream always makes the same name.
/// Used by the reader alone, so it isn't made for several callers at once.
/// </summary>
public sealed class ArchiveWriter(IArchiveStore store, IOptions<ListeningOptions> options, TimeProvider time)
{
    private static readonly byte[] NewLine = "\n"u8.ToArray();
    private readonly Queue<ArchiveFile> closed = new();

    private MemoryStream? buffer;
    private GZipStream? gzip;
    private long hour = -1, firstUs, lastUs, rawBytes;
    private int posts;
    private DateTimeOffset openedAt;

    public bool HasClosedFiles => closed.Count > 0;

    /// <summary>Adds a post. A post from a new hour, or one that would overfill the file, closes the file first.</summary>
    public void Add(ReadOnlySpan<byte> json, long timeUs)
    {
        var itsHour = timeUs / 3_600_000_000;
        if (gzip is not null && (itsHour != hour || rawBytes >= options.Value.ArchiveFileBytes))
        {
            Close();
        }
        if (gzip is null)
        {
            buffer = new MemoryStream();
            gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true);
            (hour, firstUs, rawBytes, posts, openedAt) = (itsHour, timeUs, 0, 0, time.GetUtcNow());
        }
        gzip.Write(json);
        gzip.Write(NewLine);
        rawBytes += json.Length + 1;
        posts++;
        lastUs = timeUs;
    }

    /// <summary>Closes the open file if it has been open long enough.</summary>
    public void CloseIfDue()
    {
        if (gzip is not null && time.GetUtcNow() - openedAt >= options.Value.ArchiveEvery)
        {
            Close();
        }
    }

    /// <summary>Closes the open file, if there is one, so it can be written.</summary>
    public void Close()
    {
        if (gzip is null || buffer is null)
        {
            return;
        }
        gzip.Dispose();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(firstUs / 1000).UtcDateTime;
        var name = $"{options.Value.ArchivePrefix.Trim('/')}/{at:yyyy/MM/dd/HH}/{firstUs}.jsonl.gz";
        var bytes = buffer.ToArray();
        closed.Enqueue(new ArchiveFile(name, bytes, posts, rawBytes, lastUs));
        (gzip, buffer, rawBytes, posts) = (null, null, 0, 0);
    }

    /// <summary>Forgets everything held. The reader does this when storage fails, and reads it again.</summary>
    public void Discard()
    {
        gzip?.Dispose();
        (gzip, buffer, rawBytes, posts) = (null, null, 0, 0);
        closed.Clear();
    }

    /// <summary>
    /// Writes the closed files to storage, oldest first, stopping at the first
    /// that fails: it is kept and tried again. Returns the files written, at most <paramref name="most"/>.
    /// </summary>
    public async Task<IReadOnlyList<ArchiveFile>> WriteClosedAsync(CancellationToken cancellationToken, int most = int.MaxValue)
    {
        var written = new List<ArchiveFile>();
        while (written.Count < most && closed.TryPeek(out var file))
        {
            await store.PutAsync(file.Name, file.Gzip, cancellationToken);
            closed.Dequeue();
            written.Add(file);
        }
        return written;
    }
}
