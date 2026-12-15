// A post, drawn from what Bluesky gives: who wrote it, its words, what it
// carries, and the row of public acts under it.
import { type AppBskyFeedDefs, RichText } from '@atproto/api';
import { useState } from 'preact/hooks';
import { Icon } from './icons';

export type Post = AppBskyFeedDefs.PostView;

type Author = { did: string; handle: string; displayName?: string; avatar?: string };
type Facets = ConstructorParameters<typeof RichText>[0]['facets'];
type AnyEmbed = { $type?: string; [key: string]: unknown };

/** Labels Bluesky puts on media that a person should choose to see. */
const SENSITIVE = new Set(['porn', 'sexual', 'nudity', 'graphic-media', 'gore']);

export function recordOf(post: { record: unknown }): { text: string; facets?: Facets; createdAt?: string; reply?: { root: Ref; parent: Ref } } {
  const record = (post.record ?? {}) as { text?: string; facets?: Facets; createdAt?: string; reply?: { root: Ref; parent: Ref } };
  return { ...record, text: record.text ?? '' };
}

export type Ref = { uri: string; cid: string };

export function urlOf(post: { uri: string; author: { handle: string; did: string } }): string {
  const who = post.author.handle === 'handle.invalid' ? post.author.did : post.author.handle;
  return `https://bsky.app/profile/${who}/post/${post.uri.split('/').pop()}`;
}

/** How long ago, as a feed says it: 12m, 3h, 2d, then the date. */
export function ago(iso: string, now = Date.now()): string {
  const then = Date.parse(iso);
  if (Number.isNaN(then)) {
    return '';
  }
  const minutes = Math.max(0, Math.round((now - then) / 60_000));
  if (minutes < 1) {
    return 'now';
  }
  if (minutes < 60) {
    return `${minutes}m`;
  }
  if (minutes < 60 * 24) {
    return `${Math.round(minutes / 60)}h`;
  }
  if (minutes < 60 * 24 * 7) {
    return `${Math.round(minutes / (60 * 24))}d`;
  }
  return day(iso);
}

export function day(iso: string): string {
  return new Date(iso).toLocaleDateString('en-GB', { day: 'numeric', month: 'short' });
}

export function Avatar({ who, size = 40 }: { who: { handle: string; displayName?: string; name?: string; avatar?: string }; size?: number }) {
  const letter = (who.displayName || who.name || who.handle || '?').trim().charAt(0).toUpperCase();
  return who.avatar
    ? <img class="avatar" src={who.avatar} alt="" width={size} height={size} loading="lazy" referrerpolicy="no-referrer" />
    : <span class="avatar avatar-letter" aria-hidden="true" style={{ width: `${size}px`, height: `${size}px` }}>{letter}</span>;
}

/** A post's words, with its links, mentions and tags as links. */
export function Words({ text, facets }: { text: string; facets?: Facets }) {
  const rich = new RichText({ text, facets });
  return (
    <>
      {[...rich.segments()].map((part, i) => {
        if (part.isLink() && part.link) {
          return <a key={i} href={part.link.uri} target="_blank" rel="noreferrer noopener">{part.text}</a>;
        }
        if (part.isMention() && part.mention) {
          return <a key={i} href={`https://bsky.app/profile/${part.mention.did}`} target="_blank" rel="noreferrer noopener">{part.text}</a>;
        }
        if (part.isTag() && part.tag) {
          return <a key={i} href={`https://bsky.app/hashtag/${encodeURIComponent(part.tag.tag)}`} target="_blank" rel="noreferrer noopener">{part.text}</a>;
        }
        return part.text;
      })}
    </>
  );
}

function host(uri: string): string {
  try {
    return new URL(uri).hostname.replace(/^www\./, '');
  } catch {
    return uri;
  }
}

function Pictures({ images }: { images: { thumb: string; fullsize: string; alt?: string }[] }) {
  return (
    <div class={`pictures pictures-${Math.min(images.length, 4)}`}>
      {images.slice(0, 4).map(image => (
        <a key={image.thumb} href={image.fullsize} target="_blank" rel="noreferrer noopener">
          <img src={image.thumb} alt={image.alt ?? ''} loading="lazy" referrerpolicy="no-referrer" />
        </a>
      ))}
    </div>
  );
}

function Quoted({ record }: { record: AnyEmbed }) {
  if (record.$type !== 'app.bsky.embed.record#viewRecord') {
    return <div class="well quiet">The post this quotes can’t be shown.</div>;
  }
  const author = record.author as Author;
  const value = (record.value ?? {}) as { text?: string; createdAt?: string };
  return (
    <a class="quoted" href={urlOf({ uri: record.uri as string, author })} target="_blank" rel="noreferrer noopener">
      <span class="quoted-who">
        <Avatar who={author} size={20} />
        <span class="name-sm">{author.displayName || author.handle}</span>
        <span class="handle">@{author.handle}</span>
      </span>
      <span class="quoted-text">{value.text}</span>
    </a>
  );
}

