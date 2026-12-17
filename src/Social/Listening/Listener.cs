using Microsoft.Extensions.Options;

namespace Social.Listening;

/// <summary>What the reader is doing, for <c>listening_status</c>. Counts are since the service started.</summary>
public sealed class ListeningStatus
{
    private long posts, files, fileBytes, lastEventUs, lastFileUs, gatedPublisher, gatedAttention, drawn;

    public volatile bool Connected;
    public volatile string? Host;
    public volatile string? LastFile;
    public volatile string? Trouble;

    public long Posts => Interlocked.Read(ref posts);
    public long Files => Interlocked.Read(ref files);
    public long FileBytes => Interlocked.Read(ref fileBytes);
    public long LastEventUs => Interlocked.Read(ref lastEventUs);
    public long LastFileUs => Interlocked.Read(ref lastFileUs);

    /// <summary>Posts sent to be scored, by why: their author posts like a publisher, draws attention, or the post was drawn at random.</summary>
    public (long Publisher, long Attention, long Draw) Sent =>
        (Interlocked.Read(ref gatedPublisher), Interlocked.Read(ref gatedAttention), Interlocked.Read(ref drawn));

    public void Saw(long timeUs, bool post)
    {
        Interlocked.Exchange(ref lastEventUs, timeUs);
        if (post)
        {
            Interlocked.Increment(ref posts);
        }
    }

    public void SentBecause(string why)
    {
        switch (why)
        {
            case GateReasons.Publisher: Interlocked.Increment(ref gatedPublisher); break;
            case GateReasons.Attention: Interlocked.Increment(ref gatedAttention); break;
            default: Interlocked.Increment(ref drawn); break;
        }
    }

    public void Wrote(ArchiveFile file)
    {
        Interlocked.Increment(ref files);
        Interlocked.Add(ref fileBytes, file.Gzip.Length);
        Interlocked.Exchange(ref lastFileUs, file.ThroughUs);
        LastFile = file.Name;
    }
}

/// <summary>
/// Decides what each event from the stream means for us.
///
/// A post tagged English, or with no language tag, is one we keep: it goes to
/// the archive, and it is counted in its author's tally. Any reply, quote or
/// repost is counted as a response in the tally of the account it answers.
///
/// A kept post is then sent to be scored when its author's tally says the
/// account posts like a publisher or draws attention, or when the post is one
/// of the few drawn at random from everyone else. A reply to another account
/// isn't scored: without the post it answers, its words say too little.
/// </summary>
public sealed class Listener(
    Tallies tallies, Scorer scorer, ArchiveWriter archive, ListeningStatus status, IOptions<ListeningOptions> options)
{
    /// <summary>
    /// Posts at or before this time were in the archive when the stream was
    /// last opened, and it repeats them. Set as the stream is opened and not
    /// while it is read: several records can share one time, and each is kept.
    /// </summary>
    public long ArchivedThroughUs { get; set; }

    /// <summary>Events at or before this time were counted when the stream was last opened. Set as <see cref="ArchivedThroughUs"/> is.</summary>
    public long CountedThroughUs { get; set; }

    /// <summary>Takes one message from the stream.</summary>
    public void Handle(ReadOnlyMemory<byte> json)
    {
        if (!StreamEvent.TryRead(json, out var read))
        {
            return;
        }
        var kept = read.IsPost && read.ForArchive;
        status.Saw(read.TimeUs, read.IsPost);
        if (kept && read.TimeUs > ArchivedThroughUs)
        {
            archive.Add(json.Span, read.TimeUs);
        }
        // A reply or a quote in another language is no part of what we listen to; a repost carries no language.
        // An event at or before the last one counted when the stream was opened is the stream repeating itself.
        var counted = read.TimeUs > CountedThroughUs;
        if (counted && (kept || !read.IsPost))
        {
            foreach (var answered in read.RespondsTo)
            {
                tallies.Responded(answered, read.TimeUs);
            }
        }
        if (!kept)
        {
            return;
        }
        // A post the stream repeats is not counted again, and is still sent to be scored: scoring it twice changes nothing.
        var tally = counted
            ? tallies.Posted(read.Did, read.TimeUs, !read.IsReply, read.LinkHost)
            : tallies.Of(read.Did, read.TimeUs) ?? default;
        if (read.IsReply || read.Words.Length < options.Value.Gate.MinWords)
        {
            return;
        }
        var why = tallies.Why(tally) ?? (tallies.Drawn(read.Uri) ? GateReasons.Draw : null);
        if (why is not null && scorer.Ask(new ToScore(read.Uri, read.Did, read.TimeUs, why, read.Words)))
        {
            status.SentBecause(why);
        }
    }
}
