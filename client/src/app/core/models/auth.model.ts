export type UserRole = 'admin' | 'manager' | 'viewer';
export type UserProvider = 'local' | 'google' | 'microsoft';

/** What a role can do, in the one line shown where it is chosen. The whole table: docs/ROLES.md. */
export const ROLE_HINTS: Readonly<Record<UserRole, string>> = {
  viewer:  'Sees the signals they are allowed, and the alerts. No Settings.',
  manager: 'Also acknowledges and silences alerts, sees the server\'s state, and gives API keys within their own scopes.',
  admin:   'Everything: alert rules, retention, users, AI access and updates, with every scope.',
};

/** Per-user read scopes (mirror of the server's ViewPermissions bit flags). */
export const enum ViewPermission {
  Logs    = 1,
  Metrics = 2,
  Traces  = 4,
  Stats   = 8,
}

/** Every scope granted — the value stored for admins and unrestricted users. */
export const ALL_VIEW_PERMISSIONS =
  ViewPermission.Logs | ViewPermission.Metrics | ViewPermission.Traces | ViewPermission.Stats;

export interface UserDto {
  id: string;
  username: string;
  displayName: string;
  email: string;
  provider: UserProvider;
  role: UserRole;
  permissions: number;
  createdAt: string;
  /** Blocked by an admin: no sign-in, refresh or request is accepted until unblocked. */
  blocked: boolean;
}

/** One signed-in browser of a user, as the user detail page lists it. */
export interface UserSessionDto {
  createdAt: string;
  lastUsedAt: string;
  /** When the session lapses unless it is used again (each use extends it). */
  expiresAt: string;
  userAgent: string;
  ip: string;
}

/** The user detail page's view: the user plus their live sessions. */
export interface UserDetailDto extends UserDto {
  sessions: UserSessionDto[];
}

/** API-key permission bit flags (mirror of the server's ApiKeyPermissions).
 *  Low three = ingest (write); the Read* bits = query (read) per signal. */
export const enum ApiKeyPermission {
  Logs        = 1,
  Traces      = 2,
  Metrics     = 4,
  ReadLogs    = 8,
  ReadTraces  = 16,
  ReadMetrics = 32,
}

/**
 * The rights a user with these view scopes may give an API key: signal by signal, those of what
 * they may see themselves. Reading the logs takes Stats as well, because such a key opens it.
 * Mirrors the server's ApiKeyScopes, which refuses anything wider.
 */
export function keyRightsWithin(scopes: number): number {
  const sees = (scope: number) => (scopes & scope) === scope;
  return (sees(ViewPermission.Logs)    ? ApiKeyPermission.Logs : 0)
       | (sees(ViewPermission.Traces)  ? ApiKeyPermission.Traces  | ApiKeyPermission.ReadTraces  : 0)
       | (sees(ViewPermission.Metrics) ? ApiKeyPermission.Metrics | ApiKeyPermission.ReadMetrics : 0)
       | (sees(ViewPermission.Logs | ViewPermission.Stats) ? ApiKeyPermission.ReadLogs : 0);
}

export interface ApiKeyDto {
  id: string;
  name: string;
  description: string;
  permissions: number;
  keyPreview: string;
  createdBy: string;
  createdAt: string;
}

export interface CreatedApiKeyDto {
  id: string;
  name: string;
  description: string;
  permissions: number;
  key: string;
  createdBy: string;
  createdAt: string;
}

export interface OAuthDomainDto {
  id: string;
  provider: 'google' | 'microsoft';
  domain: string;
  role: UserRole;
  /** Default view scopes granted to users auto-provisioned by this rule. */
  permissions: number;
  createdAt: string;
}

export interface LoginResponseDto {
  token: string;
  expiresIn: number;
  role: UserRole;
  /** Effective view-scope bitmask (admin → all). Falls back to the JWT `perm` claim. */
  permissions?: number;
}

export interface AuthProvidersDto {
  local: boolean;
  google: boolean;
  microsoft: boolean;
}
