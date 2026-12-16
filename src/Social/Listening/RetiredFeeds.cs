using Microsoft.Extensions.Options;
using Social.Posting;
using Social.Posting.Platforms;

namespace Social.Listening;

/// <summary>
/// Takes down from our Bluesky account the feeds the service once published
/// and no longer serves: the ones named in <see cref="ListeningOptions.RetiredFeeds"/>.
/// A feed left published would show on our profile and answer nobody. It runs
/// when the service starts, and taking down a feed that is already gone does nothing.
/// </summary>
public sealed class RetiredFeeds(
    Bluesky bluesky, IOptions<ListeningOptions> options, IOptions<PostingOptions> posting, ILogger<RetiredFeeds> log) : BackgroundService
{
    public const string Collection = "app.bsky.feed.generator";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var keys = options.Value.RetiredFeeds;
        if (!options.Value.Enabled || keys.Length == 0
            || posting.Value.AllAccounts().FirstOrDefault(a => a.Platform == "bluesky" && a.Id.Length > 0) is not { } account)
        {
            return;
        }
        foreach (var key in keys)
        {
            try
            {
                await bluesky.DeleteRecordAsync(account, Collection, key, stoppingToken);
                log.LogInformation("The feed {Feed} is off our Bluesky account", key);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                log.LogWarning("The feed {Feed} wasn't taken down: {Fault}", key, e.GetType().Name);
            }
        }
    }
}
