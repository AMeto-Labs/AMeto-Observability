import { describe, it, expect } from 'vitest';
import { loginOf } from './auth.service';

/** An access token as the server writes one: its payload base64url, its bytes UTF-8. */
function token(payload: object): string {
  let bin = '';
  for (const b of new TextEncoder().encode(JSON.stringify(payload))) bin += String.fromCharCode(b);
  return `e30.${btoa(bin).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')}.signature`;
}

/** The login the page shows for who acted — the name the server writes into a forgotten group's note. */
describe('the login an access token names', () => {
  it('reads the name the server writes, in any script', () => {
    expect(loginOf(token({ unique_name: 'aigerim', role: 'manager' }))).toBe('aigerim');
    expect(loginOf(token({ unique_name: 'Айгерім Әлі?>' }))).toBe('Айгерім Әлі?>');
    expect(loginOf(token({ 'http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name': 'ops' }))).toBe('ops');
  });

  it('is null for no token, one that names nobody, and one it cannot read', () => {
    expect(loginOf(null)).toBeNull();
    expect(loginOf(token({ role: 'admin' }))).toBeNull();
    expect(loginOf(token({ unique_name: '' }))).toBeNull();
    expect(loginOf('not-a-token')).toBeNull();
    expect(loginOf('a.%%%.b')).toBeNull();
  });
});
