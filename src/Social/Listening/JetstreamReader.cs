using System.Buffers;
using System.Net.WebSockets;
using Microsoft.Extensions.Options;

namespace Social.Listening;

/// <summary>
/// Reads Bluesky's Jetstream: every post and repost, made or deleted. It
/// keeps its place in the stream in the database, and moves it on only when
/// the archive has written everything up to there, so a restart resumes
/// without a gap. When storage won't take the archive, it stops reading,
/// drops what it holds and later reads it again from that place, rather than
/// hold more in memory or let posts go by.
/// </summary>
public sealed class JetstreamReader(
    Listener listener, ArchiveWriter archive, IListeningStore store, ListeningStatus status,
    IOptions<ListeningOptions> options, TimeProvider time, ILogger<JetstreamReader> logger) : BackgroundService
{
    private static readonly TimeSpan[] Waits =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    private static readonly TimeSpan Chores = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TrimEvery = TimeSpan.FromHours(1);

    private long? cursorUs;
    private DateTimeOffset nextFollows, nextTrim;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled || options.Value.JetstreamHosts.Length == 0)
        {
            return;
        }
        var failures = 0;
        var host = 0;
        string? lastHost = null;
        var prepared = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!prepared)
                {
                    await store.PrepareAsync(stoppingToken);
                    await listener.RefreshAsync(stoppingToken, first: true);
                    cursorUs = await store.CursorAsync(stoppingToken);
                    listener.ArchivedThroughUs = cursorUs ?? 0;
                    prepared = true;
                }
                // Whatever is still held is written before more is read. If it
                // can't be, it is dropped: the stream gives it again from the cursor.
                try
                {
                    await DoChoresAsync(stoppingToken, closeOpenFile: true);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    archive.Discard();
                    throw;
                }

                var name = options.Value.JetstreamHosts[host % options.Value.JetstreamHosts.Length];
                var from = cursorUs;
                if (from is { } place && lastHost is not null && lastHost != name)
                {
                    from = place - (long)options.Value.HostChangeRewind.TotalMicroseconds;
                }
                using var socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                var address = new Uri(
                    $"wss://{name}/subscribe?wantedCollections={StreamEvent.Post}&wantedCollections={StreamEvent.Repost}"
                    + (from is { } at ? $"&cursor={at}" : ""));
                await socket.ConnectAsync(address, stoppingToken);
                (status.Connected, status.Host, status.Trouble, lastHost) = (true, name, null, name);
                logger.LogInformation("Reading Jetstream from {Host}, resuming: {Resuming}", name, from is not null);
                failures = 0;
                await ReadAsync(socket, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // The fault's type, never its message: a message can quote what was read.
                status.Trouble = e.GetType().Name;
                logger.LogWarning("Reading Jetstream stopped with {Fault}", e.GetType().Name);
                failures++;
                if (failures % 3 == 0)
                {
                    host++;
                }
            }
            status.Connected = false;
            try
            {
                await Task.Delay(Waits[Math.Min(failures, Waits.Length - 1)], time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        await StopAsync();
    }

    private async Task ReadAsync(ClientWebSocket socket, CancellationToken stoppingToken)
    {
        var message = new ArrayBufferWriter<byte>(64 * 1024);
        var nextChores = time.GetUtcNow() + Chores;
        while (socket.State == WebSocketState.Open)
        {
            message.ResetWrittenCount();
            ValueWebSocketReceiveResult part;
            using (var silence = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                silence.CancelAfter(options.Value.Silence);
                try
                {
                    do
                    {
                        part = await socket.ReceiveAsync(message.GetMemory(16 * 1024), silence.Token);
                        message.Advance(part.Count);
                    }
                    while (!part.EndOfMessage);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    throw new TimeoutException("The stream went silent.");
                }
            }
            if (part.MessageType == WebSocketMessageType.Close)
            {
                throw new WebSocketException("The stream was closed.");
            }
            if (part.MessageType == WebSocketMessageType.Text)
            {
                await listener.HandleAsync(message.WrittenMemory, stoppingToken);
            }
            if (time.GetUtcNow() >= nextChores || archive.HasClosedFiles)
            {
                await DoChoresAsync(stoppingToken, closeOpenFile: false);
                nextChores = time.GetUtcNow() + Chores;
            }
        }
    }

    /// <summary>Writes the archive's closed files, moves the cursor on, and keeps the follow list and the feed current.</summary>
    private async Task DoChoresAsync(CancellationToken cancellationToken, bool closeOpenFile)
    {
        var now = time.GetUtcNow();
        if (closeOpenFile)
        {
            archive.Close();
        }
        else
        {
            archive.CloseIfDue();
        }
        while (archive.HasClosedFiles)
        {
            // One at a time, so the cursor follows each file that reaches storage.
            var written = await archive.WriteClosedAsync(cancellationToken, most: 1);
            foreach (var file in written)
            {
                status.Wrote(file);
                cursorUs = file.ThroughUs;
                listener.ArchivedThroughUs = file.ThroughUs;
                await store.SaveCursorAsync(file.ThroughUs, cancellationToken);
            }
        }
        if (now >= nextFollows)
        {
            await listener.RefreshAsync(cancellationToken);
            nextFollows = now + options.Value.FollowsRefresh;
        }
        if (now >= nextTrim)
        {
            await store.TrimAsync((now - options.Value.FeedWindow).ToUnixTimeMilliseconds() * 1000, cancellationToken);
            nextTrim = now + TrimEvery;
        }
    }

    /// <summary>On the way down, writes what is held, so a deploy's restart repeats as little as it can.</summary>
    private async Task StopAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await DoChoresAsync(limit.Token, closeOpenFile: true);
        }
        catch (Exception e)
        {
            logger.LogWarning("The archive's last file wasn't written: {Fault}", e.GetType().Name);
        }
    }
}
