// The Bluesky client's one screen: a channel's posts, the ones in it and the
// ones that just missed it, each with its public acts and its training marks,
// and beside the selected post why it is here, who wrote it and what the
// channel is for.
import type { AppBskyActorDefs } from '@atproto/api';
import { useCallback, useEffect, useRef, useState } from 'preact/hooks';
import { type Bluesky, words } from './bluesky';
import { Composer, type Draft } from './composer';
import { Icon } from './icons';
import { Modal } from './modal';
import { AccountPanel, ChannelEditor, ChannelPanel, gateName, score, WhyPanel } from './panel';
import { Actions, type Acts, Avatar, Body, Head, type Post, recordOf } from './post';
import { type Channels, type Counted, type Definition, type Entry, type Mark, NotAllowed, type PostsPage, type Service, SignedOut, type View, type Why } from './service';
import { type Config, signOut } from './signin';
import { Thread } from './thread';

const VIEWS: { id: View; name: string; about: string }[] = [
  { id: 'in', name: 'In the channel', about: 'The posts the scoring puts in the channel. Mark the ones that don’t belong.' },
  { id: 'outside', name: 'Just outside', about: 'The posts that just missed the channel. Mark the ones that belong.' },
];

type Profile = AppBskyActorDefs.ProfileViewDetailed | AppBskyActorDefs.ProfileViewBasic;

