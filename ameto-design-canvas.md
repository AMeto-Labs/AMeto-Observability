# ameto-design-canvas.md — retention section screen change

**Date:** 2026-12-28
**Owner approval:** given (2026-12-28, session reply "да делай")

## What changes

| Element | Before | After |
|---|---|---|
| `client/src/app/pages/settings/sections/retention-section/retention-section.ts:64` | `readonly metricsDays = signal(30)` | `readonly metricsDays = signal(90)` |

## Why

The server default `MetricsDays` was changed from 30 to 90 days (retention patch `work-2026-12-28.patch`, applied on branch `metrics`). The client's initial value of 30 only mattered when `GET /api/retention` failed — then the form showed 30, and a user click on "Save" would write 30 back to the server, silently cutting metric retention from 90 to 30 days. Changing the initial signal to 90 keeps client and server defaults aligned even when the load request fails.

## Visual impact

None. The `dot-metrics` CSS class is unchanged; no new colors, no violet/purple on screens. No HTML or SCSS changes.

## Risk

Low. The value is overwritten by `r.metricsDays` on successful GET (line 132). The signal default is only a fallback.
