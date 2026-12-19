// ADR 0094 §2: Google returns here after the owner signs in. This static page changes nothing itself: it removes the one-time code and
// state from the address bar at once, then hands them over a same-origin BroadcastChannel to the JARVIS tab that started the sign-in.
// That tab checks the state is its own and posts the code to Core with owner step-up. Nothing is stored, logged or sent anywhere else.
const params = new URLSearchParams(location.search);
const code = params.get('code'), state = params.get('state'), refused = params.has('error');
history.replaceState(null, '', location.pathname);
const status = document.getElementById('status');
const say = text => { status.textContent = text; };
const usable = value => typeof value === 'string' && value.length > 0 && value.length <= 2048 && /^[\x21-\x7e]+$/.test(value);
if (!usable(state) || (!refused && !usable(code))) say('This page only finishes a Gmail sign-in started in JARVIS. Go back to JARVIS and choose Connect Gmail.');
else if (typeof BroadcastChannel !== 'function') say('This browser can’t hand the sign-in back to JARVIS. Use a current browser and try again.');
else {
  const channel = new BroadcastChannel('jarvis-mail-signin');
  let received = false;
  channel.addEventListener('message', event => {
    if (event.data?.type !== 'received' || event.data.state !== state) return;
    received = true; channel.close();
    say(refused ? 'JARVIS was told the sign-in was cancelled. You can close this tab.' : 'Handed back to JARVIS. Finish in the JARVIS tab; you can close this one.');
  });
  channel.postMessage(refused ? { type: 'google-reply', state, code: null } : { type: 'google-reply', state, code });
  say('Handing the sign-in back to JARVIS…');
  setTimeout(() => { if (!received) { channel.close(); say('The JARVIS tab that started this sign-in didn’t answer. Go back to it and choose Connect Gmail again.'); } }, 4000);
}