export function App({ config, service, bluesky, me }: {
  config: Config; service: Service; bluesky: Bluesky; me: { name: string | null; canChange: boolean };
}) {
  const [view, setView] = useState<View>('in');
  const [unmarkedOnly, setUnmarkedOnly] = useState(false);
  const [channels, setChannels] = useState<Channels | null>(null);
  const [key, setKey] = useState<string | null>(null);
  const [editing, setEditing] = useState(false);
  const [page, setPage] = useState<PostsPage | null>(null);
  const [loading, setLoading] = useState(false);
  const [posts, setPosts] = useState<Record<string, Post | null>>({});
  const [selected, setSelected] = useState<string | null>(null);
  const [why, setWhy] = useState<Why | null>(null);
  const [snippets, setSnippets] = useState<Record<string, string>>({});
  const [profile, setProfile] = useState<Profile | null>(null);
  const [counted, setCounted] = useState<Counted | null>(null);
  const [draft, setDraft] = useState<Draft | null>(null);
  const [thread, setThread] = useState<string | null>(null);
  const [menu, setMenu] = useState(false);
  const [adding, setAdding] = useState(false);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState<string | null>(bluesky.trouble);
  // Counts up when the chosen account or what it did changes, so what is read as that account is read again.
  const [version, setVersion] = useState(0);
  const loaded = useRef(0);

  const acting = bluesky.current?.account ?? null;

  const fail = useCallback((what: string, e: unknown) => {
    if (e instanceof SignedOut) {
      location.reload();
      return;
    }
    setNotice(e instanceof NotAllowed ? e.message : `${what}: ${words(e)}`);
  }, []);

  /** Reads posts from Bluesky, 25 at a time. A post Bluesky no longer has is kept as null. */
  const hydrate = useCallback(async (uris: string[]) => {
    for (let i = 0; i < uris.length; i += 25) {
      const batch = uris.slice(i, i + 25);
      try {
        const { data } = await bluesky.reader.getPosts({ uris: batch });
        const found = Object.fromEntries(data.posts.map(post => [post.uri, post]));
        setPosts(now => ({ ...now, ...Object.fromEntries(batch.map(uri => [uri, found[uri] ?? null])) }));
      } catch (e) {
        fail('Bluesky didn’t give the posts', e);
        return;
      }
    }
  }, [bluesky, fail]);

  const readChannels = useCallback(async () => {
    try {
      const read = await service.channels();
      setChannels(read);
      setKey(now => (now && read.channels.some(c => c.key === now) ? now : read.channels[0]?.key ?? null));
    } catch (e) {
      fail('The service didn’t give the channels', e);
    }
  }, [service, fail]);

  useEffect(() => {
    void readChannels();
  }, []);

  const channel = channels?.channels.find(c => c.key === key) ?? null;

  const load = useCallback(async (more: boolean) => {
    if (!key) {
      return;
    }
    const turn = ++loaded.current;
    setLoading(true);
    try {
      const read = await service.posts(key, view, unmarkedOnly, more ? page?.cursor : null);
      if (turn !== loaded.current) {
        return;
      }
      setPage(now => (more && now ? { ...read, posts: [...now.posts, ...read.posts.filter(p => !now.posts.some(n => n.post === p.post))] } : read));
      if (!more) {
        setSelected(read.posts[0]?.post ?? null);
      }
      void hydrate(read.posts.map(p => p.post));
    } catch (e) {
      fail('The service didn’t give the channel’s posts', e);
    } finally {
      if (turn === loaded.current) {
        setLoading(false);
      }
    }
  }, [service, key, view, unmarkedOnly, page?.cursor, hydrate, fail]);

  useEffect(() => {
    setPage(null);
    void load(false);
  }, [key, view, unmarkedOnly]);

  // Another account sees its own likes, reposts and follows on the same posts.
  useEffect(() => {
    if (version > 0 && page) {
      void hydrate(page.posts.map(p => p.post));
    }
  }, [acting?.did]);

  const entry = page?.posts.find(p => p.post === selected) ?? null;
  const post = selected ? posts[selected] ?? null : null;

  // Beside the selected post: why it scored as it did, and its author.
  useEffect(() => {
    setWhy(null);
    if (!selected || !key) {
      return;
    }
    let current = true;
    service.why(key, selected).then(async read => {
      if (!current) {
        return;
      }
      setWhy(read);
      const examples = [...read.belongs, ...read.doesNotBelong].map(n => n.post).filter((u): u is string => Boolean(u) && !(u! in snippets));
      if (examples.length) {
        const { data } = await bluesky.reader.getPosts({ uris: examples.slice(0, 25) });
        setSnippets(now => ({ ...now, ...Object.fromEntries(data.posts.map(p => [p.uri, recordOf(p).text.slice(0, 140) || 'A post without words'])) }));
      }
    }).catch(e => current && fail('The service didn’t say why', e));
    return () => { current = false; };
  }, [selected, page?.agreement.markedLess, page?.agreement.markedMore]);

  const author = post?.author.did ?? null;
  useEffect(() => {
    setProfile(post?.author ?? null);
    setCounted(null);
    if (!author) {
      return;
    }
    let current = true;
    service.account(author).then(read => current && setCounted(read)).catch(e => current && fail('The service didn’t give the account’s counts', e));
    bluesky.reader.getProfile({ actor: author }).then(read => current && setProfile(read.data)).catch(() => {});
    return () => { current = false; };
  }, [author, version]);

  /** The chosen account's agent, or the dialog that adds one. */
  const agent = () => {
    if (!bluesky.current) {
      setAdding(true);
      return null;
    }
    return bluesky.current.agent;
  };

  const patch = (uri: string, change: (post: Post) => Post) =>
    setPosts(now => (now[uri] ? { ...now, [uri]: change(now[uri]!) } : now));

  const publicAct = async (what: string, run: () => Promise<void>) => {
    setBusy(true);
    try {
      await run();
      setVersion(v => v + 1);
    } catch (e) {
      fail(`Bluesky didn’t take the ${what}`, e);
    } finally {
      setBusy(false);
    }
  };

  const acts: Acts = {
    reply: to => agent() && setDraft({ kind: 'reply', to }),
    quote: of => agent() && setDraft({ kind: 'quote', of }),
    like: on => {
      const as = agent();
      if (!as) {
        return;
      }
      void publicAct('like', async () => {
        if (on.viewer?.like) {
          await as.deleteLike(on.viewer.like);
          patch(on.uri, p => ({ ...p, likeCount: Math.max(0, (p.likeCount ?? 1) - 1), viewer: { ...p.viewer, like: undefined } }));
        } else {
          const made = await as.like(on.uri, on.cid);
          patch(on.uri, p => ({ ...p, likeCount: (p.likeCount ?? 0) + 1, viewer: { ...p.viewer, like: made.uri } }));
        }
      });
    },
    repost: on => {
      const as = agent();
      if (!as) {
        return;
      }
      void publicAct('repost', async () => {
        if (on.viewer?.repost) {
          await as.deleteRepost(on.viewer.repost);
          patch(on.uri, p => ({ ...p, repostCount: Math.max(0, (p.repostCount ?? 1) - 1), viewer: { ...p.viewer, repost: undefined } }));
        } else {
          const made = await as.repost(on.uri, on.cid);
          patch(on.uri, p => ({ ...p, repostCount: (p.repostCount ?? 0) + 1, viewer: { ...p.viewer, repost: made.uri } }));
        }
      });
    },
    thread: of => setThread(of.uri),
  };

  const followOnBluesky = () => {
    const as = agent();
    if (!as || !profile) {
      return;
    }
    void publicAct('follow', async () => {
      if (profile.viewer?.following) {
        await as.deleteFollow(profile.viewer.following);
      } else {
        await as.follow(profile.did);
      }
    });
  };

  /** A training mark: private, kept by our service, and never an act on Bluesky. */
  const mark = async (uri: string, to: Mark) => {
    const was = page?.posts.find(p => p.post === uri)?.mark ?? null;
    if (!page || !key || was === to || !me.canChange) {
      return;
    }
    const set = (value: Mark, agreement?: PostsPage['agreement']) => setPage(now => now && {
      ...now,
      agreement: agreement ?? now.agreement,
      posts: now.posts.map(p => (p.post === uri ? { ...p, mark: value } : p)),
      counts: { ...now.counts, [view]: { ...now.counts[view], unmarked: now.counts[view].unmarked + (value ? 0 : 1) - (now.posts.find(p => p.post === uri)?.mark ? 0 : 1) } },
    });
    set(to);
    try {
      const kept = await service.mark(key, uri, to);
      set(kept.mark, kept.agreement);
    } catch (e) {
      set(was);
      fail('The mark wasn’t kept', e);
    }
  };

  const saveChannel = async (to: Definition) => {
    if (!key) {
      return;
    }
    await service.setChannel(key, to);
    setEditing(false);
    await readChannels();
    void load(false);
  };

  // The keys: J and K move, M and L mark, U takes a mark back, R replies, O opens the thread.
  const keys = useRef<(e: KeyboardEvent) => void>(() => {});
  keys.current = e => {
    const typing = (e.target as HTMLElement | null)?.closest('input, textarea, select, dialog');
    if (typing || e.metaKey || e.ctrlKey || e.altKey || !page) {
      return;
    }
    const at = page.posts.findIndex(p => p.post === selected);
    const move = (to: number) => {
      const next = page.posts[Math.max(0, Math.min(page.posts.length - 1, to))];
      if (next) {
        setSelected(next.post);
        document.getElementById(`post-${next.post}`)?.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
      }
    };
    switch (e.key.toLowerCase()) {
      case 'j': move(at + 1); break;
      case 'k': move(at - 1); break;
      case 'm': selected && void mark(selected, 'more'); break;
      case 'l': selected && void mark(selected, 'less'); break;
      case 'u': selected && void mark(selected, null); break;
      case 'r': post && acts.reply(post); break;
      case 'o': post && setThread(post.uri); break;
      default: return;
    }
    e.preventDefault();
  };
  useEffect(() => {
    const heard = (e: KeyboardEvent) => keys.current(e);
    window.addEventListener('keydown', heard);
    return () => window.removeEventListener('keydown', heard);
  }, []);

  const current = VIEWS.find(v => v.id === view)!;
  const agreement = page?.agreement;
  const marked = agreement ? agreement.markedLess + agreement.markedMore : 0;

  return (
    <div class="desk">
      <header class="top">
        <span class="title-sm">Social Desk</span>
        <span class="quiet">Bluesky</span>
        <span class="grow" />
        <div class="menu-anchor">
          <button class="account" aria-haspopup="true" aria-expanded={menu} onClick={() => setMenu(open => !open)}>
            {acting ? <Avatar who={acting} size={32} /> : <span class="avatar avatar-letter" aria-hidden="true" style={{ width: '32px', height: '32px' }}>?</span>}
            <span class="account-words">
              <span class="tiny quiet">{acting ? 'Acting on Bluesky as' : 'Not acting on Bluesky'}</span>
              <span class="handle strong">{acting ? `@${acting.handle}` : 'Add an account'}</span>
            </span>
            <Icon name="caretDown" size={16} />
          </button>
          {menu ? (
            <div class="menu" role="menu">
              {bluesky.accounts.map(account => (
                <button
                  key={account.did} role="menuitemradio" aria-checked={account.did === acting?.did} class="menu-item"
                  onClick={async () => { setMenu(false); await bluesky.choose(account.did); setNotice(bluesky.trouble); setVersion(v => v + 1); }}>
                  <Avatar who={account} size={24} /><span class="handle strong">@{account.handle}</span>
                  {account.did === acting?.did ? <span class="chip">Acting</span> : null}
                </button>
              ))}
              <button role="menuitem" class="menu-item" onClick={() => { setMenu(false); setAdding(true); }}><Icon name="plus" />Add a Bluesky account</button>
              {acting ? (
                <button role="menuitem" class="menu-item" onClick={async () => { setMenu(false); await bluesky.remove(acting.did); setVersion(v => v + 1); }}>
                  <Icon name="x" />Remove @{acting.handle} from this browser
                </button>
              ) : null}
              <hr />
              <div class="menu-note small quiet">Signed in to the Social Desk{me.name ? ` as ${me.name}` : ''}.</div>
              <button role="menuitem" class="menu-item" onClick={() => { signOut(); location.reload(); }}>Sign out of the Social Desk</button>
            </div>
          ) : null}
        </div>
        <button class="button primary" onClick={() => agent() && setDraft({ kind: 'post' })}><Icon name="pencil" />New post</button>
      </header>

      <main class="main">
        <div class="heading">
          <h1 class="title-xl">{channel?.name ?? 'Channels'}</h1>
          {channels && channels.channels.length > 1 ? (
            <select aria-label="Channel" value={key ?? ''} onChange={e => setKey((e.target as HTMLSelectElement).value)}>
              {channels.channels.map(c => <option key={c.key} value={c.key}>{c.name}</option>)}
            </select>
          ) : null}
        </div>
        <p class="quiet lead">{current.about}</p>
        <div class="bar">
          <nav aria-label="Views" class="tabs">
            {VIEWS.map(v => (
              <button key={v.id} class={`tab ${v.id === view ? 'on' : ''}`} aria-current={v.id === view ? 'page' : undefined} onClick={() => setView(v.id)}>
                {v.name}<span class="value quiet">{page ? page.counts[v.id].all : ''}</span>
              </button>
            ))}
          </nav>
          <span class="grow" />
          <label class="check">
            <input type="checkbox" checked={unmarkedOnly} onChange={e => setUnmarkedOnly((e.target as HTMLInputElement).checked)} />
            Only posts not yet marked <span class="value quiet">{page ? page.counts[view].unmarked : ''}</span>
          </label>
        </div>

        {notice ? (
          <div class="notice" role="alert">
            <Icon name="warning" /><span>{notice}</span><span class="grow" />
            <button class="link" onClick={() => setNotice(null)}>Dismiss</button>
          </div>
        ) : null}

        <div class="columns">
          <section aria-label="Posts" class="posts">
            {channels && !channels.scoring ? <div class="strip">This copy of the service has no scoring model, so it scores no posts.</div> : null}
            {channels && channels.scoring && !channel ? <div class="strip">The service has no channel yet. It makes the first within a minute of starting.</div> : null}
            {agreement ? (
              <div class="strip">
                <span>{marked ? `The scoring agrees with ${agreement.lessLeftOut + agreement.moreKept} of the ${marked} marked posts.` : 'No post is marked yet.'}</span>
                <span class="grow" />
                {marked ? <span class="small quiet">{agreement.lessLeftOut} of {agreement.markedLess} Less · {agreement.moreKept} of {agreement.markedMore} More</span> : null}
              </div>
            ) : null}
            {!page && loading ? <p class="quiet">Reading the channel…</p> : null}
            {page && !page.posts.length ? <p class="quiet">No posts here{unmarkedOnly ? ' that aren’t marked' : ''}.</p> : null}
            {page?.posts.map(item => (
              <ChannelPost
                key={item.post} item={item} post={posts[item.post]} selected={item.post === selected} acts={acts} busy={busy}
                canMark={me.canChange} onSelect={() => setSelected(item.post)} onMark={to => void mark(item.post, to)} />
            ))}
            {page?.cursor ? <button class="button block" disabled={loading} onClick={() => void load(true)}>{loading ? 'Reading…' : 'Show older posts'}</button> : null}
          </section>

          <aside class="side">
            {entry ? <WhyPanel why={why} snippets={snippets} about={post ? recordOf(post).text.slice(0, 80) || 'a post without words' : '…'} /> : null}
            {profile ? <AccountPanel profile={profile} counted={counted} acting={acting?.handle ?? null} busy={busy} onFollow={followOnBluesky} /> : null}
            {channel ? <ChannelPanel channel={channel} canChange={me.canChange} onEdit={() => setEditing(true)} /> : null}
            <dl class="keys" aria-label="Keys">
              {[['J', 'next'], ['K', 'previous'], ['M', 'more'], ['L', 'less'], ['U', 'undo'], ['R', 'reply'], ['O', 'open thread']].map(([key, does]) => (
                <div key={key}><dt><kbd>{key}</kbd></dt><dd>{does}</dd></div>
              ))}
            </dl>
          </aside>
        </div>
      </main>

      {draft && bluesky.current ? (
        <Composer
          draft={draft} account={bluesky.current.account} agent={bluesky.current.agent} service={service}
          onClose={() => setDraft(null)} onPosted={() => { setDraft(null); setVersion(v => v + 1); }} />
      ) : null}
      {thread ? (
        <Thread uri={thread} reader={bluesky.reader} acts={{ ...acts, thread: undefined }} busy={busy} version={version} onClose={() => setThread(null)} onOpen={setThread} />
      ) : null}
      {editing && channel ? <ChannelEditor channel={channel} onSave={saveChannel} onClose={() => setEditing(false)} /> : null}
      {adding ? <AddAccount bluesky={bluesky} onClose={() => setAdding(false)} /> : null}
    </div>
  );
}

