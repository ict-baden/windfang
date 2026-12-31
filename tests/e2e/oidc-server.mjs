// SPDX-License-Identifier: MIT
// Kleiner OpenID-Anbieter auf 127.0.0.1 für die Browsertests. Er meldet jeden sofort als die eingestellte Person an.
import { createHash, generateKeyPairSync, randomUUID, sign } from 'node:crypto';
import { createServer } from 'node:http';

const encode = (x) => Buffer.from(typeof x === 'string' ? x : JSON.stringify(x)).toString('base64url');

/** @param {{clientId: string, clientSecret: string, person: object}} o person: Angaben im ID-Token */
export async function startOidc(o) {
  const { publicKey, privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });
  const codes = new Map();
  let url = '';
  const seen = { signOuts: 0 };
  const server = createServer(async (request, response) => {
    const at = new URL(request.url, url);
    const json = (body, status = 200) => { response.writeHead(status, { 'Content-Type': 'application/json' }); response.end(JSON.stringify(body)); };
    const to = (address) => { response.writeHead(302, { Location: String(address) }); response.end(); };
    if (at.pathname === '/.well-known/openid-configuration') {
      json({ issuer: url, authorization_endpoint: url + '/authorize', token_endpoint: url + '/token', jwks_uri: url + '/keys', end_session_endpoint: url + '/end', response_types_supported: ['code'], subject_types_supported: ['public'],
        id_token_signing_alg_values_supported: ['RS256'], code_challenge_methods_supported: ['S256'], token_endpoint_auth_methods_supported: ['client_secret_basic', 'client_secret_post'] });
    } else if (at.pathname === '/keys') json({ keys: [{ ...publicKey.export({ format: 'jwk' }), kid: 'k1', use: 'sig', alg: 'RS256' }] });
    else if (at.pathname === '/authorize') {
      const q = Object.fromEntries(at.searchParams);
      const code = randomUUID();
      codes.set(code, q);
      const back = new URL(q.redirect_uri);
      back.searchParams.set('code', code);
      back.searchParams.set('state', q.state);
      to(back);
    } else if (at.pathname === '/token') {
      let text = '';
      for await (const part of request) text += part;
      const form = new URLSearchParams(text);
      const q = codes.get(form.get('code'));
      codes.delete(form.get('code'));
      const basic = Buffer.from((request.headers.authorization || '').replace(/^Basic /, ''), 'base64').toString();
      const known = basic === `${o.clientId}:${o.clientSecret}` || (form.get('client_id') === o.clientId && form.get('client_secret') === o.clientSecret);
      if (!q || !known || createHash('sha256').update(form.get('code_verifier') || '').digest('base64url') !== q.code_challenge) { json({ error: 'invalid_grant' }, 400); return; }
      const now = Math.floor(Date.now() / 1000);
      const body = encode({ alg: 'RS256', kid: 'k1', typ: 'JWT' }) + '.' + encode({ iss: url, aud: o.clientId, iat: now, exp: now + 300, nonce: q.nonce, ...o.person });
      json({ access_token: randomUUID(), token_type: 'Bearer', expires_in: 300, id_token: body + '.' + sign('sha256', Buffer.from(body), privateKey).toString('base64url') });
    } else if (at.pathname === '/end') { seen.signOuts++; to(at.searchParams.get('post_logout_redirect_uri')); } else json({ error: 'not_found' }, 404);
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', () => resolve()));
  url = 'http://127.0.0.1:' + /** @type {any} */ (server.address()).port;
  return { url, seen, stop: () => new Promise(resolve => { server.closeAllConnections(); server.close(() => resolve()); }) };
}
