# ADR 004 — Browser-only product channel

Status: accepted.

## Context

The Harness started from Microsoft's MIT-licensed Windows 365 for Agents playground sample, which is a
Microsoft Teams / Bot Framework agent. Keeping Teams as a product channel would cost every organization a bot
registration, Teams Developer Portal setup with no CLI path, a public Bot-JWT endpoint, and a shared session
lease so Teams and the browser can't drive one Cloud PC at the same time.

## Decision

1. The browser workspace is the only end-user channel. It handles Microsoft Entra sign-in, its own
   back-end-for-frontend API under `/ui`, chat, live viewing, take/return control and ending sessions.
2. Cloud PC sessions use the Windows 365 for Agents partner session API and the Agent 365 tools (MCP)
   service with the agent user's token. No Teams turn is needed.
3. Teams-only code paths are not part of the product and are not exposed.

## Consequences

- Install needs only Entra objects the guided script can create (blueprint, agent identity, agent user,
  web sign-in app) plus the Cloud PC pool.
- One channel owns each Cloud PC session, so there is no cross-channel lease.
