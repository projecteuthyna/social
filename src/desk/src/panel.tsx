// Beside the selected post: why the scoring put it where it is, the account
// that wrote it and what the service has counted of it, and what the channel
// is for.
import type { AppBskyActorDefs } from '@atproto/api';
import { useState } from 'preact/hooks';
import { Icon } from './icons';
import { Modal } from './modal';
import { Avatar, day } from './post';
import type { Channel, Counted, Definition, Gate, Why } from './service';

const GATES: Record<Gate, string> = { publisher: 'Publisher', attention: 'Draws attention', draw: 'Random draw' };

export function gateName(why: Gate): string {
  return GATES[why] ?? why;
}

export function score(value: number): string {
  return `${value < 0 ? '−' : '+'}${Math.abs(value).toFixed(2)}`;
}

export function WhyPanel({ why, snippets, about }: { why: Why | null; snippets: Record<string, string>; about: string }) {
  const list = (title: string, more: boolean, examples: Why['belongs']) => (
    <>
      <h3 class="label quiet">{title}</h3>
      <ul class="examples">
        {examples.map((near, i) => (
          <li key={i}>
            <span class="example-text">
              <span class="clamp-1">{near.sentence ?? (near.post ? snippets[near.post] ?? 'A marked post' : '')}</span>
              <span class="small quiet">
                {near.sentence ? 'A sentence of the channel' : `A post marked ${more ? 'More' : 'Less'}${near.markedAt ? `, ${day(near.markedAt)}` : ''}`}
              </span>
            </span>
            <span class="value quiet">{near.similarity.toFixed(2)}</span>
          </li>
        ))}
      </ul>
    </>
  );
  const over = why?.now != null && why.now >= why.line;
  const close = why?.closeness != null && why.closeness >= why.minCloseness;
  return (
    <section class="panel" aria-label="Why this post is here">
      <h2 class="title-md">Why this post is here</h2>
      <p class="small quiet clamp-1">The selected post: {about}</p>
      {!why ? <p class="quiet">Reading…</p> : !why.scored || why.now == null || why.closeness == null ? (
        <p class="quiet">The service no longer holds this post, so it has no score.</p>
      ) : (
        <>
          <p class="why-score">
            <span class="value-lg">{score(why.now)}</span>
            <span class="quiet">Its score: how much closer it is to what belongs than to what doesn’t. {over ? 'At or over' : 'Under'} the line of {why.line.toFixed(2)}.</span>
          </p>
          <p class="why-score">
            <span class="value-lg">{why.closeness.toFixed(2)}</span>
            <span class="quiet">Its closeness to what belongs. {close ? 'At or over' : 'Under'} the least a post needs, {why.minCloseness.toFixed(2)}.</span>
          </p>
          <p>{over && close ? 'Both hold, so the post is in the channel.' : 'A post needs both, so this one is outside the channel.'}</p>
          {why.why ? <p class="small quiet">{GATE_WHY[why.why]}</p> : null}
          <hr />
          {list('Closest to, of what belongs', true, why.belongs)}
          <hr />
          {list('Closest to, of what does not belong', false, why.doesNotBelong)}
        </>
      )}
    </section>
  );
}

const GATE_WHY: Record<Gate, string> = {
  publisher: 'It was scored because its author posts like a publisher.',
  attention: 'It was scored because its author’s posts draw replies, quotes and reposts.',
  draw: 'It was scored as one of the few posts drawn at random from every other account.',
};

function share(part: number | undefined, whole: number | undefined): string {
  return whole && part != null ? `${Math.round((100 * part) / whole)}%` : 'none';
}

