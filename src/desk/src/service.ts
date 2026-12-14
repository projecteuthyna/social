// What the page asks the service for: the feed's posts as pointers with their
// scores and marks, why a post scored as it did, marking, and the follow list.
import { type Config, signOut, token } from './signin';

export type View = 'euthyna' | 'not' | 'borderline';
export type Mark = 'more' | 'less' | null;

export type Entry = {
  post: string;
  by: { did: string; handle: string | null; name: string | null; kind: string };
  repost: string | null;
  at: string;
  score: number | null;
  verdict: 'kept' | 'left out' | 'always kept' | 'waiting' | 'nothing to score';
  mark: Mark;
};

export type Agreement = { markedLess: number; lessLeftOut: number; markedMore: number; moreKept: number };
export type Count = { all: number; unmarked: number };

export type FeedPage = {
  posts: Entry[];
  cursor: string | null;
  line: number;
  margin: number;
  scoring: boolean;
  counts: Record<View, Count>;
  agreement: Agreement;
};

export type Near = { post: string | null; topicLine: string | null; similarity: number; markedAt: string | null };
export type Why = { scored: boolean; score?: number | null; now?: number; line: number; belongs: Near[]; doesNotBelong: Near[] };

export type Listed = {
  followed: boolean; did: string | null; handle: string | null; name: string | null; kind: string | null; addedAt: string | null;
  kinds: string[];
};

export type LinkCard = { url: string; title: string; description: string; image: string | null };

/** The person has to sign in to the service again. */
export class SignedOut extends Error {}

/** The person is signed in, and their account doesn't hold the role this takes. */
export class NotAllowed extends Error {}

export class Service {
  constructor(private readonly config: Config) {}

  private async call(path: string, init: RequestInit = {}): Promise<Response> {
    const bearer = await token(this.config);
    if (!bearer) {
      throw new SignedOut('Sign in to the Social Desk again.');
    }
    const response = await fetch(`/desk/api/${path}`, {
      ...init,
      headers: { ...(init.body ? { 'Content-Type': 'application/json' } : {}), Authorization: `Bearer ${bearer}` },
    });
    if (response.status === 401) {
      signOut();
      throw new SignedOut('Sign in to the Social Desk again.');
    }
    if (response.status === 403) {
      throw new NotAllowed('Your account doesn’t have the role this takes.');
    }
    if (!response.ok) {
      const said = (await response.json().catch(() => null)) as { error?: string } | null;
      throw new Error(said?.error ?? `The service answered ${response.status}.`);
    }
    return response;
  }

  private async json<T>(path: string, init?: RequestInit): Promise<T> {
    return (await (await this.call(path, init)).json()) as T;
  }

  me = () => this.json<{ name: string | null; canChange: boolean }>('me');

  feed = (view: View, unmarked: boolean, cursor?: string | null) =>
    this.json<FeedPage>('feed?' + new URLSearchParams({ view, unmarked: String(unmarked), ...(cursor ? { cursor } : {}) }));

  why = (post: string) => this.json<Why>('why?' + new URLSearchParams({ post }));

  mark = (post: string, mark: Mark) =>
    this.json<{ post: string; mark: Mark; agreement: Agreement }>('marks', { method: 'POST', body: JSON.stringify({ post, mark: mark ?? 'none' }) });

  account = (did: string) => this.json<Listed>('account?' + new URLSearchParams({ did }));

  follow = (did: string, kind?: string) => this.json<Listed>('follows', { method: 'PUT', body: JSON.stringify({ did, kind }) });

  unfollow = (did: string) => this.json<Listed>('follows?' + new URLSearchParams({ did }), { method: 'DELETE' });

  linkCard = (url: string) => this.json<LinkCard>('link-card?' + new URLSearchParams({ url }));

  linkCardImage = async (url: string) => (await this.call('link-card/image?' + new URLSearchParams({ url }))).blob();
}
