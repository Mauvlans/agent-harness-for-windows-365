# Browser tests

`frontend.test.cjs` uses Node's built-in test runner and Playwright Chromium. Production has no Node or
Playwright dependency; the .NET app serves `src/wwwroot` directly.

```sh
scripts/fetch-vendor.sh                                    # once: pinned screen-share script
npm install --prefix "$TMPDIR/harness-ui-tools" playwright@1.64.1
"$TMPDIR/harness-ui-tools/node_modules/.bin/playwright" install chromium
NODE_PATH="$TMPDIR/harness-ui-tools/node_modules" node --test tests/ui/frontend.test.cjs
```

- `CHROMIUM_PATH=/path/to/chrome` uses an existing Chromium.
- `UI_SCREENSHOTS=<dir>` saves every page and dialog in light and dark, at 1440 px and 390 px.

The test server binds 127.0.0.1 on an ephemeral port. Every `/ui` response (identity, messages, snapshots,
tickets, recordings, presenters) is a local fixture; no Microsoft API, tenant, pool or agent is contacted.
Static assets are the exact production files.
