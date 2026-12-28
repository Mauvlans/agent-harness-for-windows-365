# 008 — Presenters managed in Studio

Date: 2026-12-28 · Status: accepted

## Context

Studio admits only allow-listed Entra object IDs (`Frontend:AllowedPresenterOids`), set by the installer. Changing
the list meant re-running the installer. The Fluent workspace adds a Presenters page so an organization can manage
who uses its Studio without redeploying.

## Decision

- **Owners** are the installer's `Frontend:AllowedPresenterOids`. They can add and remove presenters in Studio and
  cannot be removed in Studio (no lock-out from the UI).
- **Added presenters** are stored as object IDs in `<ChatStatePath>/access/presenters.json` on the private share.
  Authorization checks owners first, then this list; tenant and object-ID shape checks are unchanged.
- The browser sends only an object ID. The server reads the person from Microsoft Graph (`/users/{id}`) before
  adding them, so names and emails are never taken from the request.
- People search and that lookup use the **web sign-in app's own identity** (application permission
  `User.ReadBasic.All`, granted by the installer). The presenter's sign-in token is not used and no new scopes are
  requested at sign-in, so session cookies don't grow.
- Missing permission is reported (`directory_permission_missing`) with the fix (run the installer update); Studio
  keeps working and the list still shows owners by object ID.

## Consequences

- One more Graph application permission on the sign-in app. It reads names, emails and photos of users only.
- Removing a presenter takes effect on their next request; their saved prompts and recordings expire normally.