/** What a post carries: pictures, a link's card, a video, a quoted post. */
export function Embed({ embed, sensitive, link }: { embed?: AnyEmbed; sensitive: boolean; link: string }) {
  const [shown, setShown] = useState(!sensitive);
  if (!embed?.$type) {
    return null;
  }
  const media = (inner: AnyEmbed) => {
    if (!shown) {
      return (
        <div class="well quiet">
          Bluesky labels this post’s media as sensitive.{' '}
          <button class="link" onClick={e => { e.stopPropagation(); setShown(true); }}>Show it</button>
        </div>
      );
    }
    switch (inner.$type) {
      case 'app.bsky.embed.images#view':
        return <Pictures images={inner.images as { thumb: string; fullsize: string; alt?: string }[]} />;
      case 'app.bsky.embed.video#view':
        return (
          <a class="video" href={link} target="_blank" rel="noreferrer noopener">
            {inner.thumbnail ? <img src={inner.thumbnail as string} alt={(inner.alt as string) ?? ''} loading="lazy" referrerpolicy="no-referrer" /> : null}
            <span class="video-note">Video. It plays on Bluesky.</span>
          </a>
        );
      case 'app.bsky.embed.external#view': {
        const external = inner.external as { uri: string; title?: string; description?: string };
        return (
          <a class="well card" href={external.uri} target="_blank" rel="noreferrer noopener">
            <span class="card-title">{external.title || external.uri}</span>
            <span class="handle">{host(external.uri)}</span>
          </a>
        );
      }
      default:
        return <div class="well quiet">This post carries something this page can’t draw. <a href={link} target="_blank" rel="noreferrer noopener">Open it on Bluesky</a>.</div>;
    }
  };
  if (embed.$type === 'app.bsky.embed.record#view') {
    return <Quoted record={embed.record as AnyEmbed} />;
  }
  if (embed.$type === 'app.bsky.embed.recordWithMedia#view') {
    return (
      <>
        {media(embed.media as AnyEmbed)}
        <Quoted record={(embed.record as { record: AnyEmbed }).record} />
      </>
    );
  }
  return media(embed);
}

export function Head({ post, right }: { post: Post; right?: preact.ComponentChildren }) {
  const record = recordOf(post);
  return (
    <div class="post-head">
      <Avatar who={post.author} />
      <div class="post-who">
        <div class="name">{post.author.displayName || post.author.handle}</div>
        <div class="handle">@{post.author.handle} · <time dateTime={record.createdAt ?? post.indexedAt}>{ago(record.createdAt ?? post.indexedAt)}</time></div>
      </div>
      {right}
    </div>
  );
}

export function Body({ post }: { post: Post }) {
  const record = recordOf(post);
  const sensitive = (post.labels ?? []).some(label => SENSITIVE.has(label.val));
  return (
    <>
      {record.text ? <p class="post-text"><Words text={record.text} facets={record.facets} /></p> : null}
      <Embed embed={post.embed as AnyEmbed | undefined} sensitive={sensitive} link={urlOf(post)} />
    </>
  );
}

export type Acts = {
  reply: (post: Post) => void;
  quote: (post: Post) => void;
  repost: (post: Post) => void;
  like: (post: Post) => void;
  thread?: (post: Post) => void;
};

function count(n?: number): string | null {
  if (!n) {
    return null;
  }
  return n < 1000 ? String(n) : n < 10_000 ? `${(n / 1000).toFixed(1)}K` : `${Math.round(n / 1000)}K`;
}

/** The public acts: each goes out on Bluesky as the chosen account. */
export function Actions({ post, acts, busy }: { post: Post; acts: Acts; busy: boolean }) {
  const liked = Boolean(post.viewer?.like);
  const reposted = Boolean(post.viewer?.repost);
  const stop = (run: () => void) => (e: Event) => {
    e.stopPropagation();
    run();
  };
  return (
    <div class="acts">
      <button class="act" aria-label={`Reply. ${post.replyCount ?? 0} replies`} onClick={stop(() => acts.reply(post))}>
        <Icon name="chatCircle" /><span class="value">{count(post.replyCount)}</span>
      </button>
      <button
        class={`act ${reposted ? 'on' : ''}`} aria-pressed={reposted} disabled={busy}
        aria-label={`${reposted ? 'Undo repost' : 'Repost'}. ${post.repostCount ?? 0} reposts`} onClick={stop(() => acts.repost(post))}>
        <Icon name="repeat" /><span class="value">{count(post.repostCount)}</span>
      </button>
      <button class="act" aria-label={`Quote. ${post.quoteCount ?? 0} quotes`} onClick={stop(() => acts.quote(post))}>
        <Icon name="quotes" /><span class="value">{count(post.quoteCount)}</span>
      </button>
      <button
        class={`act ${liked ? 'on' : ''}`} aria-pressed={liked} disabled={busy}
        aria-label={`${liked ? 'Unlike' : 'Like'}. ${post.likeCount ?? 0} likes`} onClick={stop(() => acts.like(post))}>
        <Icon name={liked ? 'heartFill' : 'heart'} /><span class="value">{count(post.likeCount)}</span>
      </button>
      <span class="grow" />
      {acts.thread ? <button class="act" onClick={stop(() => acts.thread!(post))}>Thread</button> : null}
      <a class="act" href={urlOf(post)} target="_blank" rel="noreferrer noopener" aria-label="Open on Bluesky" onClick={e => e.stopPropagation()}>
        <Icon name="arrowSquareOut" />
      </a>
    </div>
  );
}
