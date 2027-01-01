export type SettingsTabId = 'dashboards' | 'events' | 'retention' | 'users' | 'api-keys' | 'ai-mcp' | 'updates';

export interface SettingsTab {
  id: SettingsTabId;
  label: string;
  icon: string;
  /** The least role that has the tab. What is behind it the server refuses to the roles below. */
  role: 'manager' | 'admin';
}

/** Ordered definition of all Settings tabs, each the role's that may use it (docs/ROLES.md). */
export const SETTINGS_TABS: readonly SettingsTab[] = [
  { id: 'dashboards', label: 'Dashboards', icon: 'layout-dashboard', role: 'manager' },
  { id: 'events',     label: 'Events',     icon: 'list',             role: 'manager' },
  // Saving a window and running enforcement delete stored data for good.
  { id: 'retention',  label: 'Retention',  icon: 'database',         role: 'admin' },
  { id: 'users',      label: 'Users',      icon: 'users',            role: 'admin' },
  // A manager's within their own view scopes: see the section.
  { id: 'api-keys',   label: 'API Keys',   icon: 'key',              role: 'manager' },
  // Every change here widens or narrows what leaves the server for an AI assistant, and the
  // preview on its Masking tab shows an event as stored.
  { id: 'ai-mcp',     label: 'AI / MCP',   icon: 'bot',              role: 'admin' },
  { id: 'updates',    label: 'Updates',    icon: 'download',         role: 'admin' },
];
