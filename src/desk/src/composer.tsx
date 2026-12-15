// Writing a post, a reply or a quote. It goes out on Bluesky as the chosen
// account when the person presses the button, and not before.
import { type Agent, RichText } from '@atproto/api';
import { useEffect, useRef, useState } from 'preact/hooks';
import type { Account } from './bluesky';
import { words } from './bluesky';
import { Modal } from './modal';
import { Avatar, type Post, recordOf, type Ref } from './post';
import type { LinkCard, Service } from './service';

export type Draft = { kind: 'post' } | { kind: 'reply'; to: Post } | { kind: 'quote'; of: Post };

const LIMIT = 300;
const LINK = /https:\/\/[^\s<>"']+[^\s<>"'.,;:!?)]/;

/** A picture small enough for Bluesky to take with a post: under a megabyte. */
async function shrink(picture: Blob): Promise<Blob> {
  const bitmap = await createImageBitmap(picture);
  const scale = Math.min(1, 1200 / bitmap.width);
  const canvas = document.createElement('canvas');
  canvas.width = Math.round(bitmap.width * scale);
  canvas.height = Math.round(bitmap.height * scale);
  canvas.getContext('2d')!.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
  for (const quality of [0.85, 0.7, 0.5]) {
    const made = await new Promise<Blob | null>(done => canvas.toBlob(done, 'image/jpeg', quality));
    if (made && made.size < 950_000) {
      return made;
    }
  }
  throw new Error('The link’s picture is too large for Bluesky.');
}

export function Composer({ draft, account, agent, service, onClose, onPosted }: {
  draft: Draft; account: Account; agent: Agent; service: Service; onClose: () => void; onPosted: () => void;
}) {
  const [text, setText] = useState('');
  const [card, setCard] = useState<LinkCard | null>(null);
  const [cardFor, setCardFor] = useState<string | null>(null);
  const [dropped, setDropped] = useState<string | null>(null);
  const [sending, setSending] = useState(false);
  const [trouble, setTrouble] = useState<string | null>(null);
  const box = useRef<HTMLTextAreaElement>(null);
  useEffect(() => box.current?.focus(), []);

  // A link in a post or a reply shows its page's card, as it does on Bluesky. A quote carries the quoted post instead.
  const link = draft.kind === 'quote' ? null : text.match(LINK)?.[0] ?? null;
  useEffect(() => {
    if (!link || link === dropped) {
      setCard(null);
      setCardFor(null);
      return;
    }
    const wait = setTimeout(async () => {
      try {
        const read = await service.linkCard(link);
        setCard(read);
        setCardFor(link);
      } catch {
        setCard(null);
        setCardFor(link);
      }
    }, 600);
    return () => clearTimeout(wait);
  }, [link, dropped]);

  const length = new RichText({ text }).graphemeLength;
  const target = draft.kind === 'reply' ? draft.to : draft.kind === 'quote' ? draft.of : null;
  const title = draft.kind === 'reply' ? 'Reply' : draft.kind === 'quote' ? 'Quote post' : 'New post';

  const send = async () => {
    setSending(true);
    setTrouble(null);
    try {
      const rich = new RichText({ text: text.trim() });
      await rich.detectFacets(agent);
      const record: Record<string, unknown> = { text: rich.text, facets: rich.facets, createdAt: new Date().toISOString(), langs: ['en'] };
      if (draft.kind === 'reply') {
        const parent: Ref = { uri: draft.to.uri, cid: draft.to.cid };
        record.reply = { root: recordOf(draft.to).reply?.root ?? parent, parent };
      }
      if (draft.kind === 'quote') {
        record.embed = { $type: 'app.bsky.embed.record', record: { uri: draft.of.uri, cid: draft.of.cid } };
      } else if (card && cardFor === link) {
        let thumb: unknown;
        if (card.image) {
          // The picture goes with the post if it can; the card still goes without it.
          try {
            const picture = await shrink(await service.linkCardImage(card.image));
            thumb = (await agent.uploadBlob(picture, { encoding: 'image/jpeg' })).data.blob;
          } catch {
            thumb = undefined;
          }
        }
        record.embed = { $type: 'app.bsky.embed.external', external: { uri: card.url, title: card.title, description: card.description, thumb } };
      }
      await agent.post(record as Parameters<Agent['post']>[0]);
      onPosted();
    } catch (e) {
      setTrouble(`Bluesky didn’t take the post: ${words(e)}`);
      setSending(false);
    }
  };

  return (
    <Modal title={title} onClose={onClose}>
      <div class="composer">
        {target ? (
          <div class="well composer-target">
            <span class="small quiet">{draft.kind === 'reply' ? 'Replying to' : 'Quoting'} @{target.author.handle}</span>
            <span class="clamp">{recordOf(target).text}</span>
          </div>
        ) : null}
        <div class="composer-as">
          <Avatar who={account} size={32} />
          <span class="small">Posting publicly on Bluesky as <span class="handle">@{account.handle}</span></span>
        </div>
        <label class="sr-only" for="composer-text">{title}</label>
        <textarea
          id="composer-text" ref={box} rows={6} value={text} placeholder="What do you want to say?"
          onInput={e => setText((e.target as HTMLTextAreaElement).value)}
          onKeyDown={e => { if ((e.metaKey || e.ctrlKey) && e.key === 'Enter' && text.trim() && length <= LIMIT && !sending) { void send(); } }} />
        {card && cardFor === link ? (
          <div class="well composer-card">
            <span class="card-title">{card.title}</span>
            <span class="small quiet clamp">{card.description}</span>
            <button class="link" onClick={() => setDropped(link)}>Post without the link’s card</button>
          </div>
        ) : null}
        {trouble ? <p class="trouble" role="alert">{trouble}</p> : null}
        <div class="composer-foot">
          <span class={`value ${length > LIMIT ? 'over' : ''}`} aria-label={`${length} of ${LIMIT} characters`}>{length} / {LIMIT}</span>
          <span class="grow" />
          <button class="button" onClick={onClose}>Cancel</button>
          <button class="button primary" disabled={!text.trim() || length > LIMIT || sending} onClick={() => void send()}>
            {sending ? 'Posting…' : draft.kind === 'reply' ? 'Reply' : 'Post'}
          </button>
        </div>
      </div>
    </Modal>
  );
}
