// A post with what it answers above it and its replies below, read from Bluesky.
import type { Agent } from '@atproto/api';
import { useEffect, useState } from 'preact/hooks';
import { words } from './bluesky';
import { Modal } from './modal';
import { Actions, type Acts, Body, Head, type Post } from './post';

type Node = { $type?: string; post?: Post; parent?: Node; replies?: Node[] };

export function Thread({ uri, reader, acts, busy, version, onClose, onOpen }: {
  uri: string; reader: Agent; acts: Acts; busy: boolean; version: number; onClose: () => void; onOpen: (uri: string) => void;
}) {
  const [thread, setThread] = useState<Node | null>(null);
  const [trouble, setTrouble] = useState<string | null>(null);
  useEffect(() => {
    let current = true;
    reader.getPostThread({ uri, depth: 1, parentHeight: 20 })
      .then(answer => { if (current) { setThread(answer.data.thread as Node); setTrouble(null); } })
      .catch(e => { if (current) { setTrouble(`Bluesky didn’t give the thread: ${words(e)}`); } });
    return () => { current = false; };
  }, [uri, reader, version]);

  const above: Post[] = [];
  for (let up = thread?.parent; up?.post; up = up.parent) {
    above.unshift(up.post);
  }
  const one = (post: Post, focus: boolean) => (
    <article key={post.uri} class={`thread-post ${focus ? 'focus' : ''}`} onClick={focus ? undefined : () => onOpen(post.uri)}>
      <Head post={post} />
      <Body post={post} />
      <Actions post={post} acts={acts} busy={busy} />
    </article>
  );
  return (
    <Modal title="Thread" onClose={onClose} wide>
      <div class="thread">
        {trouble ? <p class="trouble" role="alert">{trouble}</p> : null}
        {!thread && !trouble ? <p class="quiet">Reading the thread…</p> : null}
        {thread && !thread.post ? <p class="quiet">Bluesky no longer has this post.</p> : null}
        {above.map(post => one(post, false))}
        {thread?.post ? one(thread.post, true) : null}
        {(thread?.replies ?? []).filter(reply => reply.post).map(reply => one(reply.post!, false))}
        {thread?.post && !(thread.replies ?? []).length ? <p class="quiet small">No replies.</p> : null}
      </div>
    </Modal>
  );
}
