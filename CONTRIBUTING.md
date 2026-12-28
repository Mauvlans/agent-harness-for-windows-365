# Contributing

Thanks for helping. Issues and pull requests are welcome.

## Before you open a pull request

1. **Server tests:** `dotnet test tests/AgentHarness.Tests.csproj` (.NET 10 SDK; recording tests need `ffmpeg`).
2. **Browser tests:** install Playwright once, then run the UI suite:
   ```bash
   npm install --prefix "$TMPDIR/harness-ui-tools" playwright
   "$TMPDIR/harness-ui-tools/node_modules/.bin/playwright" install chromium
   NODE_PATH="$TMPDIR/harness-ui-tools/node_modules" node --test tests/ui/frontend.test.cjs
   ```
   `UI_SCREENSHOTS=<dir>` also saves every page in light and dark.
3. **Installer changes:** keep `infra/azure/deploy.ps1` and `deploy.sh` in step; both must stay re-runnable
   (find before create) and must not create billable objects without asking.

The CI workflow runs both suites on every pull request.

## Ground rules

- Never commit real tenant IDs, credentials, recordings or screenshots of real Cloud PCs. Use sample values.
- Keep user-facing text plain: say what happens and what to do next.
- One change per pull request, with tests for new behaviour.