function ChannelPost({ item, post, selected, acts, busy, canMark, onSelect, onMark }: {
  item: Entry; post: Post | null | undefined; selected: boolean; acts: Acts; busy: boolean; canMark: boolean;
  onSelect: () => void; onMark: (to: Mark) => void;
}) {
  const stop = (run: () => void) => (e: Event) => {
    e.stopPropagation();
    run();
  };
  return (
    <article id={`post-${item.post}`} class={`card post ${selected ? 'selected' : ''}`} aria-current={selected ? 'true' : undefined} onClick={onSelect}>
      <div class="post-main">
        {post === undefined ? <p class="quiet">Reading the post from Bluesky…</p> : null}
        {post === null ? <p class="quiet">Bluesky no longer has this post.</p> : null}
        {post ? (
          <>
            <Head post={post} right={<span class="chip">{gateName(item.why)}</span>} />
            <Body post={post} />
            <Actions post={post} acts={acts} busy={busy} />
          </>
        ) : null}
      </div>
      <div class="training">
        <span class="label quiet strong">Training</span>
        <button class={`button ${item.mark === 'less' ? 'marked' : ''}`} aria-pressed={item.mark === 'less'} disabled={!canMark} onClick={stop(() => onMark(item.mark === 'less' ? null : 'less'))}>
          <Icon name={item.mark === 'less' ? 'thumbsDownFill' : 'thumbsDown'} />Less
        </button>
        <button class={`button ${item.mark === 'more' ? 'marked' : ''}`} aria-pressed={item.mark === 'more'} disabled={!canMark} onClick={stop(() => onMark(item.mark === 'more' ? null : 'more'))}>
          <Icon name={item.mark === 'more' ? 'thumbsUpFill' : 'thumbsUp'} />More
        </button>
        {item.mark ? (
          <span class="small quiet">Marked {item.mark === 'more' ? 'More' : 'Less'}. <button class="link" onClick={stop(() => onMark(null))}>Undo</button></span>
        ) : null}
        <span class="grow" />
        <span class="small quiet">Score <span class="value strong">{score(item.score)}</span></span>
        <span class="small quiet">Closeness <span class="value strong">{item.closeness.toFixed(2)}</span></span>
      </div>
    </article>
  );
}

