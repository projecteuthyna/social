using System.Buffers;
using System.Net.WebSockets;
using Microsoft.Extensions.Options;

namespace Social.Listening;

/// <summary>
/// Reads Bluesky's Jetstream: every new post and repost. It keeps its place
/// in the stream in the database, and moves it on only when the archive has
/// written everything up to there, the posts sent for scoring have been
/// scored, and the tallies have been saved, so a restart resumes without a
/// gap and counts nothing twice. When storage won't take the archive, it
/// stops reading, drops what it holds and later reads it again from that
/// place, rather than hold more in memory or let posts go by.
/// </summary>
public sealed class JetstreamReader(
    Listener listener, ArchiveWriter archive, Tallies tallies, Scorer scorer, IListeningStore store, ListeningStatus status,
    IOptions<ListeningOptions> options, TimeProvider time, ILogger<JetstreamReader> logger) : BackgroundService
{
    private static readonly TimeSpan[] Waits =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    private static readonly TimeSpan Chores = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ScoringLimit = TimeSpan.FromSeconds(30);

    private long? cursorUs;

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
                    var (saved, sinceUs, throughUs) = await store.TalliesAsync(stoppingToken);
                    tallies.Load(saved, sinceUs, throughUs);
                    cursorUs = await store.CursorAsync(stoppingToken);
                    logger.LogInformation("Holding the tallies of {Accounts} accounts", tallies.Count);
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
                // What was written and counted before now is what the stream may repeat.
                listener.ArchivedThroughUs = cursorUs ?? 0;
                listener.CountedThroughUs = tallies.ThroughUs;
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
                listener.Handle(message.WrittenMemory);
            }
            if (time.GetUtcNow() >= nextChores || archive.HasClosedFiles)
            {
                await DoChoresAsync(stoppingToken, closeOpenFile: false);
                nextChores = time.GetUtcNow() + Chores;
            }
        }
    }

    /// <summary>
    /// Writes the archive's closed files. With each, waits for the posts sent
    /// for scoring, saves the tallies, and only then moves the cursor on.
    /// </summary>
    private async Task DoChoresAsync(CancellationToken cancellationToken, bool closeOpenFile)
    {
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
                await scorer.DrainAsync(ScoringLimit, time, cancellationToken);
                await SaveTalliesAsync(cancellationToken);
                cursorUs = file.ThroughUs;
                await store.SaveCursorAsync(file.ThroughUs, cancellationToken);
            }
        }
    }

    /// <summary>Saves the tallies that changed since the last save, with the last event they count.</summary>
    private async Task SaveTalliesAsync(CancellationToken cancellationToken)
    {
        var through = tallies.ThroughUs;
        var changes = tallies.TakeChanges(Math.Max(through, status.LastEventUs));
        try
        {
            await store.SaveTalliesAsync(changes, tallies.SinceUs, through, cancellationToken);
        }
        catch
        {
            tallies.PutBack(changes);
            throw;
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
