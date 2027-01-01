# Roles: who may do what

A user has one **role** — `viewer`, `manager` or `admin` — and a set of **view scopes**: Logs, Metrics, Traces, Stats.
The role says what they may do with the server, the scopes say which signals they may see. An administrator sets both in
**Settings → Users**, for a user or for everybody of a domain who signs in through Google or Microsoft. An administrator
holds every scope.

| What | viewer | manager | admin |
|------|--------|---------|-------|
| Logs, Query, Traces, Metrics, Stats | by view scope | by view scope | yes |
| One's own saved queries | with the Logs or the Traces scope | with the Logs or the Traces scope | yes |
| The queries the AI saved | see and copy those over what their scopes cover | see and copy those over what their scopes cover | yes, and delete |
| One's own search history | yes | yes | yes |
| Alerts: see the rules, what fires, the history, silences and maintenance | yes | yes | yes |
| Alerts: acknowledge, silence, maintenance windows | no | yes | yes |
| Alerts: rules and their channels, and the drafts of rules the AI proposes | no | no | yes |
| Settings | no | yes | yes |
| State of the server (Settings → Dashboards, `GET /api/diagnostics`) and of the cluster's nodes | no | yes | yes |
| API keys | no | within their own view scopes | yes |
| AI / MCP administration | no | no | yes |
| Retention, storage limit, deleting events, users, updates | no | no | yes |

The server holds to the table, not the page: what a role may not do is answered `403`, whoever asks for it. The page then
leaves out what the role does not have — the entry in the menu, the tab, the button — and the address of such a page leads
to one the user has. Stats shows a band for each signal among the user's scopes.
In Settings a manager has Dashboards, Events and API Keys; an administrator has every tab.

## API keys of a manager

A key goes on working whoever made it, so a manager can give one no more than they have themselves, signal by signal:

| To give a key | a manager needs the scope |
|---------------|---------------------------|
| writing or reading of traces | Traces |
| writing or reading of metrics | Metrics |
| writing of logs | Logs |
| reading of logs | Logs and Stats: such a key opens the statistics too |

- It is the same when a key is made and when its rights are changed. Rights left out of a request to make a key are the
  writing of all three signals, and are measured like any others.
- **A key that covers more than the manager sees** is in their list, which holds no secret, and that is all: only an
  administrator renames it, changes its rights or deletes it. Any of these may reach a signal the manager has no say over.
- What counts is the role and the scopes the manager has at that moment, whatever they were when the manager signed in.
- **Taking a scope or the role from a manager does not change the keys that are there**, those the manager made included.
  Look through **Settings → API Keys** when you do it: the list says who made each key and what it covers.

## When a change of role takes effect

**What is taken away is gone at once.** A signed-in user carries the role and the scopes in an access token, and a token
that carries more than its user has now is refused with `401` on every endpoint; a live tail it opened is cut. The user
stays signed in: the page renews the token and goes on with the rights they have. A script that signs in as a user does the
same with `POST /api/auth/refresh`, or signs in again.

**What is added comes with the next token**, within 15 minutes. A change of the name alone changes nothing else.

## What is not a user

Three credentials have no role, and none of them opens anything of a role's:

- an **API key** writes the signals it is given (`POST /api/events`, OTLP) and reads, through the same endpoints as the
  Logs, Query, Traces, Metrics and Stats pages, those it is given to read;
- the **key of an AI profile** opens `/mcp` and nothing else: see [MCP.md](MCP.md);
- the **replication secret** is how the nodes of a cluster know each other: see
  [CONFIGURATION.md](CONFIGURATION.md#replication-options-ametoreplication).