function AddAccount({ bluesky, onClose }: { bluesky: Bluesky; onClose: () => void }) {
  const [handle, setHandle] = useState('');
  const [going, setGoing] = useState(false);
  const [trouble, setTrouble] = useState<string | null>(null);
  const go = async () => {
    setGoing(true);
    setTrouble(null);
    try {
      await bluesky.add(handle);
    } catch (e) {
      setTrouble(`Bluesky couldn’t start the sign-in: ${words(e)}`);
      setGoing(false);
    }
  };
  return (
    <Modal title="Add a Bluesky account" onClose={onClose}>
      <form class="composer" onSubmit={e => { e.preventDefault(); void go(); }}>
        <p class="quiet">
          You sign in on Bluesky’s own page and come back here. The account then stays in this browser, and what you do as it
          (posts, replies, likes, reposts, follows) is public on Bluesky.
        </p>
        <label class="label" for="handle">The account’s handle</label>
        <input id="handle" type="text" autocomplete="username" autocapitalize="none" spellcheck={false} placeholder="example.bsky.social"
          value={handle} onInput={e => setHandle((e.target as HTMLInputElement).value)} />
        {trouble ? <p class="trouble" role="alert">{trouble}</p> : null}
        <div class="composer-foot">
          <span class="grow" />
          <button type="button" class="button" onClick={onClose}>Cancel</button>
          <button type="submit" class="button primary" disabled={!handle.trim() || going}>{going ? 'Going to Bluesky…' : 'Continue on Bluesky'}</button>
        </div>
      </form>
    </Modal>
  );
}
