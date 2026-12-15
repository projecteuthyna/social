// Signing in to the service. The person signs in with Entra ID through the
// service's own sign-in endpoints (the ones its MCP clients use), with the
// authorization-code flow and PKCE. The token is kept in this browser and sent
// only to this service.

export type Config = {
  version: string;
  signIn: { clientId: string; scope: string; redirectUri: string };
  bluesky: { clientId: string };
};

type Kept = { access: string; refresh?: string; expires: number };

const KEPT = 'desk.signin';
const PENDING = 'desk.signin.pending';

function base64Url(bytes: Uint8Array): string {
  return btoa(String.fromCharCode(...bytes)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function random(length: number): string {
  return base64Url(crypto.getRandomValues(new Uint8Array(length)));
}

function kept(): Kept | null {
  try {
    return JSON.parse(localStorage.getItem(KEPT) ?? 'null') as Kept | null;
  } catch {
    return null;
  }
}

async function exchange(config: Config, fields: Record<string, string>): Promise<Kept> {
  const response = await fetch('/token', {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({ client_id: config.signIn.clientId, ...fields }),
  });
  const answer = (await response.json()) as { access_token?: string; refresh_token?: string; expires_in?: number; error_description?: string };
  if (!response.ok || !answer.access_token) {
    throw new Error(answer.error_description?.split('\n')[0] ?? 'Signing in did not finish.');
  }
  const now: Kept = {
    access: answer.access_token,
    refresh: answer.refresh_token ?? fields.refresh_token,
    expires: Date.now() + (answer.expires_in ?? 3600) * 1000,
  };
  localStorage.setItem(KEPT, JSON.stringify(now));
  return now;
}

/** Sends the person to sign in. They come back to /desk/signin. */
export async function signIn(config: Config): Promise<never> {
  const verifier = random(48);
  const state = random(16);
  const challenge = base64Url(new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier))));
  sessionStorage.setItem(PENDING, JSON.stringify({ verifier, state }));
  location.assign('/authorize?' + new URLSearchParams({
    redirect_uri: config.signIn.redirectUri, state, code_challenge: challenge, code_challenge_method: 'S256',
  }));
  return new Promise<never>(() => {});
}

/** Whether this page load is the person coming back from signing in. */
export function returning(): boolean {
  return location.pathname === '/desk/signin';
}

/** Finishes a sign-in: trades the code for a token, and puts the page's address back. */
export async function finishSignIn(config: Config): Promise<void> {
  const query = new URLSearchParams(location.search);
  const pending = JSON.parse(sessionStorage.getItem(PENDING) ?? 'null') as { verifier: string; state: string } | null;
  sessionStorage.removeItem(PENDING);
  history.replaceState(null, '', '/desk/');
  if (query.get('error')) {
    throw new Error(query.get('error_description')?.split('\n')[0] ?? 'Signing in was refused.');
  }
  const code = query.get('code');
  if (!code || !pending || query.get('state') !== pending.state) {
    throw new Error('That sign-in was not started from this page. Try again.');
  }
  await exchange(config, {
    grant_type: 'authorization_code', code, redirect_uri: config.signIn.redirectUri, code_verifier: pending.verifier,
  });
}

let refreshing: Promise<Kept> | null = null;

/** A token for the service, renewed when it is about to run out. Null when the person has to sign in. */
export async function token(config: Config): Promise<string | null> {
  const now = kept();
  if (!now) {
    return null;
  }
  if (now.expires - Date.now() > 60_000) {
    return now.access;
  }
  if (!now.refresh) {
    return null;
  }
  try {
    refreshing ??= exchange(config, { grant_type: 'refresh_token', refresh_token: now.refresh, scope: config.signIn.scope });
    return (await refreshing).access;
  } catch {
    localStorage.removeItem(KEPT);
    return null;
  } finally {
    refreshing = null;
  }
}

export function signedIn(): boolean {
  return kept() !== null;
}

export function signOut(): void {
  localStorage.removeItem(KEPT);
}
