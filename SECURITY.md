# Security

Please **don't open a public issue** for a security problem. Report it privately through GitHub:
**Security → Report a vulnerability** on this repository. Include what you found, how to reproduce it and
which version (image digest or commit) you ran.

You can expect an acknowledgement within a week. Fixes ship as a new image; existing installs pick them up
with `deploy.ps1 -Update` / `deploy.sh --update`.

## Design notes for reviewers

- Each organization runs its own copy; there is no shared service.
- The app holds no secrets: Azure resources, the agent blueprint and the web sign-in app are reached through
  the app's user-assigned managed identity (federated credentials).
- Only allow-listed Microsoft Entra object IDs in the installing tenant can sign in. Owners come from the
  installer; owners can add presenters, who are stored by object ID only.
- Writes require a same-origin request and an anti-forgery token. A strict Content Security Policy forbids
  inline scripts and styles.
- Recordings are screenshots, kept 7 days by default, on private storage. Pause recording before typing
  credentials on a Cloud PC.
