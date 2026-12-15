// Beside the selected post: why the scoring put it where it is, and the
// account that wrote it: our private follow list, and following on Bluesky.
import type { AppBskyActorDefs } from '@atproto/api';
import { Icon } from './icons';
import { Avatar, day } from './post';
import type { Listed, Why } from './service';

const KINDS: Record<string, string> = { member: 'Member', committee: 'Committee', news: 'News', organisation: 'Organisation', other: 'Other' };

export function kindName(kind: string): string {
  return KINDS[kind] ?? kind;
}

export function score(value: number): string {
  return `${value < 0 ? '−' : '+'}${Math.abs(value).toFixed(2)}`;
}

export function WhyPanel({ why, snippets, about }: { why: Why | null; snippets: Record<string, string>; about: string }) {
  const list = (title: string, examples: Why['belongs']) => (
    <>
      <h3 class="label quiet">{title}</h3>
      <ul class="examples">
        {examples.map((near, i) => (
          <li key={i}>
            <span class="example-text">
              <span class="clamp-1">{near.topicLine ?? (near.post ? snippets[near.post] ?? 'A marked post' : '')}</span>
              <span class="small quiet">
                {near.topicLine ? 'A sentence of the topic' : `A post marked ${title.includes('not') ? 'Less' : 'More'}${near.markedAt ? `, ${day(near.markedAt)}` : ''}`}
              </span>
            </span>
            <span class="value quiet">{near.similarity.toFixed(2)}</span>
          </li>
        ))}
      </ul>
    </>
  );
  return (
    <section class="panel" aria-label="Why this post is here">
      <h2 class="title-md">Why this post is here</h2>
      <p class="small quiet clamp-1">The selected post: {about}</p>
      {!why ? <p class="quiet">Reading…</p> : !why.scored || why.score == null ? (
        <p class="quiet">This post has no score: it is waiting for one, has no words to read, or this copy of the service has no scoring model.</p>
      ) : (
        <>
          <p class="why-score">
            <span class="value-lg">{score(why.score)}</span>
            <span class="quiet">
              {why.score < why.line ? 'Under' : 'Over'} the line of {why.line.toFixed(2)}, so the scoring {why.score < why.line ? 'leaves it out' : 'keeps it'}.
            </span>
          </p>
          {list('Closest to, of what belongs', why.belongs)}
          <hr />
          {list('Closest to, of what does not belong', why.doesNotBelong)}
        </>
      )}
    </section>
  );
}

export function AccountPanel({ profile, listed, canChange, acting, busy, onList, onUnlist, onKind, onFollow }: {
  profile: AppBskyActorDefs.ProfileViewDetailed | AppBskyActorDefs.ProfileViewBasic;
  listed: Listed | null;
  canChange: boolean;
  acting: string | null;
  busy: boolean;
  onList: () => void;
  onUnlist: () => void;
  onKind: (kind: string) => void;
  onFollow: () => void;
}) {
  const following = Boolean(profile.viewer?.following);
  return (
    <section class="panel" aria-label="The post’s author">
      <div class="post-head">
        <Avatar who={profile} />
        <div class="post-who">
          <div class="name">{profile.displayName || profile.handle}</div>
          <div class="handle">@{profile.handle}</div>
        </div>
      </div>
      {!listed ? <p class="quiet">Reading…</p> : (
        <>
          <div class="row">
            <span class="label quiet">Our follow list</span>
            <span>{listed.followed ? `On it since ${listed.addedAt ? day(listed.addedAt) : 'before'}` : 'Not on it'}</span>
          </div>
          {listed.followed ? (
            <div class="row">
              <label class="label quiet" for="kind">Kind</label>
              <select id="kind" value={listed.kind ?? 'other'} disabled={!canChange || busy} onChange={e => onKind((e.target as HTMLSelectElement).value)}>
                {listed.kinds.map(kind => <option key={kind} value={kind}>{kindName(kind)}</option>)}
              </select>
            </div>
          ) : null}
          <button class="button block" disabled={!canChange || busy} onClick={listed.followed ? onUnlist : onList}>
            {listed.followed ? 'Remove from follow list' : 'Add to follow list'}
          </button>
          <p class="small quiet">
            {canChange ? 'Private. Nobody on Bluesky sees the list or the kind.' : 'Your account can read the follow list and can’t change it.'}
          </p>
        </>
      )}
      <hr />
      <button class="button block" disabled={!acting || busy} aria-pressed={following} onClick={onFollow}>
        <Icon name="userPlus" />{following ? 'Unfollow on Bluesky' : 'Follow on Bluesky'}
      </button>
      <p class="small quiet">{acting ? `Public, as @${acting}.` : 'Add a Bluesky account to follow from it.'}</p>
    </section>
  );
}