export function AccountPanel({ profile, counted, acting, busy, onFollow }: {
  profile: AppBskyActorDefs.ProfileViewDetailed | AppBskyActorDefs.ProfileViewBasic;
  counted: Counted | null;
  acting: string | null;
  busy: boolean;
  onFollow: () => void;
}) {
  const following = Boolean(profile.viewer?.following);
  const row = (name: string, value: string, needs?: string) => (
    <div class="count-row">
      <span class="label quiet">{name}</span>
      <span class="count-value"><span class="value strong">{value}</span>{needs ? <span class="tiny">{needs}</span> : null}</span>
    </div>
  );
  return (
    <section class="panel" aria-label="The post’s author">
      <div class="post-head">
        <Avatar who={profile} />
        <div class="post-who">
          <div class="name">{profile.displayName || profile.handle}</div>
          <div class="handle">@{profile.handle}</div>
        </div>
        {counted?.why ? <span class="chip">{gateName(counted.why)}</span> : null}
      </div>
      {!counted ? <p class="quiet">Reading…</p> : !counted.counted ? (
        <p class="quiet">The service holds no counts for this account, so only a post drawn at random is scored, 1 in {counted.drawOneIn}.</p>
      ) : (
        <>
          <h3 class="label quiet">What we’ve counted</h3>
          {row('Posts', (counted.posts ?? 0).toFixed(1), `a publisher has ${counted.needs?.posts} or more`)}
          {row('Its own, not replies', share(counted.originals, counted.posts), `a publisher: ${share(counted.needs?.originals, 1)} or more`)}
          {row('With a link', share(counted.linked, counted.posts), `a publisher: ${share(counted.needs?.links, 1)} or more`)}
          {row(counted.site ? `Links to ${counted.site}` : 'Links to one site', counted.site ? share(counted.oneSite, 1) : 'none', `a publisher: ${share(counted.needs?.oneSite, 1)} or more`)}
          {row('Responses a day', (counted.responsesADay ?? 0).toFixed(1), `attention is ${counted.needs?.responsesADay} or more`)}
          <p class="small quiet">
            Counts fade: one from {counted.halfLifeDays} days ago counts half.
            {counted.countingSince ? ` Counting began ${day(counted.countingSince)}.` : ''}
            {counted.why ? '' : ` Neither holds, so only a post drawn at random is scored, 1 in ${counted.drawOneIn}.`}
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

export function ChannelPanel({ channel, canChange, onEdit }: { channel: Channel; canChange: boolean; onEdit: () => void }) {
  const list = (title: string, sentences: string[]) => (
    <>
      <h3 class="label quiet">{title}</h3>
      <ul class="sentences">{sentences.map(sentence => <li key={sentence}>{sentence}</li>)}</ul>
    </>
  );
  return (
    <section class="panel" aria-label="What the channel is for">
      <h2 class="title-md">What the channel is for</h2>
      {list('Belongs', channel.belongs)}
      {list('Does not belong', channel.doesNotBelong)}
      <p class="small quiet">
        A post is in the channel with a score of {score(channel.line)} or more and a closeness of {channel.minCloseness.toFixed(2)} or more.
        {channel.rescoring ? ' Its posts are being scored again.' : ''}
      </p>
      <button class="button block" disabled={!canChange} onClick={onEdit}><Icon name="pencil" />Change the channel</button>
      {canChange ? null : <p class="small quiet">Your account can read the channel and can’t change it.</p>}
    </section>
  );
}

const sentences = (text: string) => text.split('\n').map(line => line.trim()).filter(Boolean);

export function ChannelEditor({ channel, onSave, onClose }: { channel: Channel; onSave: (to: Definition) => Promise<void>; onClose: () => void }) {
  const [belongs, setBelongs] = useState(channel.belongs.join('\n'));
  const [doesNot, setDoesNot] = useState(channel.doesNotBelong.join('\n'));
  const [line, setLine] = useState(String(channel.line));
  const [least, setLeast] = useState(String(channel.minCloseness));
  const [saving, setSaving] = useState(false);
  const [trouble, setTrouble] = useState<string | null>(null);
  const numbers = [Number(line), Number(least)];
  const ready = sentences(belongs).length > 0 && sentences(doesNot).length > 0 && numbers.every(n => Number.isFinite(n) && n >= -1 && n <= 1)
    && line.trim() !== '' && least.trim() !== '';
  const save = async () => {
    setSaving(true);
    setTrouble(null);
    try {
      await onSave({ name: channel.name, belongs: sentences(belongs), doesNotBelong: sentences(doesNot), line: Number(line), minCloseness: Number(least) });
    } catch (e) {
      setTrouble(e instanceof Error ? e.message : String(e));
      setSaving(false);
    }
  };
  const text = (id: string, label: string, value: string, set: (to: string) => void) => (
    <>
      <label class="label" for={id}>{label}</label>
      <textarea id={id} class="sentences-edit" rows={8} value={value} onInput={e => set((e.target as HTMLTextAreaElement).value)} />
    </>
  );
  const number = (id: string, label: string, value: string, set: (to: string) => void) => (
    <div class="number">
      <label class="label" for={id}>{label}</label>
      <input id={id} type="text" inputmode="decimal" value={value} onInput={e => set((e.target as HTMLInputElement).value)} />
    </div>
  );
  return (
    <Modal title={`Change ${channel.name}`} wide onClose={onClose}>
      <form class="composer" onSubmit={e => { e.preventDefault(); void save(); }}>
        <p class="quiet">One sentence to a line, up to 12 each. Saving scores the channel’s posts again, which takes a few minutes.</p>
        {text('belongs', 'Belongs', belongs, setBelongs)}
        {text('does-not', 'Does not belong', doesNot, setDoesNot)}
        <div class="numbers">
          {number('line', 'Score a post needs', line, setLine)}
          {number('least', 'Closeness a post needs', least, setLeast)}
        </div>
        {trouble ? <p class="trouble" role="alert">{trouble}</p> : null}
        <div class="composer-foot">
          <span class="grow" />
          <button type="button" class="button" onClick={onClose}>Cancel</button>
          <button type="submit" class="button primary" disabled={!ready || saving}>{saving ? 'Saving…' : 'Save the channel'}</button>
        </div>
      </form>
    </Modal>
  );
}
