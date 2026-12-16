// What the page asks the service for: the channels and their definitions, a
// channel's posts as pointers with their scores and marks, why a post scored
// as it did, marking, and what the service has counted of an account.
import { type Config, signOut, token } from './signin';

export type View = 'in' | 'outside';
export type Mark = 'more' | 'less' | null;

/** Why a post was scored at all: what its author's counts say, or the random draw. */
export type Gate = 'publisher' | 'attention' | 'draw';

export type Entry = { post: string; by: string; at: string; why: Gate; score: number; closeness: number; mark: Mark };

export type Agreement = { markedLess: number; lessLeftOut: number; markedMore: number; moreKept: number };
export type Count = { all: number; unmarked: number };

export type Channel = {
  key: string; name: string; belongs: string[]; doesNotBelong: string[]; line: number; minCloseness: number;
  posts: number; justOutside: number; agreement: Agreement; rescoring: boolean;
};

export type Channels = { scoring: boolean; margin: number; channels: Channel[] };

export type Definition = { name: string; belongs: string[]; doesNotBelong: string[]; line: number; minCloseness: number };

export type PostsPage = { posts: Entry[]; cursor: string | null; counts: Record<View, Count>; agreement: Agreement; rescoring: boolean };

export type Near = { post: string | null; sentence: string | null; similarity: number; markedAt: string | null };
export type Why = {
  scored: boolean; why?: Gate | null; score?: number | null; now?: number; closeness?: number; line: number; minCloseness: number;
  belongs: Near[]; doesNotBelong: Near[];
};

export type Counted = {
  counted: boolean; countingSince: string | null; halfLifeDays: number; drawOneIn: number;
  why?: Gate | null; posts?: number; originals?: number; linked?: number; site?: string | null; oneSite?: number; responsesADay?: number;
  needs?: { posts: number; originals: number; links: number; oneSite: number; responsesADay: number };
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

  channels = () => this.json<Channels>('channels');

  setChannel = (channel: string, to: Definition) =>
    this.json<Channel>('channel', { method: 'PUT', body: JSON.stringify({ channel, ...to }) });

  posts = (channel: string, view: View, unmarked: boolean, cursor?: string | null) =>
    this.json<PostsPage>('posts?' + new URLSearchParams({ channel, view, unmarked: String(unmarked), ...(cursor ? { cursor } : {}) }));

  why = (channel: string, post: string) => this.json<Why>('why?' + new URLSearchParams({ channel, post }));

  mark = (channel: string, post: string, mark: Mark) =>
    this.json<{ post: string; mark: Mark; agreement: Agreement }>('marks', { method: 'POST', body: JSON.stringify({ channel, post, mark: mark ?? 'none' }) });

  account = (did: string) => this.json<Counted>('account?' + new URLSearchParams({ did }));

  linkCard = (url: string) => this.json<LinkCard>('link-card?' + new URLSearchParams({ url }));

  linkCardImage = async (url: string) => (await this.call('link-card/image?' + new URLSearchParams({ url }))).blob();
}
