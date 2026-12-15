import { render } from 'preact';
import { App } from './app';
import { Bluesky, words } from './bluesky';
import { NotAllowed, Service } from './service';
import { type Config, finishSignIn, returning, signedIn, signIn, signOut } from './signin';

const root = document.getElementById('app')!;

function Welcome({ config, trouble, signedInWithoutRole }: { config: Config | null; trouble?: string; signedInWithoutRole?: boolean }) {
  return (
    <div class="welcome">
      <div class="card welcome-card">
        <h1 class="title-lg">Social Desk</h1>
        <p class="quiet">Project Euthyna’s social media work.</p>
        {trouble ? <p class="trouble" role="alert">{trouble}</p> : null}
        {config ? (
          <button class="button primary block" onClick={() => { if (signedInWithoutRole) { signOut(); } void signIn(config); }}>
            {signedInWithoutRole ? 'Sign in with another account' : 'Sign in'}
          </button>
        ) : null}
      </div>
    </div>
  );
}

async function start() {
  let config: Config;
  try {
    config = (await (await fetch('/desk/config.json')).json()) as Config;
  } catch {
    render(<Welcome config={null} trouble="The service didn’t answer. Try again in a minute." />, root);
    return;
  }
  if (returning()) {
    try {
      await finishSignIn(config);
    } catch (e) {
      render(<Welcome config={config} trouble={words(e)} />, root);
      return;
    }
  }
  if (!signedIn()) {
    render(<Welcome config={config} />, root);
    return;
  }
  const service = new Service(config);
  let me: { name: string | null; canChange: boolean };
  try {
    me = await service.me();
  } catch (e) {
    render(e instanceof NotAllowed
      ? <Welcome config={config} signedInWithoutRole trouble="You are signed in, but your account doesn’t have a role on the social service. Ask for Social.Read, and Social.Posts.Write to mark posts and change the follow list." />
      : <Welcome config={config} trouble={signedIn() ? words(e) : undefined} />, root);
    return;
  }
  const bluesky = new Bluesky();
  try {
    await bluesky.start(config);
  } catch (e) {
    bluesky.trouble = `Bluesky accounts can’t be used right now: ${words(e)}`;
  }
  render(<App config={config} service={service} bluesky={bluesky} me={me} />, root);
}

void start();
