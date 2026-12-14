// Bluesky, from the browser. Everything public a person does here (a post, a
// reply, a like, a repost, a follow) goes from this page straight to Bluesky,
// as the account they chose. Each account is added by signing in at its own
// Bluesky server (OAuth); the session that results is kept in this browser and
// never reaches our service.
import { Agent } from '@atproto/api';
import { BrowserOAuthClient, type OAuthSession } from '@atproto/oauth-client-browser';
import type { Config } from './signin';

export type Account = { did: string; handle: string; name?: string; avatar?: string };

const ACCOUNTS = 'desk.bluesky.accounts';
const CURRENT = 'desk.bluesky.current';
const SCOPE = 'atproto transition:generic';

function read(): Account[] {
  try {
    return (JSON.parse(localStorage.getItem(ACCOUNTS) ?? '[]') as Account[]).filter(a => a?.did);
  } catch {
    return [];
  }
}

export class Bluesky {
  private client!: BrowserOAuthClient;

  /** Reads without an account: what anyone can see. Used until an account is chosen. */
  readonly anyone = new Agent('https://public.api.bsky.app');

  /** The account public acts go out as, and its agent. Null when none is chosen. */
  current: { account: Account; agent: Agent } | null = null;

  accounts: Account[] = read();

  /** Why the last account couldn't be used, in words, when it couldn't. */
  trouble: string | null = null;

  async start(config: Config): Promise<void> {
    const local = ['localhost', '127.0.0.1', '[::1]'].includes(location.hostname);
    // On a laptop Bluesky lets a page be its own client; deployed, the service says who the desk is.
    const options = { handleResolver: 'https://bsky.social', onSessionDeleted: (did: string) => this.forget(did) };
    // Bluesky's rule for a laptop client: it is named http://localhost, and comes back to 127.0.0.1.
    const clientId = local
      ? 'http://localhost?' + new URLSearchParams({ redirect_uri: `http://127.0.0.1:${location.port}/desk/`, scope: SCOPE })
      : config.bluesky.clientId;
    this.client = await BrowserOAuthClient.load({ clientId, ...options });

    // A person coming back from adding an account arrives with the answer in the address.
    const answer = this.client.readCallbackParams();
    if (answer) {
      try {
        const arrived = await this.client.initCallback(answer);
        history.replaceState(null, '', '/desk/');
        await this.use(arrived.session);
        return;
      } catch (e) {
        history.replaceState(null, '', '/desk/');
        this.trouble = `Bluesky didn’t finish adding the account: ${words(e)}`;
      }
    }
    const last = localStorage.getItem(CURRENT);
    if (last && this.accounts.some(a => a.did === last)) {
      await this.choose(last);
    }
  }

  /** Sends the person to sign in at the account's own Bluesky server. They come back to this page. */
  async add(handle: string): Promise<void> {
    await this.client.signInRedirect(handle.trim().replace(/^@/, ''), { scope: SCOPE });
  }

  /** Makes an account the one public acts go out as. */
  async choose(did: string): Promise<void> {
    try {
      await this.use(await this.client.restore(did));
      this.trouble = null;
    } catch (e) {
      // The session ran out or was taken back: the account has to be added again.
      const gone = this.accounts.find(a => a.did === did);
      this.forget(did);
      this.trouble = `${gone ? '@' + gone.handle : 'That account'} has to be added again: ${words(e)}`;
    }
  }

  /** Takes an account off this browser, and tells its server the session is over. */
  async remove(did: string): Promise<void> {
    await this.client.revoke(did).catch(() => {});
    this.forget(did);
  }

  private async use(session: OAuthSession): Promise<void> {
    const agent = new Agent(session);
    let account: Account = this.accounts.find(a => a.did === session.did) ?? { did: session.did, handle: session.did };
    try {
      const { data } = await agent.getProfile({ actor: session.did });
      account = { did: data.did, handle: data.handle, name: data.displayName || undefined, avatar: data.avatar };
    } catch {
      // The profile is for show; the session works without it.
    }
    this.accounts = [...this.accounts.filter(a => a.did !== account.did), account].sort((a, b) => a.handle.localeCompare(b.handle));
    localStorage.setItem(ACCOUNTS, JSON.stringify(this.accounts));
    localStorage.setItem(CURRENT, account.did);
    this.current = { account, agent };
  }

  private forget(did: string): void {
    this.accounts = this.accounts.filter(a => a.did !== did);
    localStorage.setItem(ACCOUNTS, JSON.stringify(this.accounts));
    if (this.current?.account.did === did) {
      this.current = null;
      localStorage.removeItem(CURRENT);
    }
  }

  /** The agent to read with: the chosen account's, so its own likes and follows show, or anyone's. */
  get reader(): Agent {
    return this.current?.agent ?? this.anyone;
  }
}

export function words(e: unknown): string {
  return e instanceof Error && e.message ? e.message : 'something went wrong.';
}
